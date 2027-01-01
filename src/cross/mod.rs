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
        "sfah-link-linux-x64" => link_linux("linux-x64", "x86_64", args),
        "sfah-link-linux-arm64" => link_linux("linux-arm64", "aarch64", args),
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

/// Заглушка ABI zlib (SONAME `libz.so.1`) для кросс-компоновки под Linux при `-lz` (.NET 8 или `UseSystemZlib=true`).
/// Во время выполнения программа динамически связывается с системной `libz.so.1` целевой машины.
const LINUX_ZLIB_STUB: &str = "\
void adler32(void) {}\n\
void adler32_combine(void) {}\n\
void adler32_combine64(void) {}\n\
void adler32_z(void) {}\n\
void compress(void) {}\n\
void compress2(void) {}\n\
void compressBound(void) {}\n\
void crc32(void) {}\n\
void crc32_combine(void) {}\n\
void crc32_combine64(void) {}\n\
void crc32_z(void) {}\n\
void deflate(void) {}\n\
void deflateBound(void) {}\n\
void deflateCopy(void) {}\n\
void deflateEnd(void) {}\n\
void deflateGetDictionary(void) {}\n\
void deflateInit_(void) {}\n\
void deflateInit2_(void) {}\n\
void deflateParams(void) {}\n\
void deflatePending(void) {}\n\
void deflatePrime(void) {}\n\
void deflateReset(void) {}\n\
void deflateResetKeep(void) {}\n\
void deflateSetDictionary(void) {}\n\
void deflateSetHeader(void) {}\n\
void deflateTune(void) {}\n\
void get_crc_table(void) {}\n\
void gzbuffer(void) {}\n\
void gzclearerr(void) {}\n\
void gzclose(void) {}\n\
void gzclose_r(void) {}\n\
void gzclose_w(void) {}\n\
void gzdirect(void) {}\n\
void gzdopen(void) {}\n\
void gzeof(void) {}\n\
void gzerror(void) {}\n\
void gzflush(void) {}\n\
void gzfread(void) {}\n\
void gzfwrite(void) {}\n\
void gzgetc(void) {}\n\
void gzgetc_(void) {}\n\
void gzgets(void) {}\n\
void gzoffset(void) {}\n\
void gzoffset64(void) {}\n\
void gzopen(void) {}\n\
void gzopen64(void) {}\n\
void gzprintf(void) {}\n\
void gzputc(void) {}\n\
void gzputs(void) {}\n\
void gzread(void) {}\n\
void gzrewind(void) {}\n\
void gzseek(void) {}\n\
void gzseek64(void) {}\n\
void gzsetparams(void) {}\n\
void gztell(void) {}\n\
void gztell64(void) {}\n\
void gzungetc(void) {}\n\
void gzvprintf(void) {}\n\
void gzwrite(void) {}\n\
void inflate(void) {}\n\
void inflateBack(void) {}\n\
void inflateBackEnd(void) {}\n\
void inflateBackInit_(void) {}\n\
void inflateCodesUsed(void) {}\n\
void inflateCopy(void) {}\n\
void inflateEnd(void) {}\n\
void inflateGetDictionary(void) {}\n\
void inflateGetHeader(void) {}\n\
void inflateInit_(void) {}\n\
void inflateInit2_(void) {}\n\
void inflateMark(void) {}\n\
void inflatePrime(void) {}\n\
void inflateReset(void) {}\n\
void inflateReset2(void) {}\n\
void inflateResetKeep(void) {}\n\
void inflateSetDictionary(void) {}\n\
void inflateSync(void) {}\n\
void inflateSyncPoint(void) {}\n\
void inflateUndermine(void) {}\n\
void inflateValidate(void) {}\n\
void uncompress(void) {}\n\
void uncompress2(void) {}\n\
void zError(void) {}\n\
void zlibCompileFlags(void) {}\n\
void zlibVersion(void) {}\n";

/// Базовая версия glibc для переносимости Linux-сборок и ступени автоматического отката
/// для сторонних статических библиотек (`.a`), собранных под более новую glibc (например `fcntl64` с 2.28).
const DEFAULT_GLIBC: &str = "2.27";
const GLIBC_FALLBACKS: &[&str] = &["2.28", "2.31", "2.35", "2.39"];
const GLIBC_ENV: &str = "SFAH_GLIBC";

