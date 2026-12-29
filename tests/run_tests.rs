//! `sfah test` на примере из `tests/outputs`: коды выхода, повтор сборки без MSBuild и отказы от него. Нужен `artifacts/dist` (`mise run build`).
//! Содержимое файлов после случайных правок сверяет с чистой сборкой `scripts/test-outputs.cs`.

mod common;

use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;

use tempfile::TempDir;

const ERRORS: i32 = 1;
const COULD_NOT_RUN: i32 = 2;
const TESTS_FAILED: i32 = 3;
const RUNNING: i32 = 4;

/// Репозиторий git с примером, своя домашняя папка и свой демон.
struct Bench {
    temp: TempDir,
}

impl Drop for Bench {
    fn drop(&mut self) {
        let _ = self
            .command(common::dist_program(), &self.root())
            .arg("stop")
            .output();
    }
}

impl Bench {
    fn new() -> Self {
        let temp = tempfile::Builder::new()
            .prefix("sfah run ")
            .tempdir()
            .unwrap();
        fs::create_dir(temp.path().join("user")).unwrap();
        let bench = Self { temp };
        let source = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/outputs");
        copy(&source, &bench.root());
        bench.write(
            "global.json",
            r#"{ "sdk": { "version": "11.0.100", "rollForward": "disable" } }"#,
        );
        bench.write(".gitignore", "bin/\nobj/\n");
        bench.git(&["init", "-q"]);
        bench.git(&["add", "-A"]);
        bench.git(&["commit", "-q", "-m", "sample"]);
        bench
    }

    fn root(&self) -> PathBuf {
        common::real(self.temp.path()).join("tree")
    }

    fn command(&self, program: impl AsRef<std::ffi::OsStr>, cwd: &Path) -> Command {
        let home = common::real(self.temp.path()).join("user");
        let mut command = Command::new(program);
        command
            .current_dir(cwd)
            .env("HOME", &home)
            .env("USERPROFILE", &home)
            .env("XDG_DATA_HOME", home.join(".local/share"))
            .env("MSBUILDDISABLENODEREUSE", "1")
            .env_remove("BASH_DEFAULT_TIMEOUT_MS")
            .env("SFAH_HOME", common::real(self.temp.path()).join("sfah"));
        command
    }

    fn git(&self, args: &[&str]) {
        let output = self
            .command("git", &self.root())
            .args(["-c", "user.name=t", "-c", "user.email=t@example.com"])
            .args(args)
            .output()
            .unwrap();
        assert!(output.status.success(), "{args:?}");
    }

    fn write(&self, name: &str, text: &str) {
        fs::write(self.root().join(name), text).unwrap();
    }

    fn replace(&self, name: &str, from: &str, to: &str) {
        let old = fs::read_to_string(self.root().join(name)).unwrap();
        assert!(old.contains(from), "{name}: {from}");
        self.write(name, &old.replace(from, to));
    }

    fn test(&self, args: &[&str]) -> Answer {
        self.test_in(&self.root(), args)
    }

    fn test_in(&self, root: &Path, args: &[&str]) -> Answer {
        let output = self
            .command(common::dist_program(), root)
            .arg("test")
            .args(args)
            .output()
            .expect("сначала mise run build");
        let text = String::from_utf8_lossy(&output.stdout).into_owned()
            + &String::from_utf8_lossy(&output.stderr);
        Answer {
            code: output.status.code().unwrap(),
            text,
        }
    }
}

struct Answer {
    code: i32,
    text: String,
}

impl Answer {
    /// Ответ получен, и MSBuild для него звали или нет.
    #[track_caller]
    fn expect(&self, code: i32, by_msbuild: bool) -> &Self {
        assert_eq!(self.code, code, "{}", self.text);
        let called = self.text.contains("building with dotnet build");
        assert_eq!(called, by_msbuild, "{}", self.text);
        self
    }

