# HAA32-multi Native Multi-Head Text OCR Runtime (`haa_text.dll` + `multi.bin`)

Self-contained C++17 AVX2+FMA+F16C (with opt-in dynamic CUDA PTX acceleration) inference runtime
for PP-OCRv6 Tiny with 5 post-trained heads sharing one backbone pass:

- `HAA_UI` (1): 2,048-class 4-language UI dictionary (`zh` / `tw` / `jp` / `en`)
- `HAA_GENERAL` (2): 6,906-class original PP-OCRv6 Tiny dictionary
- `HAA_JAPANESE` (3): 2,448-class Housamo-tuned Japanese projection + local context + `ScriptPrior`
- `HAA_DIGITS` (4): 32-class numeric/HP/ATK/Lv/AP dictionary (`0123456789OIlSB,/.:+-%xHPATKLMV`)
- `HAA_WIDE` (5): 7,586-class extended multilingual dictionary

## Runtime Files

- `build/haa_text.dll` (gitignored, built via `build_runtime.cmd`)
- `build/multi.bin` (gitignored `"HAMT"` v3 binary model embedding all 5 heads and 258 normalized 4-language UI lexicon entries)

Zero external ONNX Runtime, OpenCV, MSVC redistributable, Python runtime, or separate `keys.txt` files are required.
