#!/usr/bin/env bash
# Собственные тесты Roslyn на исходниках без патчей и с патчами: suites.sh <версия SDK> [сборка тестов]...
# Исходники с тестами лежат в <рабочая папка>/src, отчёты xunit — в <рабочая папка>/suites/<версия SDK>/{stock,patched}.
# Тесты собраны в Debug, поэтому работают и внутренние Debug.Assert компилятора.
set -euo pipefail
cd "$(dirname "$0")/.."
source compat/lib.sh

root="$PWD"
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
    (cd "$roslyn" && dotnet msbuild "$root/compat/suites.proj" -restore -t:Build -p:Roslyn="$roslyn" -m:4 -nr:false -v:m) \
      >"$tree/build-$variant.log" 2>&1 || { grep -m 5 'error' "$tree/build-$variant.log"; exit 1; }
    # Патченая сборка идёт поверх стоковой, поэтому готовые тесты сначала откладываются в сторону.
    rm -rf "$tree/$variant"
    if [[ $variant == stock ]]; then cp -a "$roslyn/artifacts/bin" "$tree/$variant"; else mv "$roslyn/artifacts/bin" "$tree/$variant"; fi
  done
  # Одинаковые компиляторы означали бы, что патчи не попали в сборку и сравнивать нечего.
  dll=Microsoft.CodeAnalysis.CSharp/Debug/net10.0/Microsoft.CodeAnalysis.CSharp.dll
  if cmp -s "$tree/stock/$dll" "$tree/patched/$dll"; then echo "$sdk: патчи не попали в сборку тестов" >&2; exit 1; fi
  # У каждой сборки тестов своя копия одних и тех же библиотек. Одинаковые файлы становятся одним: экономит гигабайты.
  find "$tree/stock" "$tree/patched" -type f -size +100k -exec shasum -a 256 {} + | sort |
    while read -r hash file; do
      if [[ "$hash" == "${last:-}" ]]; then ln -f "$first" "$file"; else last="$hash" first="$file"; fi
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
    # Отчёт новее сборки тестов значит, что этот прогон уже был.
    [[ "$results/$name.xml" -nt "$tree/.built" ]] && continue
    rm -f "$results/$name.xml"
    # Код возврата не важен: часть тестов падает на Linux и без патчей. Сравниваются отчёты.
    (cd "$tree/$variant/$name/Debug/net10.0" &&
      dotnet vstest "$name.dll" --logger:"xunit;LogFilePath=$results/$name.xml") \
      >"$results/$name.log" 2>&1 </dev/null || true
    [[ -f "$results/$name.xml" ]] || { echo "$sdk $suite $variant: нет отчёта, см. $results/$name.log"; continue; }
  done
done
dotnet artifacts/compat/compat.dll suites "$work/suites/$sdk/stock" "$work/suites/$sdk/patched"