    #[track_caller]
    fn says(&self, part: &str) -> &Self {
        assert!(self.text.contains(part), "нет «{part}»:\n{}", self.text);
        self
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
fn edits_are_tested_without_msbuild_and_exit_codes_differ() {
    let bench = Bench::new();
    bench
        .test(&["XTests"])
        .expect(0, true)
        .says("Passed:     5");
    bench.test(&["XTests"]).expect(0, false);

    bench.replace("Core/Rates.cs", "\"large\"", "\"huge\"");
    bench.test(&["XTests"]).expect(TESTS_FAILED, false);
    bench.replace("Core/Rates.cs", "\"huge\"", "\"large\"");
    bench.test(&["XTests"]).expect(0, false);

    bench.replace("Core/Rates.cs", "\"large\"", "missing");
    bench
        .test(&["XTests"])
        .expect(ERRORS, false)
        .says("error CS0103")
        .says("the tests did not run");
    bench.replace("Core/Rates.cs", "missing", "\"large\"");

    bench
        .test(&["XTests", "--filter", "FullyQualifiedName~AddsPages"])
        .expect(0, false)
        .says("Passed:     1");
    bench
        .test(&["XTests", "--filter", "FullyQualifiedName~Nothing"])
        .expect(COULD_NOT_RUN, false);
}

/// Ответ анализаторов сохранён, поэтому сборка идёт без них, а повторяется только то, чего касается правка. Ошибка всё равно находится.
#[test]
fn analyzers_repeat_only_the_edit_and_still_stop_the_tests() {
    let bench = Bench::new();
    let trace = common::real(bench.temp.path()).join("trace.tsv");
    let test = || {
        fs::write(&trace, "").unwrap();
        let output = bench
            .command(common::dist_program(), &bench.root())
            .env("SFAH_TRACE", &trace)
            .env("SFAH_VERIFY_INCREMENTAL", "1")
            .args(["test", "XTests"])
            .output()
            .unwrap();
        let text = String::from_utf8_lossy(&output.stdout).into_owned()
            + &String::from_utf8_lossy(&output.stderr);
        let answer = Answer {
            code: output.status.code().unwrap(),
            text,
        };
        let repeated = fs::read_to_string(&trace)
            .unwrap()
            .lines()
            .any(|line| line.starts_with("redone\t") && line.contains("Core.dll\t"));
        (answer, repeated)
    };
    bench.write(
        ".editorconfig",
        "root = true\n[Core/*.cs]\ndotnet_diagnostic.CA1822.severity = error\n",
    );
    bench.write(
        "Core/Analyzed.cs",
        "namespace Core;\npublic class Analyzed\n{\n    private readonly int _own = 1;\n    public int Other() => _own;\n    public int Value()\n    {\n        return _own;\n    }\n}\n",
    );
    test().0.expect(0, true);
    bench.replace("Core/Analyzed.cs", "return _own;", "return _own + 1;");
    test().0.expect(0, false);
    bench.replace("Core/Analyzed.cs", "return _own + 1;", "return _own + 2;");
    let (answer, repeated) = test();
    answer.expect(0, false).says("Passed:     5");
    assert!(repeated, "анализаторы повторены целиком");

    bench.replace("Core/Analyzed.cs", "return _own + 2;", "return 3;");
    let (answer, repeated) = test();
    answer
        .expect(ERRORS, false)
        .says("Core/Analyzed.cs(6,16): error CA1822");
    assert!(repeated, "анализаторы повторены целиком");
    bench.replace("Core/Analyzed.cs", "return 3;", "return _own + 3;");
    test().0.expect(0, false).says("Passed:     5");
}

#[test]
fn new_file_is_compiled_and_a_changed_project_goes_to_msbuild() {
    let bench = Bench::new();
    bench.test(&["XTests"]).expect(0, true);
    bench.write(
        "XTests/Added.cs",
        "namespace XTests; public class Added { [Fact] public void Fails() => Assert.True(false); }",
    );
    bench
        .test(&["XTests"])
        .expect(TESTS_FAILED, false)
        .says("Added.Fails");
    fs::remove_file(bench.root().join("XTests/Added.cs")).unwrap();
    bench.test(&["XTests"]).expect(0, false);

    bench.write(
        "Core/Core.csproj",
        r#"<Project Sdk="Microsoft.NET.Sdk"><!-- changed --></Project>"#,
    );
    bench
        .test(&["XTests"])
        .expect(0, true)
        .says("Core.csproj was changed");
    bench.test(&["XTests"]).expect(0, false);
}

#[test]
fn step_after_the_compiler_always_goes_to_msbuild() {
    let bench = Bench::new();
    let command = if cfg!(windows) {
        "echo x &gt;&gt; &quot;@(IntermediateAssembly->'%(FullPath)')&quot;"
    } else {
        "printf x &gt;&gt; &quot;@(IntermediateAssembly->'%(FullPath)')&quot;"
    };
    bench.write(
        "Core/Core.csproj",
        &format!(r#"<Project Sdk="Microsoft.NET.Sdk"><Target Name="Weave" AfterTargets="CoreCompile"><Exec Command="{command}" /></Target></Project>"#),
    );
    for _ in 0..2 {
        bench
            .test(&["NTests"])
            .expect(0, true)
            .says("a step after the compiler changed");
    }
}

#[test]
fn deadline_is_not_a_result_and_the_next_call_picks_the_run_up() {
    let bench = Bench::new();
    bench.write(
        "XTests/Slow.cs",
        "namespace XTests; public class Slow { [Fact] public void Sleeps() => System.Threading.Thread.Sleep(5000); }",
    );
    bench.test(&["XTests"]).expect(0, true);
    bench
        .test(&["XTests", "--deadline", "3"])
        .expect(RUNNING, false)
        .says("This is not a result");
    // Правка во время прогона: прежние тесты ничего не говорят о новом коде.
    bench.replace("Core/Rates.cs", "\"large\"", "\"huge\"");
    bench.test(&["XTests"]).expect(TESTS_FAILED, false);
    bench.replace("Core/Rates.cs", "\"huge\"", "\"large\"");
    bench
        .test(&["XTests", "--deadline", "3"])
        .expect(RUNNING, false);
    bench
        .test(&["XTests"])
        .expect(0, false)
        .says("Passed:     6");
}

/// Тесты, которые не запускались, не должны выглядеть прошедшими сейчас: непоказанный ответ говорит, когда он получен, а с другим окружением
/// его нет вовсе.
#[test]
fn unseen_answer_says_when_the_tests_ran() {
    let bench = Bench::new();
    let runs = common::real(bench.temp.path()).join("runs");
    bench.write(
        "XTests/Slow.cs",
        &format!(
            "namespace XTests; public class Slow {{ [Fact] public void Sleeps() {{ System.IO.File.AppendAllText(@\"{}\", \"x\"); System.Threading.Thread.Sleep(5000); }} }}",
            runs.display()
        ),
    );
    let count = || fs::read_to_string(&runs).unwrap_or_default().len();
    bench.test(&["XTests"]).expect(0, true);
    assert_eq!(count(), 1);
    let leave = || {
        bench
            .test(&["XTests", "--deadline", "3"])
            .expect(RUNNING, false);
        let jobs = common::real(bench.temp.path()).join("sfah/tests");
        let began = std::time::Instant::now();
        while !fs::read_dir(&jobs)
            .unwrap()
            .all(|job| job.unwrap().path().join("outcome.json").exists())
        {
            assert!(began.elapsed().as_secs() < 60);
            std::thread::sleep(std::time::Duration::from_millis(50));
        }
    };
    leave();
    assert_eq!(count(), 2);
    bench
        .test(&["XTests"])
        .expect(0, false)
        .says("the tests did not run again")
        .says("Passed:     6");
    assert_eq!(count(), 2);
    // Ответ показан: такая же команда — новый запуск.
    let fresh = bench.test(&["XTests"]);
    fresh.expect(0, false);
    assert!(!fresh.text.contains("did not run again"), "{}", fresh.text);
    assert_eq!(count(), 3);
    leave();
    assert_eq!(count(), 4);
    let output = bench
        .command(common::dist_program(), &bench.root())
        .args(["test", "XTests"])
        .env("DATABASE", "another")
        .output()
        .unwrap();
    let text = String::from_utf8_lossy(&output.stdout);
    assert!(output.status.success(), "{text}");
    assert!(!text.contains("did not run again"), "{text}");
    assert_eq!(count(), 5);
}

/// Проверка внутри сборки не оставляет файлов, и запись сборки её молча пропустила бы.
#[test]
fn check_during_the_build_runs_every_time() {
    let bench = Bench::new();
    let runs = common::real(bench.temp.path()).join("runs");
    bench.write(
        "Core/Core.csproj",
        &format!(
            r#"<Project Sdk="Microsoft.NET.Sdk"><Target Name="Check" AfterTargets="Build"><Exec Command="echo x&gt;&gt;&quot;{}&quot;" /></Target></Project>"#,
            runs.display()
        ),
    );
    for number in 1..3 {
        bench.test(&["NTests"]).expect(0, true);
        let text = fs::read_to_string(&runs).unwrap();
        assert_eq!(text.lines().count(), number);
    }
}

#[test]
fn platform_application_gets_its_launch_profile() {
    let bench = Bench::new();
    bench.write(
        "global.json",
        r#"{ "sdk": { "version": "11.0.100", "rollForward": "disable" }, "test": { "runner": "Microsoft.Testing.Platform" } }"#,
    );
    fs::create_dir(bench.root().join("PTests/Properties")).unwrap();
    bench.write(
        "PTests/Properties/launchSettings.json",
        r#"{ "profiles": { "PTests": { "commandName": "Project", "environmentVariables": { "SHELF": "from profile" } } } }"#,
    );
    bench.write(
        "PTests/Profile.cs",
        "namespace PTests; [TestClass] public class Profile { [TestMethod] public void IsUsed() => Assert.AreEqual(\"from profile\", Environment.GetEnvironmentVariable(\"SHELF\")); }",
    );
    bench.test(&["PTests"]).expect(0, true);
    bench.test(&["PTests"]).expect(0, false);
}

/// xUnit v3 без аргументов dotnet test запускает свой исполнитель: у того другие параметры и коды выхода.
#[test]
fn application_that_looks_for_its_caller_is_started_by_dotnet_test() {
    let bench = Bench::new();
    bench.write(
        "global.json",
        r#"{ "sdk": { "version": "11.0.100", "rollForward": "disable" }, "test": { "runner": "Microsoft.Testing.Platform" } }"#,
    );
    fs::create_dir(bench.root().join("VTests")).unwrap();
    bench.write(
        "VTests/VTests.csproj",
        r#"<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup><PackageReference Include="xunit.v3.mtp-v2" Version="3.2.2" /></ItemGroup></Project>"#,
    );
    let test = |expected: i32| {
        bench.write(
            "VTests/Sum.cs",
            &format!("namespace VTests; public class Sum {{ [Xunit.Fact] public void IsRight() => Xunit.Assert.Equal({expected}, 1 + 1); }}"),
        );
    };
    test(2);
    bench.test(&["VTests"]).expect(0, true);
    test(3);
    bench.test(&["VTests"]).expect(TESTS_FAILED, false);
    bench
        .test(&["VTests", "--", "--filter-class", "VTests.None"])
        .expect(COULD_NOT_RUN, false);
}

/// Цель пакета кладёт копии среди исходников, как переводы у Orchard Core. Пока сборка их не сделала, это не правка исходников.
#[test]
fn deleted_outputs_come_back_without_msbuild() {
    let bench = Bench::new();
    fs::create_dir(bench.root().join("shared")).unwrap();
    bench.write("shared/hello.txt", "hello");
    bench.write(".gitignore", "bin/\nobj/\nPlaced/\n");
    let project = bench.root().join("Core/Core.csproj");
    let text = fs::read_to_string(&project).unwrap();
    let target = r#"<Target Name="Place" BeforeTargets="BeforeBuild"><Copy SourceFiles="../shared/hello.txt" DestinationFolder="Placed" SkipUnchangedFiles="true" /></Target></Project>"#;
    assert!(text.contains("<Project ") && !text.contains("Name=\"Place\""));
    fs::write(
        &project,
        if text.contains("</Project>") {
            text.replace("</Project>", target)
        } else {
            text.replace("/>", &format!(">{target}"))
        },
    )
    .unwrap();
    // Файлы генераторов компилятор пишет на диск сам, поэтому такой результат из кэша брать нельзя.
    bench.replace(
        "NTests/NTests.csproj",
        "</Project>",
        "<PropertyGroup><EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles></PropertyGroup></Project>",
    );
    bench.write(
        "NTests/Digits.cs",
        "using System.Text.RegularExpressions; namespace NTests; public static partial class Digits { [GeneratedRegex(\"[0-9]+\")] public static partial Regex All(); }",
    );
    bench.git(&["add", "-A"]);
    bench.git(&["commit", "-q", "-m", "place"]);

    bench.test(&["NTests"]).expect(0, true);
    bench.test(&["PTests"]).expect(0, true);
    let built = outputs(&bench.root());
    assert!(built.keys().any(|name| name.ends_with("Placed/hello.txt")));
    assert!(
        built
            .keys()
            .any(|name| name.ends_with("RegexGenerator.g.cs"))
    );
    bench.git(&["clean", "-xdfq"]);
    assert!(outputs(&bench.root()).is_empty());
    bench.test(&["NTests"]).expect(0, false);
    bench.test(&["PTests"]).expect(0, false);
    let again = outputs(&bench.root());
    assert!(built.keys().eq(again.keys()));
    for (name, content) in &built {
        assert!(again[name] == *content, "{name}");
    }

    // Файл, который лежал до записанной сборки, MSBuild видел среди исходников, поэтому о его удалении спрашивают MSBuild.
    let text = fs::read_to_string(&project).unwrap();
    fs::write(
        &project,
        text.replace("</Project>", "<!-- new --></Project>"),
    )
    .unwrap();
    bench.test(&["NTests"]).expect(0, true);
    bench.test(&["NTests"]).expect(0, false);
    fs::remove_file(bench.root().join("Core/Placed/hello.txt")).unwrap();
    bench.test(&["NTests"]).expect(0, true);
}

/// Worktree внутри репозитория: MSBuild берёт ещё и `.editorconfig` из папок над ним. Запись сборки самого репозитория о нём не знает,
/// и без проверки ответ был бы зелёным там, где `dotnet build` красная.
#[test]
fn worktree_inside_a_repository_is_built_with_the_settings_above_it() {
    let bench = Bench::new();
    bench.write(".editorconfig", "[*.cs]\nindent_size = 4\n");
    bench.write(
        "Core/Unused.cs",
        "namespace Core; public static class Unused { public static void Run() { int unused = 0; } }",
    );
    bench.git(&["add", "-A"]);
    bench.git(&["commit", "-q", "-m", "settings"]);
    bench.test(&["XTests"]).expect(0, true);
    bench.test(&["XTests"]).expect(0, false);
    bench.git(&["worktree", "add", "-q", "--detach", ".trees/inner"]);
    let inner = bench.root().join(".trees/inner");
    bench.write(
        ".editorconfig",
        "[*.cs]\ndotnet_diagnostic.CS0219.severity = error\n",
    );
    bench
        .test_in(&inner, &["XTests"])
        .expect(ERRORS, true)
        .says("error CS0219");
}

/// С `root = true` настройки сверху ни на что не влияют, хотя MSBuild всё равно называет их компилятору. Запись вложенного worktree
/// годится и самому репозиторию: тот же файл не должен попасть в аргументы дважды.
#[test]
fn record_is_shared_with_a_worktree_inside_when_the_settings_above_are_off() {
    let bench = Bench::new();
    bench.write(".editorconfig", "root = true\n");
    bench.git(&["add", "-A"]);
    bench.git(&["commit", "-q", "-m", "settings"]);
    bench.git(&["worktree", "add", "-q", "--detach", ".trees/inner"]);
    let inner = bench.root().join(".trees/inner");
    bench.test_in(&inner, &["XTests"]).expect(0, true);
    bench.test(&["XTests"]).expect(0, false);
}

/// Файлы из bin, файлы генераторов и копии среди исходников, с правами.
fn outputs(root: &Path) -> std::collections::BTreeMap<String, (u32, Vec<u8>)> {
    fn walk(folder: &Path, found: &mut std::collections::BTreeMap<String, (u32, Vec<u8>)>) {
        for entry in fs::read_dir(folder).unwrap() {
            let path = entry.unwrap().path();
            if path.is_dir() {
                walk(&path, found);
            } else {
                let name = path.to_string_lossy().replace('\\', "/");
                if name.contains("/bin/")
                    || name.contains("/Placed/")
                    || name.contains("/generated/")
                {
                    found.insert(name, (mode(&path), fs::read(&path).unwrap()));
                }
            }
        }
    }
    let mut found = std::collections::BTreeMap::new();
    walk(root, &mut found);
    found
}

#[cfg(unix)]
fn mode(path: &Path) -> u32 {
    use std::os::unix::fs::PermissionsExt;
    fs::metadata(path).unwrap().permissions().mode()
}

#[cfg(not(unix))]
fn mode(_: &Path) -> u32 {
    0
}
