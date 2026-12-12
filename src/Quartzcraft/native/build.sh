#!/bin/bash
# 用 MSVC 编译 cubiomes 精简 DLL。
# 不能调 vcvars64.bat（它内部会起 reg.exe，在某些环境里被安全策略拦），
# 所以这里手工拼 INCLUDE / LIB。
set -e
cd "$(dirname "$0")"
export MSYS_NO_PATHCONV=1

MSVCW="C:/Program Files (x86)/Microsoft Visual Studio/2022/BuildTools/VC/Tools/MSVC/14.44.35207"
SDKW="C:/Program Files (x86)/Windows Kits/10"
SDKVER="10.0.26100.0"

export INCLUDE="$MSVCW/include;$SDKW/Include/$SDKVER/ucrt;$SDKW/Include/$SDKVER/um;$SDKW/Include/$SDKVER/shared;$SDKW/Include/$SDKVER/winrt"
export LIB="$MSVCW/lib/x64;$SDKW/Lib/$SDKVER/ucrt/x64;$SDKW/Lib/$SDKVER/um/x64"
export PATH="/c/Program Files (x86)/Microsoft Visual Studio/2022/BuildTools/VC/Tools/MSVC/14.44.35207/bin/Hostx64/x64:$PATH"

C=../cubiomes-master
cl -nologo -LD -O2 -MT -W1 -utf-8 \
   breeze_seedmap.c \
   $C/generator.c $C/layers.c $C/biomes.c $C/noise.c \
   $C/biomenoise.c $C/finders.c $C/util.c $C/quadbase.c \
   -I$C -Fe:cubiomes.dll
echo "built: $(ls -la cubiomes.dll | awk '{print $5}') bytes"
