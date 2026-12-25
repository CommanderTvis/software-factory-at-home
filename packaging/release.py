# /// script
# requires-python = ">=3.12"
# dependencies = ["cargo-zigbuild==0.25.1", "ziglang==0.17.1"]
# ///
"""Собирает релизные архивы sfah в artifacts/release. Запуск: mise run release [-- --platform linux-x64].

В архиве бинарник, воркеры под каждый SDK и лицензии. Повторная сборка того же коммита тем же инструментом
на той же системе даёт те же байты.
"""

import argparse
import gzip
import hashlib
import io
import json
import os
import platform as host_platform
import shutil
import subprocess
import sys
import tarfile
import tomllib
import zipfile
from pathlib import Path

import manifests

ROOT = Path(__file__).resolve().parent.parent
# Сборки Roslyn с нашими изменениями. Воркер грузит их вместо сборок из SDK.
PATCHED = ["Microsoft.CodeAnalysis.CSharp.dll", "Microsoft.CodeAnalysis.dll"]
PLATFORMS = ["linux-x64", "linux-arm64", "macos-arm64", "windows-x64", "windows-arm64"]
# Linux статически с musl: один бинарник на любой дистрибутив.
ZIG = {
    "linux-x64": "x86_64-unknown-linux-musl",
    "linux-arm64": "aarch64-unknown-linux-musl",
    "windows-x64": "x86_64-pc-windows-gnu",
    "windows-arm64": "aarch64-pc-windows-gnullvm",
}


def toolchain(name):
    """Цель Rust и команда сборки на этой системе. None, если здесь платформу не собрать."""
    system = host_platform.system()
    if name == "macos-arm64":
        # Нужны системные фреймворки из Apple SDK, они есть только на macOS.
        return ("aarch64-apple-darwin", "build") if system == "Darwin" else None
    if system == "Windows" and name.startswith("windows-"):
        arch = "x86_64" if name.endswith("x64") else "aarch64"
        return f"{arch}-pc-windows-msvc", "build"
    return ZIG[name], "zigbuild"


def run(command, **options):
    print("+", " ".join(map(str, command)), flush=True)
    subprocess.run(command, check=True, cwd=ROOT, **options)


def output(command):
    return subprocess.run(command, check=True, cwd=ROOT, capture_output=True, text=True).stdout


def source_epoch():
    if value := os.environ.get("SOURCE_DATE_EPOCH"):
        return int(value)
    return int(output(["git", "log", "-1", "--format=%ct"]))


def build_payload():
    """Воркеры собирает scripts/build.sh, из artifacts/il берутся сборки без машинного кода: он у каждой платформы свой."""
    artifacts = ROOT / "artifacts"
    stale = [artifacts / "dist", artifacts / "workers", artifacts / "il", artifacts / "publicized"]
    stale += artifacts.glob("obj/[0-9]*")
    for path in stale:
        shutil.rmtree(path, ignore_errors=True)
    # MSBuild читает переменные окружения как свойства: так пути сборки не попадают в DLL.
    env = os.environ | {"DebugType": "none", "DebugSymbols": "false", "PathMap": f"{ROOT}/=/sfah/"}
    run(["bash", "scripts/build.sh"], env=env)
    return artifacts / "il"


def precompile(name, il):
    """Воркеры с машинным кодом платформы. Собираются на любой системе."""
    out = ROOT / "artifacts/release-workers" / name
    shutil.rmtree(out, ignore_errors=True)
    for worker in sorted(il.glob("roslyn-*")):
        sdk = worker.name.removeprefix("roslyn-")
        run(["bash", "roslyn/build/crossgen/precompile.sh", sdk, worker.as_posix(), (out / worker.name).as_posix(), name])
    return out


def set_link_time(executable, epoch):
    """Время компоновки в заголовке PE — единственное, чем отличаются две сборки для Windows."""
    data = bytearray(executable)
    header = int.from_bytes(data[0x3C:0x40], "little")
    if data[header:header + 4] != b"PE\0\0":
        sys.exit("бинарник для Windows не похож на PE")
    data[header + 8:header + 12] = epoch.to_bytes(4, "little")
    return bytes(data)


def build_binary(name, target, command):
    run(["rustup", "target", "add", target])
    cargo_home = Path(os.environ.get("CARGO_HOME", Path.home() / ".cargo"))
    flags = [f"--remap-path-prefix={ROOT}=/sfah", f"--remap-path-prefix={cargo_home}=/cargo"]
    if target.endswith("msvc"):
        flags.append("-Ctarget-feature=+crt-static")  # иначе нужен Visual C++ Redistributable
    target_dir = ROOT / "artifacts/release-target"
    env = os.environ | {"CARGO_ENCODED_RUSTFLAGS": "\x1f".join(flags), "CARGO_TARGET_DIR": str(target_dir)}
    cargo = ["cargo-zigbuild", "zigbuild"] if command == "zigbuild" else ["cargo", "build"]
    run([*cargo, "--release", "--locked", "--target", target], env=env)
    return target_dir / target / "release" / ("sfah.exe" if name.startswith("windows-") else "sfah")


