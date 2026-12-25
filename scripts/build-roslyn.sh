#!/usr/bin/env bash
# Собирает Roslyn с патчами sfah: artifacts/roslyn/<версия SDK>. Без аргументов — для всех поддерживаемых SDK.
# Исходники скачивает и патчит scripts/fetch-roslyn.sh, он вызывается отсюда.
set -euo pipefail
cd "$(dirname "$0")/.."

sdks=("$@")
if [[ ${#sdks[@]} -eq 0 ]]; then
  while read -r sdk _; do sdks+=("$sdk"); done < <(grep -v '^#' roslyn/versions.txt)
fi

# Исходники уже на месте, если их коммит и патчи не менялись.
scripts/fetch-roslyn.sh
frugal=(-m:1 -nodeReuse:false -p:UseSharedCompilation=false)
dotnet build "${frugal[@]}" -v q -c Release roslyn/build/prepare -o artifacts/prepare
for sdk in "${sdks[@]}"; do
  # Сборка повторяется, только если изменились исходники, патчи или сами правила сборки.
  state="$(cat ".roslyn/$sdk/.fetched") $(cat scripts/build-roslyn.sh roslyn/build/*.* roslyn/build/prepare/*.* | shasum -a 256 | cut -d' ' -f1)"
  if [[ -f "artifacts/roslyn/$sdk/.built" && "$(cat "artifacts/roslyn/$sdk/.built")" == "$state" ]]; then
    echo "Roslyn с патчами для SDK $sdk: уже собран"
    continue
  fi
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
  echo "$state" > "artifacts/roslyn/$sdk/.built"
  echo "Roslyn с патчами для SDK $sdk: artifacts/roslyn/$sdk"
done
