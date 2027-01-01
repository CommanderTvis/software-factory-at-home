//! Кросс-компоновка NativeAOT под Windows (x64 и arm64) с macOS и Linux без Windows SDK и без принятия лицензий.
//! Библиотеки импорта генерируются `zig dlltool` из файлов `.def`/`.def.in` mingw-w64 (ZPL-2.1 / общественное достояние),
//! входящих в дистрибутив `zig`, а прослойка CRT собирается `zig cc` из встроенных исходников `win_crt_*.c`/`.S`.

use std::collections::BTreeSet;
use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode};
use std::{fs, io};

use crate::cross::{exit_code, find_zig};
use crate::paths;

const CRT_CORE: &str = include_str!("win_crt_core.c");
const CRT_EXE: &str = include_str!("win_crt_exe.c");
const CRT_DLL: &str = include_str!("win_crt_dll.c");
const CRT_SEH: &str = include_str!("win_crt_seh.c");
const CRT_X64_ASM: &str = include_str!("win_crt_x64.S");
const CRT_ARM64_ASM: &str = include_str!("win_crt_arm64.S");

/// Базовые библиотеки импорта из Microsoft.NETCore.Native.Windows.targets + ucrtbase.
const BASE_LIBS: &[(&str, &str)] = &[
    ("advapi32", "advapi32"),
    ("bcrypt", "bcrypt"),
    ("crypt32", "crypt32"),
    ("iphlpapi", "iphlpapi"),
    ("kernel32", "kernel32"),
    ("mswsock", "mswsock"),
    ("ncrypt", "ncrypt"),
    ("normaliz", "normaliz"),
    ("ntdll", "ntdll"),
    ("ole32", "ole32"),
    ("oleaut32", "oleaut32"),
    ("secur32", "secur32"),
    ("Synchronization", "api-ms-win-core-synch-l1-2-0"),
    ("user32", "user32"),
    ("version", "version"),
    ("ws2_32", "ws2_32"),
    ("ucrt", "ucrtbase"),
];

#[derive(Clone, Copy)]
pub enum WinArch {
    X64,
    Arm64,
}

impl WinArch {
    fn rid(self) -> &'static str {
        match self {
            Self::X64 => "win-x64",
            Self::Arm64 => "win-arm64",
        }
    }

    fn key(self) -> &'static str {
        match self {
            Self::X64 => "x64",
            Self::Arm64 => "arm64",
        }
    }

    fn msvc_triple(self) -> &'static str {
        match self {
            Self::X64 => "x86_64-windows-msvc",
            Self::Arm64 => "aarch64-windows-msvc",
        }
    }

    fn gnu_triple(self) -> &'static str {
        match self {
            Self::X64 => "x86_64-windows-gnu",
            Self::Arm64 => "aarch64-windows-gnu",
        }
    }

    fn dlltool_machine(self) -> &'static str {
        match self {
            Self::X64 => "i386:x86-64",
            Self::Arm64 => "arm64",
        }
    }

    fn crt_asm(self) -> &'static str {
        match self {
            Self::X64 => CRT_X64_ASM,
            Self::Arm64 => CRT_ARM64_ASM,
        }
    }
}

/// Компонует исполняемый файл или DLL Windows через `zig lld-link` с кэшированными библиотеками импорта и `sfah_crt.lib`.
pub fn link(arch: WinArch, args: &[OsString]) -> io::Result<ExitCode> {
    let zig = find_zig(arch.rid())?;
    let (zig_version, lib_dir) = zig_env(&zig)?;
    let mingw_dir = lib_dir.join("libc/mingw");
    let def_dir = mingw_dir.join("lib-common");
    let def_inc = mingw_dir.join("def-include");
    if !def_dir.is_dir() {
        return Err(io::Error::new(
            io::ErrorKind::NotFound,
            format!(
                "zig mingw-w64 definitions not found at {}",
                def_dir.display()
            ),
        ));
    }

    let extra_libs = requested_bare_libs(args);
    let cache = ensure_libs(
        arch,
        &zig,
        &zig_version,
        &lib_dir,
        &def_dir,
        &def_inc,
        &extra_libs,
    )?;

    let (link_args, temp_rsps) = prepare_link_args(args, &cache)?;
    let mut command = Command::new(&zig);
    command.arg("lld-link");
    command.args(&link_args);
    command.arg(format!("/LIBPATH:{}", cache.display()));
    command.args([
        "/NODEFAULTLIB:LIBCMT",
        "/NODEFAULTLIB:libcpmt",
        "/NODEFAULTLIB:OLDNAMES",
        "/NODEFAULTLIB:uuid.lib",
        "/MERGE:.CRT=.rdata",
    ]);
    command.arg(cache.join("sfah_crt.lib"));
    let status = command.status();
    for path in temp_rsps {
        let _ = fs::remove_file(path);
    }
    Ok(exit_code(status?))
}

