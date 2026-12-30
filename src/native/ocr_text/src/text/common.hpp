#pragma once
#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <string>
#include <vector>
#include <cstdio>
#include <memory>
#include <cmath>
#include <cstdint>
#include <algorithm>
#include <random>
#include <map>
#include <set>
#include <array>
#include <stdexcept>
#include <cstring>
#include <numeric>
namespace ui {
using namespace std;
constexpr int CAP=1536; // 192 timesteps
constexpr int DIM=80;
constexpr int GENERAL=6906;
constexpr int PAD=6912;
inline void require(bool ok,const char* message){if(!ok)throw runtime_error(message);}
// With a fixed schedule both precision variants export the same update count.
inline bool lastEpochOnly(int& argc,wchar_t** argv){
    if(argc>1&&wstring(argv[argc-1])==L"--last"){--argc;return true;}
    return false;
}
using File=unique_ptr<FILE,decltype(&fclose)>;
inline File file(const wstring& path,const wchar_t* mode){
    File f(_wfopen(path.c_str(),mode),fclose);
    if(!f)fwprintf(stderr,L"cannot open %ls\n",path.c_str());
    require(!!f,"file open failed");return f;
}
inline void get(FILE* f,void* p,size_t n){if(n)require(fread(p,1,n,f)==n,"short read");}
inline void put(FILE* f,const void* p,size_t n){if(n)require(fwrite(p,1,n,f)==n,"write failed");}
inline wstring wide(const string& s){
    if(s.empty())return {};
    int n=MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,s.data(),int(s.size()),nullptr,0);
    require(n>0,"invalid UTF-8");
    wstring w(n,0);MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,s.data(),int(s.size()),&w[0],n);
    return w;
}
inline string utf(const wstring& s){
    if(s.empty())return {};
    int n=WideCharToMultiByte(CP_UTF8,0x80,s.data(),int(s.size()),nullptr,0,nullptr,nullptr);
    require(n>0,"invalid UTF-16");
    string u(n,0);WideCharToMultiByte(CP_UTF8,0x80,s.data(),int(s.size()),&u[0],n,nullptr,nullptr);return u;
}
inline vector<wstring> lines(const wstring& path){
    auto f=file(path,L"rb");vector<wstring> v;
    char buf[16384];
    while(fgets(buf,sizeof buf,f.get())){
        string s=buf;require(s.size()+1<sizeof buf,"line too long");
        while(!s.empty()&&(s.back()=='\r'||s.back()=='\n'))s.pop_back();
        auto w=wide(s);if(v.empty()&&!w.empty()&&w[0]==0xfeff)w.erase(0,1);
        v.push_back(w);
    }
    require(!ferror(f.get()),"read failed");return v;
}
inline vector<wstring> split(const wstring& w,wchar_t delim=L'\t'){
    vector<wstring> v;
    for(size_t i=0;;){auto j=w.find(delim,i);v.push_back(w.substr(i,j-i));if(j==wstring::npos)break;i=j+1;}
    return v;
}
inline wstring norm(const wstring& s,bool fold=false){
    wstring out;
    for(auto ch:s){
        if(ch>=0xff01&&ch<=0xff5e)ch-=0xfee0;
        if(ch==0x3000)ch=L' ';
        if(ch==L' '&&(fold||out.empty()||out.back()==L' '))continue;
        if(fold&&ch>=L'A'&&ch<=L'Z')ch+=32;
        out+=ch;
    }
    if(!out.empty()&&out.back()==L' ')out.pop_back();
    return out;
}
inline wstring keys(const wstring& path){
    wstring dict(1,0);for(auto& ch:lines(path)){require(ch.size()==1,"expected one BMP character per key");dict+=ch;}
    dict+=L' ';require(dict.size()==GENERAL,"invalid v6 Tiny vocabulary");return dict;
}
inline int width(int w,int h){
    require(w>=3&&w<=8192&&h>=3&&h<=2048,"invalid image shape");
    return clamp(((48*w+h-1)/h+15)/16*16,64,CAP);
}
inline int language(const wstring& l){return l==L"zh"?0:l==L"tw"?1:l==L"jp"?2:l==L"en"?3:-1;}
inline const char* langname(int l){return l==0?"zh":l==1?"tw":l==2?"jp":l==3?"en":"any";}
inline int font(int l){return l==0?1:l==1?2:0;}
inline bool kana(wchar_t c){return c>=0x3040&&c<=0x30ff;}
inline bool cjk(wchar_t c){return c>=0x3400&&c<=0x9fff;}
inline int script(const wstring& t,int locale){
    for(auto c:t)if(kana(c))return 2;
    for(auto c:t)if(cjk(c))return locale==3?0:locale;
    return 3;
}
inline int minSteps(const wstring& t){
    int n=int(t.size());for(int i=1;i<int(t.size());i++)n+=t[i-1]==t[i];return n;
}
}