def crate_licenses(target):
    """Список и тексты лицензий крейтов, чей код попадает в бинарник этой платформы."""
    tree = output(["cargo", "tree", "--locked", "--target", target, "-e", "normal,no-proc-macro",
                   "--prefix", "none", "-f", "{p}"])
    linked = {tuple(line.split()[:2]) for line in tree.splitlines() if line}
    metadata = json.loads(output(["cargo", "metadata", "--locked", "--format-version", "1"]))
    sysroot = Path(output(["rustc", "--print", "sysroot"]).strip())
    apache = sysroot / "share/doc/rust/licenses/Apache-2.0.txt"
    summary, texts = [], []
    for package in sorted(metadata["packages"], key=lambda p: (p["name"], p["version"])):
        name, version = package["name"], package["version"]
        if (name, f"v{version}") not in linked or name == "sfah":
            continue
        expression = package["license"] or "см. файл лицензии"
        summary.append(f"{name} {version}: {expression}")
        files = sorted(
            path for path in Path(package["manifest_path"]).parent.iterdir()
            if path.is_file() and path.name.lower().startswith(("license", "licence", "copying", "notice", "unlicense"))
        )
        if not files:
            if "Apache-2.0" not in expression:
                sys.exit(f"у крейта {name} {version} нет файла лицензии ({expression})")
            summary[-1] += " (файла лицензии в пакете нет, используется по Apache-2.0)"
            files = [apache]
        for path in files:
            texts.append(f"\n{'=' * 80}\n{name} {version}: {path.name}\n{'=' * 80}\n\n"
                         + path.read_text(encoding="utf-8", errors="replace"))
    header = "Крейты Rust, код которых входит в бинарник sfah, и их лицензии.\n\n"
    return header + "\n".join(summary) + "\n" + "".join(texts)


def runtime_licenses(target):
    """Стандартная библиотека Rust и то, что вместе с ней статически попадает в бинарник."""
    documents = Path(output(["rustc", "--print", "sysroot"]).strip()) / "share/doc/rust"
    files = {
        "rust-std/COPYRIGHT-library.html": documents / "COPYRIGHT-library.html",
        "rust-std/LICENSE-MIT.txt": documents / "licenses/MIT.txt",
        "rust-std/LICENSE-APACHE.txt": documents / "licenses/Apache-2.0.txt",
    }
    if target.endswith(("musl", "gnu", "gnullvm")):
        import ziglang

        zig = Path(ziglang.__file__).parent
        files["zig/LICENSE.txt"] = zig / "LICENSE"  # compiler-rt
        if target.endswith("musl"):
            files["musl/COPYRIGHT.txt"] = zig / "lib/libc/musl/COPYRIGHT"
        else:
            files["mingw-w64/COPYING.txt"] = zig / "lib/libc/mingw/COPYING"
        if target.endswith("gnullvm"):
            files["llvm-libunwind/LICENSE.txt"] = zig / "lib/libunwind/LICENSE.TXT"
    return {name: path.read_bytes() for name, path in files.items()}


def roslyn_licenses(modified):
    """Лицензия Roslyn, пометка об изменениях и сами изменения."""
    notice = [
        "Roslyn (компилятор C#), https://github.com/dotnet/roslyn, лицензия MIT: LICENSE.txt.",
        "",
        "sfah изменяет Roslyn. Изменения лежат в patches/<версия SDK>/ и накладываются на исходники коммитов",
        "github.com/dotnet/dotnet, из которых собраны эти SDK:",
        "",
    ]
    files = {"LICENSE.txt": (ROOT / "packaging/roslyn/LICENSE.txt").read_bytes()}
    for line in (ROOT / "roslyn/versions.txt").read_text().splitlines():
        if line and not line.startswith("#"):
            sdk, commit = line.split()
            notice.append(f"  SDK {sdk}: коммит {commit}")
            for patch in sorted((ROOT / "roslyn/patches" / sdk).glob("*.patch")):
                files[f"patches/{sdk}/{patch.name}"] = patch.read_bytes()
    notice += ["", "Изменённые сборки: " + ", ".join(modified), ""]
    files["NOTICE.txt"] = "\n".join(notice).encode()
    return files


