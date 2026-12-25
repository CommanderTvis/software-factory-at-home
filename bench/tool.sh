#!/usr/bin/env bash
# Собирает скрипт стенда и запускает его: bench/tool.sh bench|report|roi [параметры].
# Сборка идёт до запуска и без серверов сборки, иначе они жили бы во время замера рядом с измеряемыми.
set -euo pipefail
cd "$(dirname "$0")/.."
name=$1
shift
MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 \
  dotnet build "bench/$name.cs" -v q -nologo -clp:ErrorsOnly -p:UseSharedCompilation=false -o "artifacts/bench/$name" >&2
exec dotnet "artifacts/bench/$name/$name.dll" "$@"
