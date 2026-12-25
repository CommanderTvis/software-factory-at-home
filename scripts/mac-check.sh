#!/bin/bash
# Проверка sfah на настоящем Mac: bash scripts/mac-check.sh [параметры] <архив или artifacts/dist>
# Описание и как читать вывод: docs/macos.md. Работает и на Linux: там он проверяет сам себя.
# Написан под bash 3.2 и утилиты BSD: на macOS других нет.
set -uo pipefail

usage() {
  cat <<'END'
Использование: bash scripts/mac-check.sh [ПАРАМЕТРЫ] <архив релиза или artifacts/dist>

  --quick            только проверки правильности, без замеров на открытых проектах
  --dotnet ПАПКА     какой .NET SDK брать (папка с файлом dotnet); по умолчанию ищет сам
  --work ПАПКА       где создать временную папку, по умолчанию /tmp
  --help             эта справка

Код выхода: 0 всё прошло, 1 есть непройденные проверки, 2 проверять не на чем.
END
}

quick="" dotnet_root="" package="" place=/tmp
while [[ $# -gt 0 ]]; do
  case $1 in
    --quick) quick=1 ;;
    --dotnet) shift; dotnet_root=${1:-} ;;
    --work) shift; place=${1:-/tmp} ;;
    --help | -h) usage; exit 0 ;;
    -*) usage >&2; exit 2 ;;
    *) package=$1 ;;
  esac
  shift
done
[[ -n $package && -e $package ]] || { usage >&2; exit 2; }

DEADLINE=540     # Секунд на всё вместе. Дальше сторож останавливает работу.
MEMORY_CAP=3900  # МБ на все процессы проверки вместе.
BUDGET=1536      # МБ на воркер. Остальное занимает MSBuild.
here=$(cd "$(dirname "$0")/.." && pwd)
sample=$here/tests/sample
system=$(uname -s)
sdk_needed=11.0.100
real_home=$HOME

say() { printf '%s\n' "$*"; }
title() { printf '\n%s\n' "$*"; }
passed=0 failed=0 skipped=0
ok() { passed=$((passed + 1)); say "  прошло      $1"; }
skip() { skipped=$((skipped + 1)); say "  пропущено   $1"; }
bad() {
  failed=$((failed + 1))
  say "  НЕ ПРОШЛО   $1"
  [[ -z ${2:-} ]] || printf '%s\n' "$2" | head -5 | cut -c1-200 | sed 's/^/              /'
}
stopped() { [[ -s $work/stop ]]; }

# ---- .NET SDK. Ищется до подмены HOME: SDK берётся у пользователя, но только читается. ----

