//! Сквозные проверки кросс-компиляции NativeAOT через `front/dotnet`:
//! образец `tests/cross-sample` собирается под целевые RID, сравнивается со стоковой сборкой
//! по выводу на текущей платформе, проверяются заголовки чужих ELF/PE/Mach-O, а также попадание в кеш `publish/`.

mod common;

use std::env;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Command, Output};
use std::thread;
use std::time::{Duration, Instant};

use tempfile::TempDir;

/// Текущий RID машины, как его называет .NET.
fn host_rid() -> Option<&'static str> {
    match (env::consts::OS, env::consts::ARCH) {
        ("linux", "x86_64") => Some("linux-x64"),
        ("linux", "aarch64") => Some("linux-arm64"),
        ("macos", "aarch64") => Some("osx-arm64"),
        ("macos", "x86_64") => Some("osx-x64"),
        ("windows", "x86_64") => Some("win-x64"),
        ("windows", "aarch64") => Some("win-arm64"),
        _ => None,
    }
}

/// Ищет zig в SFAH_ZIG, PATH и установках mise (как `src/cross/mod.rs`).
fn find_zig() -> Option<PathBuf> {
    let exe = if cfg!(windows) { "zig.exe" } else { "zig" };
    if let Ok(custom) = env::var("SFAH_ZIG") {
        let p = PathBuf::from(custom);
        if p.is_file() {
            return Some(p);
        }
    }
    if let Some(paths) = env::var_os("PATH") {
        for dir in env::split_paths(&paths) {
            let candidate = dir.join(exe);
            if candidate.is_file() {
                return Some(candidate);
            }
        }
    }
    let mise_data = env::var_os("MISE_DATA_DIR")
        .filter(|v| !v.is_empty())
        .map(PathBuf::from)
        .or_else(|| {
            env::var_os("XDG_DATA_HOME")
                .filter(|v| !v.is_empty())
                .map(|v| PathBuf::from(v).join("mise"))
        })
        .or_else(|| env::var_os("HOME").map(|h| PathBuf::from(h).join(".local/share/mise")));
    if let Some(root) = mise_data {
        let installs = root.join("installs/zig");
        if let Ok(entries) = fs::read_dir(&installs) {
            let mut dirs: Vec<PathBuf> = entries
                .filter_map(|e| e.ok().map(|e| e.path()))
                .filter(|p| p.is_dir())
                .collect();
            dirs.sort();
            for dir in dirs.into_iter().rev() {
                for rel in [Path::new("bin").join(exe), PathBuf::from(exe)] {
                    let candidate = dir.join(rel);
                    if candidate.is_file() {
                        return Some(candidate);
                    }
                }
            }
        }
    }
    None
}

/// Путь к `sfah`: предпочитает `artifacts/dist/bin/sfah`, чтобы у `publish/` был `Sfah.Publish.Logger.dll`.
fn sfah_program() -> PathBuf {
    let dist = common::dist_program();
    if dist.is_file() {
        dist
    } else {
        PathBuf::from(env!("CARGO_BIN_EXE_sfah"))
    }
}

/// Создаёт временную копию `tests/cross-sample` внутри git-репозитория.
fn copy_sample(root: &Path) -> PathBuf {
    let src = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/cross-sample");
    let dst = root.join("cross-sample");
    fs::create_dir_all(&dst).unwrap();
    for name in ["CrossSample.csproj", "Program.cs"] {
        fs::copy(src.join(name), dst.join(name)).unwrap();
    }
    let init = Command::new("git")
        .args(["init", "-q"])
        .current_dir(&dst)
        .status()
        .unwrap();
    assert!(init.success(), "git init failed in {}", dst.display());
    for args in [
        &["config", "user.email", "test@example.invalid"][..],
        &["config", "user.name", "test"],
        // Ключ подписи ждёт человека, а эти коммиты никуда не уходят.
        &["config", "commit.gpgsign", "false"],
        &["add", "-A"],
        &["commit", "-q", "-m", "init"],
    ] {
        let status = Command::new("git")
            .args(args)
            .current_dir(&dst)
            .status()
            .unwrap();
        assert!(status.success(), "git {:?} failed", args);
    }
    dst
}

fn format_output(out: &Output) -> String {
    format!(
        "exit={:?}\n--- stdout ---\n{}\n--- stderr ---\n{}",
        out.status.code(),
        String::from_utf8_lossy(&out.stdout),
        String::from_utf8_lossy(&out.stderr)
    )
}

fn assert_same_output(label: &str, stock: &Output, cross: &Output, repro: &str) {
    let stock_out = String::from_utf8_lossy(&stock.stdout).replace("\r\n", "\n");
    let cross_out = String::from_utf8_lossy(&cross.stdout).replace("\r\n", "\n");
    let stock_err = String::from_utf8_lossy(&stock.stderr).replace("\r\n", "\n");
    let cross_err = String::from_utf8_lossy(&cross.stderr).replace("\r\n", "\n");
    if stock.status.code() != cross.status.code()
        || stock_out != cross_out
        || stock_err != cross_err
    {
        let mut diff = String::new();
        let s_lines: Vec<&str> = stock_out.lines().collect();
        let c_lines: Vec<&str> = cross_out.lines().collect();
        for i in 0..s_lines.len().max(c_lines.len()) {
            let s = s_lines.get(i).copied().unwrap_or("<missing>");
            let c = c_lines.get(i).copied().unwrap_or("<missing>");
            if s != c {
                diff.push_str(&format!("  line {}: stock={s:?} != cross={c:?}\n", i + 1));
            }
        }
        panic!(
            "{label}: cross-compiled output differs from stock native build\n\
             exit: stock={:?}, cross={:?}\n\
             stdout diff:\n{diff}\
             stderr stock={stock_err:?}\n\
             stderr cross={cross_err:?}\n\
             repro: {repro}",
            stock.status.code(),
            cross.status.code()
        );
    }
}

/// Проверяет ELF64-заголовок (магия, 64-бит, little-endian, e_machine) и наличие `.dbg` рядом.
fn assert_elf64(path: &Path, expected_machine: u16, label: &str) {
    let bytes =
        fs::read(path).unwrap_or_else(|e| panic!("{label}: cannot read {}: {e}", path.display()));
    assert!(
        bytes.len() > 64,
        "{label}: ELF file too small ({} bytes)",
        bytes.len()
    );
    assert_eq!(
        &bytes[0..4],
        b"\x7fELF",
        "{label}: missing ELF magic in {}",
        path.display()
    );
    assert_eq!(
        bytes[4], 2,
        "{label}: expected ELF64 (class 2), got {}",
        bytes[4]
    );
    assert_eq!(
        bytes[5], 1,
        "{label}: expected little-endian ELF, got {}",
        bytes[5]
    );
    let machine = u16::from_le_bytes([bytes[18], bytes[19]]);
    assert_eq!(
        machine,
        expected_machine,
        "{label}: expected e_machine={expected_machine}, got {machine} in {}",
        path.display()
    );
    let dbg = path.with_extension("dbg");
    assert!(
        dbg.is_file(),
        "{label}: expected stripped debug sidecar {}",
        dbg.display()
    );
    let dbg_bytes = fs::read(&dbg).unwrap();
    assert_eq!(
        &dbg_bytes[0..4],
        b"\x7fELF",
        "{label}: .dbg is not an ELF file"
    );
}

