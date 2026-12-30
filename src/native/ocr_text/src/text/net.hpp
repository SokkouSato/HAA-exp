#pragma once
#include "common.hpp"
namespace ui {
constexpr int VOC=2048;
constexpr int DEPTH=1103804;
constexpr int FC=543932;
constexpr int NECK=160;
constexpr int PROJECTION=FC-(NECK+1)*DIM;
constexpr int SAMPLES_MAX=256;
struct Entry{
    int category,lang;
    wstring name;
};
struct Dict {
    wstring chars;
    vector<int> origin,langs;
    array<int,65536> id{};
    explicit Dict(const wstring& path){
        chars.push_back(0);origin.push_back(0);langs.push_back(0);
        for(auto& line:lines(path)){
            auto v=split(line);require(v.size()==5&&v[1].size()==1&&stoi(v[0])==int(chars.size()),"bad vocab");
            int index=stoi(v[2]),lang=language(v[3]);wchar_t c=v[1][0];
            require(c&&index>=-1&&index<GENERAL&&lang>=0&&!id[c],"vocab range");
            id[c]=int(chars.size());chars+=c;origin.push_back(index);langs.push_back(lang);
        }
        require(chars.size()==VOC,"dictionary length");
    }
    bool covers(const wstring& text)const{
        return all_of(text.begin(),text.end(),[&](auto c){return id[c]!=0;});
    }
    vector<int> encode(const wstring& text)const{
        vector<int> labels;
        for(auto c:text){require(id[c]!=0,"unknown character");labels.push_back(id[c]);}
        return labels;
    }
};
inline vector<Entry> entries(const wstring& path){
    vector<Entry> result;
    for(auto& line:lines(path)){
        auto v=split(line);require(v.size()==3,"word fields");
        int l=language(v[1]),k=stoi(v[0]);require(k>=0&&k<=3&&l>=0&&!v[2].empty(),"invalid label");
        result.push_back({k,l,v[2]});
    }return result;
}
struct Net{
    vector<float> w,mem;
    Net():mem(576*CAP){}
    explicit Net(const wstring& path);
    void prepare(const uint8_t* data,int w,int h,int stride,int W,float* dst);
    // Points into scratch storage. Consumed before the next image is prepared.
    const float* neck(const uint8_t* data,int w,int h,int stride,int W,bool parallel=false);
    void features(const uint8_t* data,int w,int h,int stride,int W,float* dst,bool parallel=false);
};
void project(const float* x,const float* packed,float* y,int T,int channels,bool parallel=false);
void linear(const float* x,const float* packed,float* y,int T,int k,int n);
void pack_head(const float* w,float* packed,int channels);
void half_pack(const float* src,uint16_t* dst,size_t n);
void half_open(const uint16_t* src,float* dst,size_t n);
bool cpu_supported();
inline int offset(int k,int j,int n){return k==80?80*n+j:(j/16*80+k)*16+j%16;}
inline vector<float> initial(const Net& net,const Dict& d){
    vector<float> w(81*VOC);
    for(int i=0;i<=80;i++)for(int j=0;j<VOC;j++){
        int g=d.origin[j];w[i*VOC+j]=g<0?0.f:net.w[FC+offset(i,g,PAD)];
    }
    return w;
}
struct Prediction {
    wstring text;
    float confidence=0,minimum=0;
};
Prediction decode(const float* y,int t,const wstring& dict,int pitch);
struct Example {
    int lang=0,cat=0,T=0;
    wstring label;
    vector<float> x;
    void save(FILE* f)const{
        int hdr[]={lang,cat,T,int(label.size())};
        put(f,hdr,sizeof hdr);put(f,label.data(),label.size()*sizeof(wchar_t));
        put(f,x.data(),x.size()*sizeof(float));
    }
    bool read(FILE* f,int channels=DIM){
        int hdr[4];size_t n=fread(hdr,1,sizeof hdr,f);
        if(!n&&feof(f))return false;
        require(n==sizeof hdr,"bad feature header");
        lang=hdr[0];cat=hdr[1];T=hdr[2];
        require(lang>=0&&lang<=3&&cat>=0&&cat<10&&T>=8&&T<=CAP/8&&hdr[3]>=0&&hdr[3]<=T,"feature bounds");
        require(channels==DIM||channels==NECK,"cached feature dimension");
        label.resize(hdr[3]);x.resize(T*channels);
        get(f,label.data(),label.size()*sizeof(wchar_t));get(f,x.data(),x.size()*sizeof(float));return true;
    }
};
// Save the same crop at both sides of the pretrained 160-to-80 projection.
// The second stream permits Japanese adaptation without another backbone pass.
inline void cacheBoth(Net& net,const uint8_t* src,int w,int h,Example& row,FILE* features,FILE* neck){
    auto a=net.neck(src,w,h,w*3,row.T*8);
    row.x.assign(a,a+row.T*NECK);row.save(neck);
    row.x.resize(row.T*DIM);
    linear(a,net.w.data()+PROJECTION,row.x.data(),row.T,NECK,DIM);row.save(features);
}
}