/// Убирает флаги MSVC link.exe, которых `lld-link` не понимает (например `/SOURCELINK:` он принимает за путь к файлу).
fn prepare_link_args(args: &[OsString], cache: &Path) -> io::Result<(Vec<OsString>, Vec<PathBuf>)> {
    let mut out = Vec::with_capacity(args.len());
    let mut temp_rsps = Vec::new();
    for (index, arg) in args.iter().enumerate() {
        let text = arg.to_string_lossy();
        if let Some(rsp) = text.strip_prefix('@') {
            let content = fs::read_to_string(rsp.trim_matches('"'))?;
            let filtered = filter_rsp_lines(&content);
            if filtered == content {
                out.push(arg.clone());
            } else {
                let path = cache.join(format!(".link.{}.{index}.rsp", std::process::id()));
                fs::write(&path, filtered.as_bytes())?;
                out.push(format!("@{}", path.display()).into());
                temp_rsps.push(path);
            }
            continue;
        }
        if is_unsupported_lld_flag(&text) {
            continue;
        }
        out.push(arg.clone());
    }
    Ok((out, temp_rsps))
}

fn filter_rsp_lines(content: &str) -> String {
    let mut out = String::with_capacity(content.len());
    for line in content.lines() {
        if is_unsupported_lld_flag(line.trim()) {
            continue;
        }
        out.push_str(line);
        out.push('\n');
    }
    out
}

fn is_unsupported_lld_flag(token: &str) -> bool {
    let lower = token.trim_matches('"').to_ascii_lowercase();
    lower.starts_with("/sourcelink:") || lower.starts_with("-sourcelink:")
}

/// Запасной компилятор C для прослоек `_AggregateExecutable` на Windows (`sfah-cl-win-*`).
pub fn compile_c(arch: WinArch, args: &[OsString]) -> io::Result<ExitCode> {
    let zig = find_zig(arch.rid())?;
    let expanded = expand_rsp(args)?;
    let mut cc_args: Vec<OsString> = vec![
        "cc".into(),
        "-target".into(),
        arch.msvc_triple().into(),
        "-O2".into(),
        "-c".into(),
    ];
    for arg in expanded {
        let trimmed = arg.trim().trim_matches('"');
        if trimmed.is_empty()
            || matches!(
                trimmed.to_ascii_lowercase().as_str(),
                "/nologo" | "/c" | "/mt" | "/w4" | "/sdl" | "/z7" | "/guard:cf"
            )
        {
            continue;
        }
        if let Some(out) = trimmed
            .strip_prefix("/Fo")
            .or_else(|| trimmed.strip_prefix("/fo"))
        {
            cc_args.push("-o".into());
            cc_args.push(out.trim_matches('"').into());
            continue;
        }
        cc_args.push(trimmed.into());
    }
    let status = Command::new(&zig).args(&cc_args).status()?;
    Ok(exit_code(status))
}

fn ensure_libs(
    arch: WinArch,
    zig: &Path,
    zig_version: &str,
    lib_dir: &Path,
    def_dir: &Path,
    def_inc: &Path,
    extra_libs: &BTreeSet<String>,
) -> io::Result<PathBuf> {
    let root = paths::home()?.join("cache/cross");
    paths::private_dir(&root)?;
    let key = paths::digest(&[
        "win-crt-v1",
        arch.key(),
        zig_version,
        &lib_dir.to_string_lossy(),
        CRT_CORE,
        CRT_EXE,
        CRT_DLL,
        CRT_SEH,
        arch.crt_asm(),
    ]);
    let dir = root.join(format!("win-{}-{key}", arch.key()));
    let ready = dir.join(".ready");

    let missing_extra = |dir: &Path| -> Vec<String> {
        extra_libs
            .iter()
            .filter(|name| !dir.join(format!("{name}.lib")).is_file())
            .cloned()
            .collect()
    };
    if ready.is_file() && missing_extra(&dir).is_empty() {
        return Ok(dir);
    }

    let lock = fs::File::create(root.join(format!("win-{}-{key}.lock", arch.key())))?;
    lock.lock()?;

    fs::create_dir_all(&dir)?;
    if !ready.is_file() {
        run_parallel(BASE_LIBS, |&(lib_stem, def_stem)| {
            build_import_lib(arch, zig, def_dir, def_inc, &dir, lib_stem, def_stem)
        })?;
        build_crt_lib(arch, zig, &dir)?;
        fs::write(&ready, "ok\n")?;
    }

    let extra: Vec<(String, String)> = missing_extra(&dir)
        .into_iter()
        .filter_map(|stem| {
            let lower = stem.to_ascii_lowercase();
            (def_dir.join(format!("{lower}.def.in")).is_file()
                || def_dir.join(format!("{lower}.def")).is_file())
            .then_some((stem, lower))
        })
        .collect();
    if !extra.is_empty() {
        run_parallel(&extra, |(stem, lower)| {
            build_import_lib(arch, zig, def_dir, def_inc, &dir, stem, lower)
        })?;
    }

    Ok(dir)
}

