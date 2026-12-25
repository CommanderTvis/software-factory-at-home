#!/usr/bin/env bash
# Собирает проекты для замеров и сохраняет командные строки их компиляций в artifacts/profiling/capture/<имя>.
# Без аргументов — все три: roslyn, mudblazor, orchard. Коммиты закреплены в profiling/subjects.txt.
set -euo pipefail
cd "$(dirname "$0")/.."
repo=$PWD
sdk=11.0.100
root=$(dotnet --list-sdks | awk -v v="$sdk" '$1 == v { gsub(/[][]/, "", $2); print $2 }')
export PROFILE_CSC="$root/$sdk/Roslyn/bincore/csc.dll"
# Полная пересборка: иначе проект, собранный раньше, не вызовет компилятор.
frugal=(--no-incremental -nodeReuse:false -p:UseSharedCompilation=false "-p:CscToolPath=$repo/profiling" -p:CscToolExe=capture-csc.sh -v q -c Release)

subjects=("$@")
[[ ${#subjects[@]} -gt 0 ]] || subjects=(roslyn mudblazor orchard)
for name in "${subjects[@]}"; do
  read -r _ url commit project extra < <(grep "^$name " profiling/subjects.txt)
  export PROFILE_CAPTURE="$repo/artifacts/profiling/capture/$name"
  rm -rf "$PROFILE_CAPTURE"
  mkdir -p "$PROFILE_CAPTURE"
  if [[ "$name" == roslyn ]]; then
    source="$repo/.roslyn/$sdk/src/roslyn/src/Compilers/CSharp/Portable"
    prepared="$repo/artifacts/obj/roslyn-$sdk"
    [[ -d "$prepared" ]] || { echo "сначала scripts/build-roslyn.sh $sdk" >&2; exit 1; }
    # PDB и ссылочная сборка включены, как в обычном проекте. Промежуточные файлы отдельно от основной сборки.
    dotnet build -m:1 -noAutoResponse "${frugal[@]}" "$source/Microsoft.CodeAnalysis.CSharp.csproj" \
      -p:DirectoryBuildPropsPath="$repo/roslyn/build/Compiler.props" \
      -p:DirectoryBuildTargetsPath="$repo/roslyn/build/Compiler.targets" \
      -p:ImportDirectoryPackagesProps=false -p:TargetFrameworks=net10.0 -p:DotNetBuildSourceOnly=true \
      -p:PreparedDir="$prepared" -p:CompilerObj="$repo/artifacts/profiling/obj/roslyn" \
      -p:DebugType=portable -p:ProduceReferenceAssembly=true -o "$repo/artifacts/profiling/out/roslyn-build"
  else
    dir="$repo/artifacts/profiling/subjects/$name"
    if [[ "$(git -C "$dir" rev-parse HEAD 2>/dev/null)" != "$commit" ]]; then
      rm -rf "$dir"
      git init -q "$dir"
      git -C "$dir" fetch -q --depth 1 "$url" "$commit"
      git -C "$dir" checkout -q FETCH_HEAD
    fi
    # shellcheck disable=SC2086
    (cd "$dir" && dotnet build -m:3 "${frugal[@]}" "$project" $extra)
  fi
  echo "$name: компиляций сохранено $(find "$PROFILE_CAPTURE" -name args.rsp | wc -l)"
done
