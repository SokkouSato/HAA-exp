#define _WIN32_WINNT 0x0601
#include <atomic>
#define HAA_SPLIT 4
#include "core.inc"
#include "local.hpp"
namespace ui {
NO_AVX bool cpu_supported(){return detect_cpu_support();}
Net::Net(const wstring& path):w(DEPTH),mem(576*CAP){
    auto f=file(path,L"rb");uint32_t hdr[4];get(f.get(),hdr,16);
    require(hdr[0]==MAGIC&&hdr[1]==1&&hdr[2]<=1&&hdr[3]==DEPTH,"invalid v6 weights");
    if(hdr[2]){
        vector<uint16_t> tmp(DEPTH);get(f.get(),tmp.data(),tmp.size()*2);
        unpack_f16_to_f32(tmp.data(),w.data(),DEPTH);
    }else get(f.get(),w.data(),w.size()*4);
    require(fgetc(f.get())==EOF,"weight length");
    for(float v:w)require(isfinite(v),"nonfinite weight");
}
void Net::prepare(const uint8_t* data,int width,int h,int stride,int W,float* dst){
    require(!preprocess_bgr_to_nchw(data,h,width,stride,dst,W),"preprocess");
}
const float* Net::neck(const uint8_t* data,int width,int h,int stride,int W,bool parallel){
    require(data&&width>=3&&width<=8192&&h>=3&&h<=2048&&stride>=width*3&&stride<=(1<<20)&&W>=64&&W<=CAP&&W%16==0,"feature input");
    const int T=W/8,half=W*288;
    auto a=mem.data(),b=a+half,p=w.data();
    require(!preprocess_bgr_to_nchw(data,h,width,stride,b,W),"preprocess");
    split_enabled=parallel;
    run_backbone_neck_dw(b,W,p,a,half,a);
    gemm<GemmMode::HSWISH>(a,p+OFF_neck_pw1d,b,T,160,160);
    split_enabled=false;
    return b;
}
void linear(const float* x,const float* packed,float* y,int T,int k,int n){
    gemm<GemmMode::PLAIN>(x,packed,y,T,k,n);
}
void Net::features(const uint8_t* data,int width,int h,int stride,int W,float* dst,bool parallel){
    static_assert(OFF_linear0==PROJECTION,"unexpected linear0 offset");
    require(dst,"feature output");
    auto b=neck(data,width,h,stride,W,parallel);
    split_enabled=parallel;
    linear(b,w.data()+PROJECTION,dst,W/8,NECK,DIM);
    split_enabled=false;
}
void project(const float* x,const float* packed,float* y,int T,int channels,bool parallel){
    split_enabled=parallel;gemm<GemmMode::PLAIN>(x,packed,y,T,80,channels);split_enabled=false;
}
void addContext(const float* src,const float* packed,float* y,int T,int pitch,bool parallel){
    // Work in blocks to avoid large stack frames or heap allocation inside each read.
    float features[32*CTX_DIM],output[32*JP_CONTEXT_SIZE];
    split_enabled=parallel;
    for(int lo=0;lo<T;lo+=32){
        int count=min(32,T-lo);
        for(int i=0;i<count;i++)sides(src,lo+i,T,features+i*CTX_DIM);
        gemm<GemmMode::PLAIN>(features,packed,output,count,CTX_DIM,JP_CONTEXT_SIZE);
        for(int i=0;i<count;i++)for(int j=0;j<JP_CONTEXT_SIZE;j++)
            y[(lo+i)*pitch+j]+=output[i*JP_CONTEXT_SIZE+j];
    }
    split_enabled=false;
}
void packContext(const float* w,float* packed){
    for(int j=0;j<JP_CONTEXT_SIZE;j++){
        for(int i=0;i<CTX_DIM;i++)packed[(j/16*CTX_DIM+i)*16+j%16]=w[i*JP_CONTEXT_SIZE+j];
        packed[CTX_DIM*JP_CONTEXT_SIZE+j]=0;
    }
}
void pack_head(const float* w,float* packed,int n){
    for(int i=0;i<=80;i++)for(int j=0;j<n;j++)packed[offset(i,j,n)]=w[i*n+j];
}
void half_pack(const float* src,uint16_t* dst,size_t n){for(size_t i=0;i<n;i++)dst[i]=_cvtss_sh(src[i],0);}
void half_open(const uint16_t* src,float* dst,size_t n){unpack_f16_to_f32(src,dst,int(n));}
// Find the maximum in parallel, then the first matching index in class order.
// Most time steps are blank. Do not compute their softmax denominators.
static inline int bestClass(const float* row,int n){
    V a=splat(-INFINITY),b=a,c=a,d=a;int i=0;
    for(;i+32<=n;i+=32){
        a=_mm256_max_ps(a,load8(row+i));b=_mm256_max_ps(b,load8(row+i+8));
        c=_mm256_max_ps(c,load8(row+i+16));d=_mm256_max_ps(d,load8(row+i+24));
    }
    a=_mm256_max_ps(_mm256_max_ps(a,b),_mm256_max_ps(c,d));
    for(;i+8<=n;i+=8)a=_mm256_max_ps(a,load8(row+i));
    float best=hmax8(a);
    for(;i<n;i++)best=max(best,row[i]);
    require(isfinite(best),"nonfinite candidate");
    if(best==row[0])return 0;
    V match=splat(best);i=0;
    for(;i+8<=n;i+=8){
        unsigned mask=_mm256_movemask_ps(_mm256_cmp_ps(load8(row+i),match,_CMP_EQ_OQ));
        if(mask)return i+__builtin_ctz(mask);
    }
    for(;i<n;i++)if(row[i]==best)return i;
    throw runtime_error("invalid argmax");
}
static inline float probability(const float* row,int n,float best){
    V denom=_mm256_setzero_ps(),maximum=splat(best),threshold=splat(best-24);
    int j=0;
    for(;j+8<=n;j+=8){
        V z=load8(row+j);
        V keep=_mm256_cmp_ps(z,threshold,_CMP_GT_OQ);
        if(!_mm256_movemask_ps(keep))continue;
        denom=_mm256_add_ps(denom,_mm256_and_ps(exp8(_mm256_sub_ps(z,maximum)),keep));
    }
    double sum=hsum8(denom);
    for(;j<n;j++)if(row[j]>best-24)sum+=expf(row[j]-best);
    require(isfinite(sum)&&sum>=1.,"invalid probability");
    return float(1./sum);
}
Prediction decode(const float* y,int T,const wstring& dict,int pitch){
    Prediction pred;float sum=0,mn=1;int last=0,n=int(dict.size());
    for(int t=0;t<T;t++){
        auto row=y+t*pitch;
        int id=bestClass(row,n);
        if(id&&id!=last){
            float p=probability(row,n,row[id]);
            mn=min(mn,p);sum+=p;pred.text+=dict[id];
        }
        last=id;
    }
    if(!pred.text.empty()){pred.confidence=sum/pred.text.size();pred.minimum=mn;}
    return pred;
}
}
