//! Кросс-компиляция NativeAOT: подмены компоновщика и objcopy поверх zig, подключаемые через MSBuild `Cross.targets`.
//! Работает для `dotnet publish` под именем `dotnet` в `~/.sfah/front` и для собственных сборок `scripts/lib/Build.cs`.
//! Пары с хоста `osx-arm64`: `osx-arm64` и `osx-x64` собираются родным clang из инструментов Xcode,
//! `linux-x64` и `linux-arm64` — через `zig cc -target *-linux-gnu.2.27` и встроенный `elf.rs`,
//! `win-x64` и `win-arm64` — через `zig lld-link`, `.def` из mingw-w64 и открытую прослойку CRT (`windows.rs`).

mod elf;
mod windows;

use std::ffi::{OsStr, OsString};
use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode};
use std::{env, fs, io};

use crate::paths;
use windows::WinArch;

const TARGETS_TEMPLATE: &str = include_str!("Cross.targets");

/// Выключатель кросс-компиляции: off или 0 отключают подмену для `dotnet publish`.
const SWITCH: &str = "SFAH_CROSS";

/// Имена ссылок в `~/.sfah/bin`, по которым `sfah` узнаёт вызов из MSBuild вместо системного компоновщика.
pub const SHIMS: &[&str] = &[
    "sfah-link-linux-x64",
    "sfah-link-linux-arm64",
    "sfah-objcopy-linux",
    "sfah-ar-linux",
    "sfah-link-win-x64",
    "sfah-link-win-arm64",
    "sfah-lib-win",
    "sfah-cl-win-x64",
    "sfah-cl-win-arm64",
];

/// Имя этой машины в терминах .NET RID (`linux-x64`, `osx-arm64`, `win-x64`, ...).
pub fn host_rid() -> &'static str {
    match (env::consts::OS, env::consts::ARCH) {
        ("linux", "x86_64") => "linux-x64",
        ("linux", "aarch64") => "linux-arm64",
        ("macos", "x86_64") => "osx-x64",
        ("macos", "aarch64") => "osx-arm64",
        ("windows", "x86_64") => "win-x64",
        ("windows", "aarch64") => "win-arm64",
        _ => "unknown",
    }
}

/// Названа ли программа одним из имён подмены кросс-компоновки.
pub fn is_shim(name: &Path) -> bool {
    name.file_stem()
        .and_then(|s| s.to_str())
        .is_some_and(|stem| SHIMS.contains(&stem))
}

/// Если программа запущена под одним из имён подмены компоновщика, выполняет его и возвращает код выхода.
pub fn dispatch(name: &Path, args: &[OsString]) -> Option<ExitCode> {
    let stem = name.file_stem()?.to_str()?;
    let result = match stem {
        "sfah-link-linux-x64" => link_linux("linux-x64", "x86_64-linux-gnu.2.27", args),
        "sfah-link-linux-arm64" => link_linux("linux-arm64", "aarch64-linux-gnu.2.27", args),
        "sfah-objcopy-linux" => objcopy_linux(args),
        "sfah-ar-linux" => run_zig("ar", "linux", args),
        "sfah-link-win-x64" => windows::link(WinArch::X64, args),
        "sfah-link-win-arm64" => windows::link(WinArch::Arm64, args),
        "sfah-lib-win" => run_zig("lib", "win", args),
        "sfah-cl-win-x64" => windows::compile_c(WinArch::X64, args),
        "sfah-cl-win-arm64" => windows::compile_c(WinArch::Arm64, args),
        _ => return None,
    };
    Some(match result {
        Ok(code) => code,
        Err(error) => {
            eprintln!("sfah cross ({stem}): {error}");
            ExitCode::FAILURE
        }
    })
}

/// Подключает `sfah-cross.targets` к `dotnet publish`, если пользователь не выключил кросс-сборку и не задал свой файл.
pub fn apply_env(command: &mut Command, args: &[OsString]) {
    if args.first().and_then(|w| w.to_str()) != Some("publish") {
        return;
    }
    if env::var(SWITCH).is_ok_and(|v| v == "off" || v == "0") {
        return;
    }
    if env::var_os("CustomAfterMicrosoftCommonTargets").is_some_and(|v| !v.is_empty()) {
        return;
    }
    if has_property(args, "customaftermicrosoftcommontargets")
        || has_property_value(args, "sfahcross", "false")
    {
        return;
    }
    match prepare_targets() {
        Ok(path) => {
            command.env("CustomAfterMicrosoftCommonTargets", path);
            if env::var(SWITCH).is_ok_and(|v| v == "force") {
                command.env("SfahCross", "force");
            }
        }
        Err(error) => {
            eprintln!("Software Factory at Home: cross-compilation targets not prepared: {error}");
        }
    }
}