fn run_parallel<T: Sync>(
    items: &[T],
    work: impl Fn(&T) -> io::Result<()> + Sync,
) -> io::Result<()> {
    if items.len() <= 1 {
        for item in items {
            work(item)?;
        }
        return Ok(());
    }
    let workers = std::thread::available_parallelism()
        .map_or(4, usize::from)
        .min(4)
        .min(items.len())
        .max(1);
    let next = std::sync::atomic::AtomicUsize::new(0);
    std::thread::scope(|scope| {
        let handles: Vec<_> = (0..workers)
            .map(|_| {
                scope.spawn(|| {
                    loop {
                        let at = next.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
                        let Some(item) = items.get(at) else {
                            return Ok::<_, io::Error>(());
                        };
                        work(item)?;
                    }
                })
            })
            .collect();
        let mut first_err: Option<io::Error> = None;
        for h in handles {
            if let Err(err) = h.join().unwrap()
                && first_err.is_none()
            {
                first_err = Some(err);
            }
        }
        match first_err {
            Some(err) => Err(err),
            None => Ok(()),
        }
    })
}

fn build_import_lib(
    arch: WinArch,
    zig: &Path,
    def_dir: &Path,
    def_inc: &Path,
    out_dir: &Path,
    lib_stem: &str,
    def_stem: &str,
) -> io::Result<()> {
    let def_in = def_dir.join(format!("{def_stem}.def.in"));
    let def_plain = def_dir.join(format!("{def_stem}.def"));
    let raw_def = if def_in.is_file() {
        let output = Command::new(zig)
            .args([
                "cc",
                "-target",
                arch.gnu_triple(),
                "-E",
                "-x",
                "c",
                "-P",
                "-w",
            ])
            .arg(format!("-I{}", def_inc.display()))
            .arg(&def_in)
            .output()?;
        if !output.status.success() {
            return Err(io::Error::other(format!(
                "failed to preprocess {}: {}",
                def_in.display(),
                String::from_utf8_lossy(&output.stderr)
            )));
        }
        String::from_utf8_lossy(&output.stdout).into_owned()
    } else if def_plain.is_file() {
        fs::read_to_string(&def_plain)?
    } else {
        return Err(io::Error::new(
            io::ErrorKind::NotFound,
            format!("missing mingw-w64 definition for {def_stem}"),
        ));
    };

    let cleaned = strip_stdcall_suffixes(&raw_def);
    let tmp_def = out_dir.join(format!(".{lib_stem}.{}.def", std::process::id()));
    let tmp_lib = out_dir.join(format!(".{lib_stem}.{}.lib", std::process::id()));
    fs::write(&tmp_def, cleaned.as_bytes())?;

    let mut dlltool = Command::new(zig);
    dlltool
        .args(["dlltool", "-m", arch.dlltool_machine(), "-d"])
        .arg(&tmp_def)
        .arg("-l")
        .arg(&tmp_lib);
    // ucrtbase.def.in уже содержит LIBRARY "ucrtbase.dll", но для прочих .def имя DLL задаём явно только если нужно.
    let output = dlltool.output()?;
    let _ = fs::remove_file(&tmp_def);
    if !output.status.success() {
        let _ = fs::remove_file(&tmp_lib);
        return Err(io::Error::other(format!(
            "zig dlltool failed for {lib_stem}: {}",
            String::from_utf8_lossy(&output.stderr)
        )));
    }
    let final_lib = out_dir.join(format!("{lib_stem}.lib"));
    fs::rename(&tmp_lib, &final_lib)?;

    // На чувствительных к регистру ФС (Linux) создаём также строчное имя, если регистр отличается.
    let lower_name = format!("{}.lib", lib_stem.to_ascii_lowercase());
    let lower_path = out_dir.join(&lower_name);
    if lower_path != final_lib && !lower_path.exists() {
        let _ = fs::hard_link(&final_lib, &lower_path)
            .or_else(|_| fs::copy(&final_lib, &lower_path).map(|_| ()));
    }
    Ok(())
}

