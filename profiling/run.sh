#!/usr/bin/env bash
# Повторяет профиль целиком: mise run profile:memory [capture|build|profile|measure|chart ...]. Без аргументов — все шаги.
# Нужны Linux, root и cgroup v1 (пик памяти), 16 ГБ памяти и около 25 ГБ диска. PROFILE_RUNS — число запусков на вариант.
# Выводы кладутся в profiling/results, дампы и трассы остаются в artifacts/profiling.
set -euo pipefail
cd "$(dirname "$0")/.."
work="$PWD/artifacts/profiling"
results="$PWD/profiling/results"
runs=${PROFILE_RUNS:-3}
tool=(dotnet "$work/tool/memprofile.dll")
mapfile -t patches < <(cd profiling/patches && ls 0[1-6]-*.patch)
subjects=(roslyn:Microsoft.CodeAnalysis.CSharp mudblazor:MudBlazor)
quiet=(DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCgen0size=0x1000000)
case_roslyn="$work/cases/roslyn/Microsoft.CodeAnalysis.CSharp"
mkdir -p docs "$results" "$work/tmp" "$work/dumps"

capture() {
  [[ -d .roslyn/11.0.100 ]] || scripts/fetch-roslyn.sh
  [[ -d artifacts/obj/roslyn-11.0.100 ]] || scripts/build-roslyn.sh 11.0.100
  profiling/capture.sh
  for name in roslyn mudblazor orchard; do
    "${tool[@]}" prepare "$work/capture/$name" "$work/cases/$name" "$work/out/$name"
  done
}

build() {
  profiling/build-variant.sh stock
  profiling/build-variant.sh patched "${patches[@]}"
  profiling/build-variant.sh trace-stock trace.patch
  profiling/build-variant.sh trace-patched trace.patch "${patches[@]}"
}

# Куда уходит память: ход по фазам, живое на границах, куча после тел методов, нечитанное и места выделения.
profile() {
  sysctl -qw vm.max_map_count=1000000
  local subject name case variant label dumps="$work/dumps/run"
  for subject in "${subjects[@]}"; do
    name=${subject%%:*}
    case="$work/cases/$name/${subject#*:}"
    for variant in stock patched; do
      label="$name-$variant"
      local compile=("${tool[@]}" compile --roslyn "$work/roslyn/trace-$variant" "$case")
      DOTNET_gcServer=1 "${compile[@]}" --timeline "$results/$label-timeline.tsv" --interval 50
      "${compile[@]}" --live "$results/$label-live.tsv"
      rm -rf "$dumps"
      env DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCgen0size=0x100000000 LD_PRELOAD="$work/tool/libtouch.so" \
        "${compile[@]}" --touch methods --touch-out "$work/tmp/touched" --dump-dir "$dumps"
      "${tool[@]}" heap "$dumps/methods.dmp" --touched "$work/tmp/touched" --top 25 > "$results/$label-heap-methods.txt"
    done
  done
  rm -rf "$dumps"
  # Три раза подряд в одном процессе: что даёт прогретый процесс без всякого кэша, и что в нём остаётся.
  "${tool[@]}" compile --roslyn "$work/roslyn/trace-stock" --timeline "$results/roslyn-stock-repeat-timeline.tsv" --interval 50 \
    --dump end --dump-dir "$dumps" "$case_roslyn" "$case_roslyn" "$case_roslyn"
  "${tool[@]}" heap "$dumps/end.dmp" --top 25 > "$results/roslyn-stock-heap-end.txt"
  rm -rf "$dumps"
  # Решение целиком в одном процессе: что остаётся после работы и сколько из этого возвращается ОС.
  DOTNET_gcServer=1 "${tool[@]}" compile --roslyn "$work/roslyn/stock" --parallel 4 --live "$results/orchard-stock-end-live.tsv" "$work"/cases/orchard/*
  env DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_EnableEventPipe=1 DOTNET_EventPipeOutputPath="$work/tmp/run.nettrace" \
    DOTNET_EventPipeOutputStreaming=1 DOTNET_EventPipeConfig='Microsoft-Windows-DotNETRuntime:0x19:5' \
    "${tool[@]}" compile --roslyn "$work/roslyn/trace-stock" "$case_roslyn" \
    --no-gc 4000 --dump-inside docs+usings=0 --dump-dir "$dumps"
  "${tool[@]}" alloc "$work/tmp/run.nettrace" --dump "$dumps/docs-usings-0.dmp" --top 25 > "$results/roslyn-stock-allocations.txt"
  rm -rf "$dumps" "$work"/tmp/run.nettrace*
}

# Пик и время обычного csc. Каждый запуск сверяет суммы файлов с первым, стоковым.
measure() {
  local out="$results/peak.tsv" subject name case variant
  rm -f "$out" "$work"/tmp/run-*.sums
  for subject in "${subjects[@]}"; do
    name=${subject%%:*}
    case=${subject#*:}
    for variant in stock patched; do
      once "$name $variant" "$name" "$out" "$work/out/$name/$case" profiling/run-csc.sh "$work/roslyn/$variant" "$work/cases/$name/$case"
      once "$name $variant, малое поколение 0" "$name" "$out" "$work/out/$name/$case" env "${quiet[@]}" profiling/run-csc.sh "$work/roslyn/$variant" "$work/cases/$name/$case"
    done
  done
  for variant in stock patched; do
    once "orchard $variant" orchard "$out" "$work/out/orchard" profiling/run-server.sh "$work/roslyn/$variant" "$work/cases/orchard" 4
    once "orchard $variant, малое поколение 0" orchard "$out" "$work/out/orchard" env "${quiet[@]}" profiling/run-server.sh "$work/roslyn/$variant" "$work/cases/orchard" 4
  done
  SERVER_IDLE=45 SERVER_LOG="$results/orchard-stock-idle.txt" profiling/run-server.sh "$work/roslyn/stock" "$work/cases/orchard" 4
}

once() {
  local label=$1 name=$2 out=$3 check=$4 random=()
  shift 4
  # Генератор ArgumentsFromInterceptor в OrchardCore называет классы случайными GUID.
  [[ "$name" != orchard ]] || random=(--random OrchardCore.Navigation --random OrchardCore.Navigation.Core --random OrchardCore.Taxonomies)
  "${tool[@]}" measure --label "$label" --runs "$runs" --out "$out" --check "$check" --sums "$work/tmp/run-$name.sums" "${random[@]}" -- "$@"
}

chart() {
  "${tool[@]}" chart docs/memory-profile.svg \
    "Стоковый компилятор: Microsoft.CodeAnalysis.CSharp" "$results/roslyn-stock-timeline.tsv" "$results/roslyn-stock-live.tsv" \
    "С патчами 01–06" "$results/roslyn-patched-timeline.tsv" "$results/roslyn-patched-live.tsv"
}

profiling/build-tool.sh
steps=("$@")
[[ ${#steps[@]} -gt 0 ]] || steps=(capture build profile measure chart)
for step in "${steps[@]}"; do "$step"; done
