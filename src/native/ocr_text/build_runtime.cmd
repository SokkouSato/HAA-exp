@echo off
setlocal EnableExtensions
pushd "%~dp0"
if not exist build mkdir build
if not exist build\obj mkdir build\obj
set "C=g++ -I. -Isrc/common -Ithird_party -std=c++17 -Wall -Wextra -O2"
set "SIMD=-mavx2 -mfma -mf16c"
%C% -Wno-unused-function -O3 %SIMD% -c src/text/net.cpp -o build/obj/net.o || goto fail
%C% -c src/gpu/cuda.cpp -o build/obj/cuda.o || goto fail
windres -i src/text/text.rc -o build/obj/textres.o || goto fail
%C% -static -s -shared src/text/reader.cpp build/obj/net.o build/obj/textres.o build/obj/cuda.o -Wl,--out-implib,build/libhaa_text.a -o build/haa_text.dll || goto fail
popd
exit /b 0
:fail
popd
exit /b 1