/// Компоновка ELF64 для Linux (`linux-x64`, `linux-arm64`) через `zig cc -target <arch>-linux-gnu.<glibc>`.
fn link_linux(rid: &str, arch: &str, args: &[OsString]) -> io::Result<ExitCode> {
    let zig = find_zig(rid)?;
    // MSBuild проверяет версию lld через `$(CppLinker) -fuse-ld=lld -Wl,--version`, чтобы создать sections.ld.
    if args.iter().any(|a| a == "-Wl,--version") {
        let status = Command::new(&zig).args(["ld.lld", "--version"]).status()?;
        return Ok(exit_code(status));
    }
    let override_glibc = parse_glibc_override()?;
    let initial_glibc = override_glibc.as_deref().unwrap_or(DEFAULT_GLIBC);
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
    // В .NET 8 и при UseSystemZlib=true передаётся `-lz`, которого нет во встроенном sysroot zig.
    // Добавляем каталог с динамической заглушкой `libz.so` (SONAME `libz.so.1`) в конец, чтобы пользовательские `-L` имели приоритет.
    if needs_libz(&filtered) {
        let stub_triple = linux_triple(arch, DEFAULT_GLIBC);
        let stub_dir = ensure_linux_libz_stub(&zig, rid, &stub_triple)?;
        filtered.push(format!("-L{}", stub_dir.display()).into());
    }

    let first = run_zig_cc(&zig, &linux_triple(arch, initial_glibc), &filtered)?;
    if first.status.success() {
        forward_output(&first)?;
        return Ok(ExitCode::SUCCESS);
    }

    // Если пользователь не зафиксировал `SFAH_GLIBC` и компоновка упала на неразрешённом символе
    // (например `fcntl64` из сторонней `.a`), пробуем более новые версии ABI glibc по возрастанию.
    if override_glibc.is_none()
        && let Some(symbol) = first_undefined_symbol(&first.stderr)
    {
        for &glibc in GLIBC_FALLBACKS {
            let retry = run_zig_cc(&zig, &linux_triple(arch, glibc), &filtered)?;
            if retry.status.success() {
                forward_output(&retry)?;
                eprintln!(
                    "Software Factory at Home: linked {rid} against glibc {glibc} for symbol {symbol}; \
                     the binary will not start on older Linux systems (set {GLIBC_ENV} to pin)."
                );
                return Ok(ExitCode::SUCCESS);
            }
            if first_undefined_symbol(&retry.stderr).is_none() {
                break;
            }
        }
    }

    forward_output(&first)?;
    Ok(exit_code(first.status))
}

fn linux_triple(arch: &str, glibc: &str) -> String {
    format!("{arch}-linux-gnu.{glibc}")
}

fn parse_glibc_override() -> io::Result<Option<String>> {
    let Some(raw) = env::var_os(GLIBC_ENV).filter(|v| !v.is_empty()) else {
        return Ok(None);
    };
    let text = raw.to_string_lossy().trim().to_owned();
    if !is_valid_glibc_version(&text) {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            format!(
                "invalid {GLIBC_ENV} value '{text}'; expected MAJOR.MINOR such as 2.28 or 2.35"
            ),
        ));
    }
    Ok(Some(text))
}

fn is_valid_glibc_version(value: &str) -> bool {
    let parts: Vec<&str> = value.split('.').collect();
    (parts.len() == 2 || parts.len() == 3)
        && parts
            .iter()
            .all(|part| !part.is_empty() && part.bytes().all(|b| b.is_ascii_digit()))
}

/// Извлекает имя первого неразрешённого символа из вывода `lld` или GNU `ld`.
fn first_undefined_symbol(stderr: &[u8]) -> Option<String> {
    let text = String::from_utf8_lossy(stderr);
    for line in text.lines() {
        if let Some((_, rest)) = line.split_once("undefined symbol:") {
            let sym = rest
                .trim()
                .trim_matches(|c| c == '\'' || c == '`' || c == '"');
            if !sym.is_empty() {
                return Some(sym.to_owned());
            }
        }
        if let Some((_, rest)) = line.split_once("undefined reference to") {
            let sym = rest
                .split_whitespace()
                .next()
                .unwrap_or("")
                .trim_matches(|c| c == '\'' || c == '`' || c == '"');
            if !sym.is_empty() {
                return Some(sym.to_owned());
            }
        }
    }
    None
}

