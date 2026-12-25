#!/bin/sh
# Установка sfah на macOS и Linux одной командой: curl -fsSL <адрес релиза>/install.sh | sh
# Прав администратора не просит, файлы оболочки не меняет, сборки не подключает: это делает sfah link.
#
# SFAH_INSTALL  куда ставить программу, по умолчанию ~/.local/share/sfah
# SFAH_BIN      куда положить ссылку на неё, по умолчанию ~/.local/bin
# SFAH_URL_BASE откуда качать, по умолчанию релиз, из которого взят этот файл
set -eu

fail() {
  echo "sfah не установлен: $1" >&2
  exit 1
}

# Всё в функции: оборвавшаяся загрузка не выполнит половину файла.
main() {
  base=${SFAH_URL_BASE:-@URL_BASE@}
  program=${SFAH_INSTALL:-$HOME/.local/share/sfah}
  bin=${SFAH_BIN:-$HOME/.local/bin}
  case $base in @*) fail "в этом файле нет адреса релиза, задайте SFAH_URL_BASE" ;; esac

  case $(uname -s) in
    Darwin)
      # Оболочка под Rosetta называет себя x86_64 и на Apple Silicon.
      [ "$(sysctl -n hw.optional.arm64 2>/dev/null)" = 1 ] || fail "нужен Mac с Apple Silicon, для Intel сборки нет"
      platform=macos-arm64 ;;
    Linux)
      case $(uname -m) in
        x86_64 | amd64) platform=linux-x64 ;;
        aarch64 | arm64) platform=linux-arm64 ;;
        *) fail "нет сборки для $(uname -m)" ;;
      esac ;;
    *) fail "этот файл для macOS и Linux, для Windows есть архив" ;;
  esac

  link=$bin/sfah
  if [ -e "$link" ] && [ ! -L "$link" ]; then fail "$link уже есть, и это не ссылка: уберите его или задайте SFAH_BIN"; fi
  if [ -e "$program" ] && [ ! -x "$program/bin/sfah" ]; then fail "$program занята не sfah: задайте SFAH_INSTALL"; fi

  mkdir -p "$(dirname "$program")" "$bin"
  # Рядом с местом установки: переименование внутри одного диска не оставит половину программы.
  work=$(mktemp -d "$program.XXXXXX")
  trap 'rm -rf "$work"' EXIT
  trap 'exit 130' INT TERM

  curl -fsSL "$base/SHA256SUMS" -o "$work/sums" || fail "не скачался $base/SHA256SUMS"
  line=$(grep -E "^[0-9a-f]{64}  sfah-[0-9A-Za-z.+-]+-$platform\.tar\.gz$" "$work/sums") || fail "в релизе нет сборки $platform"
  sum=${line%% *} archive=${line##* }
  echo "Качаю $archive"
  curl -fsSL "$base/$archive" -o "$work/$archive" || fail "не скачался $base/$archive"
  if command -v sha256sum >/dev/null; then actual=$(sha256sum "$work/$archive"); else actual=$(shasum -a 256 "$work/$archive"); fi
  [ "${actual%% *}" = "$sum" ] || fail "контрольная сумма $archive не сошлась"
  tar -xzf "$work/$archive" -C "$work"
  new=$work/${archive%.tar.gz}
  version=$("$new/bin/sfah" --version) || fail "скачанная программа не запускается"

  if [ -e "$program" ]; then
    # Старый демон грузит воркеры из папки, которую сейчас заменят.
    "$program/bin/sfah" stop >/dev/null 2>&1 || true
    mv "$program" "$work/old"
  fi
  # Путь от версии не зависит, поэтому после обновления sfah link повторять не нужно.
  mv "$new" "$program" || { [ ! -e "$work/old" ] || mv "$work/old" "$program"; fail "не удалось записать $program"; }
  ln -sfn "$program/bin/sfah" "$link"

  echo "Установлен $version: $link"
  case ":$PATH:" in
    *":$bin:"*) ;;
    *) echo "Папки $bin нет в PATH. Добавьте в настройки оболочки: export PATH=\"$bin:\$PATH\"" ;;
  esac
  echo "Дальше в папке с C#: sfah check. Чтобы через sfah шёл и dotnet build: sfah link"
}

main
