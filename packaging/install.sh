#!/bin/sh
# Установка sfah на macOS и Linux одной командой: curl -fsSL <адрес релиза>/install.sh | sh
# Запускает её агент по скиллу. Прав администратора не просит, файлы оболочки не меняет, сборки не подключает: это делает
# sfah link в одном репозитории. Удаляет всё sfah uninstall.
#
# SFAH_INSTALL  куда ставить программу, по умолчанию ~/.local/share/sfah
# SFAH_BIN      куда положить ссылку на неё, по умолчанию ~/.local/bin
# SFAH_URL_BASE откуда качать, по умолчанию релиз, из которого взят этот файл
set -eu

fail() {
  echo "sfah is not installed: $1" >&2
  echo "next: ${2:-use dotnet build}" >&2
  exit 1
}

# Всё в функции: оборвавшаяся загрузка не выполнит половину файла.
main() {
  base=${SFAH_URL_BASE:-@URL_BASE@}
  program=${SFAH_INSTALL:-$HOME/.local/share/sfah}
  bin=${SFAH_BIN:-$HOME/.local/bin}
  case $base in @*) fail "this file has no release address, no build is published yet" ;; esac

  case $(uname -s) in
    Darwin)
      # Оболочка под Rosetta называет себя x86_64 и на Apple Silicon.
      [ "$(sysctl -n hw.optional.arm64 2>/dev/null)" = 1 ] || fail "a Mac with Apple Silicon is needed, there is no build for Intel"
      platform=macos-arm64 ;;
    Linux)
      case $(uname -m) in
        x86_64 | amd64) platform=linux-x64 ;;
        aarch64 | arm64) platform=linux-arm64 ;;
        *) fail "there is no build for $(uname -m)" ;;
      esac ;;
    *) fail "this file is for macOS and Linux" "on Windows use winget" ;;
  esac

  link=$bin/sfah
  if [ -e "$link" ] && [ ! -L "$link" ]; then fail "$link exists and is not a link" "the same command with SFAH_BIN=<another folder> before sh"; fi
  if [ -e "$program" ] && [ ! -x "$program/bin/sfah" ]; then fail "$program holds something other than sfah" "the same command with SFAH_INSTALL=<another folder> before sh"; fi

  mkdir -p "$(dirname "$program")" "$bin"
  # Рядом с местом установки: переименование внутри одного диска не оставит половину программы.
  work=$(mktemp -d "$program.XXXXXX")
  trap 'rm -rf "$work"' EXIT
  trap 'exit 130' INT TERM

  curl -fsSL "$base/SHA256SUMS" -o "$work/sums" || fail "could not download $base/SHA256SUMS"
  line=$(grep -E "^[0-9a-f]{64}  sfah-[0-9A-Za-z.+-]+-$platform\.tar\.gz$" "$work/sums") || fail "the release has no build for $platform"
  sum=${line%% *} archive=${line##* }
  echo "Downloading $archive"
  curl -fsSL "$base/$archive" -o "$work/$archive" || fail "could not download $base/$archive"
  if command -v sha256sum >/dev/null; then actual=$(sha256sum "$work/$archive"); else actual=$(shasum -a 256 "$work/$archive"); fi
  [ "${actual%% *}" = "$sum" ] || fail "the checksum of $archive does not match"
  tar -xzf "$work/$archive" -C "$work"
  new=$work/${archive%.tar.gz}
  version=$("$new/bin/sfah" --version) || fail "the downloaded program does not start"

  # По этому файлу sfah uninstall узнаёт, что программу ставили отсюда, и какую ссылку убрать.
  echo "$link" > "$new/installed"

  if [ -e "$program" ]; then
    # Старый демон грузит воркеры из папки, которую сейчас заменят.
    "$program/bin/sfah" stop >/dev/null 2>&1 || true
    mv "$program" "$work/old"
  fi
  # Путь от версии не зависит, поэтому после обновления подключённые репозитории остаются подключены.
  mv "$new" "$program" || { [ ! -e "$work/old" ] || mv "$work/old" "$program"; fail "could not write $program"; }
  ln -sfn "$program/bin/sfah" "$link"

  echo "Installed $version: $link"
  # Файлы оболочки не меняются: без папки в PATH программа вызывается полным путём.
  case ":$PATH:" in
    *":$bin:"*) echo "Next, in a folder with C#: sfah check" ;;
    *) echo "$bin is not in PATH. Next, in a folder with C#: $link check" ;;
  esac
}

main
