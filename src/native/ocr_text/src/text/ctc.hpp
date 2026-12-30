#pragma once
#include "backward.hpp"
constexpr double neg=-1e90;
static double ladd(double u,double v){
    if(u<v)swap(u,v);
    return v-u<-35?u:u+log1p(exp(v-u));
}
// Standard blank-interleaved CTC. Nonzero skip transitions require different labels.
// Reuse the logit array for dLoss/dLogit to keep each minibatch small.
static double ctc(float* scores,int T,int N,const vector<int>& labels){
    int L=int(labels.size())*2+1;
    vector<int> sym(L);
    for(size_t i=0;i<labels.size();i++)sym[1+i*2]=labels[i];
    vector<double> a((T+1)*L,neg),lp(T*L);
    a[0]=0;
    for(int t=0;t<T;t++){
        auto z=scores+t*N;auto cur=a.data()+t*L;
        __m256 top8=_mm256_set1_ps(-INFINITY);
        int cursor=0;
        for(;cursor+8<=N;cursor+=8)top8=_mm256_max_ps(top8,_mm256_loadu_ps(z+cursor));
        float top=-INFINITY,values[8];_mm256_storeu_ps(values,top8);
        for(auto v:values)top=max(top,v);
        for(;cursor<N;cursor++)top=max(top,z[cursor]);
        double sum=0;
        for(int j=0;j<L;j++)lp[t*L+j]=z[sym[j]]-top;
        const auto vtop=_mm256_set1_ps(top),cutoff=_mm256_set1_ps(-26.f);
        int start=0;
        for(;start+8<=N;start+=8){
            auto shifted=_mm256_sub_ps(_mm256_loadu_ps(z+start),vtop);
            auto active=_mm256_movemask_ps(_mm256_cmp_ps(shifted,cutoff,_CMP_GE_OQ));
            if(!active){_mm256_storeu_ps(z+start,_mm256_setzero_ps());continue;}
            for(int i=0;i<8;i++){
                auto& v=z[start+i];v=(active&(1<<i))?expf(v-top):0;sum+=v;
            }
        }
        for(;start<N;start++){float& v=z[start];float u=v-top;v=u<-26.f?0:expf(u);sum+=v;}
        require(sum>=1&&isfinite(sum),"invalid softmax");
        float inv=float(1/sum);double ln=log(sum);
        for(int k=0;k<N;k++)z[k]*=inv;
        for(int j=0;j<L;j++){
            double u=cur[j];
            if(j)u=ladd(u,cur[j-1]);
            if(j>=2&&sym[j]!=0&&sym[j]!=sym[j-2])u=ladd(u,cur[j-2]);
            lp[t*L+j]-=ln;
            cur[L+j]=u+lp[t*L+j];
        }
    }
    auto end=a.data()+T*L;
    double z=end[L-1];if(L>1)z=ladd(z,end[L-2]);
    require(isfinite(z)&&z>neg/2,"impossible CTC label");
    vector<double> post(L),prev(L);
    post[L-1]=exp(end[L-1]-z);
    if(L>1)post[L-2]=exp(end[L-2]-z);
    for(int t=T-1;t>=0;t--){
        auto cur=a.data()+t*L;
        fill(prev.begin(),prev.end(),0.);
        for(int j=0;j<L;j++){
            if(post[j]<1e-13)continue;
            scores[t*N+sym[j]]-=float(post[j]);
            double norm=cur[L+j]-lp[t*L+j];
            for(int k=0;k<=2&&k<=j;k++){
                if(k==2&&(!sym[j]||sym[j]==sym[j-2]))continue;
                double v=cur[j-k]-norm;if(v>-38)prev[j-k]+=post[j]*exp(v);
            }
        }
        post.swap(prev);
    }
    return -z;
}
static void checkDerivative(){
    mt19937 rng(81);normal_distribution<float> rnd;
    for(auto label:vector<vector<int>>{{},{2},{3,3,4,5},{1,3,1,2,5}}){
        vector<float> y(9*8),d(y.size()),a(y.size()),b(y.size());double s=0;
        for(size_t i=0;i<y.size();i++){
            y[i]=rnd(rng);d[i]=rnd(rng);
            a[i]=y[i]+.002f*d[i];b[i]=y[i]-.002f*d[i];
        }
        ctc(y.data(),9,8,label);
        for(size_t i=0;i<y.size();i++)s+=y[i]*d[i];
        double ref=(ctc(a.data(),9,8,label)-ctc(b.data(),9,8,label))/.004;
        require(abs(ref-s)<.001,"CTC derivative mismatch");
    }
    puts("CTC derivative check passed");
}
static void save(const wstring& path,const vector<float>& data){
    auto f=file(path,L"wb");put(f.get(),data.data(),data.size()*4);require(!fflush(f.get()),"flush failed");
}
