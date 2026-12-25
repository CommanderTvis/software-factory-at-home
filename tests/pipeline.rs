//! Конвейер: зависимые проекты начинаются по ссылочной сборке, пока тела проекта ещё проверяются. Ответ от этого не меняется.
//! Проверку останавливает в нужном месте генератор: каждый его запуск оставляет отметку и ждёт, пока есть файл с таким же номером.
//! Нужен собранный `artifacts/dist`.
#![cfg(unix)]

mod common;

use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::thread;
use std::time::{Duration, Instant};

use tempfile::TempDir;

const SDKS: [(&str, &str); 2] = [("10.0.404", "net10.0"), ("11.0.100", "net11.0")];
const PATIENCE: Duration = Duration::from_secs(90);

const GATE: &str = r#"
using System.IO;
using System.Threading;
using Microsoft.CodeAnalysis;

[Generator]
public sealed class Gate : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterSourceOutput(context.CompilationProvider, static (output, compilation) =>
        {
            var number = 1;
            while (File.Exists($"{MARKS}/reached.{compilation.AssemblyName}.{number}"))
                number++;
            File.WriteAllText($"{MARKS}/reached.{compilation.AssemblyName}.{number}", "");
            while (File.Exists($"{MARKS}/hold.{compilation.AssemblyName}.{number}"))
            {
                output.CancellationToken.ThrowIfCancellationRequested();
                Thread.Sleep(10);
            }
        });
}
"#;

const GATE_PROJECT: &str = r#"<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework><LangVersion>latest</LangVersion><ImplicitUsings>disable</ImplicitUsings></PropertyGroup><ItemGroup><PackageReference Include="Microsoft.CodeAnalysis.CSharp" Version="4.8.0" PrivateAssets="all" /></ItemGroup></Project>"#;

/// Имя проекта, файл, строка для ошибки в объявлении и строка для ошибки в теле.
const PLACES: [(&str, &str, &str, &str); 3] = [
    (
        "Root",
        "Root/Fields.cs",
        "    public int Idle() => idle;",
        "=> ++total;",
    ),
    (
        "Direct",
        "Direct/Direct.cs",
        "    public string Name()",
        "=> Api.Pick(4)",
    ),
    (
        "Far",
        "Far/Far.cs",
        "    public static string Run(Derived derived)",
        "=> derived.Inherited()",
    ),
];

struct Bench {
    temp: TempDir,
    parallel: Option<&'static str>,
}

impl Drop for Bench {
    fn drop(&mut self) {
        let _ = self.sfah(self.temp.path(), &["stop"]).output();
    }
}

struct Tree {
    root: PathBuf,
    marks: PathBuf,
}

impl Tree {
    fn hold(&self, project: &str, number: usize) {
        fs::write(self.marks.join(format!("hold.{project}.{number}")), "").unwrap();
    }

    fn release(&self, project: &str, number: usize) {
        fs::remove_file(self.marks.join(format!("hold.{project}.{number}"))).unwrap();
    }

    fn wait(&self, project: &str, number: usize) {
        let mark = self.marks.join(format!("reached.{project}.{number}"));
        let started = Instant::now();
        while !mark.exists() {
            assert!(
                started.elapsed() < PATIENCE,
                "{project} не дошёл до запуска {number}"
            );
            thread::sleep(Duration::from_millis(10));
        }
    }

    /// Следующий запуск генератора снова первый.
    fn forget(&self) {
        fs::remove_dir_all(&self.marks).unwrap();
        fs::create_dir(&self.marks).unwrap();
    }

    fn replace(&self, file: &str, from: &str, to: &str) {
        let path = self.root.join(file);
        let content = fs::read_to_string(&path).unwrap();
        assert!(content.contains(from), "{from} нет в {file}");
        fs::write(path, content.replacen(from, to, 1)).unwrap();
    }
}

impl Bench {
    fn new(parallel: Option<&'static str>) -> Self {
        Self {
            temp: tempfile::tempdir().unwrap(),
            parallel,
        }
    }

