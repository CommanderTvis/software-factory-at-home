#!/usr/bin/env bash
# Собирает фаззер и запускает его. Параметры передаются как есть, справка: fuzz/run.sh --help.
set -euo pipefail
cd "$(dirname "$0")/.."

dotnet build -m:1 -nodeReuse:false -p:UseSharedCompilation=false -nologo -clp:NoSummary -v q -c Release fuzz/src -o artifacts/fuzz/bin
export SFAH_FUZZ_REPO="$PWD"
sdk=()
# Без своего решения и явного --sdk проверяются все поддерживаемые SDK.
if [[ " $* " != *" --sdk "* && " $* " != *" --solution "* ]]; then
  sdk=(--sdk "$(grep -v '^#' roslyn/versions.txt | awk 'NF { print $1 }' | paste -sd, -)")
fi
exec dotnet artifacts/fuzz/bin/sfah-fuzz.dll "$@" ${sdk[@]+"${sdk[@]}"}
