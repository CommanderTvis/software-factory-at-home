#!/usr/bin/env bash
# Скачивает проекты из compat/projects.txt, собирает их обычным dotnet build и записывает командные строки csc:
# <рабочая папка>/commands/<версия SDK>/<проект>/*.txt. Аргументы: <версия SDK> [проект]...
set -euo pipefail
cd "$(dirname "$0")/.."
source compat/lib.sh

sdk="$1"
shift
targets="$PWD/compat/capture.targets"
export NBGV_GitEngine=Disabled MSBUILDDISABLENODEREUSE=1 GIT_TERMINAL_PROMPT=0

while read -r only name repo commit path options; do
  [[ -z "$only" || "$only" == \#* ]] && continue
  [[ "$only" != "*" && "$only" != "$sdk" ]] && continue
  [[ $# -gt 0 && " $* " != *" $name "* ]] && continue
  tree="$work/projects/$sdk/$name"
  commands="$work/commands/$sdk/$name"
  if [[ -f "$commands/.done" && "$(cat "$commands/.done")" == "$commit $path $options" ]]; then
    echo "$sdk $name: уже есть, команд $(find "$commands" -name '*.txt' | wc -l)"
    continue
  fi
  rm -rf "$tree" "$commands"
  mkdir -p "$commands"
  if [[ "$repo" == local ]]; then
    mkdir -p "$(dirname "$tree")"
    cp -a "compat/$name" "$tree"
  else
    git init -q "$tree"
    git -C "$tree" remote add origin "https://github.com/$repo"
    git -C "$tree" fetch -q --depth 1 origin "$commit"
    git -C "$tree" checkout -q FETCH_HEAD
  fi
  pin_sdk "$tree" "$sdk"
  # Код возврата не важен: у чужого проекта могут не собраться тесты, а записанные команды всё равно годятся.
  # shellcheck disable=SC2086
  (cd "$tree" && timeout 900 dotnet build "$path" -c Release -m:3 -v:m -tl:off -p:UseSharedCompilation=true \
    -p:EnableWindowsTargeting=true -p:NuGetAudit=false -p:CheckSdkVulnerabilities=false -p:CustomAfterMicrosoftCommonTargets="$targets" -p:SfahCompatCapture="$commands" $options) \
    >"$commands/build.log" 2>&1 </dev/null || echo "$sdk $name: сборка с ошибками, см. $commands/build.log"
  compat/prune.sh "$tree" "$commands"
  echo "$commit $path $options" >"$commands/.done"
  echo "$sdk $name: команд $(find "$commands" -name '*.txt' | wc -l)"
done <compat/projects.txt