fn run_zig_cc(zig: &Path, triple: &str, args: &[OsString]) -> io::Result<std::process::Output> {
    Command::new(zig)
        .arg("cc")
        .arg("-target")
        .arg(triple)
        .args(args)
        .output()
}

fn forward_output(output: &std::process::Output) -> io::Result<()> {
    use std::io::Write;
    if !output.stdout.is_empty() {
        io::stdout().write_all(&output.stdout)?;
    }
    if !output.stderr.is_empty() {
        io::stderr().write_all(&output.stderr)?;
    }
    Ok(())
}

fn needs_libz(args: &[OsString]) -> bool {
    args.iter().any(|arg| {
        let s = arg.to_string_lossy();
        s == "-lz" || s == "-l:libz.so" || s == "-l:libz.so.1"
    })
}

fn ensure_linux_libz_stub(zig: &Path, rid: &str, triple: &str) -> io::Result<PathBuf> {
    let root = paths::home()?.join("cache/cross");
    paths::private_dir(&root)?;
    let key = paths::digest(&["linux-libz-v1", rid, triple, LINUX_ZLIB_STUB]);
    let dir = root.join(format!("{rid}-libz-{key}"));
    let stub = dir.join("libz.so");
    if stub.is_file() {
        return Ok(dir);
    }

    let lock = fs::File::create(root.join(format!("{rid}-libz-{key}.lock")))?;
    lock.lock()?;
    if stub.is_file() {
        return Ok(dir);
    }

    fs::create_dir_all(&dir)?;
    let pid = std::process::id();
    let src = dir.join(format!(".libz.{pid}.c"));
    let tmp = dir.join(format!(".libz.{pid}.so"));
    fs::write(&src, LINUX_ZLIB_STUB.as_bytes())?;
    let output = Command::new(zig)
        .args([
            "cc",
            "-target",
            triple,
            "-shared",
            "-nostdlib",
            "-Wl,-soname,libz.so.1",
        ])
        .arg(&src)
        .arg("-o")
        .arg(&tmp)
        .output();
    let _ = fs::remove_file(&src);
    let output = output?;
    if !output.status.success() {
        let _ = fs::remove_file(&tmp);
        return Err(io::Error::other(format!(
            "failed to build libz.so stub for {rid}: {}",
            String::from_utf8_lossy(&output.stderr)
        )));
    }
    fs::rename(&tmp, &stub)?;
    Ok(dir)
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
        let crc = elf::crc32_file(&dbg_path)?;
        let out = elf::add_gnu_debuglink_crc(&bytes, &dbg_path, crc)?;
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

    #[test]
    fn detects_libz_linker_flag() {
        let with_z: Vec<OsString> = ["app.o", "-lz", "-lm"]
            .into_iter()
            .map(OsString::from)
            .collect();
        let with_soname: Vec<OsString> = ["app.o", "-l:libz.so.1"]
            .into_iter()
            .map(OsString::from)
            .collect();
        let without_z: Vec<OsString> = ["app.o", "libz.a", "-lm"]
            .into_iter()
            .map(OsString::from)
            .collect();
        assert!(needs_libz(&with_z));
        assert!(needs_libz(&with_soname));
        assert!(!needs_libz(&without_z));
    }

    #[test]
    fn validates_glibc_version_strings() {
        assert!(is_valid_glibc_version("2.27"));
        assert!(is_valid_glibc_version("2.28"));
        assert!(is_valid_glibc_version("2.39.0"));
        assert!(!is_valid_glibc_version(""));
        assert!(!is_valid_glibc_version("2"));
        assert!(!is_valid_glibc_version("2."));
        assert!(!is_valid_glibc_version(".28"));
        assert!(!is_valid_glibc_version("2..28"));
        assert!(!is_valid_glibc_version("2.28-foo"));
    }

    #[test]
    fn extracts_first_undefined_symbol_from_linker_stderr() {
        assert_eq!(
            first_undefined_symbol(b"ld.lld: error: undefined symbol: fcntl64\n").as_deref(),
            Some("fcntl64")
        );
        assert_eq!(
            first_undefined_symbol(b"foo.o: undefined reference to `fcntl64'\n").as_deref(),
            Some("fcntl64")
        );
        assert_eq!(
            first_undefined_symbol(b"error: unable to find library\n"),
            None
        );
    }
}
