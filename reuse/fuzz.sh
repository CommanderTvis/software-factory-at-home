#!/usr/bin/env bash
# Случайные правки проекта reuse/probe: проверка по корню сверяется с чистой проверкой.
# reuse/fuzz.sh [версия SDK] [аргументы измерителя, например --seed 1 --count 500 --row dependency]
set -euo pipefail
cd "$(dirname "$0")/.."
sdk=${1:-10.0.404}
shift || true
meter="${METER_DIR:-$PWD/artifacts/reuse/$sdk}/sfah-reuse-meter.dll"
root=$(dotnet --list-sdks | awk -v v="$sdk" '$1 == v { gsub(/[][]/, "", $2); print $2 }')
refs=$(ls -d "$root"/../packs/Microsoft.NETCore.App.Ref/10.*/ref/net10.0 | tail -1)
plan="$PWD/artifacts/reuse/probe.rsp"
{
  printf '%s\n' /target:exe /unsafe+ /nullable:enable /langversion:14 /doc:probe.xml /nowarn:1591 /define:TRACE /deterministic+
  for name in System.Runtime System.Collections System.Console System.Linq System.Memory System.Runtime.Extensions System.Threading; do echo "/reference:$refs/$name.dll"; done
  ls "$PWD"/reuse/probe/*.cs
} > "$plan.$$" && mv "$plan.$$" "$plan"
exec dotnet "$meter" fuzz "$plan" --dir "$PWD/reuse/probe" "$@"