/// Готовит ссылки подмен и `sfah-cross.targets` в `~/.sfah/bin` и возвращает путь к файлу целей.
pub fn prepare_targets() -> io::Result<PathBuf> {
    let bin = paths::home()?.join("bin");
    paths::private_dir(&bin)?;
    let program = paths::program()?;
    let exe = if cfg!(windows) { ".exe" } else { "" };
    for shim in SHIMS {
        install_shim(&program, &bin.join(format!("{shim}{exe}")))?;
    }
    let bin_str = bin.to_string_lossy().replace('\\', "/");
    let content = TARGETS_TEMPLATE
        .replace("{host_rid}", host_rid())
        .replace("{bin}", &bin_str)
        .replace("{exe}", exe);
    let targets = bin.join("sfah-cross.targets");
    write_if_changed(&targets, content.as_bytes())?;
    Ok(targets)
}

fn install_shim(program: &Path, dest: &Path) -> io::Result<()> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::symlink;
        if fs::read_link(dest).is_ok_and(|target| target == program) {
            return Ok(());
        }
        let temp = dest.with_extension(format!("tmp.{}", std::process::id()));
        let _ = fs::remove_file(&temp);
        symlink(program, &temp)?;
        fs::rename(&temp, dest)?;
        Ok(())
    }
    #[cfg(not(unix))]
    {
        let origin = dest.with_extension(paths::ORIGIN);
        let needs_copy = match (fs::metadata(program), fs::metadata(dest)) {
            (Ok(src), Ok(dst)) => {
                src.len() != dst.len()
                    || src.modified().ok() != dst.modified().ok()
                    || fs::read_to_string(&origin).ok().as_deref() != program.to_str()
            }
            _ => true,
        };
        if needs_copy {
            let temp = dest.with_extension(format!("tmp.{}.exe", std::process::id()));
            fs::copy(program, &temp)?;
            let _ = fs::remove_file(dest);
            fs::rename(&temp, dest)?;
            fs::write(&origin, program.to_string_lossy().as_bytes())?;
        }
        Ok(())
    }
}

fn write_if_changed(path: &Path, content: &[u8]) -> io::Result<()> {
    if fs::read(path).is_ok_and(|existing| existing == content) {
        return Ok(());
    }
    let temp = path.with_extension(format!("tmp.{}", std::process::id()));
    fs::write(&temp, content)?;
    fs::rename(&temp, path)?;
    Ok(())
}

/// Ищет `zig`: переменная `SFAH_ZIG`, `PATH` и установленные версии в mise.
pub fn find_zig(rid: &str) -> io::Result<PathBuf> {
    let exe = if cfg!(windows) { "zig.exe" } else { "zig" };
    if let Some(custom) = env::var_os("SFAH_ZIG").filter(|v| !v.is_empty()) {
        let path = PathBuf::from(custom);
        if path.is_file() {
            return Ok(path);
        }
        return Err(io::Error::new(
            io::ErrorKind::NotFound,
            format!("SFAH_ZIG points to missing file: {}", path.display()),
        ));
    }
    if let Some(path_var) = env::var_os("PATH") {
        for folder in env::split_paths(&path_var) {
            let candidate = folder.join(exe);
            if candidate.is_file() {
                return Ok(candidate);
            }
        }
    }
    if let Some(found) = find_mise_zig(exe) {
        return Ok(found);
    }
    Err(io::Error::new(
        io::ErrorKind::NotFound,
        format!(
            "zig is required to cross-link NativeAOT for {rid}; install zig in PATH or set SFAH_ZIG"
        ),
    ))
}

fn find_mise_zig(exe: &str) -> Option<PathBuf> {
    let data = env::var_os("MISE_DATA_DIR")
        .filter(|v| !v.is_empty())
        .map(PathBuf::from)
        .or_else(|| {
            env::var_os("XDG_DATA_HOME")
                .filter(|v| !v.is_empty())
                .map(|d| PathBuf::from(d).join("mise"))
        })
        .or_else(|| env::home_dir().map(|h| h.join(".local/share/mise")))?;
    let dir = data.join("installs/zig");
    let mut versions: Vec<PathBuf> = fs::read_dir(&dir)
        .ok()?
        .filter_map(|entry| entry.ok().map(|e| e.path()))
        .filter(|path| path.is_dir())
        .collect();
    versions.sort();
    for version in versions.into_iter().rev() {
        for candidate in [version.join("bin").join(exe), version.join(exe)] {
            if candidate.is_file() {
                return Some(candidate);
            }
        }
    }
    None
}

