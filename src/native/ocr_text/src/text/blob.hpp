#pragma once
#include "local.hpp"
namespace ui {
constexpr uint32_t version=3;
constexpr uint32_t magic=0x544D4148; // HAMT
constexpr int MAX_EXTRA=2048;
inline uint32_t checksum(const uint8_t* data,size_t len){
    uint32_t value=2166136261u;
    for(size_t i=0;i<len;i++)value=(value^data[i])*16777619u;
    return value;
}
struct Blob {
    vector<uint8_t> data;
    size_t pos=0;
    uint32_t format=version;
    void append(const void* p,size_t n){
        auto a=static_cast<const uint8_t*>(p);data.insert(data.end(),a,a+n);
    }
    void read(void* dst,size_t n){
        require(n<=data.size()-pos,"invalid data extent");
        memcpy(dst,data.data()+pos,n);pos+=n;
    }
    void number(uint32_t v){append(&v,4);}
    unsigned value(){unsigned n=0;read(&n,4);return n;}
    void write(const vector<float>& w){number(unsigned(w.size()));append(w.data(),w.size()*4);}
    void read(vector<float>& w,size_t n){
        require(value()==n,"invalid weights length");w.resize(n);read(w.data(),n*4);
        for(float x:w)require(isfinite(x),"invalid weight");
    }
    void write(const wstring& s){number(unsigned(s.size()));append(s.data(),s.size()*2);}
    wstring text(size_t limit){
        auto n=value();require(n>0&&n<=limit,"invalid text length");
        wstring s(n,0);read(s.data(),2*n);return s;
    }
    void store(const wstring& path){
        auto f=file(path,L"wb");uint32_t hdr[]={magic,format,uint32_t(data.size()),checksum(data.data(),data.size())};
        put(f.get(),hdr,sizeof hdr);put(f.get(),data.data(),data.size());require(!fflush(f.get()),"flush failed");
    }
    void load(const wstring& path){
        auto f=file(path,L"rb");uint32_t h[4];get(f.get(),h,16);
        require(h[0]==magic&&(h[1]==2||h[1]==version)&&h[2]>4000000&&h[2]<8000000,"bad multi-head header");
        format=h[1];
        data.resize(h[2]);get(f.get(),data.data(),data.size());
        require(fgetc(f.get())==EOF&&h[3]==checksum(data.data(),data.size()),"corrupt multi-head weights");
    }
};
inline void validateKeys(const wstring& s){
    require(!s.empty()&&!s.front(),"missing blank");
    vector<bool> used(65536);
    for(auto c:s){
        require(!used[c]&&(c<0xd800||c>0xdfff),"invalid dictionary key");
        used[c]=true;
    }
}
}