/// Проверяет PE32+-заголовок (MZ, PE\0\0, COFF Machine, PE32+ magic 0x20b) и наличие `.pdb`.
fn assert_pe64(path: &Path, expected_machine: u16, label: &str) {
    let bytes =
        fs::read(path).unwrap_or_else(|e| panic!("{label}: cannot read {}: {e}", path.display()));
    assert!(
        bytes.len() > 256,
        "{label}: PE file too small ({} bytes)",
        bytes.len()
    );
    assert_eq!(
        &bytes[0..2],
        b"MZ",
        "{label}: missing MZ header in {}",
        path.display()
    );
    let pe_off = u32::from_le_bytes([bytes[0x3c], bytes[0x3d], bytes[0x3e], bytes[0x3f]]) as usize;
    assert!(
        pe_off + 26 <= bytes.len(),
        "{label}: invalid PE offset {pe_off}"
    );
    assert_eq!(
        &bytes[pe_off..pe_off + 4],
        b"PE\0\0",
        "{label}: missing PE signature"
    );
    let machine = u16::from_le_bytes([bytes[pe_off + 4], bytes[pe_off + 5]]);
    assert_eq!(
        machine,
        expected_machine,
        "{label}: expected COFF Machine=0x{expected_machine:04x}, got 0x{machine:04x} in {}",
        path.display()
    );
    let opt_magic = u16::from_le_bytes([bytes[pe_off + 24], bytes[pe_off + 25]]);
    assert_eq!(
        opt_magic, 0x20b,
        "{label}: expected PE32+ magic 0x20b, got 0x{opt_magic:04x}"
    );
    let pdb = path.with_extension("pdb");
    assert!(
        pdb.is_file(),
        "{label}: expected symbol file {}",
        pdb.display()
    );
    let pdb_bytes =
        fs::read(&pdb).unwrap_or_else(|e| panic!("{label}: cannot read {}: {e}", pdb.display()));
    assert!(
        pdb_bytes.starts_with(b"Microsoft C/C++ MSF 7.00"),
        "{label}: expected native MSF 7.00 PDB in {} (got {:?})",
        pdb.display(),
        pdb_bytes.get(..24)
    );
}

/// Проверяет Mach-O 64-bit little-endian заголовок (`0xfeedfacf`) и `cputype`.
#[cfg(target_os = "macos")]
fn assert_macho64(path: &Path, expected_cputype: u32, label: &str) {
    let bytes =
        fs::read(path).unwrap_or_else(|e| panic!("{label}: cannot read {}: {e}", path.display()));
    assert!(
        bytes.len() > 32,
        "{label}: Mach-O file too small ({} bytes)",
        bytes.len()
    );
    let magic = u32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]]);
    assert_eq!(
        magic, 0xfeed_facf,
        "{label}: expected Mach-O 64-bit magic, got 0x{magic:08x}"
    );
    let cputype = u32::from_le_bytes([bytes[4], bytes[5], bytes[6], bytes[7]]);
    assert_eq!(
        cputype, expected_cputype,
        "{label}: expected Mach-O cputype=0x{expected_cputype:08x}, got 0x{cputype:08x}"
    );
}

fn setup_front(sfah: &Path, home: &Path) -> (PathBuf, String) {
    let out = Command::new(sfah)
        .arg("front")
        .env("SFAH_HOME", home)
        .output()
        .unwrap();
    assert!(
        out.status.success(),
        "sfah front failed:\n{}",
        format_output(&out)
    );
    let front = home.join("front");
    let old_path = env::var("PATH").unwrap_or_default();
    let sep = if cfg!(windows) { ';' } else { ':' };
    let new_path = format!("{}{sep}{old_path}", front.display());
    let dotnet = front.join(if cfg!(windows) {
        "dotnet.exe"
    } else {
        "dotnet"
    });
    (dotnet, new_path)
}

fn run_publish(
    dotnet: &Path,
    project_dir: &Path,
    home: &Path,
    path_env: &str,
    rid: &str,
    out_dir: &Path,
    extra_env: &[(&str, &str)],
) -> Output {
    run_publish_args(
        dotnet,
        project_dir,
        home,
        path_env,
        rid,
        out_dir,
        &[],
        extra_env,
    )
}

#[allow(clippy::too_many_arguments)]
fn run_publish_args(
    dotnet: &Path,
    project_dir: &Path,
    home: &Path,
    path_env: &str,
    rid: &str,
    out_dir: &Path,
    extra_args: &[&str],
    extra_env: &[(&str, &str)],
) -> Output {
    let mut cmd = Command::new(dotnet);
    cmd.args([
        "publish",
        "-c",
        "Release",
        "-r",
        rid,
        "-v",
        "m",
        "-p:UseSharedCompilation=false",
    ])
    .args(extra_args)
    .arg("-o")
    .arg(out_dir)
    .current_dir(project_dir)
    .env("PATH", path_env)
    .env("SFAH_HOME", home)
    .env("SFAH_BUILD", "off")
    .env("MSBUILDDISABLENODEREUSE", "1")
    .env("DOTNET_CLI_USE_MSBUILD_SERVER", "0");
    for (k, v) in extra_env {
        cmd.env(k, v);
    }
    cmd.output().unwrap()
}

