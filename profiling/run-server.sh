#!/usr/bin/env bash
# Компилирует все проекты решения через один стоковый сервер компиляции:
#   run-server.sh <папка компилятора> <папка cases> <параллельность> [аргументы csc]
# Сервер остаётся в cgroup замера, клиенты уходят из неё: интересна память сервера, а не запускающих процессов.
set -euo pipefail
compiler=$1
cases=$(cd "$2" && pwd)
parallel=$3
shift 3
pipe="memprofile-$$"
log=$(mktemp)
dotnet exec "$compiler/VBCSCompiler.dll" "-pipename:$pipe" > /dev/null 2>&1 &
server=$!
trap 'kill $server 2>/dev/null || true' EXIT
if [[ -w /sys/fs/cgroup/memory/cgroup.procs ]]; then
  echo $$ > /sys/fs/cgroup/memory/cgroup.procs
  echo $$ > /sys/fs/cgroup/cpuacct/cgroup.procs
fi
sleep 1
export compiler pipe
compile() {
  local project=$1 target
  shift
  target=$(< "$project/out")
  mkdir -p "$target/ref"
  cd "$(< "$project/cwd")"
  dotnet exec "$compiler/csc.dll" "/shared:$pipe" /keepalive:600 /noconfig "@$project/args.rsp" "$@" > "$target/diagnostics.txt" \
    || { echo "ошибка в $project" >&2; head -5 "$target/diagnostics.txt" >&2; return 1; }
}
export -f compile
printf '%s\0' "$cases"/* | xargs -0 -P "$parallel" -I{} bash -c 'compile "$@"' _ {} "$@" 2> "$log" || { cat "$log" >&2; exit 1; }
# Клиент, который не дождался сервера, компилирует сам, и замер теряет смысл.
kill -0 "$server"
# Остаток после решения: сразу и после простоя, когда сервер сам собирает мусор (через 30 секунд без запросов).
if [[ -n "${SERVER_IDLE:-}" ]]; then
  { echo "сразу: $(grep RssAnon "/proc/$server/status")"; sleep "$SERVER_IDLE"; echo "через $SERVER_IDLE с: $(grep RssAnon "/proc/$server/status")"; } > "$SERVER_LOG"
fi
