#!/usr/bin/env bash
# Встаёт на место csc в сборке MSBuild: сохраняет командную строку компиляции и зовёт стоковый csc.
# Папку для записи задаёт PROFILE_CAPTURE, путь к стоковому csc.dll — PROFILE_CSC.
set -euo pipefail
dir=$(mktemp -d "$PROFILE_CAPTURE/XXXXXXXX")
pwd > "$dir/cwd"
for arg in "$@"; do
  if [[ "$arg" == @* ]]; then cat "${arg#@}"; echo; else printf '%s\n' "$arg"; fi
done > "$dir/args.rsp"
exec dotnet exec "$PROFILE_CSC" "$@"