#[test]
fn cross_publish_sample_matches_native_and_links_all_targets() {
    let Some(host) = host_rid() else {
        eprintln!("SKIPPED: unsupported host RID for cross-compilation test");
        return;
    };
    let zig = find_zig();
    if zig.is_none() && !cfg!(target_os = "macos") {
        eprintln!(
            "SKIPPED: zig not installed; run with mise exec zig@0.17.1 -- cargo test --test cross_aot"
        );
        return;
    }

    let tmp = TempDir::new().unwrap();
    let home = tmp.path().join("sfah-home");
    let sfah = sfah_program();
    let (dotnet, path_env) = setup_front(&sfah, &home);
    let project = copy_sample(tmp.path());

    // 1. Стоковая нативная сборка под текущий хост (SFAH_CROSS=off).
    let stock_dir = tmp.path().join("out-stock");
    let stock_pub = run_publish(
        &dotnet,
        &project,
        &home,
        &path_env,
        host,
        &stock_dir,
        &[("SFAH_CROSS", "off"), ("SFAH_PUBLISH", "off")],
    );
    assert!(
        stock_pub.status.success(),
        "stock publish for {host} failed:\n{}",
        format_output(&stock_pub)
    );
    let exe_name = if cfg!(windows) {
        "CrossSample.exe"
    } else {
        "CrossSample"
    };
    let stock_run = Command::new(stock_dir.join(exe_name))
        .args(["alpha", "beta"])
        .output()
        .unwrap();
    assert!(
        stock_run.status.success(),
        "stock {host} CrossSample failed:\n{}",
        format_output(&stock_run)
    );

    // 2. На Linux проверяем кросс-компоновку хоста (SFAH_CROSS=force) и сверяем вывод байт в байт.
    if cfg!(target_os = "linux") {
        let zig_path = zig.as_ref().unwrap();
        let force_dir = tmp.path().join("out-force");
        let force_pub = run_publish(
            &dotnet,
            &project,
            &home,
            &path_env,
            host,
            &force_dir,
            &[
                ("SFAH_CROSS", "force"),
                ("SFAH_PUBLISH", "off"),
                ("SFAH_ZIG", zig_path.to_str().unwrap()),
            ],
        );
        assert!(
            force_pub.status.success(),
            "forced cross-link publish for {host} failed:\n{}",
            format_output(&force_pub)
        );
        let expected_machine = if host == "linux-x64" { 62 } else { 183 };
        assert_elf64(
            &force_dir.join("CrossSample"),
            expected_machine,
            "linux-force",
        );
        let force_run = Command::new(force_dir.join("CrossSample"))
            .args(["alpha", "beta"])
            .output()
            .unwrap();
        assert_same_output(
            &format!("{host} (SFAH_CROSS=force) vs stock {host}"),
            &stock_run,
            &force_run,
            &format!("SFAH_CROSS=force dotnet publish tests/cross-sample -c Release -r {host}"),
        );
    }

    // 3. На macOS проверяем osx-x64 через Xcode CLT.
    #[cfg(target_os = "macos")]
    {
        let x64_dir = tmp.path().join("out-osx-x64");
        let x64_pub = run_publish(
            &dotnet,
            &project,
            &home,
            &path_env,
            "osx-x64",
            &x64_dir,
            &[("SFAH_PUBLISH", "off")],
        );
        assert!(
            x64_pub.status.success(),
            "osx-x64 publish failed:\n{}",
            format_output(&x64_pub)
        );
        assert_macho64(&x64_dir.join("CrossSample"), 0x0100_0007, "osx-x64");
    }

    // 4. Кросс-сборка под Linux и Windows (если есть zig).
    let Some(zig_path) = zig else {
        eprintln!("SKIPPED Linux/Windows cross-targets: zig not installed");
        return;
    };
    let zig_str = zig_path.to_str().unwrap();

    for (rid, machine) in [("linux-x64", 62u16), ("linux-arm64", 183u16)] {
        if rid == host {
            continue;
        }
        let out_dir = tmp.path().join(format!("out-{rid}"));
        let pub_res = run_publish(
            &dotnet,
            &project,
            &home,
            &path_env,
            rid,
            &out_dir,
            &[("SFAH_PUBLISH", "off"), ("SFAH_ZIG", zig_str)],
        );
        assert!(
            pub_res.status.success(),
            "cross-publish {host} -> {rid} failed:\n{}\nrepro: dotnet publish tests/cross-sample -c Release -r {rid}",
            format_output(&pub_res)
        );
        assert_elf64(&out_dir.join("CrossSample"), machine, rid);
    }

    for (rid, machine) in [("win-x64", 0x8664u16), ("win-arm64", 0xAA64u16)] {
        if rid == host {
            continue;
        }
        let out_dir = tmp.path().join(format!("out-{rid}"));
        let pub_res = run_publish(
            &dotnet,
            &project,
            &home,
            &path_env,
            rid,
            &out_dir,
            &[("SFAH_PUBLISH", "off"), ("SFAH_ZIG", zig_str)],
        );
        assert!(
            pub_res.status.success(),
            "cross-publish {host} -> {rid} failed:\n{}\nrepro: dotnet publish tests/cross-sample -c Release -r {rid}",
            format_output(&pub_res)
        );
        assert_pe64(&out_dir.join("CrossSample.exe"), machine, rid);
    }
}

#[test]
fn cross_publish_cache_hit_reuses_cross_compiled_output() {
    let Some(host) = host_rid() else {
        return;
    };
    let Some(zig_path) = find_zig() else {
        eprintln!("SKIPPED: zig not installed");
        return;
    };
    let sfah = sfah_program();
    if !sfah.parent().and_then(|p| p.parent()).is_some_and(|root| {
        root.join("libexec/sfah/publish/Sfah.Publish.Logger.dll")
            .is_file()
    }) {
        eprintln!(
            "SKIPPED: artifacts/dist/libexec/sfah/publish/Sfah.Publish.Logger.dll not built yet"
        );
        return;
    }

    let tmp = TempDir::new().unwrap();
    let home = tmp.path().join("sfah-home");
    let (dotnet, path_env) = setup_front(&sfah, &home);
    let project = copy_sample(tmp.path());
    let target_rid = if host.starts_with("win-") {
        "linux-x64"
    } else {
        "win-x64"
    };
    let out_dir = project.join("published");
    let zig_str = zig_path.to_str().unwrap();

    // Первый запуск: промах кеша, кросс-сборка и запись в хранилище.
    let first = run_publish(
        &dotnet,
        &project,
        &home,
        &path_env,
        target_rid,
        &out_dir,
        &[("SFAH_PUBLISH", "on"), ("SFAH_ZIG", zig_str)],
    );
    assert!(
        first.status.success(),
        "first cached cross-publish ({target_rid}) failed:\n{}",
        format_output(&first)
    );
    let bin_name = if target_rid.starts_with("win-") {
        "CrossSample.exe"
    } else {
        "CrossSample"
    };
    let first_bytes = fs::read(out_dir.join(bin_name)).unwrap();
    if target_rid == "win-x64" {
        assert_pe64(&out_dir.join(bin_name), 0x8664, "cached-win-x64-first");
    } else {
        assert_elf64(&out_dir.join(bin_name), 62, "cached-linux-x64-first");
    }

    // Ждём завершения фоновой записи в хранилище publish/.
    wait_for_publish_store(&home);

    // Удаляем результат и публикуем повторно: ожидаем мгновенное попадание в кеш.
    fs::remove_dir_all(&out_dir).unwrap();
    let start = Instant::now();
    let second = run_publish(
        &dotnet,
        &project,
        &home,
        &path_env,
        target_rid,
        &out_dir,
        &[("SFAH_PUBLISH", "on"), ("SFAH_ZIG", zig_str)],
    );
    let elapsed = start.elapsed();
    assert!(
        second.status.success(),
        "second cached cross-publish ({target_rid}) failed:\n{}",
        format_output(&second)
    );
    let combined = format!(
        "{}\n{}",
        String::from_utf8_lossy(&second.stdout),
        String::from_utf8_lossy(&second.stderr)
    );
    assert!(
        combined.contains("Software Factory at Home: published to"),
        "expected publish cache hit for {target_rid}, got:\n{combined}"
    );
    let second_bytes = fs::read(out_dir.join(bin_name)).unwrap();
    assert_eq!(
        first_bytes, second_bytes,
        "cached cross-compiled binary bytes differ from first build (elapsed {elapsed:?})"
    );
}

