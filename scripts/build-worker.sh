#!/usr/bin/env bash
# Собирает воркер Roslyn под каждый поддерживаемый SDK: artifacts/workers/roslyn-<версия SDK>.
# Рядом с воркером кладутся сборки Roslyn с патчами из artifacts/roslyn/<версия SDK>, их готовит scripts/build-roslyn.sh.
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
  roslyn="$PWD/artifacts/roslyn/$sdk"
  public="$PWD/artifacts/publicized/$sdk"
  target="artifacts/workers/roslyn-$sdk"
  scripts/build-roslyn.sh "$sdk"
  dotnet artifacts/publicize/publicize.dll "$public" \
    "$roslyn/Microsoft.CodeAnalysis.dll" "$roslyn/Microsoft.CodeAnalysis.CSharp.dll"
  dotnet build "${frugal[@]}" -v q -c Release worker/Sfah.Worker.Roslyn.csproj \
    -p:WorkerFramework="net${sdk%%.*}.0" -p:PublicizedDir="$public" \
    -p:BaseIntermediateOutputPath="$PWD/artifacts/obj/$sdk/" \
    -o "$target"
  cp "$roslyn/Microsoft.CodeAnalysis.dll" "$roslyn/Microsoft.CodeAnalysis.CSharp.dll" "$target/"
  echo "воркер для SDK $sdk: $target"
done