resolve() { # Настоящий путь файла, сквозь ссылки. readlink -f есть не на всех macOS.
  local path=$1 target
  while [[ -L $path ]]; do
    target=$(readlink "$path")
    case $target in /*) path=$target ;; *) path=$(dirname "$path")/$target ;; esac
  done
  (cd "$(dirname "$path")" 2>/dev/null && printf '%s/%s\n' "$(pwd -P)" "$(basename "$path")")
}

# Папка с SDK, которой принадлежит этот dotnet. У Homebrew в bin лежит скрипт, а сам SDK рядом, в libexec.
root_of() {
  local file directory
  file=$(resolve "$1") && [[ -n $file ]] || return 1
  directory=$(dirname "$file")
  if [[ -d $directory/sdk ]]; then say "$directory"; elif [[ -d $directory/../libexec/sdk ]]; then (cd "$directory/../libexec" && pwd -P); else return 1; fi
}

candidates() {
  [[ -z $dotnet_root ]] || { say "$dotnet_root/dotnet"; return; }
  [[ -z ${DOTNET_ROOT:-} ]] || say "$DOTNET_ROOT/dotnet"
  command -v dotnet || true
  say "${MISE_DATA_DIR:-$real_home/.local/share/mise}/dotnet-root/dotnet"
  say /usr/local/share/dotnet/dotnet
  say /opt/homebrew/bin/dotnet
  say /usr/local/bin/dotnet
  say "$real_home/.dotnet/dotnet"
}

title "SDK на этой машине"
sdk_root="" seen=""
while IFS= read -r candidate; do
  [[ -x $candidate ]] && root=$(root_of "$candidate") || continue
  case $seen in *"|$root|"*) continue ;; esac
  seen="$seen|$root|"
  versions=$(ls "$root/sdk" | grep '^[0-9]' | tr '\n' ' ')
  say "  $root: $versions"
  case " $versions" in
    *" $sdk_needed "*) [[ -n $sdk_root ]] || sdk_root=$root ;;
  esac
done < <(candidates)
if [[ -z $sdk_root ]]; then
  say "Нужен .NET SDK $sdk_needed: под другие версии в sfah нет воркера. Поставить рядом с остальными можно так:"
  say "  mise install dotnet@$sdk_needed   (в папке sfah хватит mise install)"
  exit 2
fi
say "  беру $sdk_root"

# ---- Своя временная папка: всё, что пишут sfah, MSBuild и NuGet, остаётся в ней. ----

# Не TMPDIR: на macOS он длинный, и сокеты не поместились бы рядом с SFAH_HOME.
work=$(mktemp -d "$place/sfah-mac.XXXXXX") && work=$(cd "$work" && pwd -P) || exit 2
package_copy=$work/package
sfah=$package_copy/bin/sfah
watchdog="" main=$$ long=""

# Процессы проверки узнаются по временной папке в командной строке, MSBuild и csc — по родителю.
ours() {
  ps -axo pid=,ppid=,command= | awk -v work="$work" -v main="$main" '
    { pid = $1; parent[pid] = $2; $1 = $2 = ""; order[++n] = pid; if (index($0, work)) mine[pid] = 1 }
    END {
      for (again = 1; again;) {
        again = 0
        for (i = 1; i <= n; i++) if (!(order[i] in mine) && parent[order[i]] in mine && parent[order[i]] != main) { mine[order[i]] = 1; again = 1 }
      }
      for (i = 1; i <= n; i++) if (order[i] in mine && order[i] != main) print order[i]
    }'
}

kill_ours() {
  local pids
  pids=$(ours)
  # shellcheck disable=SC2086
  [[ -z $pids ]] || kill "$1" $pids 2>/dev/null
}

short_dirs() { find /tmp/. -maxdepth 1 -type d -name 'sfah-*' ! -name 'sfah-mac.*' 2>/dev/null | sort; }

finish() {
  local status=$?
  trap - EXIT INT TERM
  [[ -z $watchdog ]] || { kill "$watchdog" 2>/dev/null; wait "$watchdog" 2>/dev/null; }
  cd /
  if [[ -x $sfah ]]; then
    "$sfah" stop >/dev/null 2>&1
    [[ -z $long || ! -d $long ]] || env SFAH_HOME="$long" "$sfah" stop >/dev/null 2>&1
  fi
  kill_ours -TERM
  sleep 1
  kill_ours -KILL
  # Короткая папка сокетов живёт вне SFAH_HOME. После остановки демона она пуста, непустую rmdir не тронет.
  if [[ -f $work/sockets-before ]]; then
    short_dirs | comm -13 "$work/sockets-before" - | while IFS= read -r directory; do rmdir "$directory" 2>/dev/null; done
  fi
  chmod -R u+w "$work" 2>/dev/null
  rm -rf "$work"
  exit "$status"
}
trap finish EXIT
trap 'exit 130' INT TERM

mkdir -p "$work/tmp" "$work/user" "$package_copy"
if [[ -d $package ]]; then
  cp -R "$package/." "$package_copy/"
else
  mkdir "$work/unpacked"
  tar -xzf "$package" -C "$work/unpacked" || exit 2
  mv "$work/unpacked"/*/* "$package_copy/"
fi
[[ -x $sfah ]] || { say "в $package нет bin/sfah"; exit 2; }

unset DOTNET_ROOT DOTNET_ROOT_ARM64 DOTNET_HOST_PATH SFAH_LIMITS SFAH_DAEMON SFAH_WORKERS SFAH_PARALLEL MSBuildSDKsPath
export HOME=$work/user DOTNET_CLI_HOME=$work/user NUGET_PACKAGES=$work/packages TMPDIR=$work/tmp
export XDG_CONFIG_HOME=$work/user/.config XDG_DATA_HOME=$work/user/.local/share GIT_CONFIG_GLOBAL=/dev/null
export SFAH_HOME=$work/home SFAH_MEMORY_MB=$BUDGET PATH=$sdk_root:$PATH
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false
SECONDS=0

# value ИМЯ PID…: сумма поля по процессам. Память — footprint, как в Мониторинге системы.
value() {
  local name=$1
  shift
  "$sfah" machine "$@" 2>/dev/null | awk -v name="$name" '{ for (i = 1; i <= NF; i++) if (index($i, name "=") == 1) sum += substr($i, length(name) + 2) } END { print sum + 0 }'
}

# Сторож: память и время.
(
  peak=0
  while sleep 2; do
    # shellcheck disable=SC2046
    used=$(value footprint_mb $(ours))
    [[ $used -le $peak ]] || { peak=$used; echo "$peak" >"$work/peak"; }
    reason=""
    [[ $used -le $MEMORY_CAP ]] || reason="память проверки дошла до $used МБ при пределе $MEMORY_CAP"
    [[ $SECONDS -le $DEADLINE ]] || reason="вышло время: $DEADLINE с"
    if [[ -n $reason ]]; then
      echo "$reason" >"$work/stop"
      kill_ours -KILL
      exit
    fi
  done
) &
watchdog=$!

# ---- Проверки правильности ----

text="" code=0 seconds=0
# run КОМАНДА…: вывод в text, код в code, время в seconds.
run() {
  local TIMEFORMAT=%R
  if stopped; then text=$(cat "$work/stop") code=99 seconds=0; return; fi
  { time "$@" >"$work/out" 2>&1; } 2>"$work/time"
  code=$?
  text=$(cat "$work/out")
  seconds=$(tail -n 1 "$work/time" | tr , .)
}

# expect ЧТО КОД ТЕКСТ КОМАНДА…
# После остановки сторожем проверки молчат: причина одна, и она в итоге.
expect() {
  local what=$1 want=$2 part=$3
  shift 3
  run "$@"
  stopped && return
  if [[ $code == "$want" && $text == *"$part"* ]]; then ok "$what"; else bad "$what" "код $code, ждали $want и «$part»
$text"; fi
}

tree() { # Копия примера из трёх проектов, для sfah — отдельный worktree
  mkdir -p "$1"
  cp -R "$sample/." "$1"
  find "$1" -depth \( -name bin -o -name obj \) -type d -exec rm -rf {} +
  echo "gitdir: elsewhere" >"$1/.git"
  echo "{\"sdk\":{\"version\":\"$sdk_needed\",\"rollForward\":\"disable\"}}" >"$1/global.json"
  echo "<Project><PropertyGroup><TargetFramework>net11.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>" >"$1/Directory.Build.props"
}

daemon_pids() { "$sfah" status 2>/dev/null | grep -oE 'pid [0-9]+' | awk '{ print $2 }'; }
in_dir() { (cd "$1" && shift && "$@"); }

title "Архив"
run "$sfah" --version
if [[ $code == 0 ]]; then ok "запускается: $text"; else
  bad "sfah не запускается" "$text"
  exit 1
fi
if [[ $system == Darwin ]]; then
  if codesign --verify "$sfah" 2>"$work/out"; then ok "подпись цела: $(codesign -dv "$sfah" 2>&1 | grep '^Signature' || echo 'есть')"; else bad "подпись" "$(cat "$work/out")"; fi
  if xattr -p com.apple.quarantine "$package" >/dev/null 2>&1; then
    say "  внимание    на $package стоит карантин: распакованное из Finder macOS не запустит, см. docs/macos.md"
  else
    ok "карантина на архиве нет"
  fi
  spctl --assess --type execute "$sfah" >/dev/null 2>&1 || say "  внимание    без нотариального заверения Gatekeeper не пустит файл, скачанный браузером"
else
  skip "подпись и карантин есть только на macOS"
fi

title "Пути и имена"
first=$work/first
tree "$first"
expect "первая проверка" 0 "ошибок нет" in_dir "$first" "$sfah" check
tree "$work/second"
expect "вторая папка берёт всё из кэша" 0 "из кэша 3" in_dir "$work/second" "$sfah" check

# В два шага: mv из GNU не переименовывает файл сам в себя.
rename() { mv "$1" "$1.tmp" && mv "$1.tmp" "$2"; }
touch "$work/CaseTest"
if [[ -e $work/casetest ]]; then
  expect "путь в другом регистре — тот же проект" 0 "из кэша" in_dir "$work/FIRST" "$sfah" check core/CORE.cs
  rename "$first/Core/Text.cs" "$first/Core/text.cs"
  expect "файл переименован только регистром" 0 "ошибок нет" in_dir "$first" "$sfah" check
  echo 'namespace Core; class Broken { int X = ""; }' >"$first/Core/text.cs"
  expect "ошибка в переименованном файле видна под новым именем" 1 "Core/text.cs(" in_dir "$first" "$sfah" check
  if [[ $system == Darwin ]]; then
    expect "она же по пути в другом регистре" 1 "CS0029" in_dir "$work/FIRST" "$sfah" check core/TEXT.cs
  else
    skip "путь к файлу в другом регистре: имя с диска по нему отдаёт только macOS"
  fi
  rename "$first/Core/text.cs" "$first/Core/Text.cs"
  cp "$sample/Core/Text.cs" "$first/Core/Text.cs"
  awk '{ gsub(/Core\/Core.csproj|Core\\Core.csproj/, "core/CORE.csproj"); print }' "$first/App/App.csproj" >"$work/App.csproj"
  if cmp -s "$work/App.csproj" "$first/App/App.csproj"; then skip "ссылка на проект в другом регистре: в примере её нет"; else
    cat "$work/App.csproj" >"$first/App/App.csproj"
    expect "ссылка на проект в другом регистре" 0 "ошибок нет" in_dir "$first" "$sfah" check
    cp "$sample/App/App.csproj" "$first/App/App.csproj"
  fi
else
  skip "диск различает регистр, проверять нечего"
fi

# «й» двумя знаками: так имена пишут распаковщики и Finder.
composed=$(printf 'Ру\320\271.cs') decomposed=$(printf 'Ру\320\270\314\206.cs')
echo 'namespace Core; public static class Accent { public static int One => 1; }' >"$first/Core/$decomposed"
expect "имя файла с разложенной «й»" 0 "ошибок нет" in_dir "$first" "$sfah" check
echo 'namespace Core; public static class Accent { public static int One => ""; }' >"$first/Core/$decomposed"
expect "правка такого файла замечена" 1 "CS0029" in_dir "$first" "$sfah" check
if [[ $system != Darwin ]]; then
  skip "он же, названный слитной «й»: имя с диска по такому пути отдаёт только macOS"
elif [[ -e $first/Core/$composed ]]; then
  expect "он же, названный слитной «й»" 1 "CS0029" in_dir "$first" "$sfah" check "Core/$composed"
else
  skip "диск различает формы Unicode"
fi
rm "$first/Core/$decomposed"
expect "после его удаления чисто" 0 "ошибок нет" in_dir "$first" "$sfah" check

# На macOS /tmp и /var — ссылки в /private. Здесь ссылка своя, а настоящая проверяется рядом.
ln -s "$first" "$work/link"
expect "папка через символьную ссылку" 0 "из кэша 3" in_dir "$work/link" "$sfah" check
before=$(daemon_pids | head -1)
ln -s "$work/home" "$work/home-link"
run env SFAH_HOME="$work/home-link" "$sfah" status
if stopped; then :; elif [[ $text == *"pid $before"* ]]; then ok "SFAH_HOME через ссылку — тот же демон"; else bad "SFAH_HOME через ссылку поднял бы второй демон" "$text"; fi
case $work in
  /private/*) expect "та же папка без /private" 0 "из кэша 3" in_dir "${first#/private}" "$sfah" check ;;
  *) skip "временная папка не в /private" ;;
esac

long=$work/$(printf 'x%.0s' 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20 21 22 23 24 25 26 27 28 29 30 31 32 33 34 35 36 37 38 39 40)/$(printf 'y%.0s' 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20 21 22 23 24 25 26 27 28 29 30 31 32 33 34 35 36 37 38 39 40)
short_dirs >"$work/sockets-before"
expect "SFAH_HOME длиннее предела для сокета (${#long} знаков)" 0 "ошибок нет" in_dir "$first" env SFAH_HOME="$long" "$sfah" check
env SFAH_HOME="$long" "$sfah" stop >/dev/null 2>&1

title "Поиск dotnet"
mkdir -p "$work/bin"
printf '#!/bin/sh\nexec "%s/dotnet" "$@"\n' "$sdk_root" >"$work/bin/dotnet"
chmod +x "$work/bin/dotnet"
bare=/usr/bin:/bin:/usr/sbin:/sbin
"$sfah" stop >/dev/null 2>&1
expect "своя папка через DOTNET_ROOT, в PATH dotnet нет" 0 "ошибок нет" in_dir "$first" env PATH=$bare DOTNET_ROOT="$sdk_root" "$sfah" check
"$sfah" stop >/dev/null 2>&1
ln -s "$sdk_root/dotnet" "$work/bin/linked"
mkdir "$work/links" && mv "$work/bin/linked" "$work/links/dotnet"
expect "в PATH ссылка на dotnet" 0 "ошибок нет" in_dir "$first" env PATH="$work/links:$bare" "$sfah" check
"$sfah" stop >/dev/null 2>&1
expect "в PATH скрипт, как у Homebrew" 0 "ошибок нет" in_dir "$first" env PATH="$work/bin:$bare" "$sfah" check
"$sfah" stop >/dev/null 2>&1
run in_dir "$first" env PATH=$bare "$sfah" check
stopped || case $code in
  0) ok "без PATH найден установленный dotnet" ;;
  2) ok "без PATH понятный отказ: $(printf '%s' "$text" | head -1)" ;;
  *) bad "без PATH" "$text" ;;
esac
"$sfah" stop >/dev/null 2>&1

title "Пределы и давление"
mkdir -p "$work/many"
for i in 1 2 3 4 5 6 7 8; do tree "$work/many/$i"; done
crowd() ( # В скобках: предел остаётся внутри
  status=0 pids=""
  ulimit -n 256
  for i in 1 2 3 4 5 6 7 8; do
    (cd "$work/many/$i" && exec "$sfah" check) &
    pids="$pids $!"
  done
  for i in $pids; do wait "$i" || status=1; done
  exit $status
)
expect "8 проверок сразу при пределе в 256 открытых файлов" 0 "ошибок нет" crowd
"$sfah" stop >/dev/null 2>&1

if stopped; then :; elif [[ $system == Darwin ]]; then
  run in_dir "$first" taskpolicy -b "$sfah" check --no-cache
  # shellcheck disable=SC2046
  set -- $(daemon_pids)
  fast=$(value fast_ms "$@") all=$(value cpu_ms "$@")
  if [[ $fast -gt 0 ]]; then ok "демон, поднятый фоновой задачей, считает на быстрых ядрах: $fast из $all мс"; else
    say "  внимание    демон, поднятый через taskpolicy -b, на быстрые ядра не попал ($all мс процессора): см. docs/macos.md"
  fi
  "$sfah" stop >/dev/null 2>&1
else
  skip "классы QoS есть только на macOS"
fi

expect "при сильном давлении памяти проверка доходит до конца" 0 "ошибок нет" in_dir "$first" env SFAH_LIMITS=pressure=4,relief-short=1000,idle-tick=500 "$sfah" check
sleep 4
stopped || { run "$sfah" status; if [[ $text == *roslyn-*pid* ]]; then bad "свободный воркер при таком давлении не завершён" "$text"; else ok "потом свободный воркер отдаёт память"; fi; }
"$sfah" stop >/dev/null 2>&1

# ---- Замеры на открытых проектах ----

# insert ФАЙЛ ЯКОРЬ СТРОКА: ставит строку перед первой, где есть якорь
insert() {
  awk -v anchor="$2" -v line="$3" '!done && index($0, anchor) { print line; done = 1 } { print } END { exit !done }' "$1" >"$work/edited" || { bad "правка: в $1 нет «$2»"; return 1; }
  cat "$work/edited" >"$1"
}

median() { sort -n | awk '{ a[NR] = $1 } END { print a[int((NR + 1) / 2)] }'; }

# measure ИМЯ КОД КОМАНДА…: строка таблицы. Процессорное время считается по демону, воркеру и их завершённым детям.
measure() {
  local name=$1 want=$2 cpu0 cpu1 pids share=""
  shift 2
  pids=$(daemon_pids)
  # shellcheck disable=SC2086
  if [[ -n $pids ]]; then cpu0=$(($(value cpu_ms $pids) + $(value children_ms $pids))); else cpu0=0; fi
  local fast0=0
  # shellcheck disable=SC2086
  [[ -z $pids ]] || fast0=$(value fast_ms $pids)
  run "$@"
  stopped && return 1
  if [[ $code != "$want" ]]; then
    bad "$name: код $code, ждали $want" "$text"
    return 1
  fi
  pids=$(daemon_pids)
  # shellcheck disable=SC2086
  cpu1=$(($(value cpu_ms $pids) + $(value children_ms $pids)))
  # shellcheck disable=SC2086
  [[ $system != Darwin ]] || share=$(awk -v f=$(($(value fast_ms $pids) - fast0)) -v c=$((cpu1 - cpu0)) 'BEGIN { if (c > 0) printf "быстрых %d%%", 100 * f / c }')
  # shellcheck disable=SC2086
  awk -v s="$seconds" -v c=$((cpu1 - cpu0)) -v m="$(value footprint_mb $pids)" -v name="$name" -v share="$share" \
    'BEGIN { printf "  %7.2f с  %5.1f ядра  %5d МБ  %s  %s\n", s, (s > 0 ? c / 1000 / s : 0), m, name, share }'
}

# project ИМЯ URL КОММИТ РЕШЕНИЕ ЛИСТ ЯКОРЬ СТРОКА КОРЕНЬ ЯКОРЬ СТРОКА ЯКОРЬ_API СТРОКА_API
project() {
  local name=$1 url=$2 commit=$3 solution=$4 leaf=$5 leaf_at=$6 leaf_line=$7 root=$8 root_at=$9
  shift 9
  local root_line=$1 api_at=$2 api_line=$3 dir=$work/$name i
  stopped && return
  title "$name: $solution, коммит $(printf '%.8s' "$commit")"
  mkdir "$dir" && cd "$dir" || return
  git init -q . && git fetch -q --depth 1 "$url" "$commit" 2>"$work/out" && git checkout -q FETCH_HEAD || {
    bad "не скачался $url" "$(cat "$work/out")"
    cd "$work"
    return
  }
  say "{\"sdk\":{\"version\":\"$sdk_needed\",\"rollForward\":\"disable\"}}" >global.json
  # Пакеты качаются отдельно, иначе первая строка меряла бы сеть.
  run dotnet restore "$solution" -maxCpuCount:4 -nodeReuse:false
  say "  $seconds с ушло на загрузку пакетов"
  measure "первая проверка с пустым кэшем" 0 "$sfah" check "$solution" || { cd "$work"; return; }
  say "              $(printf '%s' "$text" | tail -1)"
  measure "без правок" 0 "$sfah" check "$solution"
  for i in 1 2 3; do insert "$leaf" "$leaf_at" "${leaf_line//@/$i}" && measure "тело метода в листе, $i" 0 "$sfah" check "$solution"; done
  for i in 1 2 3; do insert "$root" "$root_at" "${root_line//@/$i}" && measure "тело метода в корне, $i" 0 "$sfah" check "$solution"; done
  insert "$root" "$api_at" "${api_line//@/1}" && measure "новый публичный член в корне" 0 "$sfah" check "$solution"
  stopped && { cd "$work"; return; }
  cp "$root" "$work/saved"
  insert "$root" "$root_at" "int sfahWrong = \"\";" && measure "ошибка в корне" 1 "$sfah" check "$solution"
  cat "$work/saved" >"$root"
  measure "ошибка исправлена" 0 "$sfah" check "$solution"
  echo "internal static class SfahAdded { }" >"$(dirname "$leaf")/SfahAdded.cs"
  measure "новый файл в листе" 0 "$sfah" check "$solution"
  git add -A && git -c user.name=sfah -c user.email=sfah@localhost commit -q --no-verify -m sfah && git worktree add -q "$dir-second" 2>"$work/out"
  cd "$dir-second" && measure "второй worktree, те же исходники" 0 "$sfah" check "$solution"
  cd "$dir" || return
  # Цена обхода: столько, не больше, сберёг бы FSEvents.
  run find . -name .git -prune -o -type f -newer "$work/package" -print
  say "  $seconds с обходит дерево и смотрит время каждого файла find ($(find . -name .git -prune -o -type f -print | wc -l | tr -d ' ') файлов)"
  cd "$work"
}

idle() {
  local pids before after w0 w1
  stopped && return
  title "Простой"
  pids=$(daemon_pids)
  # shellcheck disable=SC2086
  before=$(value footprint_mb $pids)
  sleep 45
  # shellcheck disable=SC2086
  after=$(value footprint_mb $pids) w0=$(value wakeups $pids) c0=$(value cpu_ms $pids)
  sleep 20
  # shellcheck disable=SC2086
  w1=$(value wakeups $pids) c1=$(value cpu_ms $pids)
  say "  $before МБ сразу после работы, $after МБ через 45 с"
  awk -v w=$((w1 - w0)) -v c=$((c1 - c0)) 'BEGIN { printf "  %.1f пробуждения в секунду, %.2f%% одного ядра\n", w / 20, c / 200 }'
}

if [[ -z $quick ]]; then
  title "Машина"
  "$sfah" machine | tr '\n' ' ' | sed 's/^/  /'
  say ""
  project GuardClauses https://github.com/ardalis/GuardClauses 7a5cbc075fe80066682359b2d086ad3b86864c44 GuardClauses.slnx \
    test/GuardClauses.UnitTests/GuardAgainstNull.cs "Assert." "        _ = @;" \
    src/GuardClauses/GuardAgainstNullExtensions.cs "if (input is null)" "        _ = @;" \
    "    /// <summary>" "    /// <summary>sfah</summary>\n    public static int SfahAdded@ => 1;"
  project Quartz https://github.com/quartznet/quartznet 12c8a2598aa9c7862061d31b4658cba970853526 Quartz.slnx \
    src/Quartz.Tests.Unit/CronFieldTest.cs "field.Add(CronExpressionConstants.AllSpec);" "        _ = @;" \
    src/Quartz/JobKey.cs "return base.CompareTo(other);" "        _ = @;" \
    "    /// <summary>" "    /// <summary>sfah</summary>\n    public static int SfahAdded@ => 1;"
  idle
fi

title "Итог"
stopped && bad "остановлено сторожем: $(cat "$work/stop")"
say "  прошло $passed, не прошло $failed, пропущено $skipped; $SECONDS с, пик памяти всех процессов $(cat "$work/peak" 2>/dev/null || echo 0) МБ"
[[ $failed -eq 0 ]]
