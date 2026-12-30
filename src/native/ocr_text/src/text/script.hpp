#pragma once
#include "local.hpp"
namespace ui {
// A coarse bigram prior over writing systems, with no literal word rules.
// Used only for competitive alternatives at existing nonblank CTC positions.
struct ScriptPrior {
    static constexpr int K=8;
    vector<float> logp;
    vector<int> alternatives;
    static int type(wchar_t c){
        if(!c)return 0;
        if(cjk(c))return 1;
        if(c==0x30fc)return 2;
        if(c>=0x30a1&&c<=0x30fa)return 3;
        if(c>=0x3041&&c<=0x3096)return 4;
        if((c>=L'a'&&c<=L'z')||(c>=L'A'&&c<=L'Z'))return 5;
        if(c>=L'0'&&c<=L'9')return 6;
        return 7;
    }
    void build(const wstring& root){
        int pair[K][K]={};
        auto count=[&](const wstring& s){
            uint32_t h=2166136261u;
            for(auto c:norm(s,true))h=(h^c)*16777619u;
            if(h%10<=2)return;
            int last=0;
            for(auto c:s){int next=type(c);pair[last][next]++;last=next;}
            pair[last][0]++;
        };
        for(auto& e:entries(root+L"words.tsv"))if(e.lang==2)count(e.name);
        for(auto& s:lines(root+L"ja-words.txt"))count(s);
        logp.resize(K*K);
        for(int i=0;i<K;i++){
            int total=accumulate(pair[i],pair[i]+K,0);
            for(int j=0;j<K;j++)logp[i*K+j]=float(log((pair[i][j]+1.)/(total+K)));
        }
    }
    void init(const wstring& dict){
        alternatives.assign(dict.size(),0);
        for(wstring ab:{L"一ー",L"ニ二",L"ハ八",L"ロ口",L"夕タ",L"工エ",L"力カ",L"卜ト",L"へヘ",L"べベ",L"ぺペ"}){
            auto a=dict.find(ab[0]),b=dict.find(ab[1]);
            if(a==wstring::npos||b==wstring::npos)continue;
            alternatives[a]=int(b);alternatives[b]=int(a);
        }
    }
    float score(int a,int m,int b)const{return logp[a*K+m]+logp[m*K+b];}
    // Re-run CTC on the adjusted scores. The horizontal vowel mark in a
    // katakana run has additional evidence from the two outer neighbors.
    bool relevant(const wstring& s)const{
        if(s.size()<3)return false;
        for(size_t i=1;i+1<s.size();i++){
            int a=type(s[i-1]),b=type(s[i+1]),c=type(s[i]);
            if(a==b&&((a==3&&c==1)||(a==1&&(c==3||c==2))))return true;
        }
        return false;
    }
    Prediction rerank(const Prediction& raw,float* y,int T,const Local& model,float weight=.8f)const{
        if(!relevant(raw.text))return raw;
        bool changed=false;int last=0;size_t j=0;
        for(int i=0;i<T;i++){
            auto row=y+i*model.pitch;
            int id=int(max_element(row,row+model.dict.size())-row);
            if(id&&id!=last){
                int alt=alternatives[id];
                if(alt&&row[id]-row[alt]<4.f){
                    int before=j?type(raw.text[j-1]):0;
                    int after=j+1<raw.text.size()?type(raw.text[j+1]):0;
                    float adjust=weight*(score(before,type(model.dict[alt]),after)-score(before,type(model.dict[id]),after));
                    int candidate=type(model.dict[alt]);
                    float limit=2.f;
                    // A horizontal stroke with kana on both sides and a
                    // contiguous run of at least three kana in total.
                    if(candidate==2&&before==3&&after==3&&
                       ((j>1&&type(raw.text[j-2])==3)||
                        (j+2<raw.text.size()&&type(raw.text[j+2])==3))){
                        adjust*=2.f;
                        limit=4.f;
                    }
                    if(before==after&&(before==1||before==3)&&type(model.dict[id])!=before&&
                        (candidate==before||(before==3&&candidate==2))&&
                        adjust>0&&row[id]-row[alt]<min(limit,adjust)){
                        row[alt]+=min(limit,adjust);changed=true;
                    }
                }
                j++;
            }
            last=id;
        }
        if(!changed)return raw;
        auto next=decode(y,T,model.dict,model.pitch);
        return next.text.size()==raw.text.size()?next:raw;
    }
};
}
