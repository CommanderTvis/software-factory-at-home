#!/usr/bin/env bash
# Собирает вариант Roslyn для замера: стоковые исходники плюс патчи из profiling/patches.
#   build-variant.sh <имя варианта> [патч.patch ...]
# Результат: artifacts/profiling/roslyn/<вариант> — копия папки компилятора из SDK с заменёнными сборками.
# Сборки проходят через crossgen2, как в SDK: иначе память JIT исказит сравнение.
set -euo pipefail
cd "$(dirname "$0")/.."
repo=$PWD
sdk=11.0.100
variant=$1
shift
root=$(dotnet --list-sdks | awk -v v="$sdk" '$1 == v { gsub(/[][]/, "", $2); print $2 }')
stock="$root/$sdk/Roslyn/bincore"
work="$repo/artifacts/profiling"
source="$work/variant-src"
prepared="$repo/artifacts/obj/roslyn-$sdk"
[[ -d "$prepared" ]] || { echo "сначала scripts/build-roslyn.sh $sdk" >&2; exit 1; }

if [[ ! -d "$source/.git" ]]; then
  cp -r ".roslyn/$sdk" "$source"
fi
git -C "$source" reset -q --hard
git -C "$source" clean -fdq
for patch in "$@"; do git -C "$source" apply "$repo/profiling/patches/$patch"; done

out="$work/build/$variant"
rm -rf "$out"
dotnet build -m:1 -nodeReuse:false -p:UseSharedCompilation=false -noAutoResponse -v q -c Release \
  "$source/src/roslyn/src/Compilers/CSharp/Portable/Microsoft.CodeAnalysis.CSharp.csproj" \
  -p:DirectoryBuildPropsPath="$repo/roslyn/build/Compiler.props" \
  -p:DirectoryBuildTargetsPath="$repo/roslyn/build/Compiler.targets" \
  -p:ImportDirectoryPackagesProps=false -p:TargetFrameworks=net10.0 -p:DotNetBuildSourceOnly=true \
  -p:PreparedDir="$prepared" -p:CompilerObj="$work/obj/variant" -o "$out"

runtime=$(dotnet --list-runtimes | awk '$1 == "Microsoft.NETCore.App" && $2 ~ /^11/ { gsub(/[][]/, "", $3); print $3 "/" $2 }' | tail -1)
version=$(basename "$runtime")
rid=
case "$(uname -s)-$(uname -m)" in
  Linux-x86_64) rid=linux-x64 ;; Linux-aarch64) rid=linux-arm64 ;; Darwin-arm64) rid=osx-arm64 ;;
esac
crossgen="$work/crossgen/$version"
if [[ ! -d "$crossgen/tools" ]]; then
  package="microsoft.netcore.app.crossgen2.$rid"
  mkdir -p "$crossgen"
  curl -fsSL "https://api.nuget.org/v3-flatcontainer/$package/$version/$package.$version.nupkg" -o "$crossgen/package.zip"
  (cd "$crossgen" && unzip -q package.zip && rm package.zip)
fi
tool=("$crossgen/tools/crossgen2")
if [[ -f "$crossgen/tools/crossgen2.dll" ]]; then tool=(dotnet exec "$crossgen/tools/crossgen2.dll"); else chmod +x "$crossgen/tools/crossgen2"; fi

target="$work/roslyn/$variant"
rm -rf "$target"
mkdir -p "$target"
cp -rL "$stock/." "$target/"
for name in Microsoft.CodeAnalysis Microsoft.CodeAnalysis.CSharp; do
  rm "$target/$name.dll"
  "${tool[@]}" "$out/$name.dll" -o "$target/$name.dll" -r "$runtime/*.dll" -r "$out/*.dll" --targetos "${rid%-*}" --targetarch "${rid#*-}" -O > /dev/null
done
echo "вариант $variant: $target"