/// На .NET 10 символы копирует цель `_CopyAotSymbols` после `Publish`: она удаляет `$(PublishDir)\$(TargetName).pdb`
/// и на Unix ищет `<имя>.exe.pdb`, тогда как `lld-link` пишет `<имя>.pdb`. Проверяем, что кросс-публикация под Windows
/// для `net10.0` (и под SDK 11, и под SDK 10) оставляет рядом с `.exe` настоящий нативный `.pdb`, а при `DebugType=none` не падает.
#[test]
fn cross_publish_win_net10_copies_native_pdb() {
    if cfg!(windows) {
        eprintln!("SKIPPED: Unix -> Windows cross-publish symbol test");
        return;
    }
    let Some(zig_path) = find_zig() else {
        eprintln!("SKIPPED: zig not installed");
        return;
    };
    let tmp = TempDir::new().unwrap();
    let home = tmp.path().join("sfah-home");
    let sfah = sfah_program();
    let (dotnet, path_env) = setup_front(&sfah, &home);
    let project = copy_sample(tmp.path());
    let zig_str = zig_path.to_str().unwrap();

    for (rid, machine) in [("win-x64", 0x8664u16), ("win-arm64", 0xAA64u16)] {
        let out_dir = tmp.path().join(format!("out-net10-{rid}"));
        let pub_res = run_publish_args(
            &dotnet,
            &project,
            &home,
            &path_env,
            rid,
            &out_dir,
            &["-p:SampleFramework=net10.0"],
            &[("SFAH_PUBLISH", "off"), ("SFAH_ZIG", zig_str)],
        );
        assert!(
            pub_res.status.success(),
            "net10.0 cross-publish -> {rid} failed:\n{}\nrepro: dotnet publish tests/cross-sample -c Release -r {rid} -p:SampleFramework=net10.0",
            format_output(&pub_res)
        );
        assert_pe64(
            &out_dir.join("CrossSample.exe"),
            machine,
            &format!("net10.0-{rid}"),
        );
    }

    // При DebugType=none lld-link не создаёт .pdb: публикация должна завершиться без ошибки и без символьного файла.
    let no_pdb_dir = tmp.path().join("out-net10-win-x64-nopdb");
    let no_pdb = run_publish_args(
        &dotnet,
        &project,
        &home,
        &path_env,
        "win-x64",
        &no_pdb_dir,
        &["-p:SampleFramework=net10.0", "-p:DebugType=none"],
        &[("SFAH_PUBLISH", "off"), ("SFAH_ZIG", zig_str)],
    );
    assert!(
        no_pdb.status.success(),
        "net10.0 DebugType=none cross-publish -> win-x64 failed:\n{}",
        format_output(&no_pdb)
    );
    assert!(no_pdb_dir.join("CrossSample.exe").is_file());
    assert!(
        !no_pdb_dir.join("CrossSample.pdb").exists(),
        "unexpected CrossSample.pdb with DebugType=none"
    );

    // Если на машине установлен .NET 10 SDK (в котором нет цели NativeCompile), проверяем и публикацию под ним.
    let sdks = Command::new(&dotnet)
        .arg("--list-sdks")
        .env("PATH", &path_env)
        .env("SFAH_HOME", &home)
        .output()
        .unwrap();
    let sdk10 = String::from_utf8_lossy(&sdks.stdout)
        .lines()
        .filter_map(|line| line.split_whitespace().next())
        .find(|v| v.starts_with("10."))
        .map(str::to_owned);
    if let Some(version) = sdk10 {
        let project10 = copy_sample(&tmp.path().join("sdk10"));
        fs::write(
            project10.join("global.json"),
            format!("{{\"sdk\":{{\"version\":\"{version}\",\"rollForward\":\"disable\"}}}}\n"),
        )
        .unwrap();
        let out_sdk10 = tmp.path().join("out-sdk10-win-x64");
        let pub_sdk10 = run_publish_args(
            &dotnet,
            &project10,
            &home,
            &path_env,
            "win-x64",
            &out_sdk10,
            &["-p:SampleFramework=net10.0"],
            &[("SFAH_PUBLISH", "off"), ("SFAH_ZIG", zig_str)],
        );
        assert!(
            pub_sdk10.status.success(),
            "SDK {version} net10.0 cross-publish -> win-x64 failed:\n{}",
            format_output(&pub_sdk10)
        );
        assert_pe64(
            &out_sdk10.join("CrossSample.exe"),
            0x8664,
            &format!("sdk-{version}-net10.0-win-x64"),
        );
    }
}

/// При `UseSystemZlib=true` (и по умолчанию в .NET 8) MSBuild передаёт `-lz`, которого нет в sysroot zig.
/// Проверяем, что подмена компоновщика подкладывает заглушку `libz.so` (`SONAME=libz.so.1`),
/// программа под `linux-arm64` компонуется, а под хост-Linux работает сжатие `GZipStream` через системную `libz.so.1`.
#[test]
fn cross_publish_linux_system_zlib_links_and_runs_gzip() {
    let Some(host) = host_rid() else {
        return;
    };
    let Some(zig_path) = find_zig() else {
        eprintln!("SKIPPED: zig not installed");
        return;
    };
    let tmp = TempDir::new().unwrap();
    let home = tmp.path().join("sfah-home");
    let sfah = sfah_program();
    let (dotnet, path_env) = setup_front(&sfah, &home);
    let project = copy_sample(tmp.path());
    let zig_str = zig_path.to_str().unwrap();

    if cfg!(target_os = "linux") {
        let out_host = tmp.path().join("out-zlib-host");
        let pub_host = run_publish_args(
            &dotnet,
            &project,
            &home,
            &path_env,
            host,
            &out_host,
            &["-p:UseSystemZlib=true"],
            &[
                ("SFAH_CROSS", "force"),
                ("SFAH_PUBLISH", "off"),
                ("SFAH_ZIG", zig_str),
            ],
        );
        assert!(
            pub_host.status.success(),
            "UseSystemZlib=true forced cross-publish for {host} failed:\n{}",
            format_output(&pub_host)
        );
        let expected_machine = if host == "linux-x64" { 62 } else { 183 };
        assert_elf64(
            &out_host.join("CrossSample"),
            expected_machine,
            "linux-zlib-host",
        );
        let run = Command::new(out_host.join("CrossSample"))
            .args(["zlib"])
            .output()
            .unwrap();
        assert!(
            run.status.success(),
            "UseSystemZlib=true binary failed to run:\n{}",
            format_output(&run)
        );
        let stdout = String::from_utf8_lossy(&run.stdout);
        assert!(
            stdout.contains("gzip=ok"),
            "expected gzip=ok from UseSystemZlib=true binary, got:\n{stdout}"
        );
    }

    let foreign = if host == "linux-arm64" {
        ("linux-x64", 62u16)
    } else {
        ("linux-arm64", 183u16)
    };
    let out_foreign = tmp.path().join(format!("out-zlib-{}", foreign.0));
    let pub_foreign = run_publish_args(
        &dotnet,
        &project,
        &home,
        &path_env,
        foreign.0,
        &out_foreign,
        &["-p:UseSystemZlib=true"],
        &[("SFAH_PUBLISH", "off"), ("SFAH_ZIG", zig_str)],
    );
    assert!(
        pub_foreign.status.success(),
        "UseSystemZlib=true cross-publish -> {} failed:\n{}",
        foreign.0,
        format_output(&pub_foreign)
    );
    assert_elf64(&out_foreign.join("CrossSample"), foreign.1, foreign.0);
}

