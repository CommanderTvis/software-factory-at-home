#!/usr/bin/env bash
# Готовит компиляторы для сравнения: <рабочая папка>/compilers/<версия SDK>/<вариант>. Каждый — копия bincore из SDK.
#   stock    без изменений
#   patched  Microsoft.CodeAnalysis*.dll собраны scripts/build-roslyn.sh с патчами
#   clean    то же, но без патчей: отличается от patched только патчами, нужен для замеров
#   traced   с патчами, и запись CheckTrace включена у каждой компиляции
set -euo pipefail
cd "$(dirname "$0")/.."
source compat/lib.sh

scripts/fetch-roslyn.sh
scripts/build-roslyn.sh

# Варианты собирает тот же scripts/build-roslyn.sh, запущенный в копии дерева с другими исходниками.
for variant in clean traced; do
  tree="$work/variants/$variant"
  mkdir -p "$tree/artifacts"
  rm -rf "$tree/roslyn" "$tree/scripts" "$tree/.roslyn"
  cp -a roslyn scripts "$tree/"
  mkdir "$tree/.roslyn"
  for sdk in $(all_sdks); do
    cp -a ".roslyn/$sdk" "$tree/.roslyn/$sdk"
    if [[ $variant == clean ]]; then
      git -C "$tree/.roslyn/$sdk" apply -R "$PWD/roslyn/patches/$sdk"/*.patch
    else
      trace="$tree/.roslyn/$sdk/src/roslyn/src/Compilers/CSharp/Portable/Compiler/CheckTrace.cs"
      perl -pi -e 's/(internal CheckTrace\? CheckTrace \{ get; set; \})/$1 = new CheckTrace();/' "$trace"
      grep -q 'set; } = new CheckTrace();' "$trace" || { echo "не найдено свойство CheckTrace в $trace" >&2; exit 1; }
    fi
  done
  "$tree/scripts/build-roslyn.sh"
done

for sdk in $(all_sdks); do
  for variant in stock patched clean traced; do
    target="$work/compilers/$sdk/$variant"
    rm -rf "$target"
    mkdir -p "$target"
    # В SDK 11 одинаковые сборки заменены ссылками, поэтому копируются сами файлы.
    cp -RL "$(sdk_dir "$sdk")/Roslyn/bincore/." "$target/"
    case $variant in
      stock) continue ;;
      patched) built="artifacts/roslyn/$sdk" ;;
      *) built="$work/variants/$variant/artifacts/roslyn/$sdk" ;;
    esac
    cp "$built/Microsoft.CodeAnalysis.dll" "$built/Microsoft.CodeAnalysis.CSharp.dll" "$target/"
  done
  if cmp -s "$work/compilers/$sdk/clean/Microsoft.CodeAnalysis.CSharp.dll" "$work/compilers/$sdk/patched/Microsoft.CodeAnalysis.CSharp.dll"; then
    echo "$sdk: патчи не попали в сборку" >&2
    exit 1
  fi
  echo "компиляторы для SDK $sdk: $work/compilers/$sdk"
done
