#pragma once
#include <vector>
#include <algorithm>
#include <cmath>
struct Pixels {
    int w,h;
    std::vector<unsigned char> data;
    Pixels(int x,int y):w(x),h(y),data(size_t(x)*y*3){}
    unsigned char* at(int x,int y){return data.data()+(y*w+x)*3;}
};
// Separable Lanczos-3, rounding after each pass as in the reference evaluator.
inline Pixels scale(Pixels& src,int w,int h){
    Pixels tmp(w,src.h),dst(w,h);
    auto pass=[](Pixels& a,Pixels& b,bool vertical){
        int n=vertical?a.h:a.w,m=vertical?b.h:b.w;
        double scale=double(n)/m,filter=std::max(1.,scale);
        for(int i=0;i<m;i++){
            double center=(i+.5)*scale,denom=0;
            int lo=std::max(0,int(center-filter*3+.5)),hi=std::min(n,int(center+filter*3+.5));
            std::vector<double> co;
            for(int j=lo;j<hi;j++){
                double x=(j+.5-center)/filter*3.141592653589793;
                double c=x==0?1:std::sin(x)*std::sin(x/3)*3/(x*x);
                co.push_back(c);denom+=c;
            }
            std::vector<int> weights;
            for(double c:co)weights.push_back(int(std::round(c*(1<<22)/denom)));
            for(int k=0;k<(vertical?b.w:b.h);k++){
                int sum[3]={1<<21,1<<21,1<<21};
                for(int j=lo;j<hi;j++){
                    auto p=vertical?a.at(k,j):a.at(j,k);
                    for(int c=0;c<3;c++)sum[c]+=p[c]*weights[j-lo];
                }
                auto q=vertical?b.at(k,i):b.at(i,k);
                for(int c=0;c<3;c++)q[c]=std::clamp(sum[c]>>22,0,255);
            }
        }
    };
    pass(src,tmp,false);pass(tmp,dst,true);return dst;
}