/// Сторонние статические библиотеки `.a` (как `Sdcb.SQLite.Static` / `libsqlite3.a`) часто собраны
/// под glibc 2.28+ и ссылаются на `fcntl64`, которого нет в glibc 2.27.
/// Проверяем, что `sfah-link-linux-*` автоматически поднимает целевую версию glibc и успешно компонует
/// и запускает такой проект, а явный `SFAH_GLIBC=2.27` отключает автоматический откат.
#[test]
fn cross_publish_linux_static_lib_requiring_glibc_228_links_and_runs() {
    let Some(host) = host_rid() else {
        return;
    };
    let Some(zig_path) = find_zig() else {
        eprintln!("SKIPPED: zig not installed");
        return;
    };
    let tmp = TempDir::new().unwrap();
    let home = tmp.path().join("sfah-home");
    let sfah = sfah_program();
    let (dotnet, path_env) = setup_front(&sfah, &home);
    let zig_str = zig_path.to_str().unwrap();

    // Собираем минимальный .a с прямой ссылкой на символ `fcntl64` (появился в glibc 2.28).
    let native_dir = tmp.path().join("native");
    fs::create_dir_all(&native_dir).unwrap();
    let c_src = native_dir.join("probe.c");
    fs::write(
        &c_src,
        "extern int fcntl64(int fd, int cmd, ...);\nint probe_fd_flags(int fd) { return fcntl64(fd, 1); }\n",
    )
    .unwrap();

    let build_archive = |arch: &str, out_a: &Path| {
        let obj = out_a.with_extension("o");
        let cc = Command::new(&zig_path)
            .args([
                "cc",
                "-target",
                &format!("{arch}-linux-gnu.2.28"),
                "-c",
                "-fPIC",
            ])
            .arg(&c_src)
            .arg("-o")
            .arg(&obj)
            .output()
            .unwrap();
        assert!(
            cc.status.success(),
            "zig cc for {arch} probe failed:\n{}",
            format_output(&cc)
        );
        let ar = Command::new(&zig_path)
            .args(["ar", "rcs"])
            .arg(out_a)
            .arg(&obj)
            .output()
            .unwrap();
        assert!(
            ar.status.success(),
            "zig ar for {arch} probe failed:\n{}",
            format_output(&ar)
        );
    };

    let project = tmp.path().join("glibc228-app");
    fs::create_dir_all(&project).unwrap();
    fs::write(
        project.join("GlibcProbe.csproj"),
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n\
           <PropertyGroup>\n\
             <OutputType>Exe</OutputType>\n\
             <TargetFramework>net10.0</TargetFramework>\n\
             <PublishAot>true</PublishAot>\n\
             <InvariantGlobalization>true</InvariantGlobalization>\n\
           </PropertyGroup>\n\
           <ItemGroup>\n\
             <DirectPInvoke Include=\"probe\" />\n\
             <NativeLibrary Include=\"$(ProbeLibPath)\" Condition=\"'$(ProbeLibPath)' != ''\" />\n\
           </ItemGroup>\n\
         </Project>\n",
    )
    .unwrap();
    fs::write(
        project.join("Program.cs"),
        "using System;\n\
         using System.Runtime.InteropServices;\n\
         [DllImport(\"probe\")]\n\
         static extern int probe_fd_flags(int fd);\n\
         var flags = probe_fd_flags(1);\n\
         Console.WriteLine($\"fcntl64={flags}\");\n",
    )
    .unwrap();

    if cfg!(target_os = "linux") {
        let host_arch = if host == "linux-x64" {
            "x86_64"
        } else {
            "aarch64"
        };
        let host_a = native_dir.join(format!("libprobe-{host_arch}.a"));
        build_archive(host_arch, &host_a);
        let lib_arg = format!("-p:ProbeLibPath={}", host_a.display());

        // Явный SFAH_GLIBC=2.27 не должен откатываться и обязан упасть на fcntl64.
        let pinned_dir = tmp.path().join("out-pinned-227");
        let pinned = run_publish_args(
            &dotnet,
            &project,
            &home,
            &path_env,
            host,
            &pinned_dir,
            &[&lib_arg],
            &[
                ("SFAH_CROSS", "force"),
                ("SFAH_PUBLISH", "off"),
                ("SFAH_ZIG", zig_str),
                ("SFAH_GLIBC", "2.27"),
            ],
        );
        assert!(
            !pinned.status.success(),
            "expected SFAH_GLIBC=2.27 to reject fcntl64, but publish succeeded"
        );

        // По умолчанию компоновщик автоматически подбирает glibc 2.28, печатает пояснение в stderr
        // (не превращающееся в ошибку MSBuild даже при TreatWarningsAsErrors=true), и бинарник работает.
        let auto_dir = tmp.path().join("out-auto-host");
        let auto_pub = run_publish_args(
            &dotnet,
            &project,
            &home,
            &path_env,
            host,
            &auto_dir,
            &[
                &lib_arg,
                "-p:TreatWarningsAsErrors=true",
                "-p:IlcTreatWarningsAsErrors=true",
            ],
            &[
                ("SFAH_CROSS", "force"),
                ("SFAH_PUBLISH", "off"),
                ("SFAH_ZIG", zig_str),
            ],
        );
        assert!(
            auto_pub.status.success(),
            "auto glibc fallback for {host} failed:\n{}",
            format_output(&auto_pub)
        );
        assert_glibc_bump_notice(&auto_pub, host, "2.28", "fcntl64");
        let run = Command::new(auto_dir.join("GlibcProbe")).output().unwrap();
        assert!(
            run.status.success(),
            "GlibcProbe failed to run:\n{}",
            format_output(&run)
        );
        let stdout = String::from_utf8_lossy(&run.stdout);
        assert!(
            stdout.trim().starts_with("fcntl64="),
            "unexpected GlibcProbe output: {stdout:?}"
        );
    }

    let (foreign_rid, foreign_arch, foreign_machine) = if host == "linux-arm64" {
        ("linux-x64", "x86_64", 62u16)
    } else {
        ("linux-arm64", "aarch64", 183u16)
    };
    let foreign_a = native_dir.join(format!("libprobe-{foreign_arch}.a"));
    build_archive(foreign_arch, &foreign_a);
    let lib_arg = format!("-p:ProbeLibPath={}", foreign_a.display());
    let out_foreign = tmp.path().join(format!("out-auto-{foreign_rid}"));
    let pub_foreign = run_publish_args(
        &dotnet,
        &project,
        &home,
        &path_env,
        foreign_rid,
        &out_foreign,
        &[
            &lib_arg,
            "-p:TreatWarningsAsErrors=true",
            "-p:IlcTreatWarningsAsErrors=true",
        ],
        &[("SFAH_PUBLISH", "off"), ("SFAH_ZIG", zig_str)],
    );
    assert!(
        pub_foreign.status.success(),
        "auto glibc fallback for {foreign_rid} failed:\n{}",
        format_output(&pub_foreign)
    );
    assert_glibc_bump_notice(&pub_foreign, foreign_rid, "2.28", "fcntl64");
    assert_elf64(
        &out_foreign.join("GlibcProbe"),
        foreign_machine,
        foreign_rid,
    );
}

