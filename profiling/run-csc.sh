#!/usr/bin/env bash
# Одна компиляция обычным csc: run-csc.sh <папка компилятора> <папка case> [аргументы csc]. Вывод уходит рядом со сборкой.
set -euo pipefail
compiler=$1
project=$(cd "$2" && pwd)
target=$(< "$project/out")
shift 2
mkdir -p "$target/ref"
cd "$(< "$project/cwd")"
exec dotnet exec "$compiler/csc.dll" /noconfig "@$project/args.rsp" "$@" > "$target/diagnostics.txt"
