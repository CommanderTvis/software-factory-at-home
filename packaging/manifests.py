# /// script
# requires-python = ">=3.12"
# ///
"""Формула Homebrew и манифест winget по архивам из artifacts/release. Ничего не публикует.

Без --url-base вместо адреса и хешей остаются заполнители @...@.
"""

import argparse
import hashlib
import tomllib
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DESCRIPTION = "Compiler daemon with a cache shared between git worktrees"
# Заполнители: у проекта пока нет ни публичного адреса, ни лицензии, ни имени издателя.
HOMEPAGE = "@HOMEPAGE@"
LICENSE = "@LICENSE@"
WINGET_ID = "Sfah.Sfah"
WINGET_SCHEMA = "1.10.0"


def archives(release, version, url_base):
    """Адрес и хеш каждого архива. Заполнитель остаётся там, где взять значение неоткуда."""

    def of(platform):
        extension = "zip" if platform.startswith("windows-") else "tar.gz"
        name = f"sfah-{version}-{platform}.{extension}"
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


def winget(of, version):
    def document(kind, body):
        return (
            "# Создано packaging/manifests.py, руками не править.\n"
            f"# yaml-language-server: $schema=https://aka.ms/winget-manifest.{kind}.{WINGET_SCHEMA}.schema.json\n\n"
            f"PackageIdentifier: {WINGET_ID}\n"
            f'PackageVersion: "{version}"\n'
            f"{body}"
            f"ManifestType: {kind}\n"
            f"ManifestVersion: {WINGET_SCHEMA}\n"
        )

    installers = ""
    for architecture in ("x64", "arm64"):
        url, sha = of(f"windows-{architecture}")
        installers += (
            f"- Architecture: {architecture}\n"
            f"  InstallerUrl: {quote(url)}\n"
            f"  InstallerSha256: {quote(sha.upper() if not sha.startswith('@') else sha)}\n"
            "  NestedInstallerFiles:\n"
            f"  - RelativeFilePath: sfah-{version}-windows-{architecture}\\bin\\sfah.exe\n"
            "    PortableCommandAlias: sfah\n"
        )
    return {
        f"{WINGET_ID}.yaml": document("version", "DefaultLocale: en-US\n"),
        f"{WINGET_ID}.installer.yaml": document(
            "installer",
            f"InstallerType: zip\nNestedInstallerType: portable\nInstallers:\n{installers}",
        ),
        f"{WINGET_ID}.locale.en-US.yaml": document(
            "defaultLocale",
            "PackageLocale: en-US\nPublisher: sfah\nPackageName: sfah\n"
            f"License: {quote(LICENSE)}\nShortDescription: {DESCRIPTION}\n",
        ),
    }


def quote(text):
    """Строка с заполнителем начинается с @, а это в YAML зарезервированный знак."""
    return f"'{text}'"


def generate(release, out, version, url_base):
    of = archives(release, version, url_base)
    (out / "homebrew").mkdir(parents=True, exist_ok=True)
    (out / "winget").mkdir(parents=True, exist_ok=True)
    (out / "homebrew/software-factory-at-home.rb").write_text(formula(of, version), encoding="utf-8", newline="\n")
    for name, text in winget(of, version).items():
        (out / "winget" / name).write_text(text, encoding="utf-8", newline="\n")
    print(f"формула и манифест: {out}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--release", type=Path, default=ROOT / "artifacts/release")
    parser.add_argument("--url-base", help="адрес папки, где будут лежать архивы")
    args = parser.parse_args()
    version = tomllib.loads((ROOT / "Cargo.toml").read_text(encoding="utf-8"))["package"]["version"]
    url_base = args.url_base.rstrip("/") if args.url_base else None
    generate(args.release, args.release / "manifests", version, url_base)


if __name__ == "__main__":
    main()