fn assert_glibc_bump_notice(out: &Output, rid: &str, glibc: &str, symbol: &str) {
    let combined = format!(
        "{}\n{}",
        String::from_utf8_lossy(&out.stdout),
        String::from_utf8_lossy(&out.stderr)
    );
    let line = combined
        .lines()
        .find(|line| line.contains("Software Factory at Home:") && line.contains("glibc"))
        .unwrap_or_else(|| {
            panic!(
                "expected glibc bump notice in publish output for {rid}, got:\n{}",
                format_output(out)
            )
        });
    assert!(
        line.contains(glibc)
            && line.contains(symbol)
            && line.contains("will not start on older Linux systems")
            && line.contains("SFAH_GLIBC"),
        "incomplete glibc bump notice for {rid}: {line:?}"
    );
}

/// Ищет `wine64` для запуска кросс-собранных `win-x64` тестов на Linux.
fn find_wine64() -> Option<PathBuf> {
    for candidate in ["/usr/lib/wine/wine64", "/usr/bin/wine64"] {
        let p = PathBuf::from(candidate);
        if p.is_file() {
            return Some(p);
        }
    }
    if let Some(paths) = env::var_os("PATH") {
        for dir in env::split_paths(&paths) {
            let candidate = dir.join("wine64");
            if candidate.is_file() {
                return Some(candidate);
            }
        }
    }
    None
}