    /// Цепочка Root ← Direct ← Far, у каждого проекта генератор Gate из того же решения.
    fn tree(&self, (sdk, framework): (&str, &str)) -> Tree {
        let base = common::real(self.temp.path());
        let (root, marks) = (
            base.join(format!("tree{sdk}")),
            base.join(format!("marks{sdk}")),
        );
        fs::create_dir(&marks).unwrap();
        copy(
            &Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/layers"),
            &root,
        );
        let write = |file: &str, text: String| {
            let path = root.join(file);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, text).unwrap();
        };
        write(".git", "gitdir: elsewhere".into());
        write("global.json", format!(r#"{{"sdk":{{"version":"{sdk}"}}}}"#));
        write(
            "Directory.Build.props",
            format!(
                "<Project><PropertyGroup><TargetFramework>{framework}</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>"
            ),
        );
        write("Gate/Gate.csproj", GATE_PROJECT.into());
        write(
            "Gate/Gate.cs",
            GATE.replace("{MARKS}", &marks.to_string_lossy()),
        );
        for (project, ..) in PLACES {
            let file = root.join(format!("{project}/{project}.csproj"));
            let text = fs::read_to_string(&file).unwrap();
            fs::write(file, text.replace("</Project>", r#"<ItemGroup><ProjectReference Include="../Gate/Gate.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" /></ItemGroup></Project>"#)).unwrap();
        }
        Tree { root, marks }
    }

    fn sfah(&self, cwd: &Path, args: &[&str]) -> Command {
        let mut command = Command::new(common::dist_program());
        command
            .args(args)
            .current_dir(cwd)
            .env("SFAH_HOME", self.temp.path().join("home"))
            .env("SFAH_MEMORY_MB", "2048")
            .env_remove("SFAH_PARALLEL")
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped());
        if let Some(parallel) = self.parallel {
            command.env("SFAH_PARALLEL", parallel);
        }
        command
    }

    fn start(&self, tree: &Tree) -> Child {
        self.sfah(&tree.root, &["check", "Far/Far.csproj"])
            .spawn()
            .unwrap()
    }

    fn check(&self, tree: &Tree, extra: &[&str]) -> (bool, String) {
        let args = [&["check", "Far/Far.csproj"], extra].concat();
        finish(self.sfah(&tree.root, &args).spawn().unwrap())
    }
}

fn copy(from: &Path, to: &Path) {
    fs::create_dir_all(to).unwrap();
    for entry in fs::read_dir(from).unwrap() {
        let entry = entry.unwrap();
        if entry.file_type().unwrap().is_dir() {
            copy(&entry.path(), &to.join(entry.file_name()));
        } else {
            fs::copy(entry.path(), to.join(entry.file_name())).unwrap();
        }
    }
}

/// Копия без того, что оставили проверка и сборка.
fn copy_sources(from: &Path, to: &Path) {
    copy(from, to);
    for entry in fs::read_dir(to).unwrap() {
        let project = entry.unwrap().path();
        for made in ["obj", "bin"] {
            let _ = fs::remove_dir_all(project.join(made));
        }
    }
}

fn finish(child: Child) -> (bool, String) {
    let output = child.wait_with_output().unwrap();
    let text = String::from_utf8_lossy(&output.stdout).into_owned()
        + &String::from_utf8_lossy(&output.stderr);
    (output.status.success(), text)
}

/// Строки об ошибках и пропущенных проектах без порядка.
fn answer(output: &str) -> Vec<&str> {
    let mut lines: Vec<_> = output
        .lines()
        .filter(|line| line.contains(" error ") || line.contains("пропущен"))
        .collect();
    lines.sort_unstable();
    lines
}

/// Ошибка в объявлении останавливает зависимых, ошибка в теле — нет. Оба SDK работают одновременно под одним демоном.
#[test]
fn errors_at_every_place_of_a_chain() {
    for parallel in [None, Some("1")] {
        let bench = Bench::new(parallel);
        let trees = SDKS.map(|sdk| bench.tree(sdk));
        thread::scope(|scope| {
            for tree in &trees {
                scope.spawn(|| {
                    let (ok, output) = bench.check(tree, &[]);
                    assert!(ok, "{output}");
                    for (place, (project, file, declaration, body)) in PLACES.iter().enumerate() {
                        let original = fs::read_to_string(tree.root.join(file)).unwrap();
                        for (from, to, skipped) in [
                            (
                                declaration,
                                format!("    public Missing Wrong;\n{declaration}"),
                                PLACES.len() - 1 - place,
                            ),
                            (body, format!("=> missing + {}", &body[3..]), 0),
                        ] {
                            tree.replace(file, from, &to);
                            let (ok, output) = bench.check(tree, &[]);
                            assert!(!ok, "{output}");
                            assert_eq!(
                                output.matches("пропущен").count(),
                                skipped,
                                "{project}: {output}"
                            );
                            assert!(output.contains(&format!("{file}(")), "{project}: {output}");
                            let (_, full) = bench.check(tree, &["--no-cache"]);
                            assert_eq!(answer(&output), answer(&full), "{project}");
                            fs::write(tree.root.join(file), &original).unwrap();
                        }
                        let (ok, output) = bench.check(tree, &[]);
                        assert!(ok, "{output}");
                    }
                });
            }
        });
    }
}

/// Подтверждающая проверка Root стоит, а Direct и Far уже идут: они получили сборку до его ответа.
#[test]
fn dependents_start_before_the_bodies_are_finished() {
    for sdk in SDKS {
        let bench = Bench::new(None);
        let tree = bench.tree(sdk);
        tree.replace("Root/Fields.cs", "=> ++total;", "=> missing;");
        tree.hold("Root", 2);
        let running = bench.start(&tree);
        tree.wait("Root", 2);
        tree.wait("Far", 1);
        tree.release("Root", 2);
        let (ok, output) = finish(running);
        assert!(
            !ok && output.contains("CS0103") && !output.contains("пропущен"),
            "{output}"
        );
    }
}

/// Файл изменился между первой и подтверждающей проверкой, и опубликованная сборка оказалась не той. Ответа по ней быть не должно.
#[test]
fn answers_built_on_a_wrong_reference_are_dropped() {
    for sdk in SDKS {
        // Чем стал Root и что из-за этого должны сообщить зависимые.
        for (to, expected) in [
            ("public static string Picked(object value)", "CS0117"),
            ("public static Missing Pick(object value)", "пропущен"),
        ] {
            let bench = Bench::new(None);
            let tree = bench.tree(sdk);
            tree.replace("Root/Fields.cs", "=> ++total;", "=> missing;");
            tree.hold("Root", 1);
            tree.hold("Root", 2);
            let running = bench.start(&tree);
            tree.wait("Root", 1);
            tree.replace("Root/Api.cs", "public static string Pick(object value)", to);
            tree.release("Root", 1);
            // Зависимые успевают ответить по прежней сборке.
            tree.wait("Root", 2);
            tree.wait("Far", 1);
            tree.release("Root", 2);
            let (ok, output) = finish(running);
            assert!(!ok && output.contains(expected), "{expected}: {output}");
            assert!(output.contains("Direct"), "{output}");
            let (_, again) = bench.check(&tree, &[]);
            assert_eq!(answer(&output), answer(&again));
        }
    }
}

/// Клиент ушёл, когда зависимые уже начаты, а проект, от которого они зависят, ещё не ответил.
#[test]
fn cancellation_in_the_middle_leaves_nothing_behind() {
    for sdk in SDKS {
        let bench = Bench::new(None);
        let tree = bench.tree(sdk);
        tree.replace("Root/Fields.cs", "=> ++total;", "=> missing;");
        tree.hold("Root", 2);
        tree.hold("Far", 1);
        let mut running = bench.start(&tree);
        tree.wait("Root", 2);
        tree.wait("Far", 1);
        running.kill().unwrap();
        running.wait().unwrap();
        let started = Instant::now();
        loop {
            let status = bench
                .sfah(&tree.root, &["status", "--json"])
                .output()
                .unwrap();
            let status: serde_json::Value = serde_json::from_slice(&status.stdout).unwrap();
            if status["daemon"]["workers"][0]["active"] == 0 {
                break;
            }
            assert!(
                started.elapsed() < PATIENCE,
                "отменённый запрос не закончился: {status}"
            );
            thread::sleep(Duration::from_millis(20));
        }
        tree.forget();
        tree.replace("Root/Fields.cs", "=> missing;", "=> ++total;");
        let (ok, output) = bench.check(&tree, &[]);
        assert!(ok, "{output}");
    }
}

/// Два worktree правят один базовый проект. Подтверждающая проверка первого стоит с уже опубликованной сборкой, а второй в это время
/// меняет в той же базе объявление. Ни ждать соседа, ни видеть его правку никто не должен.
#[test]
fn neighbours_edit_one_base_project_at_once() {
    for sdk in SDKS {
        let bench = Bench::new(None);
        let first = bench.tree(sdk);
        // Генератор у обоих один и тот же, поэтому второй проверяется по корню первого.
        let second = Tree {
            root: first.root.with_extension("second"),
            marks: first.marks.clone(),
        };
        let (ok, output) = bench.check(&first, &[]);
        assert!(ok, "{output}");
        // Папки obj и bin от первой проверки у нового worktree не появляются.
        copy_sources(&first.root, &second.root);
        let (ok, output) = bench.check(&second, &[]);
        assert!(ok, "{output}");

        first.forget();
        first.replace("Root/Fields.cs", "=> ++total;", "=> missing;");
        first.hold("Root", 2);
        let running = bench.start(&first);
        first.wait("Root", 2);
        second.replace(
            "Root/Api.cs",
            "string Inherited()",
            "string Inherited(int extra)",
        );
        let (ok, neighbour) = finish(bench.start(&second));
        assert!(!ok && neighbour.contains("CS7036"), "{neighbour}");
        assert!(!neighbour.contains("CS0103"), "{neighbour}");
        first.release("Root", 2);
        let (ok, own) = finish(running);
        assert!(!ok && own.contains("CS0103"), "{own}");
        assert!(!own.contains("CS7036"), "{own}");

        for (tree, output) in [(&first, &own), (&second, &neighbour)] {
            let (_, full) = bench.check(tree, &["--no-cache"]);
            assert_eq!(answer(output), answer(&full));
        }
        first.replace("Root/Fields.cs", "=> missing;", "=> ++total;");
        second.replace(
            "Root/Api.cs",
            "string Inherited(int extra)",
            "string Inherited()",
        );
        for tree in [&first, &second] {
            let (ok, output) = bench.check(tree, &[]);
            assert!(ok, "{output}");
        }
    }
}

const MAKER: &str = r#"
using Microsoft.CodeAnalysis;

[Generator]
public sealed class Maker : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterSourceOutput(context.CompilationProvider, static (output, compilation) =>
        {
            if (compilation.AssemblyName == "Root")
                output.AddSource("Made", $"namespace Root; public static class Made {{ public static {Words.Type()} Value => default!; }}");
        });
}
"#;

/// Генератор зовёт библиотеку из того же решения, и в ней меняется только тело. Ссылочная сборка библиотеки та же,
/// но созданный код другой, и заметить это должны проекты, зависящие от того, где он появился.
#[test]
fn body_of_a_library_used_by_a_generator_reaches_dependents() {
    for sdk in SDKS {
        let bench = Bench::new(None);
        let tree = bench.tree(sdk);
        let write = |file: &str, text: &str| {
            let path = tree.root.join(file);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, text).unwrap();
        };
        write(
            "Words/Words.csproj",
            r#"<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework><LangVersion>latest</LangVersion><ImplicitUsings>disable</ImplicitUsings></PropertyGroup></Project>"#,
        );
        write(
            "Words/Words.cs",
            "public static class Words { public static string Type() => \"string\"; }",
        );
        write("Gate/Maker.cs", MAKER);
        let reference = |project: &str, extra: &str| {
            format!(
                r#"<ItemGroup><ProjectReference Include="../{project}/{project}.csproj" {extra}/></ItemGroup></Project>"#
            )
        };
        tree.replace("Gate/Gate.csproj", "</Project>", &reference("Words", ""));
        let analyzer = r#"OutputItemType="Analyzer" ReferenceOutputAssembly="false" "#;
        tree.replace(
            "Root/Root.csproj",
            "</Project>",
            &reference("Words", analyzer),
        );
        write(
            "Far/Uses.cs",
            "namespace Far; public static class Uses { public static int Size() => Root.Made.Value.Length; }",
        );
        for (from, to, green) in [
            ("", "", true),
            ("\"string\"", "\"int\"", false),
            ("\"int\"", "\"string\"", true),
            ("\"string\"", "\"System.Uri\"", false),
        ] {
            tree.replace("Words/Words.cs", from, to);
            let (ok, output) = bench.check(&tree, &[]);
            assert_eq!(ok, green, "{to}: {output}");
            assert_eq!(output.contains("CS1061"), !green, "{to}: {output}");
            let (_, full) = bench.check(&tree, &["--no-cache"]);
            assert_eq!(answer(&output), answer(&full), "{to}");
        }
    }
}
