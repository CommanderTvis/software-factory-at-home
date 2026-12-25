#!/usr/bin/env bash
# Скачивает исходники Roslyn тех коммитов, из которых собраны поддерживаемые SDK, в .roslyn/<версия SDK>.
# Берутся только компиляторы, их зависимости и файлы сборки. Затем накладываются патчи из roslyn/patches/<версия SDK>.
set -euo pipefail
cd "$(dirname "$0")/.."

while read -r sdk commit; do
  [[ -z "$sdk" || "$sdk" == \#* ]] && continue
  dir=".roslyn/$sdk"
  # Изменившийся патч тоже повод взять исходники заново.
  state="$commit $(cat "roslyn/patches/$sdk"/*.patch | shasum -a 256 | cut -d' ' -f1)"
  if [[ -f "$dir/.fetched" && "$(cat "$dir/.fetched")" == "$state" ]]; then
    echo "$sdk: уже есть"
    continue
  fi
  rm -rf "$dir"
  git init -q "$dir"
  git -C "$dir" remote add origin https://github.com/dotnet/dotnet
  git -C "$dir" sparse-checkout set --cone \
    src/roslyn/eng src/roslyn/src/Compilers src/roslyn/src/Dependencies
  git -C "$dir" fetch -q --depth 1 --filter=blob:none origin "$commit"
  git -C "$dir" checkout -q FETCH_HEAD
  git -C "$dir" apply "$PWD/roslyn/patches/$sdk"/*.patch
  echo "$state" > "$dir/.fetched"
  echo "$sdk: $commit"
done < roslyn/versions.txt
