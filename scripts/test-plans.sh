#!/usr/bin/env bash
# Случайные операции с файлами: обновлённый план против плана, который MSBuild делает заново.
#   scripts/test-plans.sh [--steps 50] [--seed 1] [--batch 3] [--sdk версия]   справка по параметрам: tests/plans/Program.cs
# Решение — Quartz.NET (49 компиляций) на закреплённом коммите. Другое: PLANS_URL, PLANS_COMMIT, PLANS_SOLUTION.
# Большое, 224 проекта, шаг около минуты: PLANS_URL=https://github.com/OrchardCMS/OrchardCore
#   PLANS_COMMIT=61ed01683a5fa7d5ac9f9bc60cdba3acda0aef84 PLANS_SOLUTION=OrchardCore.slnx
set -euo pipefail
cd "$(dirname "$0")/.."

url=${PLANS_URL:-https://github.com/quartznet/quartznet}
commit=${PLANS_COMMIT:-12c8a2598aa9c7862061d31b4658cba970853526}
solution=${PLANS_SOLUTION:-Quartz.slnx}
work="$PWD/artifacts/plans"
mkdir -p "$work"
name=${PLANS_NAME:-$(basename "$url")}
source="$work/$name"
if [[ "$(git -C "$source" rev-parse HEAD 2>/dev/null)" != "$commit" ]]; then
  rm -rf "$source"
  git init -q "$source"
  git -C "$source" fetch -q --depth 1 "$url" "$commit"
  git -C "$source" checkout -q FETCH_HEAD
fi
# Два прогона в одной папке мешали бы друг другу. Для второго задайте PLANS_NAME.
lock="$source.lock"
if ! mkdir "$lock" 2>/dev/null; then
  echo "в $source уже идёт прогон, если это не так, удалите $lock" >&2
  exit 1
fi
trap 'rmdir "$lock"' EXIT
# Прерванный прогон оставляет свои правки.
git -C "$source" checkout -q -- .
git -C "$source" clean -fdq
dotnet build -m:1 -nodeReuse:false -p:UseSharedCompilation=false -nologo -clp:NoSummary -v q -c Release tests/plans -o "$work/bin-$name" > "$work/build-$name.log" || { cat "$work/build-$name.log"; exit 1; }
sdk=(--sdk "$(grep -v '^#' roslyn/versions.txt | awk 'NF { print $1 }' | tail -1)")
[[ " $* " == *" --sdk "* ]] && sdk=()
cd "$source"
dotnet "$work/bin-$name/plans.dll" --workers "$OLDPWD/artifacts/workers" --cache "$work/cache-$name" --solution "$source/$solution" ${sdk[@]+"${sdk[@]}"} "$@"
