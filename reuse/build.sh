#!/usr/bin/env bash
# Собирает измеритель переиспользования: artifacts/reuse/<версия SDK>.
# Патченый Roslyn должен быть уже собран (scripts/build-roslyn.sh <версия SDK>).
# Другую папку со сборками компилятора задаёт ROSLYN_DIR.
set -euo pipefail
cd "$(dirname "$0")/.."

sdk=${1:-10.0.404}
roslyn="${ROSLYN_DIR:-$PWD/artifacts/roslyn/$sdk}"
frugal=(-m:1 -nodeReuse:false -p:UseSharedCompilation=false)
public="$PWD/artifacts/reuse/publicized/$sdk"
out="$PWD/artifacts/reuse/$sdk"
[[ -f artifacts/publicize/publicize.dll ]] || dotnet build "${frugal[@]}" -v q -c Release worker/publicize -o artifacts/publicize
dotnet artifacts/publicize/publicize.dll "$public" "$roslyn/Microsoft.CodeAnalysis.dll" "$roslyn/Microsoft.CodeAnalysis.CSharp.dll"
dotnet build "${frugal[@]}" -v q -c Release reuse/meter/Sfah.Reuse.Meter.csproj \
  -p:PublicizedDir="$public" -p:BaseIntermediateOutputPath="$PWD/artifacts/obj/reuse-$sdk/" -o "$out"
cp "$roslyn"/Microsoft.CodeAnalysis.dll "$roslyn"/Microsoft.CodeAnalysis.CSharp.dll "$out/"
echo "измеритель: $out/sfah-reuse-meter.dll"
