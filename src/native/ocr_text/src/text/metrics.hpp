#pragma once
#include "net.hpp"
namespace ui {
inline vector<Example> readset(const wstring& path,int dim=DIM){
    auto f=file(path,L"rb");vector<Example> set;Example row;
    size_t total=0;
    while(row.read(f.get(),dim)){
        total+=row.x.size();require(total<18000000,"feature shard too large");
        set.push_back(move(row));
    }
    require(!set.empty(),"empty set");return set;
}
inline int edits(const wstring& a,const wstring& b){
    vector<int> v(b.size()+1);iota(v.begin(),v.end(),0);int i=0;
    for(auto c:a){
        int prev=v[0];v[0]=++i;
        for(size_t j=1;j<=b.size();j++){
            int next=v[j];v[j]=min({next+1,v[j-1]+1,prev+int(c!=b[j-1])});prev=next;
        }
    }
    return v.back();
}
struct Metrics{
    int exact=0,relaxed=0,n=0,dist=0,len=0;
    void add(const wstring& text,const wstring& target){
        n++;exact+=text==target;
        wstring a=norm(text,true),b=norm(target,true);
        relaxed+=a==b;
        dist+=edits(a,b);len+=int(b.size());
    }
    double cer()const{return len?100.*dist/len:0;}
};
struct Report{
    Metrics g[5][5]; // 0 pipeline, 1 unseen, 2 JP with kana, 3 unseen JP with kana, 4 unseen UI
    void tally(const Example& e,const Prediction& p){
        int which=e.cat==3?0:1;
        for(int l:{e.lang,4}){
            g[which][l].add(p.text,e.label);
            if(e.lang==2&&any_of(e.label.begin(),e.label.end(),kana))g[2+which][l].add(p.text,e.label);
            if(e.cat==5)g[4][l].add(p.text,e.label);
        }
    }
    int objective()const{
        auto& a=g[0][4];auto& b=g[1][4];auto& c=g[3][4];
        return 2*a.exact+3*a.relaxed-2*a.dist+2*b.relaxed-b.dist+2*c.relaxed-c.dist;
    }
    void write(FILE* f,const char* label)const{
        static const char* names[]={"pipeline","unseen","kana-known","kana-novel","unseen-ui"};
        for(int j=0;j<5;j++)for(int l=0;l<=4;l++){
            auto& m=g[j][l];if(!m.n)continue;
            fprintf(f,"%s,%s,%s,%d,%d,%d,%.4f\n",label,names[j],langname(l),m.n,m.exact,m.relaxed,m.cer());
        }
    }
};
inline Report evaluate(const vector<Example>& data,const float* packed,const wstring& dict,int n,FILE* dump=nullptr){
    Report r;
    vector<float> y(CAP/8*n);
    for(auto& e:data){
        project(e.x.data(),packed,y.data(),e.T,n);
        auto p=decode(y.data(),e.T,dict,n);
        r.tally(e,p);
        if(dump)fprintf(dump,"%d\t%s\t%s\t%s\t%.5f\t%.5f\n",e.cat,langname(e.lang),utf(e.label).c_str(),utf(p.text).c_str(),p.confidence,p.minimum);
    }
    return r;
}
}
