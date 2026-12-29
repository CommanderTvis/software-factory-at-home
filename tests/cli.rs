//! Проверки CLI. Первая часть идёт без .NET SDK. Остальным, как и `e2e.rs`, нужен `artifacts/dist` (`mise run build`).

mod common;

use std::ffi::OsStr;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Command, Output};

use tempfile::TempDir;

const SDKS: [(&str, &str); 2] = [("10.0.404", "net10.0"), ("11.0.100", "net11.0")];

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
        // Программы может уже не быть: её удаляет sfah uninstall.
        let _ = self
            .command(&self.program, self.temp.path())
            .arg("stop")
            .output();
    }
}

impl Bench {
    fn new(program: impl Into<PathBuf>) -> Self {
        // Пробел в пути достаётся и SFAH_HOME, и репозиториям.
        let temp = tempfile::Builder::new()
            .prefix("sfah cli ")
            .tempdir()
            .unwrap();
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
        let root = self.sample_for("tree", SDKS[0]);
        fs::write(root.join(".git"), "gitdir: elsewhere").unwrap();
        root
    }

    /// Копия примера вне git.
    fn sample_for(&self, name: &str, (sdk, framework): (&str, &str)) -> PathBuf {
        let root = self.path().join(name);
        copy(&repository().join("tests/sample"), &root);
        fs::write(
            root.join("Directory.Build.props"),
            format!("<Project><PropertyGroup><TargetFramework>{framework}</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>"),
        )
        .unwrap();
        fs::write(
            root.join("global.json"),
            format!(r#"{{"sdk":{{"version":"{sdk}"}}}}"#),
        )
        .unwrap();
        root
    }

    #[cfg(target_os = "linux")]
    fn git(&self, cwd: &Path, args: &[&str]) {
        let output = self
            .command("git", cwd)
            .args(["-c", "user.name=t", "-c", "user.email=t@example.com"])
            .args(args)
            .output()
            .unwrap();
        assert!(output.status.success(), "{args:?}: {}", text(&output));
    }

    /// Собирает папку и отвечает, компилировал ли её демон.
    #[cfg(target_os = "linux")]
    fn builds_through_sfah(&self, root: &Path) -> bool {
        self.sfah(root, &["stop"]);
        let built = self
            .command("dotnet", root)
            .args(["build", "--no-incremental", "-m:1", "-nodeReuse:false"])
            .output()
            .unwrap();
        assert!(built.status.success(), "{}", text(&built));
        let status = self.sfah(root, &["status", "--json"]);
        let answer: serde_json::Value = serde_json::from_slice(&status.stdout).unwrap();
        // Без демона стоковый csc собрал всё: подмену никто не вызывал.
        answer["running"] == true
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
fn help_is_english_with_examples() {
    let bench = Bench::built();
    for command in ["", "check", "verify", "doctor", "status"] {
        let args: Vec<_> = [command, "--help"]
            .into_iter()
            .filter(|a| !a.is_empty())
            .collect();
        let help = stdout(&bench.sfah(&bench.path(), &args));
        assert!(
            help.contains("Usage") && help.contains("Example") && !help.contains('я'),
            "{help}"
        );
    }
}

#[test]
fn status_and_stop_do_not_start_the_daemon() {
    let bench = Bench::built();
    for args in [&["status"][..], &["stop"], &["status"]] {
        let output = bench.sfah(&bench.path(), args);
        assert!(output.status.success() && stdout(&output).contains("not running"));
    }
    let status = bench.sfah(&bench.path(), &["status", "--json"]);
    let answer: serde_json::Value = serde_json::from_slice(&status.stdout).unwrap();
    assert_eq!(answer["running"], false);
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
    assert!(lines[2].contains("1 errors, 1 warnings"), "{lines:?}");
    assert!(lines[3].contains("checked Core.csproj"), "{lines:?}");
    assert_eq!(
        lines[4],
        "repository is not linked: dotnet build uses stock csc; run: sfah link"
    );
    assert_eq!(lines.len(), 5, "{lines:?}");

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
    assert!(stdout(&output).contains("outside the named paths: 3 errors"));
}

/// После сборки MSBuild считает CoreCompile свежим, и проекты выпадали из проверки: она отвечала «no errors».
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
    assert!(stdout(&output).contains("projects 3"), "{}", text(&output));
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
    let root = bench.sample_for("tree", SDKS[0]);
    bench.git(&root, &["init", "-q"]);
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

    assert!(run(&["doctor"], 1).contains("fix: sfah link"));
    assert!(run(&["link"], 0).contains(&*imports.join("sfah.targets").to_string_lossy()));
    assert!(run(&["link"], 0).contains("already linked"));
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
    assert!(run(&["unlink"], 0).contains("was not linked"));
    assert!(imports.join("user.targets").is_file() && !imports.join("sfah.targets").exists());

    fs::write(imports.join("sfah.targets"), "<Project />").unwrap();
    assert!(run(&["link"], 2).contains("next: rename"));
    run(&["unlink"], 2);
    assert_eq!(
        fs::read_to_string(imports.join("sfah.targets")).unwrap(),
        "<Project />"
    );
}

/// Готовая программа несёт свою подмену загрузчика Gradle, и скрипт указывает именно на неё.
#[test]
fn maven_is_connected_from_the_packaged_product() {
    let bench = Bench::dist();
    let home = bench.path().join("gradle home");
    let maven = |action: &str| {
        let mut command = bench.command(&bench.program, &bench.path());
        let command = command.args(["maven", action]);
        let output = command.env("GRADLE_USER_HOME", &home).output().unwrap();
        assert!(output.status.success(), "{action}: {}", text(&output));
        stdout(&output)
    };
    let script = home.join("init.d/sfah-maven.init.gradle");
    assert!(maven("on").contains("sfah-maven.init.gradle"));
    let written = fs::read_to_string(&script).unwrap();
    let start = written.find("new File('").unwrap() + "new File('".len();
    let end = start + written[start..].find("')").unwrap();
    let hook = PathBuf::from(written[start..end].replace("\\\\", "\\"));
    let bytes = fs::read(&hook).unwrap();
    assert!(hook.ends_with("workers/maven/hook.jar") && bytes.starts_with(b"PK"));
    assert!(maven("status").starts_with("on"));
    maven("off");
    assert!(!script.exists() && maven("status").starts_with("off"));
}

/// Подключение одного репозитория: действует на все его worktree и не действует ни на что другое.
#[cfg(target_os = "linux")]
#[test]
fn link_ends_at_the_border_of_the_repository() {
    // У каждого SDK свои демон и папки, поэтому они проверяются одновременно.
    std::thread::scope(|scope| {
        for sdk in SDKS {
            scope.spawn(move || link_one_of_many(sdk));
        }
    });
}

#[cfg(target_os = "linux")]
fn link_one_of_many(sdk: (&str, &str)) {
    let bench = Bench::dist();
    let run = |cwd: &Path, args: &[&str], code: i32| {
        let output = bench.sfah(cwd, args);
        assert_eq!(output.status.code(), Some(code), "{}", text(&output));
        text(&output)
    };
    let create = |name: &str| {
        let root = bench.sample_for(name, sdk);
        fs::write(root.join(".gitignore"), "bin/\nobj/\n").unwrap();
        bench.git(&root, &["init", "-q"]);
        bench.git(&root, &["add", "."]);
        bench.git(&root, &["commit", "-qm", "sample"]);
        root
    };
    let (first, other) = (create("first, 'a' (1)"), create("Other"));
    let outside = bench.sample_for("outside", sdk);

    assert!(run(&first, &["link"], 0).contains("now compiles"));
    assert!(bench.builds_through_sfah(&first));
    assert!(!bench.builds_through_sfah(&other));
    assert!(!bench.builds_through_sfah(&outside));
    let status = bench
        .command("git", &first)
        .args(["status", "--porcelain"])
        .output();
    assert_eq!(text(&status.unwrap()), "");

    // Worktree, созданный после подключения.
    let second = bench.path().join("second tree");
    bench.git(
        &first,
        &["worktree", "add", "-qb", "second", second.to_str().unwrap()],
    );
    assert!(bench.builds_through_sfah(&second));
    run(&second.join("Core"), &["doctor"], 0);
    assert!(run(&second, &["link"], 0).contains("already linked"));

    assert!(run(&other, &["status"], 0).contains("not linked"));
    assert!(run(&other, &["doctor"], 1).contains("fix: sfah link"));
    assert!(run(&outside, &["link"], 2).contains("not in a git repository"));
    assert!(run(&outside, &["doctor"], 1).contains("not in a git repository"));

    run(&other, &["link"], 0);
    assert!(run(&second, &["unlink"], 0).contains("still linked: 1"));
    assert!(!bench.builds_through_sfah(&first));
    assert!(bench.builds_through_sfah(&other));

    // Регистр отличает папки: сосед с похожим именем не подключён.
    let lower = create("other");
    assert!(!bench.builds_through_sfah(&lower));

    // Подключённый репозиторий удалили с диска. С последним отключённым уходит и импорт.
    run(&first, &["link"], 0);
    fs::remove_dir_all(&other).unwrap();
    run(&first, &["unlink"], 0);
    assert!(!bench.path().join("user/.local/share/Microsoft").exists());
    assert!(!bench.path().join("sfah/bin/sfah-csc").exists());
}

#[cfg(target_os = "linux")]
#[test]
fn uninstall_removes_the_program_and_every_link() {
    let mut bench = Bench::dist();
    let root = bench.sample_for("tree", SDKS[0]);
    bench.git(&root, &["init", "-q"]);
    let user = bench.path().join("user");

    // Программу из сборки проекта команда не удаляет.
    let copy_of_dist = common::dist_program();
    let output = bench.sfah(&root, &["uninstall"]);
    assert!(output.status.success(), "{}", text(&output));
    assert!(copy_of_dist.is_file() && text(&output).contains("install.sh did not install it"));

    let program = user.join("programs/sfah");
    copy(
        &copy_of_dist.parent().unwrap().join("../libexec"),
        &program.join("libexec"),
    );
    fs::create_dir(program.join("bin")).unwrap();
    common::install(&copy_of_dist, &program.join("bin/sfah"));
    let link = user.join("bin/sfah");
    fs::create_dir(user.join("bin")).unwrap();
    std::os::unix::fs::symlink(program.join("bin/sfah"), &link).unwrap();
    fs::write(program.join("installed"), format!("{}\n", link.display())).unwrap();
    bench.program = link.clone();
    for args in [&["check"][..], &["link"], &["uninstall"]] {
        let output = bench.sfah(&root, args);
        assert!(output.status.success(), "{}", text(&output));
    }
    assert!(!program.exists() && fs::symlink_metadata(&link).is_err());
    assert!(!bench.path().join("sfah").exists());
    assert!(!user.join(".local/share/Microsoft").exists());
}

/// SFAH_HOME указывает на папку, где уже есть чужое: ни одна команда в ней ничего не меняет.
#[test]
fn a_folder_with_other_files_is_never_the_state_folder() {
    let bench = Bench::built();
    let home = bench.path().join("sfah");
    let foreign =
        ["bin/tool", "cache/data", "logs/log", "run/pid", "tmp/draft"].map(|f| home.join(f));
    for file in &foreign {
        fs::create_dir_all(file.parent().unwrap()).unwrap();
        fs::write(file, "foreign").unwrap();
    }
    for args in [&["uninstall"][..], &["stop"], &["status"], &["uninstall"]] {
        let output = bench.sfah(&home, args);
        assert_eq!(output.status.code(), Some(2), "{}", text(&output));
        assert!(
            text(&output).contains("already holds other files"),
            "{}",
            text(&output)
        );
    }
    assert!(
        foreign
            .iter()
            .all(|file| fs::read_to_string(file).unwrap() == "foreign")
    );
    assert_eq!(fs::read_dir(&home).unwrap().count(), foreign.len());

    // В своей папке чужой файл с другим именем переживает удаление.
    fs::remove_dir_all(&home).unwrap();
    assert!(bench.sfah(bench.temp.path(), &["status"]).status.success());
    fs::write(home.join("notes"), "foreign").unwrap();
    let output = bench.sfah(bench.temp.path(), &["uninstall"]);
    assert!(output.status.success(), "{}", text(&output));
    let left: Vec<_> = fs::read_dir(&home)
        .unwrap()
        .map(|e| e.unwrap().file_name())
        .collect();
    assert_eq!(left, ["notes"]);
}