def contents(name, target, binary, precompiled, version, epoch):
    """Файлы архива: путь внутри него и содержимое."""
    executable = binary.read_bytes()
    if binary.suffix == ".exe":
        executable = set_link_time(executable, epoch)
    files = {f"bin/{binary.name}": executable}
    for path in precompiled.rglob("*"):
        if path.is_file() and path.suffix != ".pdb":
            files[f"libexec/sfah/workers/{path.relative_to(precompiled).as_posix()}"] = path.read_bytes()
    workers = [path for path in files if path.endswith("/sfah-worker-roslyn.dll")]
    if not workers:
        sys.exit(f"в {precompiled} нет воркеров")
    modified = sorted(f"{Path(worker).parent.as_posix()}/{name}" for worker in workers for name in PATCHED)
    if missing := [path for path in modified if path not in files]:
        sys.exit(f"нет изменённых сборок Roslyn: {', '.join(missing)}")
    files |= {f"licenses/roslyn/{path}": data for path, data in roslyn_licenses(modified).items()}
    files |= {f"licenses/{path}": data for path, data in runtime_licenses(target).items()}
    files["licenses/rust-crates.txt"] = crate_licenses(target).encode()
    # Лицензии самого sfah в репозитории пока нет. Появится файл LICENSE*, и он попадёт в архив.
    files |= {path.name: path.read_bytes() for path in ROOT.glob("LICENSE*") if path.is_file()}
    files["README.txt"] = (
        f"sfah {version}, {name}\n\n"
        "Нужен .NET SDK " + " или ".join(sorted(w.split("roslyn-")[1].split("/")[0] for w in workers)) + ".\n"
        "Папки bin и libexec должны лежать рядом, как здесь. Дальше: bin/sfah doctor, bin/sfah link.\n"
        "Перед обновлением остановите демон: sfah stop.\n"
    ).encode()
    return files


def write_archive(path, prefix, files, epoch):
    """Архив, зависящий только от имён и содержимого: порядок, время и права заданы явно."""
    mode = lambda name: 0o755 if name.startswith("bin/") else 0o644
    if path.suffix == ".zip":
        when = __import__("time").gmtime(max(epoch, 315532800))[:6]  # zip не знает дат раньше 1980 года
        with zipfile.ZipFile(path, "w") as archive:
            for name in sorted(files):
                info = zipfile.ZipInfo(f"{prefix}/{name}", when)
                info.create_system = 3
                info.external_attr = (0o100000 | mode(name)) << 16
                archive.writestr(info, files[name], zipfile.ZIP_DEFLATED, 9)
        return
    with path.open("wb") as raw, gzip.GzipFile("", "wb", 9, raw, epoch) as packed:
        with tarfile.open(fileobj=packed, mode="w", format=tarfile.GNU_FORMAT) as archive:
            for name in sorted(files):
                info = tarfile.TarInfo(f"{prefix}/{name}")
                info.size, info.mtime, info.mode = len(files[name]), epoch, mode(name)
                archive.addfile(info, io.BytesIO(files[name]))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--platform", action="append", choices=PLATFORMS, help="по умолчанию все, что собираются здесь")
    parser.add_argument("--il", type=Path, help="готовый artifacts/il: воркеры не собираются заново")
    parser.add_argument("--out", type=Path, default=ROOT / "artifacts/release")
    args = parser.parse_args()

    requested = args.platform or PLATFORMS
    skipped = [name for name in requested if toolchain(name) is None]
    if args.platform and skipped:
        sys.exit(f"на этой системе не собрать: {', '.join(skipped)} (нужна macOS)")

    version = tomllib.loads((ROOT / "Cargo.toml").read_text(encoding="utf-8"))["package"]["version"]
    epoch = source_epoch()
    il = args.il.resolve() if args.il else build_payload()
    out = args.out.resolve()
    shutil.rmtree(out, ignore_errors=True)
    out.mkdir(parents=True)

    sums = []
    for name in requested:
        if name in skipped:
            continue
        target, command = toolchain(name)
        binary = build_binary(name, target, command)
        prefix = f"sfah-{version}-{name}"
        archive = out / (prefix + (".zip" if name.startswith("windows-") else ".tar.gz"))
        write_archive(archive, prefix, contents(name, target, binary, precompile(name, il), version, epoch), epoch)
        sums.append(f"{hashlib.sha256(archive.read_bytes()).hexdigest()}  {archive.name}\n")
    (out / "SHA256SUMS").write_text("".join(sorted(sums, key=lambda line: line.split()[1])), newline="\n")
    manifests.generate(out, out / "manifests", version, url_base=None)

    print(f"архивы: {out}")
    if skipped:
        print(f"не собраны на этой системе: {', '.join(skipped)} (нужна macOS)")


if __name__ == "__main__":
    main()
