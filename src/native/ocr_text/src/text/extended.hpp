#pragma once
#include "metrics.hpp"
namespace ui {
struct Extended {
    wstring dict;
    int N,extra,tail;
    array<int,65536> id{};
    Extended(const wstring& base,const wstring& path):dict(base){
        for(auto& line:lines(path)){
            require(line.size()==1&&dict.find(line[0])==wstring::npos,"bad JP vocabulary");dict+=line;
        }
        N=(int(dict.size())+15)/16*16;extra=int(dict.size())-GENERAL;
        require(extra>0&&extra<=2048,"too many JP labels");
        tail=(extra+15)/16*16;
        for(int i=1;i<int(dict.size());i++)id[dict[i]]=i;
    }
    bool covers(const wstring& s)const{
        return all_of(s.begin(),s.end(),[&](auto c){return id[c]!=0;});
    }
    vector<float> join(const Net& base,const vector<float>& added)const{
        vector<float> w(N*81);
        require(int(added.size())==tail*81,"bad JP parameters");
        for(int i=0;i<=80;i++){
            for(int j=0;j<GENERAL;j++)w[offset(i,j,N)]=base.w[FC+offset(i,j,PAD)];
            for(int j=0;j<extra;j++)w[offset(i,j+GENERAL,N)]=added[i*tail+j];
        }
        return w;
    }
};
inline vector<float> readHead(const wstring& path,int n){
    auto f=file(path,L"rb");vector<float> w(n*81);
    get(f.get(),w.data(),w.size()*4);require(fgetc(f.get())==EOF,"invalid head size");
    for(float x:w)require(isfinite(x),"invalid parameters");
    return w;
}
}
