#!/usr/bin/env bash
# Компилирует Roslyn и воркер в машинный код (ReadyToRun), как это делает .NET SDK со своим компилятором.
#   precompile.sh <версия SDK> <папка воркера в IL> <папка результата> [платформа]
# Платформа: linux-x64, linux-arm64, macos-arm64, windows-x64, windows-arm64. По умолчанию эта машина.
# IL остаётся в сборках: код, который не подошёл рантайму пользователя, он компилирует сам.
set -euo pipefail
sdk=$1 il=$(cd "$2" && pwd) out=$3 platform=${4:-}
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../../.." && pwd)
cd "$repo"

case "$(uname -s)" in
  Linux) system=linux ;; Darwin) system=macos ;; MINGW* | MSYS*) system=windows ;;
  *) echo "crossgen2 для этой системы нет: $(uname -s)" >&2; exit 1 ;;
esac
arch=$(dotnet --info | awk '$1 == "Architecture:" { print $2; exit }')
platform=${platform:-$system-$arch}
case "$system" in macos) host=osx-$arch ;; windows) host=win-$arch ;; *) host=$system-$arch ;; esac
case "$platform" in macos-*) os=osx ;; *) os=${platform%-*} ;; esac

read -r runtime sum < <(awk -v s="$sdk" -v h="$host" '$1 == s && $3 == h { print $2, $4 }' "$here/packages.txt") || {
  echo "в $here/packages.txt нет crossgen2 для SDK $sdk на $host" >&2; exit 1; }
framework=$(dotnet --list-runtimes | awk -v v="$runtime" '$1 == "Microsoft.NETCore.App" && $2 == v { sub(/^[^[]*\[/, ""); sub(/\][^]]*$/, ""); print }')
[[ -n "$framework" ]] || { echo "нет рантайма $runtime, с которым поставляется SDK $sdk" >&2; exit 1; }
framework="$framework/$runtime"
msbuild="$(dotnet --list-sdks | awk -v v="$sdk" '$1 == v { sub(/^[^[]*\[/, ""); sub(/\][^]]*$/, ""); print }')/$sdk"

tool="artifacts/crossgen/$host-$runtime"
if [[ ! -d "$tool" ]]; then
  mkdir -p artifacts/crossgen
  work=$(mktemp -d "artifacts/crossgen/download.XXXXXX")
  trap 'rm -rf "${work:?}"' EXIT
  package="microsoft.netcore.app.crossgen2.$host"
  curl -fsSL --retry 3 "https://api.nuget.org/v3-flatcontainer/$package/$runtime/$package.$runtime.nupkg" -o "$work/package.zip"
  [[ "$(shasum -a 256 "$work/package.zip" | cut -d' ' -f1)" == "$sum" ]] || {
    echo "сумма $package $runtime не совпала с записанной" >&2; exit 1; }
  unzip -q "$work/package.zip" 'tools/*' -d "$work"
  chmod +x "$work"/tools/crossgen2*
  mv "$work/tools" "$tool"
fi

mkdir -p "$out"
cache="artifacts/precompiled/$platform/$sdk"
mkdir -p "$cache"
# Код сборки зависит от неё самой и от тех, на которые она ссылается: они идут раньше.
inputs="$(shasum -a 256 "$here/precompile.sh" | cut -d' ' -f1) $sum"
for name in Microsoft.CodeAnalysis Microsoft.CodeAnalysis.CSharp sfah-worker-roslyn; do
  inputs="$inputs $(shasum -a 256 "$il/$name.dll" | cut -d' ' -f1)"
  if [[ ! -f "$cache/$name.dll" || "$(cat "$cache/$name.inputs" 2>/dev/null)" != "$inputs" ]]; then
    # Ссылки на рантайм этой машины годятся для любой платформы: чужой код в сборку не попадает,
    # а совпадение типов рантайм проверяет при загрузке.
    log=$("$tool/crossgen2" "$il/$name.dll" -o "$cache/$name.dll" --targetos "$os" --targetarch "${platform##*-}" -O \
      -r "$framework/*.dll" -r "$il/*.dll" -r "$msbuild/Microsoft.Build*.dll" 2>&1) || { echo "$log" >&2; exit 1; }
    echo "$inputs" > "$cache/$name.inputs"
  fi
  cp "$cache/$name.dll" "$out/"
done
for file in "$il"/*; do
  [[ "$file" == *.dll ]] || cp "$file" "$out/"
done
