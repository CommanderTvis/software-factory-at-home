#!/usr/bin/env bash
# Освобождает место после сборки чужого проекта: из bin удаляется всё, на что не ссылаются записанные команды csc.
# Аргументы: <папка проекта> <папка команд>.
set -euo pipefail
tree="$1"
[[ -n "$(find "$2" -name "*.txt" -print -quit)" ]] || exit 0
keep=$(mktemp)
trap 'rm -f "$keep"' EXIT
# Нужны сами ссылки и целиком папки анализаторов: их зависимости лежат рядом.
cat "$2"/*.txt 2>/dev/null | tr -d '"' | awk -F'\t' -v tree="$tree/" '
  $1 == "cwd" { cwd = $2 }
  $1 == "arg" && $2 ~ /^\/(reference|r|analyzer|a|link|l|resource|additionalfile|analyzerconfig):/ {
    folder = $2 ~ /^\/(analyzer|a):/
    path = $2; sub(/^[^:]*:/, "", path); sub(/,.*/, "", path); if (path !~ /^\//) { n = index(path, "="); if (n) path = substr(path, n + 1) }
    if (path !~ /^\//) path = cwd "/" path
    if (folder) sub(/[^\/]*$/, "", path)
    print path
  }' | sort -u | while read -r path; do realpath -ms "$path"; done | sort -u >"$keep"
find "$tree" -type f -path '*/bin/*' -size +20k -printf '%h\t%p\n' |
  awk -F'\t' 'NR == FNR { keep[$1]; next } !($1 in keep) && !($2 in keep) { printf "%s%c", $2, 0 }' "$keep" - | xargs -0 -r rm -f
rm -rf "$tree/.git"