/// Компоновка ELF64 для Linux (`linux-x64`, `linux-arm64`) через `zig cc -target <arch>-linux-gnu.2.27`.
fn link_linux(rid: &str, triple: &str, args: &[OsString]) -> io::Result<ExitCode> {
    let zig = find_zig(rid)?;
    // MSBuild проверяет версию lld через `$(CppLinker) -fuse-ld=lld -Wl,--version`, чтобы создать sections.ld.
    if args.iter().any(|a| a == "-Wl,--version") {
        let status = Command::new(&zig).args(["ld.lld", "--version"]).status()?;
        return Ok(exit_code(status));
    }
    let mut filtered = filter_linux_args(args);
    // Без секции __modules в скрипте компоновки lld под --gc-sections теряет __start___modules/__stop___modules.
    let has_gc = filtered.iter().any(|a| a == "-Wl,--gc-sections");
    let has_script = filtered.iter().any(|a| {
        let s = a.to_string_lossy();
        s == "-T" || s.starts_with("-Wl,-T,") || s.starts_with("-Wl,-T")
    });
    if has_gc && !has_script {
        let script = ensure_sections_ld()?;
        filtered.push(format!("-Wl,-T,{}", script.display()).into());
    }
    let status = Command::new(&zig)
        .arg("cc")
        .arg("-target")
        .arg(triple)
        .args(&filtered)
        .status()?;
    Ok(exit_code(status))
}

/// Отбрасывает флаги, которые Microsoft.NETCore.Native.Unix.targets передаёт clang/gcc, но `zig cc` не принимает.
fn filter_linux_args(args: &[OsString]) -> Vec<OsString> {
    let mut out = Vec::with_capacity(args.len());
    for arg in args {
        let text = arg.to_string_lossy();
        if text.starts_with("--target=")
            || text.starts_with("-fuse-ld=")
            || text == "-Wl,-pie"
            || text.starts_with("-Wl,--icf=")
        {
            continue;
        }
        out.push(arg.clone());
    }
    out
}

fn ensure_sections_ld() -> io::Result<PathBuf> {
    let dir = paths::home()?.join("cache/cross");
    paths::private_dir(&dir)?;
    let path = dir.join("sections.ld");
    write_if_changed(
        &path,
        b"OVERWRITE_SECTIONS { __modules : { KEEP(*(__modules)) } }\n",
    )?;
    Ok(path)
}

fn run_zig(subcommand: &str, rid: &str, args: &[OsString]) -> io::Result<ExitCode> {
    let zig = find_zig(rid)?;
    let status = Command::new(&zig).arg(subcommand).args(args).status()?;
    Ok(exit_code(status))
}

/// Реализует три вызова objcopy из Microsoft.NETCore.Native.targets для ELF64 на любой системе без GNU binutils.
fn objcopy_linux(args: &[OsString]) -> io::Result<ExitCode> {
    let mut only_keep_debug = false;
    let mut strip_debug = false;
    let mut debuglink: Option<PathBuf> = None;
    let mut files: Vec<PathBuf> = Vec::new();

    for arg in args {
        let text = arg.to_string_lossy();
        if text == "--only-keep-debug" {
            only_keep_debug = true;
        } else if text == "--strip-debug" || text == "--strip-unneeded" {
            strip_debug = true;
        } else if let Some(path) = text.strip_prefix("--add-gnu-debuglink=") {
            debuglink = Some(PathBuf::from(path));
        } else if text.starts_with('-') {
            return Err(io::Error::new(
                io::ErrorKind::InvalidInput,
                format!("unsupported objcopy flag: {text}"),
            ));
        } else {
            files.push(PathBuf::from(arg));
        }
    }

    if only_keep_debug {
        let [input, output] = files.as_slice() else {
            return Err(io::Error::new(
                io::ErrorKind::InvalidInput,
                "--only-keep-debug expects <input> <output>",
            ));
        };
        let bytes = fs::read(input)?;
        let out = elf::only_keep_debug(&bytes)?;
        write_atomic(output, &out, None)?;
        return Ok(ExitCode::SUCCESS);
    }
    if strip_debug {
        let input = files.first().ok_or_else(|| {
            io::Error::new(io::ErrorKind::InvalidInput, "--strip-debug expects a file")
        })?;
        let output = files.get(1).unwrap_or(input);
        let perms = fs::metadata(input)?.permissions();
        let bytes = fs::read(input)?;
        let out = elf::strip_debug(&bytes)?;
        write_atomic(output, &out, Some(perms))?;
        return Ok(ExitCode::SUCCESS);
    }
    if let Some(dbg_path) = debuglink {
        let input = files.first().ok_or_else(|| {
            io::Error::new(
                io::ErrorKind::InvalidInput,
                "--add-gnu-debuglink expects a file",
            )
        })?;
        let output = files.get(1).unwrap_or(input);
        let perms = fs::metadata(input)?.permissions();
        let bytes = fs::read(input)?;
        let dbg_bytes = fs::read(&dbg_path)?;
        let out = elf::add_gnu_debuglink(&bytes, &dbg_path, &dbg_bytes)?;
        write_atomic(output, &out, Some(perms))?;
        return Ok(ExitCode::SUCCESS);
    }
    Err(io::Error::new(
        io::ErrorKind::InvalidInput,
        "objcopy called without --only-keep-debug, --strip-debug or --add-gnu-debuglink",
    ))
}

