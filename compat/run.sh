#!/usr/bin/env bash
# Полная проверка совместимости патченого Roslyn со стоковым. Аргументы: число прогонов на каждую версию SDK (1600).
# Готовое в рабочей папке (~/.cache/sfah-compat или SFAH_COMPAT_DIR) не повторяется, прерванный запуск продолжается.
# Чтобы повторить сравнение с нуля, удалите в ней results и suites. Код возврата 0 — различий нет.
set -uo pipefail
cd "$(dirname "$0")/.."
source compat/lib.sh

runs="${1:-1600}"
failed=0
step() { echo "== $*"; "$@" || { failed=1; echo "== не прошло: $*"; }; }

step compat/compilers.sh || exit 1
step dotnet build -v q -c Release compat/Compat.csproj -p:BaseIntermediateOutputPath="$PWD/artifacts/obj/compat/" -o artifacts/compat
for sdk in $(all_sdks); do
  step dotnet artifacts/compat/compat.dll api "$work" "$sdk"
  step dotnet artifacts/compat/compat.dll depth "$work" "$sdk"
  step compat/projects.sh "$sdk"
  step dotnet artifacts/compat/compat.dll diff "$work" "$sdk" --runs "$runs"
  step compat/suites.sh "$sdk"
  step dotnet artifacts/compat/compat.dll perf "$work" "$sdk"
done
exit $failed
