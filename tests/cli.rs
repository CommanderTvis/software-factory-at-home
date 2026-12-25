//! Проверки CLI. Первая часть идёт без .NET SDK. Остальным, как и `e2e.rs`, нужен `artifacts/dist` (`mise run build`).

mod common;

use std::ffi::OsStr;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Command, Output};

use tempfile::TempDir;

fn repository() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR"))
}

fn stdout(output: &Output) -> String {
    String::from_utf8_lossy(&output.stdout).into_owned()
}

fn text(output: &Output) -> String {
    stdout(output) + &String::from_utf8_lossy(&output.stderr)
}

/// Отдельные домашняя папка и SFAH_HOME: настройки пользователя тесты не трогают.
struct Bench {
    temp: TempDir,
    program: PathBuf,
}

impl Drop for Bench {
    fn drop(&mut self) {
        let _ = self.sfah(self.temp.path(), &["stop"]);
    }
}

impl Bench {
    fn new(program: impl Into<PathBuf>) -> Self {
        let temp = tempfile::tempdir().unwrap();
        // Без существующей домашней папки dotnet не запускается.
        fs::create_dir(temp.path().join("user")).unwrap();
        Self {
            temp,
            program: program.into(),
        }
    }

    fn built() -> Self {
        Self::new(env!("CARGO_BIN_EXE_sfah"))
    }

    fn dist() -> Self {
        Self::new(common::dist_program())
    }

    fn path(&self) -> PathBuf {
        common::real(self.temp.path())
    }

    fn command(&self, program: impl AsRef<OsStr>, cwd: &Path) -> Command {
        let home = self.path().join("user");
        let mut command = Command::new(program);
        command
            .current_dir(cwd)
            .env("HOME", &home)
            .env("USERPROFILE", &home)
            .env("XDG_DATA_HOME", home.join(".local/share"))
            .env_remove("CLAUDE_CONFIG_DIR")
            .env("SFAH_HOME", self.path().join("sfah"))
            .env("SFAH_MEMORY_MB", "1024")
            .env("SFAH_PARALLEL", "1");
        command
    }

    fn sfah(&self, cwd: &Path, args: &[&str]) -> Output {
        self.command(&self.program, cwd)
            .args(args)
            .output()
            .expect("сначала mise run build")
    }

    /// Копия примера в отдельном worktree.
    fn sample(&self) -> PathBuf {
        let root = self.path().join("tree");
        copy(&repository().join("tests/sample"), &root);
        fs::write(root.join(".git"), "gitdir: elsewhere").unwrap();
        fs::write(
            root.join("Directory.Build.props"),
            "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>",
        )
        .unwrap();
        fs::write(
            root.join("global.json"),
            r#"{"sdk":{"version":"10.0.404"}}"#,
        )
        .unwrap();
        root
    }
}

fn copy(from: &Path, to: &Path) {
    fs::create_dir_all(to).unwrap();
    for entry in fs::read_dir(from).unwrap() {
        let entry = entry.unwrap();
        let name = entry.file_name();
        if name == "obj" || name == "bin" {
            continue;
        }
        if entry.file_type().unwrap().is_dir() {
            copy(&entry.path(), &to.join(name));
        } else {
            fs::copy(entry.path(), to.join(name)).unwrap();
        }
    }
}

#[test]
fn own_failures_have_their_own_exit_code() {
    let bench = Bench::built();
    for args in [&["check", "missing"][..], &["--bogus"], &["check"]] {
        let output = bench.sfah(&bench.path(), args);
        assert_eq!(output.status.code(), Some(2), "{args:?}: {}", text(&output));
    }
    let output = bench.sfah(&bench.path(), &["check", "missing", "--json"]);
    let answer: serde_json::Value = serde_json::from_slice(&output.stdout).unwrap();
    assert_eq!(answer["exitCode"], 2);
    assert!(answer["error"].as_str().unwrap().contains("missing"));
}

#[test]
fn help_is_russian_with_examples() {
    let bench = Bench::built();
    for command in ["", "check", "verify", "doctor", "status"] {
        let args: Vec<_> = [command, "--help"]
            .into_iter()
            .filter(|a| !a.is_empty())
            .collect();
        let help = stdout(&bench.sfah(&bench.path(), &args));
        assert!(
            help.contains("Использование") && help.contains("Пример") && !help.contains("Usage"),
            "{help}"
        );
    }
}

#[test]
fn status_and_stop_do_not_start_the_daemon() {
    let bench = Bench::built();
    for args in [&["status"][..], &["stop"], &["status"]] {
        let output = bench.sfah(&bench.path(), args);
        assert!(output.status.success() && stdout(&output).contains("не запущен"));
    }
    let status = bench.sfah(&bench.path(), &["status", "--json"]);
    let answer: serde_json::Value = serde_json::from_slice(&status.stdout).unwrap();
    assert_eq!(answer["running"], false);
}

