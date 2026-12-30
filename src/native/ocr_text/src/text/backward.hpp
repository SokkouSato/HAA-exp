#pragma once
#include <immintrin.h>
// Accumulate X^T dY for a whole line, in the same temporal order as the
// reference rank-one updates. Keep five rows by sixteen output columns in
// registers, reducing read/write traffic on the large classifier gradient.
namespace ui {
inline void accumulateLayer(float* g,const float* x,const float* dz,
                            int T,int k,int n,int gstride,int dstride,bool bias){
    require(k%5==0&&n>0&&n<=gstride&&n<=dstride,"gradient dimensions");
    for(int j=0;j<n;j+=16){
        int count=std::min(n-j,16);
        if(count==16){
            for(int i=0;i<k;i+=5){
                auto p=g+i*gstride+j;
                #define GRAD_INIT(q) __m256 l##q=_mm256_loadu_ps(p+gstride*q),h##q=_mm256_loadu_ps(p+gstride*q+8)
                GRAD_INIT(0);GRAD_INIT(1);GRAD_INIT(2);GRAD_INIT(3);GRAD_INIT(4);
                #undef GRAD_INIT
                for(int t=0;t<T;t++){
                    auto z=dz+t*dstride+j,a=x+t*k+i;
                    auto lo=_mm256_loadu_ps(z),hi=_mm256_loadu_ps(z+8);
                    #define GRAD_FMA(q) do{auto value=_mm256_broadcast_ss(a+q); \
                        l##q=_mm256_fmadd_ps(value,lo,l##q);h##q=_mm256_fmadd_ps(value,hi,h##q);}while(0)
                    GRAD_FMA(0);GRAD_FMA(1);GRAD_FMA(2);GRAD_FMA(3);GRAD_FMA(4);
                    #undef GRAD_FMA
                }
                #define GRAD_STORE(q) _mm256_storeu_ps(p+gstride*q,l##q);_mm256_storeu_ps(p+gstride*q+8,h##q)
                GRAD_STORE(0);GRAD_STORE(1);GRAD_STORE(2);GRAD_STORE(3);GRAD_STORE(4);
                #undef GRAD_STORE
            }
        }else{
            for(int i=0;i<k;i++)for(int t=0;t<T;t++){
                float a=x[t*k+i];auto p=g+i*gstride+j;auto z=dz+t*dstride+j;int q=0;
                if(count>=8){
                    _mm256_storeu_ps(p,_mm256_fmadd_ps(_mm256_set1_ps(a),_mm256_loadu_ps(z),_mm256_loadu_ps(p)));
                    q=8;
                }
                for(;q<count;q++)p[q]+=a*z[q];
            }
        }
        if(bias){
            auto p=g+k*gstride+j;
            for(int t=0;t<T;t++){
                auto z=dz+t*dstride+j;
                for(int a=0;a<count;a++)p[a]+=z[a];
            }
        }
    }
}
}
