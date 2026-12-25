# /// script
# requires-python = ">=3.12"
# ///
"""Установщик install.sh и формула Homebrew по архивам из artifacts/release. Ничего не публикует.

Без --url-base вместо адреса и хешей остаются заполнители @...@.
"""

import argparse
import hashlib
import tomllib
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DESCRIPTION = "Compiler daemon with a cache shared between git worktrees"
# Заполнитель: у проекта пока нет публичного адреса.
HOMEPAGE = "@HOMEPAGE@"


def archives(release, label, url_base):
    """Адрес и хеш каждого архива. Заполнитель остаётся там, где взять значение неоткуда."""

    def of(platform):
        extension = "zip" if platform.startswith("windows-") else "tar.gz"
        name = f"sfah-{label}-{platform}.{extension}"
        path = release / name
        key = platform.upper().replace("-", "_")
        if url_base is None or not path.is_file():
            return f"{url_base or '@URL_BASE@'}/{name}", f"@SHA256_{key}@"
        return f"{url_base}/{name}", hashlib.sha256(path.read_bytes()).hexdigest()

    return of


def formula(of, version):
    def block(platform, indent):
        url, sha = of(platform)
        return f'{indent}url "{url}"\n{indent}sha256 "{sha}"\n'

    return (
        "# Создано packaging/manifests.py, руками не править.\n"
        "class SoftwareFactoryAtHome < Formula\n"
        f'  desc "{DESCRIPTION}"\n'
        f'  homepage "{HOMEPAGE}"\n'
        f'  version "{version}"\n\n'
        "  on_macos do\n"
        "    depends_on arch: :arm64\n\n"
        + block("macos-arm64", "    ")
        + "  end\n\n"
        "  on_linux do\n"
        "    on_intel do\n" + block("linux-x64", "      ") + "    end\n"
        "    on_arm do\n" + block("linux-arm64", "      ") + "    end\n"
        "  end\n\n"
        "  def install\n"
        '    bin.install "bin/sfah"\n'
        '    (libexec/"sfah").install "libexec/sfah/workers"\n'
        '    prefix.install "licenses"\n'
        "  end\n\n"
        "  def caveats\n"
        "    <<~TEXT\n"
        "      Нужен свой .NET SDK. Подключить к dotnet build: sfah link\n"
        "      После обновления: sfah stop, затем снова sfah link\n"
        "    TEXT\n"
        "  end\n\n"
        "  test do\n"
        '    assert_match version.to_s, shell_output("#{bin}/sfah --version")\n'
        "  end\n"
        "end\n"
    )


def generate(release, out, version, label, url_base):
    of = archives(release, label, url_base)
    (out / "homebrew").mkdir(parents=True, exist_ok=True)
    (out / "homebrew/software-factory-at-home.rb").write_text(formula(of, version), encoding="utf-8", newline="\n")
    # Установщик ставит тот релиз, рядом с которым лежит.
    script = (ROOT / "packaging/install.sh").read_text(encoding="utf-8")
    if url_base:
        script = script.replace("@URL_BASE@", url_base)
    (release / "install.sh").write_text(script, encoding="utf-8", newline="\n")
    print(f"установщик: {release / 'install.sh'}, формула: {out}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--release", type=Path, default=ROOT / "artifacts/release")
    parser.add_argument("--url-base", help="адрес папки, где будут лежать архивы")
    parser.add_argument("--label", help="что стоит в именах архивов вместо версии, например nightly")
    args = parser.parse_args()
    version = tomllib.loads((ROOT / "Cargo.toml").read_text(encoding="utf-8"))["package"]["version"]
    url_base = args.url_base.rstrip("/") if args.url_base else None
    generate(args.release, args.release / "manifests", version, args.label or version, url_base)


if __name__ == "__main__":
    main()
