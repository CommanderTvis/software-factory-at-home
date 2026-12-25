#!/usr/bin/env bash
# Собственные тесты Roslyn на исходниках без патчей и с патчами: suites.sh <версия SDK> [сборка тестов]...
# Исходники с тестами лежат в <рабочая папка>/src, отчёты xunit — в <рабочая папка>/suites/<версия SDK>/{stock,patched}.
# Тесты собраны в Debug, поэтому работают и внутренние Debug.Assert компилятора.
set -euo pipefail
cd "$(dirname "$0")/.."
source compat/lib.sh

sdk="$1"
shift
commit=$(awk -v v="$sdk" '$1 == v { print $2 }' roslyn/versions.txt)
tree="$work/src/$sdk"
roslyn="$tree/src/roslyn"
patches=("$PWD/roslyn/patches/$sdk"/*.patch)
state="$commit $(cat "${patches[@]}" compat/suites.proj | shasum -a 256 | cut -d' ' -f1)"

if [[ "$(cat "$tree/.built" 2>/dev/null)" != "$state" ]]; then
  if [[ ! -d "$tree/.git" ]]; then
    git init -q "$tree"
    git -C "$tree" remote add origin https://github.com/dotnet/dotnet
  fi
  git -C "$tree" sparse-checkout set --cone src/roslyn
  git -C "$tree" fetch -q --depth 1 --filter=blob:none origin "$commit"
  git -C "$tree" checkout -q -f FETCH_HEAD
  git -C "$tree" clean -q -fd
  pin_sdk "$roslyn" "$sdk"
  for variant in stock patched; do
    [[ $variant == patched ]] && git -C "$tree" apply "${patches[@]}"
    (cd "$roslyn" && dotnet msbuild "$OLDPWD/compat/suites.proj" -restore -p:Roslyn="$roslyn" -m:4 -nr:false -v:m) \
      >"$tree/build-$variant.log" 2>&1 || { grep -m 5 'error' "$tree/build-$variant.log"; exit 1; }
    # Патченая сборка идёт поверх стоковой, поэтому готовые тесты сначала откладываются в сторону.
    rm -rf "$tree/$variant"
    cp -a "$roslyn/artifacts/bin" "$tree/$variant"
  done
  echo "$state" >"$tree/.built"
fi

suites=("$@")
if [[ ${#suites[@]} -eq 0 ]]; then
  suites=(Syntax Symbol Semantic Emit Emit2 Emit3 CSharp15 IOperation CommandLine EndToEnd Core)
fi
for suite in "${suites[@]}"; do
  name="Microsoft.CodeAnalysis.CSharp.$suite.UnitTests"
  [[ $suite == Core ]] && name="Microsoft.CodeAnalysis.UnitTests"
  for variant in stock patched; do
    results="$work/suites/$sdk/$variant"
    mkdir -p "$results"
    rm -f "$results/$name.xml"
    # Код возврата не важен: часть тестов падает на Linux и без патчей. Сравниваются отчёты.
    (cd "$tree/$variant/$name/Debug/net10.0" &&
      dotnet vstest "$name.dll" --logger:"xunit;LogFilePath=$results/$name.xml" --blame-hang --blame-hang-timeout:20m) \
      >"$results/$name.log" 2>&1 </dev/null || true
    [[ -f "$results/$name.xml" ]] || { echo "$sdk $suite $variant: нет отчёта, см. $results/$name.log"; continue; }
  done
done
dotnet artifacts/compat/compat.dll suites "$work/suites/$sdk/stock" "$work/suites/$sdk/patched"
