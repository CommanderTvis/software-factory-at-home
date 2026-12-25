#!/usr/bin/env bash
# Проверка готового архива: bash packaging/smoke.sh <архив или распакованная папка> [пример]
# Нужны только bash и .NET SDK. Подключает sfah к dotnet build пользователя и отключает в конце,
# поэтому запускается в контейнере или на CI, а не на рабочей машине.
set -euo pipefail
archive=$1
sample=${2:-$(cd "$(dirname "$0")/.." && pwd)/tests/sample}
work=$(mktemp -d)
export SFAH_HOME="$work/home" SFAH_MEMORY_MB="${SFAH_MEMORY_MB:-1024}" SFAH_PARALLEL=1

if [[ -d $archive ]]; then
  package=$(cd "$archive" && pwd)
else
  mkdir "$work/package"
  case $archive in
    *.zip) unzip -q "$archive" -d "$work/package" ;;
    *) tar -xzf "$archive" -C "$work/package" ;;
  esac
  package=$(echo "$work/package"/*)
fi
sfah="$package/bin/sfah"
[[ -x $sfah ]] || sfah="$sfah.exe"
# Пустой массив под set -u в bash 3.2 — ошибка, а на macOS другого bash и команды timeout нет.
limit=()
command -v timeout >/dev/null && limit=(timeout 300)

finish() {
  status=$?
  (cd "$work" && "$sfah" unlink && "$sfah" stop) >/dev/null 2>&1 || true
  rm -rf "$work" 2>/dev/null || true
  exit "$status"
}
trap finish EXIT

fail() {
  echo "НЕ ПРОШЛО: $1" >&2
  cat "$SFAH_HOME"/logs/*.log >&2 2>/dev/null || true
  exit 1
}

# Выполняет команду и требует код завершения и строку в выводе.
expect() {
  local code=$1 text=$2 actual=0 out
  shift 2
  out=$(${limit[@]+"${limit[@]}"} "$@" 2>&1) || actual=$?
  [[ $actual == "$code" && $out == *"$text"* ]] || fail "$* (код $actual, ждали $code и «$text»)
$out"
}

worktree() {
  local root="$work/$1"
  mkdir -p "$root"
  cp -R "$sample/." "$root"
  find "$root" -depth \( -name bin -o -name obj \) -type d -exec rm -rf {} +
  echo "gitdir: elsewhere" >"$root/.git"
  echo "{\"sdk\":{\"version\":\"$sdk\",\"rollForward\":\"disable\"}}" >"$root/global.json"
  echo "<Project><PropertyGroup><TargetFramework>net${sdk%%.*}.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>" >"$root/Directory.Build.props"
  cd "$root"
}

notice="$package/licenses/roslyn/NOTICE.txt"

"$sfah" --version
mkdir "$work/empty"
cd "$work/empty"
expect 2 "не найдено решение" "$sfah" check
cd "$work"
tested=0
for worker in "$package"/libexec/sfah/workers/roslyn-*; do
  sdk=${worker##*/roslyn-}
  for name in Microsoft.CodeAnalysis.dll Microsoft.CodeAnalysis.CSharp.dll; do
    [[ -s $worker/$name ]] || fail "в архиве нет изменённой сборки roslyn-$sdk/$name"
    grep -q "workers/roslyn-$sdk/${name//./\\.}" "$notice" || fail "NOTICE.txt не называет roslyn-$sdk/$name"
  done
  installed=$(dotnet --list-sdks | tr -d '\r' | sed -n "s/^${sdk//./\\.} \[\(.*\)\]$/\1/p")
  if [[ -z $installed ]]; then
    echo "SDK $sdk не установлен, пропущен"
    continue
  fi
  tested=$((tested + 1))
  for name in Microsoft.CodeAnalysis.dll Microsoft.CodeAnalysis.CSharp.dll; do
    stock="$installed/$sdk/Roslyn/bincore/$name"
    [[ -s $stock ]] || fail "нет стоковой сборки $stock"
    ! cmp -s "$worker/$name" "$stock" || fail "roslyn-$sdk/$name не изменена: совпадает с файлом из SDK"
  done
  rm -rf "$work/first" "$work/second" "$SFAH_HOME/cache"

  worktree first
  expect 0 "из кэша 0" "$sfah" check
  worktree second
  expect 0 "из кэша 3" "$sfah" check
  # Через канал: демон не должен держать чужой вывод открытым.
  expect 0 "ошибок нет" bash -c '"$1" stop >/dev/null && "$1" check 2>&1 | cat' _ "$sfah"
  sed 's/Hello/Hallo/' Core/Core.cs >Core/Core.tmp && mv Core/Core.tmp Core/Core.cs
  expect 1 "CS0117" "$sfah" check

  worktree first
  expect 0 "sfah" "$sfah" link
  expect 0 "компилирует через sfah" "$sfah" doctor
  "$sfah" stop >/dev/null
  rm -f "$SFAH_HOME/logs/daemon.log"
  # Демон стартует из самой сборки, а её вывод читается из канала.
  expect 0 "Build succeeded" bash -c 'DOTNET_CLI_UI_LANGUAGE=en dotnet build -m:1 -nodeReuse:false | tail -n 8'
  expect 0 "roslyn-$sdk" "$sfah" status
  # Если подмена не справится, проект молча соберёт стоковый csc. Поэтому считаем ответы демона.
  compiled=$(grep -c ' compile .*: код 0, ' "$SFAH_HOME/logs/daemon.log" || true)
  [[ $compiled == 3 ]] || fail "демон собрал проектов: $compiled из 3, остальные собрал стоковый csc"
  expect 0 "расхождений со стоковым csc нет" "$sfah" verify
  expect 0 "снова использует стоковый csc" "$sfah" unlink
  "$sfah" stop >/dev/null
  cd "$work"
  echo "SDK $sdk: изменённые сборки Roslyn, check, кэш между worktree, ошибки, dotnet build через демон, verify — прошли"
done
[[ $tested -gt 0 ]] || fail "нет ни одного SDK из архива"
