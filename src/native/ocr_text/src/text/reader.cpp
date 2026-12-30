#define HAA_BUILD
#include "engine.hpp"
void* haa_text_open(const wchar_t* path,int gpu,char* msg,int n){
    if(msg&&n>0)*msg=0;
    try{
        require(path&&*path&&(gpu==0||gpu==1),"invalid model path or device");
        require(cpu_supported(),"requires AVX2/FMA/F16C");
        return new Reader(path,gpu!=0,msg,n);
    }catch(const exception& e){if(msg&&n>0)snprintf(msg,n,"%s",e.what());return nullptr;}
    catch(...){return nullptr;}
}
void haa_text_close(void* ptr){delete static_cast<Reader*>(ptr);}
void haa_text_fallback(void* ptr,HaaFallback fn,void* user){
    if(ptr){auto& r=*static_cast<Reader*>(ptr);r.extra=fn;r.user=user;}
}
int haa_text_read(void* ptr,const HaaImage* roi,int lang,int mode,const char* expected,HaaResult* out){
    if(!out)return HAA_INVALID;
    *out={};
    if(!ptr||!valid(roi)||lang< -1||lang>3||mode<0||mode>HAA_EXTERNAL)return HAA_INVALID;
    try{
        wstring key;
        if(expected&&*expected){
            if(strlen(expected)>=1024)return HAA_INVALID;
            try{key=norm(wide(expected));}catch(...){return HAA_INVALID;}
            if(key.empty())return HAA_INVALID;
        }
        return readImpl(*static_cast<Reader*>(ptr),roi,lang,mode,key,*out);
    }catch(...){*out={};return HAA_FAILED;}
}
int haa_text_all(void* ptr,const HaaImage* roi,HaaResult* results,int capacity){
    if(!results||capacity<5)return HAA_INVALID;
    fill_n(results,5,HaaResult{});
    if(!ptr||!valid(roi))return HAA_INVALID;
    try{
        auto& r=*static_cast<Reader*>(ptr);int T=r.prepare(*roi);
        for(int mode:{HAA_UI,HAA_JAPANESE,HAA_DIGITS,HAA_WIDE})
            emit(results[mode-1],r.predict(mode,T),mode);
        // The first 6906 columns of the wide projection are the original ones.
        // Decode them with their own softmax, saving an extra matrix multiply.
        emit(results[HAA_GENERAL-1],decode(r.y.data(),T,r.original,r.jpPitch),HAA_GENERAL);
        for(int j=0;j<5;j++)results[j].feature_passes=1;
        return HAA_ACCEPTED;
    }catch(...){fill_n(results,5,HaaResult{});return HAA_FAILED;}
}
