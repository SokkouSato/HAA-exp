#pragma once
#include <stddef.h>
#include "haa.h"
#ifdef __cplusplus
extern "C" {
#endif
// Independent text reader. The existing digit-only API remains available.
enum HaaMode {
    HAA_AUTO=0, HAA_UI=1, HAA_GENERAL=2, HAA_JAPANESE=3, HAA_DIGITS=4,
    HAA_WIDE=5, HAA_OPEN_TEXT=6, HAA_EXTERNAL=7
};
enum HaaLanguage { HAA_ANY=-1, HAA_ZH=0,HAA_TW=1,HAA_JP=2,HAA_EN=3 };
enum HaaStatus { HAA_UNCERTAIN=0, HAA_ACCEPTED=1, HAA_INVALID=-1, HAA_FAILED=-2 };
enum HaaReason {
    HAA_UNKNOWN_LABEL=1, HAA_LOW_CONFIDENCE=2, HAA_OUT_OF_VOCAB=4,
    HAA_EXPECTED_MISMATCH=8, HAA_EXTERNAL_CALLED=16, HAA_OPEN_REQUEST=32,
    HAA_NON_TEXT=64, HAA_CONFLICT=128, HAA_CONTEXT_APPLIED=256
};
typedef struct {
    char text[1024]; // UTF-8, terminated. Empty on rejected automatic requests.
    float confidence; // mean of retained CTC character probabilities
    float minimum;
    int head; // one of UI, GENERAL, JAPANESE, DIGITS, WIDE, EXTERNAL
    unsigned reasons;
    int feature_passes;
} HaaResult;
// An optional host recognizer such as MaaFramework. Return 1 with valid UTF-8,
// mean and minimum confidence in [0,1], 0 for no match, negative for failure.
typedef int (*HaaFallback)(void* context,const HaaImage* crop,int language,HaaResult* result);
HAA_API void* haa_text_open(const wchar_t* model,int cuda,char* device_or_error,int capacity);
HAA_API void haa_text_close(void* reader);
HAA_API void haa_text_fallback(void* reader,HaaFallback fn,void* context);
// mode AUTO tries known UI first. OPEN_TEXT bypasses UI. expected is one optional
// UTF-8 literal. Match case-sensitively after width and whitespace normalization.
// UI through WIDE without expected return raw non-empty results. If supplied,
// literals with consecutive I or l also require minimum confidence >= 0.90.
// One reader per worker. A callback must not re-enter the same reader.
HAA_API int haa_text_read(void* reader,const HaaImage* roi,int language,int mode,
                          const char* expected,HaaResult* result);
// Diagnostics: one pass. Results in order UI, original Tiny, Japanese, numeric, wide.
// Capacity is in HaaResult elements. Returns HAA_INVALID with no writes if below 5.
HAA_API int haa_text_all(void* reader,const HaaImage* roi,HaaResult* results,int capacity);
#ifdef __cplusplus
}
#endif
