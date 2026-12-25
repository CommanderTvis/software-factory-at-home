#!/usr/bin/env bash
# Собирает Roslyn с патчами sfah: artifacts/roslyn/<версия SDK>. Без аргументов — для всех поддерживаемых SDK.
# Исходники скачивает scripts/fetch-roslyn.sh, он же накладывает патчи из roslyn/patches.
set -euo pipefail
cd "$(dirname "$0")/.."

sdks=("$@")
if [[ ${#sdks[@]} -eq 0 ]]; then
  while read -r sdk _; do sdks+=("$sdk"); done < <(grep -v '^#' roslyn/versions.txt)
fi

frugal=(-m:1 -nodeReuse:false -p:UseSharedCompilation=false)
dotnet build "${frugal[@]}" -v q -c Release roslyn/build/prepare -o artifacts/prepare
for sdk in "${sdks[@]}"; do
  root=$(dotnet --list-sdks | awk -v v="$sdk" '$1 == v { gsub(/[][]/, "", $2); print $2 }')
  stock="$root/$sdk/Roslyn/bincore"
  source="$PWD/.roslyn/$sdk/src/roslyn/src/Compilers"
  prepared="$PWD/artifacts/obj/roslyn-$sdk"
  dotnet artifacts/prepare/prepare.dll "$stock/Microsoft.CodeAnalysis.dll" \
    "$source/Core/Portable/CodeAnalysisResources.resx" Microsoft.CodeAnalysis "$prepared"
  dotnet artifacts/prepare/prepare.dll "$stock/Microsoft.CodeAnalysis.CSharp.dll" \
    "$source/CSharp/Portable/CSharpResources.resx" Microsoft.CodeAnalysis.CSharp "$prepared"
  dotnet build "${frugal[@]}" -noAutoResponse -v q -c Release "$source/CSharp/Portable/Microsoft.CodeAnalysis.CSharp.csproj" \
    -p:DirectoryBuildPropsPath="$PWD/roslyn/build/Compiler.props" \
    -p:DirectoryBuildTargetsPath="$PWD/roslyn/build/Compiler.targets" \
    -p:ImportDirectoryPackagesProps=false \
    -p:TargetFrameworks=net10.0 -p:DotNetBuildSourceOnly=true \
    -p:PreparedDir="$prepared" -p:CompilerObj="$prepared" \
    -o "artifacts/roslyn/$sdk"
  echo "Roslyn с патчами для SDK $sdk: artifacts/roslyn/$sdk"
done
