#!/usr/bin/env bash
# Повторяет случай на пустом кэше. Код 1 — расхождение есть, 0 — его нет.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
sfah=${SFAH:-sfah}
[[ "$sfah" != */* ]] || sfah=$(cd "$(dirname "$sfah")" && pwd)/$(basename "$sfah")
work=$(cd "$(mktemp -d)" && pwd -P)
export SFAH_HOME="$work/home" SFAH_MEMORY_MB=${SFAH_MEMORY_MB:-1024}
finish() {
  for home in "$work/home" "$work/full-home"; do
    [[ ! -d "$home" ]] || SFAH_HOME="$home" "$sfah" stop > /dev/null 2>&1 || true
  done
  rm -rf "$work"
}
trap finish EXIT

tree() { [[ -d "$work/tree$1" ]] || { cp -R "$here/start" "$work/tree$1"; echo "gitdir: elsewhere" > "$work/tree$1/.git"; }; }
put() {
  local from="$here/$2" to="$work/tree$1" path
  [[ -d "$from" ]] || return 0
  (cd "$from" && find . -type f ! -name deleted.txt -print0) | while IFS= read -r -d '' path; do
    mkdir -p "$(dirname "$to/$path")"
    cat "$from/$path" > "$to/$path"
  done
  if [[ -f "$from/deleted.txt" ]]; then
    while IFS= read -r path; do rm -f "$to/$path"; done < "$from/deleted.txt"
  fi
}
check() { (cd "$work/tree$1" && "$sfah" check "Demo.slnx" "${@:2}" 2> "$work/errors$1") > "$work/answer$1" && echo 0 > "$work/code$1" || echo $? > "$work/code$1"; }
build() { (cd "$work/tree$1" && dotnet build Demo.slnx -nologo -v:q -clp:NoSummary -nodeReuse:false -m:2 -p:UseSharedCompilation=false -p:SfahDisabled=true > /dev/null) || true; }
answer() { sed "s|$work/tree$1|{root}|g" "$work/answer$1" | LC_ALL=C sort; echo "код $(cat "$work/code$1")"; }

tree 0
put 0 steps/01-tree0; build 0; check 0
tree 0
put 0 steps/02-tree0; check 0

answer 0 > "$work/ours"
grep "не подтвердился" "$work/errors0" && exit 1
# Полная проверка идёт в чистой копии: чужие obj и bin ей тоже мешали бы.
cp -R "$work/tree0" "$work/treefull"
find "$work/treefull" -type d \( -name bin -o -name obj \) -prune -exec rm -rf {} +
export SFAH_HOME="$work/full-home"
check full --no-cache
answer full > "$work/full"
if diff "$work/full" "$work/ours"; then echo "расхождения нет"; else echo "расхождение: < полная проверка, > sfah check"; exit 1; fi