fn build_crt_lib(arch: WinArch, zig: &Path, out_dir: &Path) -> io::Result<()> {
    let work = out_dir.join(format!(".crt-build-{}", std::process::id()));
    let _ = fs::remove_dir_all(&work);
    fs::create_dir_all(&work)?;

    let result = (|| -> io::Result<()> {
        let units: [(&str, &str, bool); 5] = [
            ("win_crt_core.c", CRT_CORE, true),
            ("win_crt_exe.c", CRT_EXE, true),
            ("win_crt_dll.c", CRT_DLL, true),
            ("win_crt_seh.c", CRT_SEH, true),
            ("win_crt_arch.S", arch.crt_asm(), false),
        ];
        run_parallel(&units, |&(name, body, is_c)| {
            let src = work.join(name);
            let obj = work.join(format!("{name}.obj"));
            fs::write(&src, body)?;
            let mut cmd = Command::new(zig);
            cmd.args(["cc", "-target", arch.msvc_triple()]);
            if is_c {
                cmd.args(["-O2", "-fno-stack-protector", "-mno-stack-arg-probe"]);
            }
            let output = cmd.arg("-c").arg(&src).arg("-o").arg(&obj).output()?;
            if !output.status.success() {
                return Err(io::Error::other(format!(
                    "failed to compile {name} for {}: {}",
                    arch.rid(),
                    String::from_utf8_lossy(&output.stderr)
                )));
            }
            Ok(())
        })?;
        let objects: Vec<PathBuf> = units
            .iter()
            .map(|(name, _, _)| work.join(format!("{name}.obj")))
            .collect();

        let tmp_lib = out_dir.join(format!(".sfah_crt.{}.lib", std::process::id()));
        let _ = fs::remove_file(&tmp_lib);
        let output = Command::new(zig)
            .args(["ar", "rcs"])
            .arg(&tmp_lib)
            .args(&objects)
            .output()?;
        if !output.status.success() {
            let _ = fs::remove_file(&tmp_lib);
            return Err(io::Error::other(format!(
                "zig ar failed for sfah_crt.lib: {}",
                String::from_utf8_lossy(&output.stderr)
            )));
        }
        fs::rename(&tmp_lib, out_dir.join("sfah_crt.lib"))?;
        Ok(())
    })();

    let _ = fs::remove_dir_all(&work);
    result
}

/// Убирает суффиксы stdcall `@число`, примыкающие к имени символа (например `bind@12` -> `bind`),
/// сохраняя ординалы вида ` @2`, отделённые пробелом.
fn strip_stdcall_suffixes(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    for line in text.lines() {
        let trimmed = line.trim_start();
        if trimmed.is_empty()
            || trimmed.starts_with(';')
            || trimmed.starts_with("LIBRARY")
            || trimmed.starts_with("EXPORTS")
        {
            out.push_str(line);
            out.push('\n');
            continue;
        }
        let bytes = line.as_bytes();
        let mut i = 0;
        while i < bytes.len() {
            if bytes[i] == b'@'
                && i > 0
                && (bytes[i - 1].is_ascii_alphanumeric() || bytes[i - 1] == b'_')
            {
                let mut j = i + 1;
                while j < bytes.len() && bytes[j].is_ascii_digit() {
                    j += 1;
                }
                if j > i + 1 {
                    i = j;
                    continue;
                }
            }
            out.push(bytes[i] as char);
            i += 1;
        }
        out.push('\n');
    }
    out
}

/// Собирает имена системных `.lib` без путей из аргументов и файлов ответов `@link.rsp`.
fn requested_bare_libs(args: &[OsString]) -> BTreeSet<String> {
    let mut result = BTreeSet::new();
    let Ok(tokens) = expand_rsp(args) else {
        return result;
    };
    for raw in tokens {
        let token = raw.trim().trim_matches('"');
        if token.starts_with('/')
            || token.starts_with('-')
            || token.contains('/')
            || token.contains('\\')
        {
            continue;
        }
        if let Some(stem) = token
            .strip_suffix(".lib")
            .or_else(|| token.strip_suffix(".LIB"))
            && !stem.is_empty()
        {
            result.insert(stem.to_owned());
        }
    }
    result
}

fn expand_rsp(args: &[OsString]) -> io::Result<Vec<String>> {
    let mut out = Vec::new();
    for arg in args {
        let text = arg.to_string_lossy();
        if let Some(path) = text.strip_prefix('@') {
            let content = fs::read_to_string(path.trim_matches('"'))?;
            for line in content.lines() {
                let line = line.trim();
                if !line.is_empty() {
                    out.push(line.to_owned());
                }
            }
        } else {
            out.push(text.into_owned());
        }
    }
    Ok(out)
}

