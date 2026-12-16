#!/bin/bash
set -euo pipefail
arch=$1
min_version=$2
output=$3
root=$(cd "$(dirname "$0")/../.." && pwd)
rid="osx-arm64"
if [ "$arch" = "x86_64" ]; then
    rid="osx-x64"
fi
mkdir -p "$(dirname "$output")"
clang++ -std=c++17 -fobjc-arc -O2 -arch "$arch" -mmacosx-version-min="$min_version" \
    -I"$root/ThirdParty/WAMR/include" \
    "$root/Platforms/MacOS/PluginWorker/PluginWorker.mm" \
    "$root/ThirdParty/WAMR/$rid/libiwasm.a" \
    -framework Foundation -lm -ldl -lpthread \
    -o "$output"
codesign --force --sign - --options runtime "$output"
