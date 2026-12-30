#pragma once
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif
#ifdef HAA_BUILD
#define HAA_API __declspec(dllexport)
#else
#define HAA_API __declspec(dllimport)
#endif
typedef struct { char text[25]; float confidence; } HaaText;
typedef struct { int level, hp, atk, top, bottom; } HaaCard;
// One handle per worker. Images are top-down BGR24, stride in bytes.
HAA_API void* haa_open(void);
// Explicit OpenCL only. Returns NULL with diagnostic on failure. No CPU fallback.
HAA_API void* haa_open_gpu(char* device_or_error,int capacity);
// Explicit NVIDIA CUDA with graph replay. Same batch API, no silent fallback.
HAA_API void* haa_open_cuda(char* device_or_error,int capacity);
typedef struct { const uint8_t* data; int w,h,stride; } HaaImage;
// GPU-only batch of 1..16 images, common width 64..192 in steps of 16.
HAA_API int haa_batch_gpu(void*,const HaaImage*,int count,int width,HaaText*);
HAA_API void haa_close(void* handle);
// width 0 selects automatically. 0 success, negative invalid/input error.
HAA_API int haa_read(void*,const uint8_t*,int w,int h,int stride,int width,HaaText*);
// 1 accepted pure digits, 0 uncertain/edge, -1 invalid bounds. Needs 16 px on both sides.
HAA_API int haa_checked(void*,const uint8_t*,int w,int h,int stride,int x,int y,int rw,int rh,HaaText*);
// 1280x720. 1..3 cards or 0 fallback. No partial output on rejected rows.
HAA_API int haa_support(void*,const uint8_t*,int w,int h,int stride,HaaCard cards[3]);
#ifdef __cplusplus
}
#endif