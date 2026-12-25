#!/usr/bin/env bash
# Собирает инструмент профиля в artifacts/profiling/tool. Внутренний API берётся у стокового компилятора SDK.
set -euo pipefail
cd "$(dirname "$0")/.."
sdk=11.0.100
root=$(dotnet --list-sdks | awk -v v="$sdk" '$1 == v { gsub(/[][]/, "", $2); print $2 }')
stock="$root/$sdk/Roslyn/bincore"
frugal=(-m:1 -nodeReuse:false -p:UseSharedCompilation=false)
work="$PWD/artifacts/profiling"
dotnet build "${frugal[@]}" -v q -c Release worker/publicize -o artifacts/publicize
dotnet artifacts/publicize/publicize.dll "$work/publicized" "$stock/Microsoft.CodeAnalysis.dll" "$stock/Microsoft.CodeAnalysis.CSharp.dll"
dotnet build "${frugal[@]}" -v q -c Release profiling/tool/MemProfile.csproj -p:PublicizedDir="$work/publicized" \
  -p:BaseIntermediateOutputPath="$work/obj/tool/" -o "$work/tool"
if [[ "$(uname -s)" == Linux ]]; then
  cc -O2 -shared -fPIC -o "$work/tool/libtouch.so" profiling/tool/touch.c -ldl
fi
