#!/usr/bin/env bash
# Собирает воркер Roslyn под каждый поддерживаемый SDK: artifacts/workers/roslyn-<версия SDK>.
# Папку со сборками компилятора можно подменить: ROSLYN_DIR=<папка> scripts/build-worker.sh <версия SDK>.
set -euo pipefail
cd "$(dirname "$0")/.."

# Без серверов сборки, которые остаются в памяти после завершения.
frugal=(-m:1 -nodeReuse:false -p:UseSharedCompilation=false)
sdks=("$@")
if [[ ${#sdks[@]} -eq 0 ]]; then
  while read -r sdk _; do sdks+=("$sdk"); done < <(grep -v '^#' roslyn/versions.txt)
fi

dotnet build "${frugal[@]}" -v q -c Release worker/publicize -o artifacts/publicize
for sdk in "${sdks[@]}"; do
  root=$(dotnet --list-sdks | awk -v v="$sdk" '$1 == v { gsub(/[][]/, "", $2); print $2 }')
  roslyn="${ROSLYN_DIR:-$root/$sdk/Roslyn/bincore}"
  public="$PWD/artifacts/publicized/$sdk"
  dotnet artifacts/publicize/publicize.dll "$public" \
    "$roslyn/Microsoft.CodeAnalysis.dll" "$roslyn/Microsoft.CodeAnalysis.CSharp.dll"
  dotnet build "${frugal[@]}" -v q -c Release worker/Sfah.Worker.Roslyn.csproj \
    -p:WorkerFramework="net${sdk%%.*}.0" -p:PublicizedDir="$public" \
    -p:BaseIntermediateOutputPath="$PWD/artifacts/obj/$sdk/" \
    -o "artifacts/workers/roslyn-$sdk"
  echo "воркер для SDK $sdk: artifacts/workers/roslyn-$sdk"
done