/// Статические библиотеки C/C++, собранные MSVC или clang под Windows с `/GS` и SEH (`__try`/`__except`/`__finally`),
/// используют `__security_check_cookie`, `__GSHandlerCheck`, `__GSHandlerCheck_SEH` и `__GSHandlerCheck_SEH_noexcept`.
/// Проверяем компоновку под `win-x64` и `win-arm64`, а при наличии `wine64` исполняем `win-x64` образ:
/// исключения ловятся, флаги `EHANDLER`/`UHANDLER` соблюдаются, а порча канарейки завершает процесс.
#[test]
fn cross_publish_win_static_lib_with_gs_seh_handler() {
    if cfg!(windows) {
        eprintln!("SKIPPED: Unix -> Windows static CRT SEH test");
        return;
    }
    let Some(zig_path) = find_zig() else {
        eprintln!("SKIPPED: zig not installed");
        return;
    };
    let tmp = TempDir::new().unwrap();
    let home = tmp.path().join("sfah-home");
    let sfah = sfah_program();
    let (dotnet, path_env) = setup_front(&sfah, &home);
    let zig_str = zig_path.to_str().unwrap();

    let native_dir = tmp.path().join("native");
    fs::create_dir_all(&native_dir).unwrap();

    // Общий C-модуль с реальными clang `-fstack-protector-strong` (/GS) и `-fms-extensions` (__try/__except).
    let x64_c_src = native_dir.join("gs_clang_x64.c");
    fs::write(
        &x64_c_src,
        r#"#include <stdint.h>
void __stdcall RaiseException(uint32_t code, uint32_t flags, uint32_t nargs, const uintptr_t *args);
extern int seh_basic(int corrupt);
extern int seh_no_ehandler_bit(void);
extern int g_uhandler_ran;
extern void gs_frame_reg(int corrupt);
extern void gs_aligned_frame(int corrupt);
extern void seh_noexcept_escape(void);

__attribute__((noinline)) void clobber_buf(volatile char *buf, int corrupt) {
    buf[0] = 42;
    if (corrupt) {
        for (int i = 32; i < 64; i++) {
            buf[i] = (char)0xAA;
        }
    }
}

__attribute__((noinline)) int clang_gs_func(int corrupt) {
    volatile char buf[32];
    clobber_buf(buf, corrupt);
    return (int)buf[0];
}

__attribute__((noinline)) int clang_seh_catch(int mode) {
    __try {
        if (mode == 1) {
            return seh_no_ehandler_bit();
        } else if (mode == 2) {
            gs_frame_reg(0);
            return -1;
        } else if (mode == 3) {
            gs_frame_reg(1);
            return -1;
        } else if (mode == 4) {
            gs_aligned_frame(0);
            return -1;
        } else if (mode == 5) {
            gs_aligned_frame(1);
            return -1;
        } else if (mode == 6) {
            seh_noexcept_escape();
            return -1;
        } else {
            RaiseException(0xE0005678u, 0, 0, 0);
            return -1;
        }
    } __except (1) {
        return mode == 1 ? (202 + g_uhandler_ran) : 202;
    }
}

int probe_run_case(int which) {
    g_uhandler_ran = 0;
    switch (which) {
        case 0: return clang_seh_catch(0);
        case 1: return clang_gs_func(0);
        case 2: return clang_gs_func(1);
        case 3: return seh_basic(0);
        case 4: return seh_basic(1);
        case 5: return clang_seh_catch(1);
        case 6: return clang_seh_catch(2);
        case 7: return clang_seh_catch(3);
        case 8: return clang_seh_catch(4);
        case 9: return clang_seh_catch(5);
        case 10: return clang_seh_catch(6);
        default: return -1;
    }
}
"#,
    )
    .unwrap();

    // Ассемблерный модуль x64 с таблицами .xdata формата MSVC для __GSHandlerCheck, __GSHandlerCheck_SEH,
    // __GSHandlerCheck_SEH_noexcept, FrameRegister != 0, HasAlignment и флагов EHANDLER/UHANDLER.
    let x64_s_src = native_dir.join("gs_msvc_x64.S");
    fs::write(
        &x64_s_src,
        r#".data
.globl g_uhandler_ran
g_uhandler_ran:
    .long 0

.text
.globl seh_basic
.seh_proc seh_basic
.seh_handler __GSHandlerCheck_SEH, @except, @unwind
seh_basic:
    subq $0x38, %rsp
    .seh_stackalloc 0x38
    .seh_endprologue
    movq __security_cookie(%rip), %rax
    xorq %rsp, %rax
    movq %rax, 0x20(%rsp)
    testl %ecx, %ecx
    jz .Lbasic_raise
    xorq $0x1234567, 0x20(%rsp)
.Lbasic_raise:
.Lbasic_try_start:
    movl $0xE0001234, %ecx
    xorl %edx, %edx
    xorl %r8d, %r8d
    xorl %r9d, %r9d
    callq RaiseException
    xorl %eax, %eax
    jmp .Lbasic_done
.Lbasic_try_end:
.Lbasic_except:
    movl $101, %eax
.Lbasic_done:
    movq 0x20(%rsp), %rcx
    xorq %rsp, %rcx
    callq __security_check_cookie
    addq $0x38, %rsp
    retq
.seh_handlerdata
    .long 1
    .long .Lbasic_try_start@IMGREL
    .long .Lbasic_try_end@IMGREL
    .long 1
    .long .Lbasic_except@IMGREL
    .long 0x20 | 0x01
.text
.seh_endproc

.globl seh_noeh_finally
seh_noeh_finally:
    movl $10, g_uhandler_ran(%rip)
    retq

.globl seh_no_ehandler_bit
.seh_proc seh_no_ehandler_bit
.seh_handler __GSHandlerCheck_SEH, @except, @unwind
seh_no_ehandler_bit:
    subq $0x38, %rsp
    .seh_stackalloc 0x38
    .seh_endprologue
    movq __security_cookie(%rip), %rax
    xorq %rsp, %rax
    movq %rax, 0x20(%rsp)
.Lnoeh_try_start:
    movl $0xE0001234, %ecx
    xorl %edx, %edx
    xorl %r8d, %r8d
    xorl %r9d, %r9d
    callq RaiseException
    xorl %eax, %eax
    jmp .Lnoeh_done
.Lnoeh_try_end:
.Lnoeh_except:
    movl $999, %eax
.Lnoeh_done:
    movq 0x20(%rsp), %rcx
    xorq %rsp, %rcx
    callq __security_check_cookie
    addq $0x38, %rsp
    retq
.seh_handlerdata
    .long 2
    .long .Lnoeh_try_start@IMGREL
    .long .Lnoeh_try_end@IMGREL
    .long 1
    .long .Lnoeh_except@IMGREL
    .long .Lnoeh_try_start@IMGREL
    .long .Lnoeh_try_end@IMGREL
    .long seh_noeh_finally@IMGREL
    .long 0
    .long 0x20 | 0x02
.text
.seh_endproc

.globl gs_frame_reg
.seh_proc gs_frame_reg
.seh_handler __GSHandlerCheck, @except, @unwind
gs_frame_reg:
    pushq %rbp
    .seh_pushreg %rbp
    subq $0x50, %rsp
    .seh_stackalloc 0x50
    leaq 0x30(%rsp), %rbp
    .seh_setframe %rbp, 0x30
    .seh_endprologue
    movq __security_cookie(%rip), %rax
    xorq %rbp, %rax
    movq %rax, 0x10(%rbp)
    testl %ecx, %ecx
    jz .Lfp_raise
    xorq $0x1234567, 0x10(%rbp)
.Lfp_raise:
    movl $0xE0001234, %ecx
    xorl %edx, %edx
    xorl %r8d, %r8d
    xorl %r9d, %r9d
    callq RaiseException
    movq 0x10(%rbp), %rcx
    xorq %rbp, %rcx
    callq __security_check_cookie
    addq $0x50, %rsp
    popq %rbp
    retq
.seh_handlerdata
    .long 0x40
.text
.seh_endproc

.globl gs_aligned_frame
.seh_proc gs_aligned_frame
.seh_handler __GSHandlerCheck, @except, @unwind
gs_aligned_frame:
    pushq %rbp
    .seh_pushreg %rbp
    subq $0xc0, %rsp
    .seh_stackalloc 0xc0
    .seh_endprologue
    leaq 0x40(%rsp), %rbp
    andq $-64, %rbp
    movq __security_cookie(%rip), %rax
    xorq %rsp, %rax
    movq %rax, 0x20(%rbp)
    testl %ecx, %ecx
    jz .Lal_raise
    xorq $0x1234567, 0x20(%rbp)
.Lal_raise:
    movl $0xE0001234, %ecx
    xorl %edx, %edx
    xorl %r8d, %r8d
    xorl %r9d, %r9d
    callq RaiseException
    movq 0x20(%rbp), %rcx
    xorq %rsp, %rcx
    callq __security_check_cookie
    addq $0xc0, %rsp
    popq %rbp
    retq
.seh_handlerdata
    .long 0x20 | 0x04
    .long 0x40
    .long 64
.text
.seh_endproc

.globl seh_noexcept_escape
.seh_proc seh_noexcept_escape
.seh_handler __GSHandlerCheck_SEH_noexcept, @except, @unwind
seh_noexcept_escape:
    subq $0x38, %rsp
    .seh_stackalloc 0x38
    .seh_endprologue
    movq __security_cookie(%rip), %rax
    xorq %rsp, %rax
    movq %rax, 0x20(%rsp)
    movl $0xE06D7363, %ecx
    xorl %edx, %edx
    xorl %r8d, %r8d
    xorl %r9d, %r9d
    callq RaiseException
    nop
    addq $0x38, %rsp
    retq
.seh_handlerdata
    .long 0
    .long 0x20 | 0x01
.text
.seh_endproc
"#,
    )
    .unwrap();

    // Для win-arm64 проверяем компоновку clang `/GS` (`__security_check_cookie`), `__try/__except`,
    // `__GSHandlerCheck`, `__GSHandlerCheck_SEH` и `__GSHandlerCheck_SEH_noexcept`.
    let arm64_c_src = native_dir.join("gs_clang_arm64.c");
    fs::write(
        &arm64_c_src,
        r#"#include <stdint.h>
void __stdcall RaiseException(uint32_t code, uint32_t flags, uint32_t nargs, const uintptr_t *args);
extern int __GSHandlerCheck(void *exc, void *frame, void *ctx, void *disp);
extern int __GSHandlerCheck_SEH(void *exc, void *frame, void *ctx, void *disp);
extern int __GSHandlerCheck_SEH_noexcept(void *exc, void *frame, void *ctx, void *disp);

__attribute__((noinline)) void touch_arm64(volatile char *buf) { buf[0] = 42; }

int probe_run_case(int which) {
    volatile char buf[32];
    touch_arm64(buf);
    if (which == 0) {
        __try {
            RaiseException(0xE0005678u, 0, 0, 0);
        } __except (1) {
            return (int)buf[0]
                + (__GSHandlerCheck != 0)
                + (__GSHandlerCheck_SEH != 0)
                + (__GSHandlerCheck_SEH_noexcept != 0);
        }
    }
    return (int)buf[0];
}
"#,
    )
    .unwrap();

    let project = tmp.path().join("win-seh-app");
    fs::create_dir_all(&project).unwrap();
    fs::write(
        project.join("WinSehProbe.csproj"),
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n\
           <PropertyGroup>\n\
             <OutputType>Exe</OutputType>\n\
             <TargetFramework>net10.0</TargetFramework>\n\
             <PublishAot>true</PublishAot>\n\
             <InvariantGlobalization>true</InvariantGlobalization>\n\
           </PropertyGroup>\n\
           <ItemGroup>\n\
             <DirectPInvoke Include=\"sehprobe\" />\n\
             <NativeLibrary Include=\"$(ProbeLibPath)\" Condition=\"'$(ProbeLibPath)' != ''\" />\n\
           </ItemGroup>\n\
         </Project>\n",
    )
    .unwrap();
    fs::write(
        project.join("Program.cs"),
        "using System;\n\
         using System.Runtime.InteropServices;\n\
         [DllImport(\"sehprobe\")]\n\
         static extern int probe_run_case(int which);\n\
         int which = args.Length > 0 ? int.Parse(args[0]) : 0;\n\
         Console.WriteLine($\"case={which} result={probe_run_case(which)}\");\n",
    )
    .unwrap();

    let mut x64_exe = None;
    for (rid, triple, machine) in [
        ("win-x64", "x86_64-windows-msvc", 0x8664u16),
        ("win-arm64", "aarch64-windows-msvc", 0xAA64u16),
    ] {
        let lib = native_dir.join(format!("sehprobe-{rid}.lib"));
        let mut objs = Vec::new();
        if rid == "win-x64" {
            let c_obj = native_dir.join("gs_clang_x64.obj");
            let s_obj = native_dir.join("gs_msvc_x64.obj");
            let cc = Command::new(&zig_path)
                .args([
                    "cc",
                    "-target",
                    triple,
                    "-fms-extensions",
                    "-fstack-protector-strong",
                    "-O2",
                    "-c",
                ])
                .arg(&x64_c_src)
                .arg("-o")
                .arg(&c_obj)
                .output()
                .unwrap();
            assert!(
                cc.status.success(),
                "zig cc x64 /GS + SEH failed:\n{}",
                format_output(&cc)
            );
            let asm = Command::new(&zig_path)
                .args(["cc", "-target", triple, "-c"])
                .arg(&x64_s_src)
                .arg("-o")
                .arg(&s_obj)
                .output()
                .unwrap();
            assert!(
                asm.status.success(),
                "zig cc x64 SEH asm failed:\n{}",
                format_output(&asm)
            );
            objs.push(c_obj);
            objs.push(s_obj);
        } else {
            let c_obj = native_dir.join("gs_clang_arm64.obj");
            let cc = Command::new(&zig_path)
                .args([
                    "cc",
                    "-target",
                    triple,
                    "-fms-extensions",
                    "-fstack-protector-strong",
                    "-O2",
                    "-c",
                ])
                .arg(&arm64_c_src)
                .arg("-o")
                .arg(&c_obj)
                .output()
                .unwrap();
            assert!(
                cc.status.success(),
                "zig cc arm64 /GS + SEH failed:\n{}",
                format_output(&cc)
            );
            objs.push(c_obj);
        }

        let ar = Command::new(&zig_path)
            .args(["ar", "rcs"])
            .arg(&lib)
            .args(&objs)
            .output()
            .unwrap();
        assert!(
            ar.status.success(),
            "zig ar for {rid} sehprobe failed:\n{}",
            format_output(&ar)
        );

        let out_dir = tmp.path().join(format!("out-{rid}"));
        let lib_arg = format!("-p:ProbeLibPath={}", lib.display());
        let pub_res = run_publish_args(
            &dotnet,
            &project,
            &home,
            &path_env,
            rid,
            &out_dir,
            &[&lib_arg],
            &[("SFAH_PUBLISH", "off"), ("SFAH_ZIG", zig_str)],
        );
        assert!(
            pub_res.status.success(),
            "cross-publish with /GS + SEH -> {rid} failed:\n{}",
            format_output(&pub_res)
        );
        let exe = out_dir.join("WinSehProbe.exe");
        assert_pe64(&exe, machine, &format!("win-seh-{rid}"));
        if rid == "win-x64" {
            x64_exe = Some(exe);
        }
    }

    if let (Some(wine64), Some(exe)) = (find_wine64(), x64_exe) {
        let wine_prefix = env::var_os("HOME")
            .map(|h| PathBuf::from(h).join(".wine64"))
            .filter(|p| p.is_dir())
            .unwrap_or_else(|| tmp.path().join("wine64-prefix"));
        let run_wine = |case_id: &str| {
            Command::new(&wine64)
                .arg(&exe)
                .arg(case_id)
                .env("WINEPREFIX", &wine_prefix)
                .env("WINEARCH", "win64")
                .env("WINEDEBUG", "-all")
                .env("DISPLAY", "")
                .output()
                .unwrap()
        };

        // Положительные случаи: валидная канарейка, перехват __except, пропуск EHANDLER=0 + запуск __finally (UHANDLER=1),
        // FrameRegister != 0 и HasAlignment=1.
        for (case_id, expected) in [
            ("0", "case=0 result=202"),
            ("1", "case=1 result=42"),
            ("3", "case=3 result=101"),
            ("5", "case=5 result=212"),
            ("6", "case=6 result=202"),
            ("8", "case=8 result=202"),
        ] {
            let out = run_wine(case_id);
            let text = String::from_utf8_lossy(&out.stdout).replace("\r\n", "\n");
            assert!(
                out.status.success() && text.trim() == expected,
                "wine64 /GS+SEH case {case_id} expected {expected:?}, got:\n{}",
                format_output(&out)
            );
        }

        // Отрицательные случаи: порча канарейки (clang /GS, __GSHandlerCheck_SEH, FrameRegister != 0, HasAlignment=1)
        // и неперехваченное C++ исключение в __GSHandlerCheck_SEH_noexcept должны аварийно завершать процесс.
        for case_id in ["2", "4", "7", "9", "10"] {
            let out = run_wine(case_id);
            assert!(
                !out.status.success(),
                "wine64 /GS+SEH corrupted/noexcept case {case_id} must terminate process, but exited 0:\n{}",
                format_output(&out)
            );
        }
    } else {
        eprintln!("SKIPPED wine64 execution of win-x64 /GS + SEH binary: wine64 not installed");
    }
}

fn wait_for_publish_store(home: &Path) {
    let deadline = Instant::now() + Duration::from_secs(30);
    let roots = home.join("cache/publish/roots");
    while Instant::now() < deadline {
        let mut locked = false;
        if let Ok(entries) = fs::read_dir(&roots) {
            for entry in entries.flatten() {
                let p = entry.path();
                if p.extension().is_some_and(|e| e == "lock")
                    && let Ok(file) = fs::OpenOptions::new().read(true).write(true).open(&p)
                    && file.try_lock().is_err()
                {
                    locked = true;
                }
            }
        }
        if !locked && roots.is_dir() {
            // Убеждаемся, что запись в хранилище хотя бы появилась.
            if fs::read_dir(&roots).is_ok_and(|mut it| it.next().is_some()) {
                return;
            }
        }
        thread::sleep(Duration::from_millis(50));
    }
}
