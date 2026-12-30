#pragma once
#include "extended.hpp"
namespace ui {
// The first C channels have a separate projection of the left and right
// neighborhood. All classes, including blank, also use center features.
constexpr int JP_CONTEXT_SIZE=224;
constexpr int CTX_DIM=2*DIM;
constexpr int CTX_WEIGHTS=(CTX_DIM+1)*JP_CONTEXT_SIZE;
inline wstring localKeys(const wstring& root,const wstring& all){
    wstring dict(1,0);
    auto append=[&](const wstring& s){
        for(auto c:s)if(all.find(c)!=wstring::npos&&dict.find(c)==wstring::npos)dict+=c;
    };
    wstring inventory=lines(root+L"ja.txt").at(0);
    append(L" 一二三八十口工力才夕卜入人刀大下上土士日目田本木千万又小");
    for(auto c:inventory)if(kana(c))append(wstring(1,c));
    append(L"・「」『』、。!?/-+()0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");
    wstring ascii;for(wchar_t c=32;c<127;c++)ascii+=c;
    append(ascii);append(inventory);
    for(auto& e:entries(root+L"words.tsv"))if(e.lang==2)append(e.name);
    require(dict.size()>JP_CONTEXT_SIZE&&dict.size()<3072,"local dictionary");
    return dict;
}
inline int align16(int n){return (n+15)/16*16;}
// Pool offsets 2..7 on either side of a time step. Zero beyond the crop.
inline void sides(const float* src,int t,int T,float* dst){
    fill_n(dst,CTX_DIM,0.f);
    for(int k=2;k<=7;k++){
        if(t>=k)for(int j=0;j<DIM;j++)dst[j]+=src[(t-k)*DIM+j];
        if(t+k<T)for(int j=0;j<DIM;j++)dst[DIM+j]+=src[(t+k)*DIM+j];
    }
    for(int j=0;j<CTX_DIM;j++)dst[j]*=(1.f/6);
}
void addContext(const float* src,const float* packed,float* y,int T,int pitch,bool parallel=false);
void packContext(const float* w,float* packed);
struct Local {
    wstring dict;
    int pitch=0;
    vector<float> fc,ctx;
    void load(const wstring& path){
        pitch=align16(int(dict.size()));
        auto f=file(path,L"rb");
        fc.resize(pitch*81);ctx.resize(CTX_WEIGHTS);
        get(f.get(),fc.data(),fc.size()*4);get(f.get(),ctx.data(),ctx.size()*4);
        require(fgetc(f.get())==EOF,"local head size");
        for(auto &p:{&fc,&ctx})for(auto v:*p)require(isfinite(v),"invalid local parameter");
    }
    Prediction predict(const float* x,float* y,int T,bool parallel=false)const{
        project(x,fc.data(),y,T,pitch,parallel);
        addContext(x,ctx.data(),y,T,pitch,parallel);
        return decode(y,T,dict,pitch);
    }
};
}
