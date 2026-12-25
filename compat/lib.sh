# Общее для скриптов compat/. Подключается через source из корня репозитория.
# Всё тяжёлое (исходники Roslyn с тестами, чужие проекты, результаты) лежит вне репозитория.
work="${SFAH_COMPAT_DIR:-$HOME/.cache/sfah-compat}"
mkdir -p "$work"

all_sdks() { grep -v '^#' roslyn/versions.txt | awk 'NF { print $1 }'; }

sdk_dir() { dotnet --list-sdks | awk -v v="$1" '$1 == v { gsub(/[][]/, "", $2); print $2 "/" v }'; }

# Закрепляет версию SDK в папке с чужим кодом, остальное в global.json остаётся.
pin_sdk() {
  local file="$1/global.json"
  if [[ -f "$file" ]]; then
    sed -E 's#^[[:space:]]*//.*##; s/^\xEF\xBB\xBF//' "$file" |
      jq --arg v "$2" '.sdk = {version: $v, allowPrerelease: true, rollForward: "disable"} | if .tools.dotnet then .tools.dotnet = $v else . end' >"$file.new"
    mv "$file.new" "$file"
  else
    printf '{"sdk":{"version":"%s","allowPrerelease":true,"rollForward":"disable"}}\n' "$2" >"$file"
  fi
}
