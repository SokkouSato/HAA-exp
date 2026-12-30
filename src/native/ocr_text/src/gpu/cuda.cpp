// Native CUDA Driver API. Loaded only when explicitly requested on Windows x64.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <cstdio>
#include <cstdint>
#include <cstring>
#include <algorithm>
#include <memory>
#include <string>
#include <stdexcept>
extern "C" IMAGE_DOS_HEADER __ImageBase;
namespace {
using Ptr=uint64_t;
using Handle=void*;
static_assert(sizeof(void*)==8,"CUDA x64 only");
// CUDA 12 driver signatures. No cudart, NVRTC or toolkit needed at runtime.
#define CUDA_FNS(X) \
 X(Init,unsigned) X(GetErrorName,int,const char**) X(DriverGetVersion,int*) \
 X(DeviceGet,int*,int) X(DeviceGetName,char*,int,int) X(DeviceGetAttribute,int*,int,int) \
 X(DevicePrimaryCtxRetain,Handle*,int) X(DevicePrimaryCtxRelease_v2,int) \
 X(CtxPushCurrent_v2,Handle) X(CtxPopCurrent_v2,Handle*) \
 X(StreamCreate,Handle*,unsigned) X(StreamSynchronize,Handle) X(StreamDestroy_v2,Handle) \
 X(ModuleLoadData,Handle*,const void*) X(ModuleUnload,Handle) X(ModuleGetFunction,Handle*,Handle,const char*) \
 X(MemAlloc_v2,Ptr*,size_t) X(MemFree_v2,Ptr) X(MemAllocHost_v2,void**,size_t) X(MemFreeHost,void*) \
 X(MemcpyHtoD_v2,Ptr,const void*,size_t) \
 X(MemcpyHtoDAsync_v2,Ptr,const void*,size_t,Handle) X(MemcpyDtoHAsync_v2,void*,Ptr,size_t,Handle) \
 X(LaunchKernel,Handle,unsigned,unsigned,unsigned,unsigned,unsigned,unsigned,unsigned,Handle,void**,void**) \
 X(StreamBeginCapture_v2,Handle,int) X(StreamEndCapture,Handle,Handle*) \
 X(GraphInstantiateWithFlags,Handle*,Handle,unsigned long long) X(GraphDestroy,Handle) \
 X(GraphExecDestroy,Handle) X(GraphLaunch,Handle,Handle)
struct Cuda {
#define FIELD(n,...) int (WINAPI *n)(__VA_ARGS__)=nullptr;
    CUDA_FNS(FIELD)
#undef FIELD
    HMODULE driver=nullptr;
    Handle ctx=nullptr,stream=nullptr,module=nullptr,fn[7]{};
    int device=0;
    Ptr weights=0,a=0,b=0;
    void *hostX=nullptr,*hostY=nullptr;
    struct Plan {int key=-1;uint64_t stamp=0;Handle exec=nullptr;};
    Plan plans[12];
    uint64_t clock=0;
    bool graph=true;
    int channels=32;
    void check(int s){
        if(!s)return;
        const char* name=nullptr;
        GetErrorName(s,&name);
        throw std::runtime_error(name?name:"CUDA status "+std::to_string(s));
    }
    struct Scope {
        Cuda* cu;
        explicit Scope(Cuda* c):cu(c){cu->check(cu->CtxPushCurrent_v2(cu->ctx));}
        ~Scope(){Handle prev=nullptr;cu->CtxPopCurrent_v2(&prev);}
    };
    ~Cuda(){
        if(ctx){
            if(!CtxPushCurrent_v2(ctx)){
                if(stream)StreamSynchronize(stream);
                for(auto& p:plans)if(p.exec)GraphExecDestroy(p.exec);
                if(module)ModuleUnload(module);
                for(auto ptr:{weights,a,b})if(ptr)MemFree_v2(ptr);
                if(hostX)MemFreeHost(hostX);
                if(hostY)MemFreeHost(hostY);
                if(stream)StreamDestroy_v2(stream);
                Handle prev=nullptr;CtxPopCurrent_v2(&prev);
            }
            DevicePrimaryCtxRelease_v2(device);
        }
        if(driver)FreeLibrary(driver);
    }
    void init(const float* p,char* msg,int len){
        driver=LoadLibraryExW(L"nvcuda.dll",nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32);
        if(!driver)throw std::runtime_error("NVIDIA CUDA driver unavailable");
#define BIND(n,...) {auto addr=GetProcAddress(driver,"cu" #n);if(!addr)throw std::runtime_error("missing cu" #n);memcpy(&n,&addr,sizeof addr);}
        CUDA_FNS(BIND)
#undef BIND
        check(Init(0));check(DeviceGet(&device,0));
        char name[256]={};
        int major,minor,version;
        check(DeviceGetName(name,sizeof name,device));check(DriverGetVersion(&version));
        check(DeviceGetAttribute(&major,75,device));check(DeviceGetAttribute(&minor,76,device));
        if(major*10+minor<75)throw std::runtime_error("requires compute capability 7.5 or later");
        check(DevicePrimaryCtxRetain(&ctx,device));
        Scope scope(this);
        check(StreamCreate(&stream,1));
        bool native=major==8&&minor>=6;
        auto self=reinterpret_cast<HMODULE>(&__ImageBase);
        auto res=FindResourceW(self,MAKEINTRESOURCEW(native?103:104),MAKEINTRESOURCEW(10));
        if(!res)throw std::runtime_error("embedded CUDA kernel missing");
        auto blob=LockResource(LoadResource(self,res));
        if(!blob)throw std::runtime_error("CUDA resource unreadable");
        check(ModuleLoadData(&module,blob));
        const char* names[]={"stem0","stem1","dw","se","pw","pool","neck"};
        for(int i=0;i<7;i++)check(ModuleGetFunction(fn+i,module,names[i]));
        check(MemAlloc_v2(&weights,(channels==32?536204:543932)*4));
        check(MemcpyHtoD_v2(weights,p,(channels==32?536204:543932)*4));
        auto transpose=[&](int off,int rows,int cols){
            float temp[160*40];
            for(int i=0;i<rows;i++)for(int j=0;j<cols;j++)temp[j*rows+i]=p[off+i*cols+j];
            check(MemcpyHtoD_v2(weights+4*off,temp,rows*cols*4));
        };
        auto se=[&](int off,int c){int h=c/4;transpose(off,h,c);transpose(off+c*h+h,c,h);};
        se(11568,48);se(47436,96);se(179492,160);
        check(MemAlloc_v2(&a,16*288*192*4));
        check(MemAlloc_v2(&b,16*288*192*4));
        check(MemAllocHost_v2(&hostX,16*144*192*4));
        check(MemAllocHost_v2(&hostY,16*24*channels*4));
        if(msg&&len>0)snprintf(msg,len,"%s sm_%d%d %s driver API %d %s",name,major,minor,native?"cubin":"PTX",version,graph?"graphs":"stream");
    }
    template<class... A>
    void launch(int id,int nx,int ny,int nt,Ptr x,Ptr y,A...args){
        void* params[]={&x,&weights,&y,&args...};
        check(LaunchKernel(fn[id],nx,ny,1,nt,1,1,0,stream,params,nullptr));
    }
    void enqueue(int W,int B){
        // W multiple of 16 ensures exact grids for stem, depthwise and neck.
        int w=W/4,T=W/8;
        Ptr x=a,y=b;
        check(MemcpyHtoDAsync_v2(x,hostX,B*144*W*4,stream));
        launch(0,B*288*W/128,1,128,x,y,W);
        launch(1,B*12*w*12/64,1,64,y,x,W/2);
        auto mm=[&](Ptr src,Ptr dst,int off,int m,int k,int n,int op){
            launch(4,(n+63)/64,(m+15)/16,64,src,dst,off,m,k,n,op);
        };
        auto block=[&](int H,int C,int D,int stride,int dw,int se,int p1,int p2){
            int M=H*w/stride;
            launch(2,B*M*C/128,1,128,x,y,dw,H,w,C,stride);
            if(se)launch(3,B,1,C*4,y,y,se,M,C);
            mm(y,x,p1,B*M,C,2*C,1);
            mm(x,y,p2,B*M,2*C,D,stride==1?2:0);
            std::swap(x,y);
        };
        block(12,48,48,1,11088,11568,12780,17484);
        block(12,48,48,1,22140,0,22620,27324);
        block(12,48,96,2,31980,0,32460,37164);
        block(6,96,96,1,46476,47436,52164,70788);
        block(6,96,96,1,89316,0,90276,108900);
        block(6,96,160,2,127428,0,128388,147012);
        block(3,160,160,1,177892,179492,192492,244012);
        block(3,160,160,1,295372,0,296972,348492);
        block(3,160,160,1,399852,0,401452,452972);
        launch(5,B*T*160/64,1,64,x,y,T);
        launch(6,B*T*160/64,1,64,y,x,T);
        mm(x,y,505292,B*T,160,160,3);
        if(channels==160){
            // Text models with a language-specific projection reuse these
            // neck features for both the original and adapted 80D sequence.
            check(MemcpyDtoHAsync_v2(hostY,y,B*T*channels*4,stream));
        }else{
            mm(y,x,531052,B*T,160,channels,0);
            check(MemcpyDtoHAsync_v2(hostY,x,B*T*channels*4,stream));
        }
    }
    Handle plan(int W,int B){
        int key=W*32+B;
        ++clock;
        Plan* slot=plans;
        for(auto& p:plans){
            if(p.key==key){p.stamp=clock;return p.exec;}
            if(p.stamp<slot->stamp)slot=&p;
        }
        if(slot->exec){check(GraphExecDestroy(slot->exec));*slot=Plan{};}
        Handle g=nullptr;
        check(StreamBeginCapture_v2(stream,1)); // thread-local capture
        try{enqueue(W,B);}
        catch(...){StreamEndCapture(stream,&g);if(g)GraphDestroy(g);throw;}
        check(StreamEndCapture(stream,&g));
        int status=GraphInstantiateWithFlags(&slot->exec,g,0);
        GraphDestroy(g);check(status);
        slot->key=key;slot->stamp=clock;
        return slot->exec;
    }
    void forward(const float* input,float* output,int W,int B){
        Scope scope(this);
        if(input!=hostX)memcpy(hostX,input,B*144*W*4);
        try{
            if(graph)check(GraphLaunch(plan(W,B),stream));
            else enqueue(W,B);
            check(StreamSynchronize(stream));
        }catch(...){StreamSynchronize(stream);throw;}
        memcpy(output,hostY,B*(W/8)*channels*4);
    }
};
}
static void* create_cuda(const float* p,char* msg,int len,bool graph,int channels){
    try{
        std::unique_ptr<Cuda> cu(new Cuda);
        cu->graph=graph;cu->channels=channels;
        cu->init(p,msg,len);
        return cu.release();
    }catch(const std::exception& e){if(msg&&len>0)snprintf(msg,len,"%s",e.what());return nullptr;}
}
void* make_cuda(const float* p,char* msg,int len,bool graph){
    return create_cuda(p,msg,len,graph,32);
}
void* make_cuda_text(const float* p,char* msg,int len,bool neck){
    return create_cuda(p,msg,len,true,neck?160:80);
}
int run_cuda_text(void* ptr,float* out,int w){
    auto cu=static_cast<Cuda*>(ptr);
    if(!cu||(cu->channels!=80&&cu->channels!=160)||!out||w<64||w>1536||w%16)return -1;
    try{cu->forward(static_cast<float*>(cu->hostX),out,w,1);return 0;}
    catch(...){return -4;}
}
float* cuda_input(void* ptr){return static_cast<float*>(static_cast<Cuda*>(ptr)->hostX);}
void free_cuda(void* ptr){delete static_cast<Cuda*>(ptr);}
int run_cuda(void* ptr,float* in,float* out,int w,int batch){
    if(!ptr||!in||!out||w<64||w>192||w%16||batch<1||batch>16)return -1;
    try{static_cast<Cuda*>(ptr)->forward(in,out,w,batch);return 0;}
    catch(...){return -4;}
}