fn write_atomic(dest: &Path, content: &[u8], perms: Option<fs::Permissions>) -> io::Result<()> {
    let name = dest.file_name().and_then(OsStr::to_str).unwrap_or("output");
    let temp = dest.with_file_name(format!(".{name}.tmp.{}", std::process::id()));
    fs::write(&temp, content)?;
    if let Some(perms) = perms {
        fs::set_permissions(&temp, perms)?;
    }
    fs::rename(&temp, dest)?;
    Ok(())
}

fn has_property(args: &[OsString], target_lower: &str) -> bool {
    parse_properties(args).any(|(k, _)| k == target_lower)
}

fn has_property_value(args: &[OsString], target_lower: &str, value_lower: &str) -> bool {
    parse_properties(args).any(|(k, v)| k == target_lower && v == value_lower)
}

fn parse_properties(args: &[OsString]) -> impl Iterator<Item = (String, String)> + '_ {
    let mut pairs = Vec::new();
    let mut iter = args.iter();
    while let Some(word) = iter.next() {
        let Some(text) = word.to_str() else {
            continue;
        };
        let lower = text.to_ascii_lowercase();
        let rest = ["-p:", "/p:", "-property:", "/property:", "--property:"]
            .iter()
            .find_map(|prefix| lower.strip_prefix(prefix))
            .map(str::to_owned)
            .or_else(|| {
                if matches!(
                    lower.as_str(),
                    "-p" | "/p" | "-property" | "/property" | "--property"
                ) {
                    iter.next()
                        .and_then(|v| v.to_str())
                        .map(|s| s.to_ascii_lowercase())
                } else {
                    None
                }
            });
        if let Some(rest) = rest {
            for entry in rest.split(';') {
                if let Some((k, v)) = entry.split_once('=') {
                    pairs.push((k.trim().to_owned(), v.trim().to_owned()));
                }
            }
        }
    }
    pairs.into_iter()
}

fn exit_code(status: std::process::ExitStatus) -> ExitCode {
    ExitCode::from(
        status
            .code()
            .and_then(|c| u8::try_from(c).ok())
            .unwrap_or(1),
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn filters_unsupported_zig_cc_flags() {
        let args: Vec<OsString> = [
            "app.o",
            "-o",
            "app",
            "--target=aarch64-linux-gnu",
            "-fuse-ld=lld",
            "-pie",
            "-Wl,-pie",
            "-Wl,--icf=all",
            "-Wl,--gc-sections",
        ]
        .into_iter()
        .map(OsString::from)
        .collect();
        let got: Vec<String> = filter_linux_args(&args)
            .into_iter()
            .map(|s| s.to_string_lossy().into_owned())
            .collect();
        assert_eq!(got, ["app.o", "-o", "app", "-pie", "-Wl,--gc-sections"]);
    }

    #[test]
    fn parses_msbuild_properties_in_all_forms() {
        let args: Vec<OsString> = [
            "publish",
            "-p:A=1;SfahCross=false",
            "-p",
            "CustomAfterMicrosoftCommonTargets=/x.targets",
        ]
        .into_iter()
        .map(OsString::from)
        .collect();
        assert!(has_property_value(&args, "sfahcross", "false"));
        assert!(has_property(&args, "customaftermicrosoftcommontargets"));
        assert!(!has_property(&args, "missing"));
    }
}