#[test]
fn skill_is_installed_once_and_keeps_edits() {
    let bench = Bench::built();
    let home = bench.path().join("user");
    let skills =
        [".claude", ".agents"].map(|base| home.join(base).join("skills/software-factory-at-home"));
    let install = || {
        let output = bench.sfah(&bench.path(), &["install-skill"]);
        assert!(output.status.success(), "{}", text(&output));
        stdout(&output)
    };
    install();
    let source = include_str!("../skills/software-factory-at-home/SKILL.md");
    for skill in &skills {
        assert_eq!(fs::read_to_string(skill.join("SKILL.md")).unwrap(), source);
    }
    assert_eq!(install().matches("уже на месте").count(), 2);

    fs::write(skills[0].join("SKILL.md"), "мои правки").unwrap();
    assert!(install().contains("SKILL.md.bak1"));
    assert_eq!(
        fs::read_to_string(skills[0].join("SKILL.md.bak1")).unwrap(),
        "мои правки"
    );
}

#[test]
fn check_reports_errors_first_with_relative_paths_and_a_cap() {
    let bench = Bench::dist();
    let root = bench.sample();
    fs::write(
        root.join("Core/Many.cs"),
        "#warning раньше по файлу\nclass A { int a = \"\"; int b = \"\"; int c = \"\"; }\n",
    )
    .unwrap();

    let output = bench.sfah(&root.join("Core"), &["check", "--limit", "2"]);
    let lines: Vec<_> = stdout(&output).lines().map(str::to_owned).collect();
    assert_eq!(output.status.code(), Some(1), "{lines:?}");
    assert!(lines[0].starts_with("Many.cs(2,") && lines[0].contains("error CS0029"));
    assert!(lines[2].contains("ошибок 1, предупреждений 1"), "{lines:?}");
    assert!(lines.last().unwrap().contains("проверено Core.csproj"));
    assert_eq!(lines.len(), 4, "{lines:?}");

    let output = bench.sfah(&root, &["check", "--json"]);
    let answer: serde_json::Value = serde_json::from_slice(&output.stdout).unwrap();
    assert_eq!(answer["exitCode"], 1);
    assert_eq!(answer["errors"], 3);
    assert_eq!(
        answer["diagnostics"][0]["file"],
        common::native("Core/Many.cs")
    );
    assert_eq!(answer["diagnostics"][3]["severity"], "warning");

    // Ошибки вне названного пути не показываются, но чистой проверка не становится.
    let output = bench.sfah(&root, &["check", "Core/Core.cs"]);
    assert_eq!(output.status.code(), Some(1), "{}", text(&output));
    assert!(stdout(&output).contains("вне указанных путей: ошибок 3"));
}

/// После сборки MSBuild считает CoreCompile свежим, и проекты выпадали из проверки: она отвечала «ошибок нет».
#[test]
fn check_after_a_build_still_checks_every_project() {
    let bench = Bench::dist();
    let root = bench.sample();
    let built = bench
        .command("dotnet", &root)
        .args(["build", "-nodeReuse:false", "-p:UseSharedCompilation=false"])
        .output()
        .unwrap();
    assert!(built.status.success(), "{}", text(&built));
    let output = bench.sfah(&root, &["check"]);
    assert!(stdout(&output).contains("проектов 3"), "{}", text(&output));
}

#[test]
fn unrestored_packages_are_named_with_the_command() {
    let bench = Bench::dist();
    let root = bench.sample();
    fs::write(
        root.join("App/App.csproj"),
        r#"<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Sfah.No.Such.Package" Version="1.0.0" /></ItemGroup></Project>"#,
    )
    .unwrap();
    let output = bench.sfah(&root.join("App"), &["check"]);
    assert_eq!(output.status.code(), Some(2), "{}", text(&output));
    assert!(stdout(&output).contains("dotnet restore App.csproj"));
}

/// Только Linux: там папку настроек MSBuild определяют HOME и XDG_DATA_HOME, и тест не выходит за временную.
#[cfg(target_os = "linux")]
#[test]
fn link_is_reversible_and_doctor_names_the_reasons() {
    let bench = Bench::dist();
    let root = bench.sample();
    let run = |args: &[&str], code: i32| {
        let output = bench.sfah(&root, args);
        assert_eq!(output.status.code(), Some(code), "{}", text(&output));
        text(&output)
    };
    let imports = bench
        .path()
        .join("user/.local/share/Microsoft/MSBuild/Current/Microsoft.Common.targets/ImportAfter");
    fs::create_dir_all(&imports).unwrap();
    fs::write(imports.join("user.targets"), "<Project />").unwrap();

    assert!(run(&["doctor"], 1).contains("исправить: sfah link"));
    assert!(run(&["link"], 0).contains(&*imports.join("sfah.targets").to_string_lossy()));
    assert!(run(&["link"], 0).contains("уже подключён"));
    run(&["doctor"], 0);

    fs::write(
        root.join("Core/Directory.Build.targets"),
        "<Project><PropertyGroup><CscToolExe>other</CscToolExe></PropertyGroup></Project>",
    )
    .unwrap();
    let report = run(&["doctor"], 1);
    assert!(
        report.contains("Core.csproj") && !report.contains("App.csproj:"),
        "{report}"
    );

    run(&["unlink"], 0);
    assert!(run(&["unlink"], 0).contains("не был подключён"));
    assert!(imports.join("user.targets").is_file() && !imports.join("sfah.targets").exists());

    fs::write(imports.join("sfah.targets"), "<Project />").unwrap();
    run(&["link"], 2);
    run(&["unlink"], 2);
    assert_eq!(
        fs::read_to_string(imports.join("sfah.targets")).unwrap(),
        "<Project />"
    );
}
