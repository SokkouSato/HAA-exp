#include "haa_text.h"
#include <stdio.h>
#include <wchar.h>

int wmain(int argc, wchar_t** argv) {
    HaaResult rows[5];
    const unsigned char data[3 * 48 * 112] = {0};
    HaaImage image = {data, 112, 48, 112 * 3};
    char info[128] = {0};
    if (argc != 2) return 2;
    void* reader = haa_text_open(argv[1], 0, info, sizeof(info));
    if (!reader) { fprintf(stderr, "%s\n", info); return 1; }
    int rc = haa_text_all(reader, &image, rows, 5);
    haa_text_close(reader);
    if (rc != HAA_ACCEPTED || rows[2].head != HAA_JAPANESE || rows[2].feature_passes != 1) return 1;
    puts("C ABI smoke test passed.");
    return 0;
}
