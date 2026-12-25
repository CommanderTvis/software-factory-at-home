#!/usr/bin/env bash
# Проверяет сам фаззер: вносит в копию воркера известную ошибку и требует, чтобы он её нашёл, сжал и записал случай,
# который повторяется на испорченном sfah и не повторяется на исправном.
#   fuzz/prove.sh [ошибка...]     по умолчанию все из fuzz/bugs
#   SFAH_SOURCE   откуда брать исходники воркера, по умолчанию этот репозиторий
#   SFAH_CLEAN    исправный sfah, по умолчанию $SFAH_SOURCE/artifacts/dist/bin/sfah
#   PROVE_TIME    сколько искать одну ошибку, по умолчанию 5m
set -euo pipefail
cd "$(dirname "$0")/.."

repo=$PWD
source=${SFAH_SOURCE:-$repo}
clean=${SFAH_CLEAN:-$source/artifacts/dist/bin/sfah}
sdk=$(grep -v '^#' roslyn/versions.txt | awk 'NF { last = $1 } END { print last }')
[[ -x "$clean" ]] || { echo "нет $clean, сначала mise run build" >&2; exit 2; }
bugs=("$@")
if [[ ${#bugs[@]} -eq 0 ]]; then
  for patch in fuzz/bugs/*.patch; do bugs+=("$(basename "$patch" .patch)"); done
fi

failed=0
for bug in "${bugs[@]}"; do
  work="$repo/artifacts/fuzz/prove/$bug"
  rm -rf "$work"
  mkdir -p "$work/tree/artifacts" "$work/dist/bin" "$work/dist/libexec/sfah"
  cp -R "$source/worker" "$source/scripts" "$source/roslyn" "$work/tree/"
  rm -rf "$work"/tree/worker/{obj,bin} "$work"/tree/worker/publicize/{obj,bin}
  patch -s -p1 -d "$work/tree" < "fuzz/bugs/$bug.patch"
  "$work/tree/scripts/build-worker.sh" "$sdk" > "$work/build.log" || { cat "$work/build.log"; exit 2; }
  cp "$clean" "$work/dist/bin/"
  mv "$work/tree/artifacts/workers" "$work/dist/libexec/sfah/workers"

  # Ошибку, которая есть и без кэша, видно только в сравнении со стоковым csc.
  stock=0
  [[ "$bug" != lost-warning ]] || stock=1
  code=0
  fuzz/run.sh --sfah "$work/dist/bin/sfah" --sdk "$sdk" --out "$work/cases" --quiet --stock-rate "$stock" --builds 0 --shrink-time "${PROVE_SHRINK:-5m}" \
    --steps 100 --max-cases 1 --time "${PROVE_TIME:-5m}" --seed "${PROVE_SEED:-1}" > "$work/fuzz.log" 2>&1 || code=$?
  found=("$work"/cases/*/)
  if [[ $code -ne 1 || ! -f "${found[0]}/repro.sh" ]]; then
    echo "$bug: НЕ НАЙДЕНА, журнал $work/fuzz.log"
    failed=1
    continue
  fi
  bad=0 good=0
  SFAH="$work/dist/bin/sfah" "${found[0]}repro.sh" > "$work/repro.log" 2>&1 || bad=$?
  SFAH="$clean" "${found[0]}repro.sh" > "$work/repro-clean.log" 2>&1 || good=$?
  if [[ $bad -eq 1 && $good -eq 0 ]]; then
    echo "$bug: найдена. $(grep -m1 'Шагов было' "$work/fuzz.log" | sed 's/ Случай:.*//') Случай: ${found[0]}"
  else
    echo "$bug: случай не повторяется (испорченный sfah: код $bad, исправный: код $good), журнал $work/repro.log"
    failed=1
  fi
done
exit $failed