/// Читает `.version` и `.lib_dir` из вывода `zig env`, запоминая ответ по пути, размеру и времени бинарника zig.
fn zig_env(zig: &Path) -> io::Result<(String, PathBuf)> {
    let canonical = fs::canonicalize(zig).unwrap_or_else(|_| zig.to_path_buf());
    let cache_path = fs::metadata(&canonical).ok().and_then(|meta| {
        let mtime = meta
            .modified()
            .ok()?
            .duration_since(std::time::UNIX_EPOCH)
            .ok()?
            .as_nanos();
        let key = paths::digest(&[
            "zig-env-v1",
            &canonical.to_string_lossy(),
            &meta.len().to_string(),
            &mtime.to_string(),
        ]);
        Some(
            paths::home()
                .ok()?
                .join("cache/cross")
                .join(format!("zig-env-{key}")),
        )
    });
    if let Some(cache) = &cache_path
        && let Ok(saved) = fs::read_to_string(cache)
        && let Some((version, lib_dir)) = saved.split_once('\n')
    {
        let lib_dir = PathBuf::from(lib_dir.trim_end_matches(['\r', '\n']));
        if !version.is_empty() && lib_dir.is_dir() {
            return Ok((version.to_owned(), lib_dir));
        }
    }
    let output = Command::new(zig).arg("env").output()?;
    if !output.status.success() {
        return Err(io::Error::other(format!(
            "zig env failed: {}",
            String::from_utf8_lossy(&output.stderr)
        )));
    }
    let text = String::from_utf8_lossy(&output.stdout);
    let version = extract_zon_string(&text, ".version")
        .ok_or_else(|| io::Error::other("zig env did not report .version"))?;
    let lib_dir = extract_zon_string(&text, ".lib_dir")
        .ok_or_else(|| io::Error::other("zig env did not report .lib_dir"))?;
    if let Some(cache) = &cache_path
        && let Some(parent) = cache.parent()
    {
        let _ = paths::private_dir(parent);
        let tmp = cache.with_extension(format!("tmp.{}", std::process::id()));
        if fs::write(&tmp, format!("{version}\n{lib_dir}\n")).is_ok() {
            let _ = fs::rename(&tmp, cache);
        }
    }
    Ok((version, PathBuf::from(lib_dir)))
}

fn extract_zon_string(text: &str, field: &str) -> Option<String> {
    for line in text.lines() {
        let trimmed = line.trim();
        let Some(rest) = trimmed.strip_prefix(field) else {
            continue;
        };
        let rest = rest.trim_start().strip_prefix('=')?.trim_start();
        let rest = rest.strip_prefix('"')?;
        let mut value = String::new();
        let mut chars = rest.chars();
        while let Some(c) = chars.next() {
            match c {
                '"' => return Some(value),
                '\\' => {
                    if let Some(next) = chars.next() {
                        value.push(next);
                    }
                }
                _ => value.push(c),
            }
        }
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn strips_stdcall_suffixes_while_keeping_ordinals() {
        let input = "LIBRARY \"WS2_32.dll\"\nEXPORTS\nbind@12 @2\nWSASocketW@24\ngetsockopt@20 == foo@20\n; comment@12\n";
        let got = strip_stdcall_suffixes(input);
        assert_eq!(
            got,
            "LIBRARY \"WS2_32.dll\"\nEXPORTS\nbind @2\nWSASocketW\ngetsockopt == foo\n; comment@12\n"
        );
    }

    #[test]
    fn parses_zig_env_zon_fields() {
        let sample = ".{\n .zig_exe = \"/opt/zig/bin/zig\",\n .lib_dir = \"/opt/zig/lib\",\n .version = \"0.17.1\",\n}\n";
        assert_eq!(
            extract_zon_string(sample, ".version").as_deref(),
            Some("0.17.1")
        );
        assert_eq!(
            extract_zon_string(sample, ".lib_dir").as_deref(),
            Some("/opt/zig/lib")
        );
    }

    #[test]
    fn strips_sourcelink_flag_from_rsp() {
        let rsp = "\"app.obj\"\n/SOURCELINK:\"obj/app.sourcelink\"\n/OUT:\"app.exe\"\n/DEBUG\n";
        let got = filter_rsp_lines(rsp);
        assert_eq!(got, "\"app.obj\"\n/OUT:\"app.exe\"\n/DEBUG\n");
    }
}
