//! Сквозные проверки на настоящем .NET SDK. Нужен собранный `artifacts/dist` (`mise run build`), запуск: `mise run test`.
//! Каждый тест проходит для всех поддерживаемых SDK и работает со своим демоном в отдельном SFAH_HOME.

use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Command, Output};

use tempfile::TempDir;

const SDKS: [(&str, &str); 2] = [("10.0.404", "net10.0"), ("11.0.100", "net11.0")];

struct Bench {
    temp: TempDir,
    sdk: &'static str,
    framework: &'static str,
}

impl Drop for Bench {
    fn drop(&mut self) {
        let _ = self.sfah(self.temp.path(), &["stop"]);
    }
}

fn repository() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR"))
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

fn text(output: &Output) -> String {
    String::from_utf8_lossy(&output.stdout).into_owned() + &String::from_utf8_lossy(&output.stderr)
}

impl Bench {
    fn each(test: impl Fn(&Bench)) {
        for (sdk, framework) in SDKS {
            test(&Bench {
                temp: tempfile::tempdir().unwrap(),
                sdk,
                framework,
            });
        }
    }

    /// Новый worktree: только исходники, без obj и bin.
    fn worktree(&self, name: &str) -> PathBuf {
        // Настоящий путь: на macOS временная папка доступна и через символическую ссылку.
        let root = self.temp.path().canonicalize().unwrap().join(name);
        copy(&repository().join("tests/sample"), &root);
        fs::write(root.join(".git"), "gitdir: elsewhere").unwrap();
        fs::write(
            root.join("global.json"),
            format!(r#"{{"sdk":{{"version":"{}"}}}}"#, self.sdk),
        )
        .unwrap();
        let properties = format!(
            "<Project><PropertyGroup><TargetFramework>{}</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>",
            self.framework
        );
        fs::write(root.join("Directory.Build.props"), properties).unwrap();
        root
    }

    fn command(&self, program: impl AsRef<std::ffi::OsStr>, cwd: &Path) -> Command {
        let mut command = Command::new(program);
        command
            .current_dir(cwd)
            .env("SFAH_HOME", self.temp.path().join("home"))
            .env("SFAH_MEMORY_MB", "1024")
            .env("SFAH_PARALLEL", "1");
        command
    }

    fn sfah(&self, cwd: &Path, args: &[&str]) -> Output {
        let program = repository().join("artifacts/dist/bin/sfah");
        self.command(program, cwd)
            .args(args)
            .output()
            .expect("сначала mise run build")
    }

    fn check(&self, cwd: &Path) -> (bool, String) {
        let output = self.sfah(cwd, &["check"]);
        (output.status.success(), text(&output))
    }

    /// Собирает проект через подмену csc. Она подключается параметром сборки, настройки пользователя не меняются.
    fn build(&self, cwd: &Path, workers: Option<&str>) -> Output {
        let shim = self.temp.path().join("shim");
        fs::create_dir_all(&shim).unwrap();
        let link = shim.join("sfah-csc");
        if !link.exists() {
            std::os::unix::fs::symlink(repository().join("artifacts/dist/bin/sfah"), &link)
                .unwrap();
        }
        let targets = shim.join("sfah.targets");
        let content = include_str!("../src/sfah.targets")
            .replace("{directory}", &shim.to_string_lossy())
            .replace("{shim}", "sfah-csc");
        fs::write(&targets, content).unwrap();
        let mut command = self.command("dotnet", cwd);
        command.args([
            "build",
            "-m:1",
            "-nodeReuse:false",
            &format!("-p:CustomAfterMicrosoftCommonTargets={}", targets.display()),
        ]);
        if let Some(workers) = workers {
            command.env("SFAH_WORKERS", workers);
        }
        command.output().unwrap()
    }

    fn stock_build(&self, cwd: &Path) -> Output {
        self.command("dotnet", cwd)
            .args([
                "build",
                "-m:1",
                "-nodeReuse:false",
                "-p:UseSharedCompilation=false",
            ])
            .output()
            .unwrap()
    }

    fn assembly(&self, root: &Path, project: &str, extension: &str) -> Vec<u8> {
        fs::read(
            root.join(project)
                .join("bin/Debug")
                .join(self.framework)
                .join(format!("{project}.{extension}")),
        )
        .unwrap()
    }
}

fn replace(path: &Path, from: &str, to: &str) {
    let content = fs::read_to_string(path).unwrap();
    assert!(content.contains(from), "{from} нет в {}", path.display());
    fs::write(path, content.replace(from, to)).unwrap();
}

#[test]
fn new_worktree_is_checked_from_cache() {
    Bench::each(|bench| {
        let (ok, output) = bench.check(&bench.worktree("first"));
        assert!(ok && output.contains("проектов 3, из кэша 0"), "{output}");
        let (ok, output) = bench.check(&bench.worktree("second"));
        assert!(ok && output.contains("проектов 3, из кэша 3"), "{output}");
    });
}

/// Генератор создаёт file-тип, а в его имени хеш пути. Правка, не меняющая API, всё равно не должна доходить до зависимых.
#[test]
fn edit_without_api_change_leaves_dependents_cached() {
    Bench::each(|bench| {
        assert!(bench.check(&bench.worktree("first")).0);
        let root = bench.worktree("second");
        replace(&root.join("Core/Core.cs"), "hi {who}", "hello {who}");
        let (ok, output) = bench.check(&root);
        assert!(ok && output.contains("проектов 3, из кэша 2"), "{output}");
        assert!(!output.contains("CS0414"), "{output}");
    });
}

#[test]
fn errors_name_files_of_their_own_worktree_and_disappear_after_fix() {
    Bench::each(|bench| {
        let (clean, broken) = (bench.worktree("clean"), bench.worktree("broken"));
        assert!(bench.check(&clean).0);

        replace(&broken.join("Core/Core.cs"), "Hello", "Hallo");
        let (ok, output) = bench.check(&broken);
        assert!(!ok && output.contains("error CS0117"), "{output}");
        // Путь от текущей папки, то есть внутри этого worktree.
        assert!(
            output.contains("App/Program.cs(") && !output.contains(&*broken.to_string_lossy()),
            "{output}"
        );
        assert!(bench.check(&clean).0, "ошибка из соседнего worktree");

        replace(&broken.join("Core/Core.cs"), "Hallo", "Hello");
        let (ok, output) = bench.check(&broken);
        assert!(ok, "{output}");
    });
}

#[test]
fn generator_from_the_same_solution_is_rebuilt() {
    Bench::each(|bench| {
        let root = bench.worktree("tree");
        assert!(bench.check(&root).0);
        replace(&root.join("Gen/Gen.cs"), "int Value = 42", "int Other = 42");
        let (ok, output) = bench.check(&root);
        assert!(!ok && output.contains("CS0117"), "{output}");
    });
}

#[test]
fn new_file_and_project_change_update_the_plan() {
    Bench::each(|bench| {
        let root = bench.worktree("tree");
        assert!(bench.check(&root).0);
        fs::write(
            root.join("Core/Extra.cs"),
            "namespace Core; public static class Extra { public static int X => \"\"; }",
        )
        .unwrap();
        let (ok, output) = bench.check(&root);
        assert!(
            !ok && output.contains("Extra.cs") && output.contains("CS0029"),
            "{output}"
        );
        fs::remove_file(root.join("Core/Extra.cs")).unwrap();
        replace(
            &root.join("App/App.csproj"),
            "<OutputType>Exe</OutputType>",
            "<OutputType>Exe</OutputType><ImplicitUsings>disable</ImplicitUsings>",
        );
        let (ok, output) = bench.check(&root);
        assert!(!ok && output.contains("CS0103"), "{output}");
    });
}

#[test]
fn single_project_is_checked_with_its_references() {
    Bench::each(|bench| {
        let (ok, output) = bench.check(&bench.worktree("tree").join("App"));
        assert!(ok && output.contains("проектов 3"), "{output}");
    });
}

#[test]
fn build_is_byte_identical_to_stock_and_notices_resources() {
    Bench::each(|bench| {
        let root = bench.worktree("tree");
        let output = bench.build(&root, None);
        assert!(output.status.success(), "{}", text(&output));
        let status = text(&bench.sfah(&root, &["status"]));
        assert!(
            status.contains("roslyn-"),
            "сборка прошла мимо демона: {status}"
        );
        let ours: Vec<_> = ["dll", "pdb"]
            .map(|extension| bench.assembly(&root, "Core", extension))
            .into();

        fs::remove_dir_all(&root).unwrap();
        assert!(bench.stock_build(&bench.worktree("tree")).status.success());
        let stock: Vec<_> = ["dll", "pdb"]
            .map(|extension| bench.assembly(&root, "Core", extension))
            .into();
        assert!(ours == stock, "сборки различаются");

        fs::write(root.join("Core/message.txt"), "другой ресурс\n").unwrap();
        assert!(bench.build(&root, None).status.success());
        assert!(
            bench.assembly(&root, "Core", "dll") != stock[0],
            "изменение ресурса не замечено"
        );
    });
}

#[test]
fn build_falls_back_to_stock_compiler() {
    Bench::each(|bench| {
        let root = bench.worktree("tree");
        let output = bench.build(&root, Some("/nonexistent"));
        assert!(output.status.success(), "{}", text(&output));
        assert!(text(&bench.sfah(&root, &["status"])).contains("не запущен"));
    });
}

#[test]
fn killed_worker_is_replaced() {
    Bench::each(|bench| {
        let root = bench.worktree("tree");
        assert!(bench.check(&root).0);
        let status = text(&bench.sfah(&root, &["status"]));
        let line = status
            .lines()
            .find(|line| line.starts_with("roslyn-"))
            .unwrap();
        let pid = line
            .split("pid ")
            .nth(1)
            .unwrap()
            .split(',')
            .next()
            .unwrap();
        assert!(
            Command::new("kill")
                .args(["-9", pid])
                .status()
                .unwrap()
                .success()
        );
        let (ok, output) = bench.check(&root);
        assert!(ok, "{output}");
    });
}

/// Случайные правки и откаты в нескольких worktree одновременно. После каждого шага результат сверяется
/// со стоковым csc: `sfah verify` сравнивает диагностики, коды завершения и содержимое сборок.
#[test]
fn random_edits_match_stock_compiler() {
    const EDITS: [(&str, &str, &str); 7] = [
        ("Core/Core.cs", "string Hello", "int Hello"),
        ("Core/Core.cs", "{who}", "{whom}"),
        ("Core/Text.cs", "?? 0", ""),
        (
            "Core/Text.cs",
            "public static int Length",
            "internal static int Length",
        ),
        ("App/Program.cs", "\"sfah\"", "null"),
        ("App/Program.cs", ");", ") + Core.Text.Length(\"a\");"),
        ("Gen/Gen.cs", "= 42", "= 43"),
    ];
    let steps: u32 = std::env::var("SFAH_TEST_STEPS")
        .ok()
        .and_then(|v| v.parse().ok())
        .unwrap_or(4);
    Bench::each(|bench| {
        std::thread::scope(|scope| {
            for tree in 0..3_u32 {
                scope.spawn(move || {
                    let root = bench.worktree(&format!("tree{tree}"));
                    let original = repository().join("tests/sample");
                    let mut seed = 0x9e37_79b9_u32.wrapping_mul(tree + 1);
                    for step in 0..steps {
                        // xorshift: последовательность случайная, но при каждом запуске одна и та же.
                        seed ^= seed << 13;
                        seed ^= seed >> 17;
                        seed ^= seed << 5;
                        let (file, from, to) = EDITS[seed as usize % EDITS.len()];
                        let current = fs::read_to_string(root.join(file)).unwrap();
                        let edited = if current.contains(from) {
                            current.replacen(from, to, 1)
                        } else {
                            fs::read_to_string(original.join(file)).unwrap()
                        };
                        fs::write(root.join(file), edited).unwrap();
                        let output = bench.sfah(&root, &["verify"]);
                        assert!(
                            output.status.success(),
                            "worktree {tree}, шаг {step}, {file}: {from} → {to}\n{}",
                            text(&output)
                        );
                    }
                });
            }
        });
    });
}
