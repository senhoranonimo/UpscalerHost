#!/bin/sh
# Compila UpscalerHook.dll (x64) com mingw-w64. No Windows com Visual Studio:
#   cl /LD /O2 /EHsc /std:c++17 hook.cpp /Fe:UpscalerHook.dll user32.lib
set -e
cd "$(dirname "$0")"
x86_64-w64-mingw32-g++ -std=c++17 -O2 -Wall -Wextra -shared -static -static-libgcc -static-libstdc++ \
  -o UpscalerHook.dll hook.cpp -luser32 -lkernel32
