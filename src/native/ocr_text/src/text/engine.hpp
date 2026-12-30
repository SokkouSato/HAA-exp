#pragma once
#include "haa_text.h"
#include "blob.hpp"
#include "script.hpp"
void* make_cuda_text(const float*,char*,int,bool);
void free_cuda(void*);
float* cuda_input(void*);
int run_cuda_text(void*,float*,int);
using namespace ui;
namespace {
struct Reader {
    Net net;
    Local local;
    ScriptPrior prior;
    wstring original,extended,labels,digits=L" 0123456789OIlSB,/.:+-%xHPATKLMV";
    vector<float> jp,small,numeric,x,y;
    vector<float> transform,neckFeatures,localX;
    int jpPitch=0;
    set<pair<int,wstring>> lexicon;
    unique_ptr<void,decltype(&free_cuda)> cu{nullptr,free_cuda};
    HaaFallback extra=nullptr;void* user=nullptr;
    Reader(const wchar_t* path,bool gpu,char* info,int n){
        Blob blob;blob.load(path);blob.read(net.w,DEPTH);
        original=blob.text(GENERAL);labels=blob.text(VOC);validateKeys(original);validateKeys(labels);
        require(original.size()==GENERAL&&labels.size()==VOC,"model dictionary mismatch");
        blob.read(small,81*VOC);
        auto more=blob.text(MAX_EXTRA);extended=original+more;validateKeys(extended);
        int tail=(int(more.size())+15)/16*16;
        vector<float> w;blob.read(w,tail*81);jpPitch=(int(extended.size())+15)/16*16;
        jp.resize(81*jpPitch);
        for(int i=0;i<=80;i++){
            for(int j=0;j<GENERAL;j++)jp[offset(i,j,jpPitch)]=net.w[FC+offset(i,j,PAD)];
            for(int j=0;j<int(more.size());j++)jp[offset(i,GENERAL+j,jpPitch)]=w[i*tail+j];
        }
        blob.read(numeric,81*32);digits[0]=0;
        local.dict=blob.text(3072);validateKeys(local.dict);
        require(local.dict.size()>=JP_CONTEXT_SIZE&&local.dict.find_first_not_of(extended)==wstring::npos,"invalid JP character set");
        local.pitch=align16(int(local.dict.size()));
        blob.read(local.fc,81*local.pitch);blob.read(local.ctx,CTX_WEIGHTS);
        if(blob.format>=3){
            blob.read(transform,(NECK+1)*DIM);
            if(equal(transform.begin(),transform.end(),net.w.begin()+PROJECTION))transform.clear();
            else{neckFeatures.resize(CAP/8*NECK);localX.resize(CAP/8*DIM);}
        }
        blob.read(prior.logp,ScriptPrior::K*ScriptPrior::K);prior.init(local.dict);
        auto count=blob.value();require(count<=65536,"bad lexicon");
        while(count--){
            unsigned lang=blob.value();require(lang<4,"invalid locale");
            auto key=blob.text(128);lexicon.insert({int(lang),key});lexicon.insert({HAA_ANY,key});
        }
        require(blob.pos==blob.data.size(),"trailing model data");
        x.resize(CAP/8*DIM);y.resize(CAP/8*jpPitch);
        if(gpu){
            char name[512]{};cu.reset(make_cuda_text(net.w.data(),name,sizeof name,!transform.empty()));
            if(!cu)throw runtime_error(name);
            if(info&&n>0)snprintf(info,n,"CUDA %s",name);
        }else if(info&&n>0)snprintf(info,n,"CPU AVX2/FMA");
    }
    int prepare(const HaaImage& im){
        int W=width(im.w,im.h);
        if(cu){
            net.prepare(im.data,im.w,im.h,im.stride,W,cuda_input(cu.get()));
            require(!run_cuda_text(cu.get(),transform.empty()?x.data():neckFeatures.data(),W),"CUDA feature extraction failed");
        }else if(transform.empty())net.features(im.data,im.w,im.h,im.stride,W,x.data(),true);
        else{
            auto n=net.neck(im.data,im.w,im.h,im.stride,W,true);
            copy_n(n,W/8*NECK,neckFeatures.data());
        }
        if(!transform.empty())linear(neckFeatures.data(),net.w.data()+PROJECTION,x.data(),W/8,NECK,DIM);
        return W/8;
    }
    Prediction predict(int mode,int T){
        const wstring* dict=nullptr;const float* head=nullptr;int n=0;
        switch(mode){
            case HAA_UI:dict=&labels;head=small.data();n=VOC;break;
            case HAA_GENERAL:dict=&original;head=net.w.data()+FC;n=PAD;break;
            case HAA_JAPANESE:
                if(transform.empty())return local.predict(x.data(),y.data(),T,true);
                linear(neckFeatures.data(),transform.data(),localX.data(),T,NECK,DIM);
                return local.predict(localX.data(),y.data(),T,true);
            case HAA_WIDE:dict=&extended;head=jp.data();n=jpPitch;break;
            case HAA_DIGITS:dict=&digits;head=numeric.data();n=32;break;
            default:throw runtime_error("bad head");
        }
        project(x.data(),head,y.data(),T,n,true);
        return decode(y.data(),T,*dict,n);
    }
    bool accepts(const wstring& key,int lang)const{
        return lexicon.count({lang,key})||lexicon.count({0,key});
    }
};
bool valid(const HaaImage* im){
    return im&&im->data&&im->w>=3&&im->w<=8192&&im->h>=3&&im->h<=2048&&
           im->stride>=3*im->w&&im->stride<=(1<<20);
}
void emit(HaaResult& o,const Prediction& p,int mode){
    string s=utf(p.text);require(s.size()<sizeof o.text,"result exceeds buffer");
    memcpy(o.text,s.c_str(),s.size()+1);o.confidence=p.confidence;o.minimum=p.minimum;o.head=mode;
}
bool matches(const wstring& wanted,const wstring& s){return wanted.empty()||norm(s)==wanted;}
// A run of uppercase I and lowercase l is almost indistinguishable on some
// game fonts. Only an explicit literal request needs this extra veto.
bool ambiguousLiteral(const wstring& wanted,float minimum){
    if(minimum>=.90f)return false;
    bool prev=false;
    for(auto c:wanted){
        bool stem=c==L'I'||c==L'l';
        if(stem&&prev)return true;
        prev=stem;
    }
    return false;
}
bool credible(const wstring& s,float confidence){
    if(s.empty())return false;
    bool human=false;
    for(auto c:s)if(cjk(c)||kana(c)||(c>=L'A'&&c<=L'Z')||(c>=L'a'&&c<=L'z'))human=true;
    if(s.size()==1&&confidence<.97f)return false;
    return human;
}
bool same(const Prediction& a,const Prediction& b){
    return !a.text.empty()&&norm(a.text)==norm(b.text);
}
bool eligible(const Prediction& p,const wstring& target,bool menu){
    return !p.text.empty()&&matches(target,p.text)&&!ambiguousLiteral(target,p.minimum)&&
           (!target.empty()||!menu||credible(p.text,p.confidence));
}
bool strong(const Prediction& p,float avg,float low){
    return !p.text.empty()&&p.confidence>=avg&&p.minimum>=low;
}
int external(Reader& r,const HaaImage* im,int l,const wstring& target,HaaResult& out,bool menu=false){
    if(!r.extra)return HAA_UNCERTAIN;
    out.reasons|=HAA_EXTERNAL_CALLED;
    HaaResult z{};int status=r.extra(r.user,im,l,&z);
    if(status<=0)return status<0?HAA_FAILED:HAA_UNCERTAIN;
    if(!memchr(z.text,0,sizeof z.text)||!z.text[0]||!isfinite(z.confidence)||!isfinite(z.minimum)||
       z.confidence>1||z.minimum>1||z.minimum>z.confidence+1e-5f||z.confidence<0||z.minimum<0)return HAA_FAILED;
    auto text=wide(z.text);
    if(!matches(target,text)){out.reasons|=HAA_EXPECTED_MISMATCH;return HAA_UNCERTAIN;}
    if(menu&&target.empty()&&!credible(text,z.confidence)){out.reasons|=HAA_NON_TEXT;return HAA_UNCERTAIN;}
    if(z.confidence<.75f||z.minimum<.30f||ambiguousLiteral(target,z.minimum)){
        out.reasons|=HAA_LOW_CONFIDENCE;return HAA_UNCERTAIN;
    }
    emit(out,{text,z.confidence,z.minimum},HAA_EXTERNAL);
    return HAA_ACCEPTED;
}
int useFeatures(Reader&,const HaaImage*,int,int,int,const wstring&,HaaResult&);
int readImpl(Reader& r,const HaaImage* im,int l,int mode,const wstring& target,HaaResult& out){
    if(mode==HAA_EXTERNAL)return external(r,im,l,target,out);
    return useFeatures(r,im,r.prepare(*im),l,mode,target,out);
}
int useFeatures(Reader& r,const HaaImage* im,int T,int l,int mode,const wstring& target,HaaResult& out){
    out.feature_passes=1;
    if(mode>=HAA_UI&&mode<=HAA_WIDE){
        auto v=r.predict(mode,T);
        if(!matches(target,v.text)){out.reasons|=HAA_EXPECTED_MISMATCH;return HAA_UNCERTAIN;}
        if(v.text.empty()||ambiguousLiteral(target,v.minimum)){
            out.reasons|=HAA_LOW_CONFIDENCE;return HAA_UNCERTAIN;
        }
        emit(out,v,mode);return HAA_ACCEPTED;
    }
    bool menu=mode==HAA_AUTO;
    auto accept=[&](const Prediction& p,int h){emit(out,p,h);return HAA_ACCEPTED;};
    auto fallback=[&](){return external(r,im,l,target,out,menu);};
    Prediction first;
    bool known=false;
    if(menu){
        first=r.predict(HAA_UI,T);
        known=target.empty()?r.accepts(norm(first.text,true),l):matches(target,first.text);
        if(!known)out.reasons|=target.empty()?HAA_UNKNOWN_LABEL:HAA_EXPECTED_MISMATCH;
        // Restrict immediate acceptance to closed pipeline labels or the caller's target.
        bool spaced=first.text.find(L' ')!=wstring::npos;
        if(known&&!ambiguousLiteral(target,first.minimum)&&
           (strong(first,.84f,.61f)||(spaced&&strong(first,.90f,.50f))))return accept(first,HAA_UI);
        // A second classifier on the same features often flips II/ll with
        // high confidence. Escalate ambiguous literal requests independently.
        if(ambiguousLiteral(target,0.f)){
            out.reasons|=HAA_LOW_CONFIDENCE;
            return fallback();
        }
        if(!strong(first,.91f,.63f))out.reasons|=HAA_LOW_CONFIDENCE;
    }else out.reasons|=HAA_OPEN_REQUEST;
    if(!target.empty()&&target.find_first_not_of(r.extended)!=wstring::npos){
        out.reasons|=HAA_OUT_OF_VOCAB;
        return fallback();
    }
    auto nc=size_t(count_if(first.text.begin(),first.text.end(),kana));
    bool japanese=nc>=2&&2*nc>=first.text.size()&&strong(first,.85f,.45f);
    bool local=l==HAA_JP||(l==HAA_ANY&&nc>0)||japanese;
    if(!target.empty()&&target.find_first_not_of(r.local.dict)!=wstring::npos)local=false;
    bool wide=l==HAA_TW||l==HAA_ANY||l==HAA_JP||
            (!target.empty()&&target.find_first_not_of(r.original)!=wstring::npos);
    int head=local?HAA_JAPANESE:wide?HAA_WIDE:HAA_GENERAL;
    auto open=r.predict(head,T);
    if(menu&&local){
        auto updated=r.prior.rerank(open,r.y.data(),T,r.local);
        if(updated.text!=open.text)out.reasons|=HAA_CONTEXT_APPLIED;
        open=move(updated);
    }
    if(!matches(target,open.text))out.reasons|=HAA_EXPECTED_MISMATCH;
    if(menu&&same(open,first)&&eligible(open,target,true)&&
        strong(first,.69f,.35f)&&strong(open,.77f,.36f)){
        // UI training collapses fullwidth punctuation. Prefer the unmodified
        // dictionary for unseen Chinese labels when both readings agree.
        if(!known&&(l==HAA_ZH||l==HAA_TW)&&open.text!=first.text&&strong(open,.9f,.70f))
            return accept(open,head);
        if(!ambiguousLiteral(target,first.minimum)&&(known||first.minimum>open.minimum))
            return accept(first,HAA_UI);
        return accept(open,head);
    }
    if(menu&&!first.text.empty()&&!open.text.empty()&&!same(first,open))out.reasons|=HAA_CONFLICT;
    if(menu&&eligible(first,target,true)&&!local&&first.text.size()>=2&&
       strong(first,.982f,.94f)&&!any_of(first.text.begin(),first.text.end(),kana)&&
       (!strong(open,.94f,.82f)||first.minimum>open.minimum+.065f))
        return accept(first,HAA_UI);
    if(eligible(open,target,menu)){
        if(strong(open,.85f,.45f))return accept(open,head);
        if(local&&strong(open,.92f,.35f)&&count_if(open.text.begin(),open.text.end(),kana)>=2)
            return accept(open,head);
    }
    if(local){
        // The wider inventory is allowed to recover names outside the Japanese
        // UI dictionary. Both reuse the same backbone pass.
        auto broad=r.predict(HAA_WIDE,T);
        if(eligible(broad,target,menu)&&(strong(broad,.87f,.50f)||
           (same(open,broad)&&strong(broad,.75f,.37f))))return accept(broad,HAA_WIDE);
        if(!matches(target,broad.text))out.reasons|=HAA_EXPECTED_MISMATCH;
    }
    if(menu&&!open.text.empty()&&!credible(open.text,open.confidence))out.reasons|=HAA_NON_TEXT;
    out.reasons|=HAA_LOW_CONFIDENCE;
    return fallback();
}
}
