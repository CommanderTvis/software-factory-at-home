//! Сквозные проверки на настоящем .NET SDK. Нужен собранный `artifacts/dist` (`mise run build`), запуск: `mise run test`.
//! Каждый тест проходит для всех поддерживаемых SDK и работает со своим демоном в отдельном SFAH_HOME.

mod common;

use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Command, Output};
use std::thread;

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
        let root = common::real(self.temp.path()).join(name);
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
        self.command(common::dist_program(), cwd)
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
        let link = shim.join(common::shim());
        if !link.exists() {
            common::install_shim(&common::dist_program(), &link);
        }
        let targets = shim.join("sfah.targets");
        let content = include_str!("../src/sfah.targets")
            .replace("{directory}", &shim.to_string_lossy())
            .replace("{shim}", &common::shim());
        fs::write(&targets, content).unwrap();
        let mut command = self.command("dotnet", cwd);
        command.args([
            "build",
            "-m:1",
            "-nodeReuse:false",
            "-p:SfahLinked=true",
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
        assert!(
            ok && output.contains("projects 3, from cache 0"),
            "{output}"
        );
        let (ok, output) = bench.check(&bench.worktree("second"));
        assert!(
            ok && output.contains("projects 3, from cache 3"),
            "{output}"
        );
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
        assert!(
            ok && output.contains("projects 3, from cache 2"),
            "{output}"
        );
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
            output.contains(&common::native("App/Program.cs("))
                && !output.contains(&*broken.to_string_lossy()),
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

/// Ошибка в теле метода не мешает ссылочной сборке, но запускать такой генератор нельзя. Старая сборка из bin не годится,
/// а без неё зависимый проект получил бы лишнюю CS0006.
#[test]
fn projects_wait_for_a_generator_with_an_error_in_a_method_body() {
    Bench::each(|bench| {
        let (built, fresh) = (bench.worktree("built"), bench.worktree("fresh"));
        let build = bench.stock_build(&built);
        assert!(build.status.success(), "{}", text(&build));
        assert!(bench.check(&built).0);
        for root in [&built, &fresh] {
            replace(
                &root.join("Gen/Gen.cs"),
                "output.AddSource(",
                "Missing.AddSource(",
            );
            // Значение используют зависимые проекты: со старым генератором их ответ был бы другим.
            replace(&root.join("Gen/Gen.cs"), "int Value = 42", "int Other = 42");
            let diagnostics = |args: &[&str]| {
                let output = bench.sfah(root, args);
                assert!(!output.status.success(), "{}", text(&output));
                let output = text(&output);
                let mut lines: Vec<_> = output
                    .lines()
                    .filter(|line| !line.contains("from cache"))
                    .map(str::to_owned)
                    .collect();
                lines.sort();
                lines
            };
            let lines = diagnostics(&["check"]);
            assert_eq!(lines, diagnostics(&["check", "--no-cache"]));
            let has = |parts: [&str; 2]| {
                lines
                    .iter()
                    .any(|line| parts.iter().all(|part| line.contains(part)))
            };
            assert!(has(["Gen.cs", "CS0103"]), "{lines:?}");
            assert!(has(["Core.csproj: skipped", "Gen.csproj"]), "{lines:?}");
            assert!(has(["App.csproj: skipped", "Core.csproj"]), "{lines:?}");
            assert!(
                !lines.iter().any(|line| line.contains("CS0006")),
                "{lines:?}"
            );
        }
    });
}

/// Генератор из того же решения создал файл, который не разбирается. csc узнаёт об этом последним, но сборка красная,
/// и проверка тоже должна быть красной: первая, после чистой в том же worktree и по корню в соседнем.
#[test]
fn syntax_error_in_a_generated_file_is_reported() {
    let (good, broken) = ("class Hidden { } }", "class Hidden { } } }");
    let found = |output: &str| {
        output
            .lines()
            .any(|line| line.contains("Generated.g.cs") && line.contains("error CS1022"))
    };
    Bench::each(|bench| {
        let red = |root: &Path, what: &str| {
            for args in [&["check"][..], &["check", "--no-cache"]] {
                let output = bench.sfah(root, args);
                let answer = text(&output);
                assert_eq!(output.status.code(), Some(1), "{what}, {args:?}\n{answer}");
                assert!(found(&answer), "{what}, {args:?}\n{answer}");
            }
        };
        let green = |root: &Path, what: &str| {
            let output = bench.sfah(root, &["check", "-v"]);
            let answer = text(&output);
            assert!(output.status.success(), "{what}\n{answer}");
            answer
        };
        let first = bench.worktree("first");
        let generator = first.join("Gen/Gen.cs");
        replace(&generator, good, broken);
        red(&first, "первая проверка");
        let build = bench.stock_build(&first);
        assert!(
            !build.status.success() && found(&text(&build)),
            "{}",
            text(&build)
        );
        replace(&generator, broken, good);
        green(&first, "генератор исправлен");
        replace(&generator, good, broken);
        red(&first, "после чистой проверки");
        replace(&generator, broken, good);
        green(&first, "генератор исправлен снова");

        let second = bench.worktree("second");
        replace(&second.join("Core/Core.cs"), "hi {who}", "hello {who}");
        let answer = green(&second, "соседний worktree");
        assert!(answer.contains("body   Core "), "{answer}");
        replace(&second.join("Gen/Gen.cs"), good, broken);
        red(&second, "по корню соседа");
        replace(&second.join("Gen/Gen.cs"), broken, good);
        green(&second, "генератор соседа исправлен");
    });
}

/// Созданный генератором файл не разбирается, а в коде проекта ошибка в теле метода. csc сообщает обе, и проверка не должна
/// останавливаться на первой: первая и по корню в соседнем worktree.
#[test]
fn syntax_error_in_a_generated_file_keeps_errors_in_bodies() {
    let body = "namespace Core;\n\npublic static class Broken\n{\n    public static void Run() => Missing();\n}\n";
    let both = |output: &str, what: &str| {
        for (file, code) in [("Generated.g.cs", "CS1022"), ("Broken.cs", "CS0103")] {
            assert!(
                output
                    .lines()
                    .any(|line| line.contains(file) && line.contains(&format!("error {code}"))),
                "{what}: нет {code}\n{output}"
            );
        }
    };
    Bench::each(|bench| {
        let red = |root: &Path, what: &str| {
            replace(
                &root.join("Gen/Gen.cs"),
                "class Hidden { } }",
                "class Hidden { } } }",
            );
            fs::write(root.join("Core/Broken.cs"), body).unwrap();
            for args in [&["check"][..], &["check", "--no-cache"]] {
                let output = bench.sfah(root, args);
                let answer = text(&output);
                assert_eq!(output.status.code(), Some(1), "{what}, {args:?}\n{answer}");
                both(&answer, &format!("{what}, {args:?}"));
            }
        };
        let first = bench.worktree("first");
        red(&first, "первая проверка");
        both(&text(&bench.stock_build(&first)), "стоковый csc");

        let second = bench.worktree("second");
        let output = bench.sfah(&second, &["check"]);
        assert!(output.status.success(), "{}", text(&output));
        red(&second, "по корню соседа");
    });
}

/// Метод с выражением, вложенным на `depth` уровней.
fn nested(depth: usize) -> String {
    format!(
        "namespace Core; public static class Deep {{ public static int Get(bool q) => {}0; }}",
        "q ? 1 : ".repeat(depth)
    )
}

/// Сколько раз демон терял воркер из-за проекта.
fn crashes(bench: &Bench) -> usize {
    fs::read_to_string(bench.temp.path().join("home/logs/daemon.log"))
        .unwrap()
        .matches("уходит к стоковому csc")
        .count()
}

/// Стоковый csc справляется с таким выражением, и воркеру тоже должно хватать стека: при проверке, правке и сборке.
#[test]
fn deep_expressions_fit_the_stack() {
    Bench::each(|bench| {
        let first = bench.worktree("first");
        fs::write(first.join("Core/Deep.cs"), nested(11_000)).unwrap();
        let (ok, output) = bench.check(&first);
        assert!(ok, "{output}");

        let second = bench.worktree("second");
        fs::write(second.join("Core/Deep.cs"), nested(11_001)).unwrap();
        let output = text(&bench.sfah(&second, &["check", "-v"]));
        assert!(output.contains("body   Core "), "{output}");

        let build = bench.build(&second, None);
        assert!(build.status.success(), "{}", text(&build));
        assert_eq!(crashes(bench), 0);
    });
}

/// Переполненный стек завершает процесс, который обслуживает все worktree. Второй раз тот же проект его не уронит:
/// пока его входы прежние, его компилирует стоковый csc. Глубина, на которой падает Roslyn, у машин разная,
/// поэтому стек здесь переполняет генератор, и только не в csc.
#[test]
fn project_that_kills_the_worker_goes_to_the_stock_compiler() {
    let kill = |root: &Path| {
        replace(
            &root.join("Gen/Gen.cs"),
            "\"Generated.g.cs\"",
            "Deeper.Go(\"Generated.g.cs\")",
        );
        fs::write(
            root.join("Gen/Deeper.cs"),
            r#"static class Deeper
{
    public static string Go(string name) =>
        System.Reflection.Assembly.GetEntryAssembly().GetName().Name == "csc" ? name : name + Sink(1);

    static int Sink(int depth) => Sink(depth + 1) + 1;
}
"#,
        )
        .unwrap();
    };
    Bench::each(|bench| {
        let (healthy, deadly) = (bench.worktree("healthy"), bench.worktree("deadly"));
        assert!(bench.check(&healthy).0);
        // Результаты пишутся после ответа, и падение тут же потеряло бы последние. Повторный вопрос дожидается их.
        assert!(bench.check(&healthy).0);
        kill(&deadly);
        let (ok, output) = bench.check(&deadly);
        assert!(ok, "{output}");
        let known = crashes(bench);
        assert_eq!(known, 1);
        assert!(bench.check(&deadly).0);
        assert_eq!(crashes(bench), known);
        // MSBuild собирает генератор в свой файл с путями этого worktree, поэтому для сборки входы другие, но тоже один раз.
        let build = bench.build(&deadly, None);
        assert!(build.status.success(), "{}", text(&build));
        let known = crashes(bench);
        fs::remove_dir_all(deadly.join("Core/obj")).unwrap();
        let build = bench.build(&deadly, None);
        assert!(build.status.success(), "{}", text(&build));
        assert_eq!(crashes(bench), known);
        // Тот же код в другом worktree.
        let copy = bench.worktree("copy");
        kill(&copy);
        let (ok, output) = bench.check(&copy);
        assert!(ok, "{output}");
        let (ok, output) = bench.check(&healthy);
        assert!(ok && output.contains("from cache 3"), "{output}");
        assert_eq!(crashes(bench), known);

        // Ошибка видна и через csc: это новые входы, и один раз воркер на них ещё упадёт.
        replace(&deadly.join("Core/Core.cs"), "hi {who}", "hi {whom}");
        for _ in 0..2 {
            let (ok, output) = bench.check(&deadly);
            assert!(!ok && output.contains("error CS0103"), "{output}");
            assert_eq!(crashes(bench), known + 1);
        }

        // Генератор исправлен: проект снова у воркера.
        replace(
            &deadly.join("Gen/Gen.cs"),
            "Deeper.Go(\"Generated.g.cs\")",
            "\"Generated.g.cs\"",
        );
        replace(&deadly.join("Core/Core.cs"), "hi {whom}", "hello {who}");
        let output = text(&bench.sfah(&deadly, &["check", "-v"]));
        assert!(output.contains("no errors"), "{output}");
        assert_eq!(crashes(bench), known + 1);
    });
}

/// Проект отдал ссылочную сборку, зависимый уже начат, и тут воркер падает на телах. Отметка должна быть и у отложенных тел.
/// Код решения при проверке тел выполняют только подавители, поэтому стек переполняет подавитель, и только не в csc.
#[test]
fn project_that_kills_the_worker_after_its_declarations_goes_to_the_stock_compiler() {
    let suppressor = r#"
[Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzer(Microsoft.CodeAnalysis.LanguageNames.CSharp)]
public sealed class Deadly : Microsoft.CodeAnalysis.Diagnostics.DiagnosticSuppressor
{
    public override System.Collections.Immutable.ImmutableArray<Microsoft.CodeAnalysis.SuppressionDescriptor> SupportedSuppressions { get; } =
        System.Collections.Immutable.ImmutableArray.Create(new Microsoft.CodeAnalysis.SuppressionDescriptor("Q1", "CS0219", "тест"));
    public override void ReportSuppressions(Microsoft.CodeAnalysis.Diagnostics.SuppressionAnalysisContext context)
    {
        if (System.Reflection.Assembly.GetEntryAssembly().GetName().Name == "csc")
            return;
        for (var i = 0; i < 1000 && !HasStarted(); i++)
            System.Threading.Thread.Sleep(20);
        if (HasStarted())
            Sink(1);
    }
    static bool HasStarted() => System.IO.File.ReadAllText(@"{trace}").Replace('\\', '/').Contains("/App.dll\twait\t");
    static int Sink(int depth) => Sink(depth + 1) + 1;
}
"#;
    Bench::each(|bench| {
        let root = bench.worktree("tree");
        let trace = common::real(bench.temp.path()).join("trace.tsv");
        let source = root.join("Gen/Gen.cs");
        let generator = fs::read_to_string(&source).unwrap()
            + &suppressor.replace("{trace}", trace.to_str().unwrap());
        fs::write(&source, generator).unwrap();
        fs::write(
            root.join("Core/Noise.cs"),
            "static class Noise { static void M() { int loud = 1; } }\n",
        )
        .unwrap();
        // При жёстком пределе в одну компиляцию зависимый ждал бы тел, поэтому предела здесь нет.
        let check = || {
            let output = bench
                .command(common::dist_program(), &root)
                .env("SFAH_PARALLEL", "0")
                .env("SFAH_TRACE", &trace)
                .arg("check")
                .output()
                .unwrap();
            (output.status.code(), text(&output))
        };
        let (code, output) = check();
        assert_eq!(code, Some(0), "{output}");
        assert!(output.contains("CS0219"), "{output}");
        let known = crashes(bench);
        // Зависимый мог ещё идти, когда воркер упал.
        assert!((1..=2).contains(&known), "падений {known}");
        // В имени журнала после версии SDK стоит хеш его пути.
        let log: String = fs::read_dir(bench.temp.path().join("home/logs"))
            .unwrap()
            .map(|entry| entry.unwrap().path())
            .filter(|path| path.to_string_lossy().contains("roslyn-"))
            .map(|path| fs::read_to_string(path).unwrap())
            .collect();
        let stock = |project: &str| {
            log.contains(&format!(
                "{}: на этих входах воркер падал",
                root.join(project).display()
            ))
        };
        assert!(stock("Core") && !stock("Gen"), "{log}");

        // Ошибка в теле видна и через csc, а новые входы роняют воркер не больше одного раза.
        replace(&root.join("Core/Core.cs"), "hi {who}", "hi {whom}");
        let (code, output) = check();
        assert_eq!(code, Some(1), "{output}");
        assert!(output.contains("error CS0103"), "{output}");
        let known = crashes(bench);
        assert_eq!(check().0, Some(1));
        assert_eq!(crashes(bench), known);
    });
}

/// Пока проект компилирует стоковый csc, его вход меняется. Ответ относится к новому содержимому и под прежним запомниться не должен.
#[test]
fn stock_answer_for_changed_inputs_is_not_remembered() {
    let generator = r#"using System.IO;
using Microsoft.CodeAnalysis;

[Generator]
public sealed class ValueGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterSourceOutput(context.AdditionalTextsProvider.Select(static (file, token) =>
        {
            if (System.Reflection.Assembly.GetEntryAssembly().GetName().Name != "csc")
                Sink(1);
            var gate = Path.Combine(Path.GetDirectoryName(file.Path)!, "hold");
            if (File.Exists(gate))
                File.WriteAllText(gate + ".reached", "");
            while (File.Exists(gate))
                System.Threading.Thread.Sleep(10);
            return file.GetText(token)!.ToString();
        }), static (output, text) => output.AddSource("Generated.g.cs", $"namespace Core {{ static class Generated {{ public const int Value = {text}; }} }}"));

    static int Sink(int depth) => Sink(depth + 1) + 1;
}
"#;
    Bench::each(|bench| {
        let root = bench.worktree("tree");
        let file = |name: &str| root.join("Core").join(name);
        fs::write(root.join("Gen/Gen.cs"), generator).unwrap();
        replace(
            &file("Core.csproj"),
            "<EmbeddedResource",
            "<AdditionalFiles Include=\"value.txt\" /><EmbeddedResource",
        );
        fs::write(file("value.txt"), "\"wrong\"").unwrap();
        fs::write(file("hold"), "").unwrap();
        thread::scope(|scope| {
            let running = scope.spawn(|| bench.check(&root));
            while !file("hold.reached").exists() {
                assert!(!running.is_finished(), "{}", running.join().unwrap().1);
                thread::sleep(std::time::Duration::from_millis(10));
            }
            fs::write(file("value.txt"), "42").unwrap();
            fs::remove_file(file("hold")).unwrap();
            let (ok, output) = running.join().unwrap();
            assert!(ok, "{output}");
        });
        assert_eq!(crashes(bench), 1);
        fs::write(file("value.txt"), "\"wrong\"").unwrap();
        let (ok, output) = bench.check(&root);
        assert!(!ok && output.contains("CS0029"), "{output}");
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

/// Проекты пропускаются мимо MSBuild, если их план не мог измениться. Счётчики считают запуски для каждого.
#[test]
fn msbuild_is_asked_only_about_affected_projects() {
    Bench::each(|bench| {
        let root = bench.worktree("tree");
        let runs = count_msbuild(&root, "", "");
        assert!(bench.check(&root).0);
        let start = runs();

        // Исходник: новая папка, переезд, удаление, привязка из соседней папки.
        let file = root.join("Core/New/Deep/Extra.cs");
        fs::create_dir_all(file.parent().unwrap()).unwrap();
        fs::write(&file, "namespace Core; public class Extra : Missing { }").unwrap();
        let (ok, output) = bench.check(&root);
        assert!(!ok && output.contains("CS0246"), "{output}");
        fs::write(&file, "namespace Core; public class Extra { }").unwrap();
        assert!(bench.check(&root).0);
        fs::rename(&file, root.join("Core/Moved.cs")).unwrap();
        assert!(bench.check(&root).0);
        fs::write(
            root.join("App/UseExtra.cs"),
            "class UseExtra { Core.Extra? X; }",
        )
        .unwrap();
        assert!(bench.check(&root).0);
        fs::remove_file(root.join("Core/Moved.cs")).unwrap();
        let (ok, output) = bench.check(&root);
        assert!(!ok && output.contains("CS0234"), "{output}");
        fs::remove_file(root.join("App/UseExtra.cs")).unwrap();
        assert!(bench.check(&root).0);
        assert_eq!(runs(), start, "MSBuild запускался из-за исходника");

        // Проектный файл: MSBuild планирует только его, а Core и Gen остаются из старого плана.
        replace(
            &root.join("App/App.csproj"),
            "<OutputType>Exe</OutputType>",
            "<OutputType>Exe</OutputType><DefineConstants>$(DefineConstants);EXTRA</DefineConstants>",
        );
        fs::write(
            root.join("App/Defined.cs"),
            "#if EXTRA\nclass Defined : Missing { }\n#endif",
        )
        .unwrap();
        let (ok, output) = bench.check(&root);
        assert!(!ok && output.contains("CS0246"), "{output}");
        assert_eq!(runs(), start + 1);
    });
}

/// macOS не различает составную и разложенную запись буквы: файл `й` из git или Finder может называться иначе, чем в проекте.
/// Подходит ли он, решает MSBuild, и спросить его надо. На Linux это разные файлы, поэтому ответ зависит от системы.
#[test]
fn decomposed_file_name_is_shown_to_msbuild() {
    let (composed, decomposed) = ("\u{439}.flag", "\u{438}\u{306}.flag");
    Bench::each(|bench| {
        let root = bench.worktree("tree");
        let condition = format!(
            "<PropertyGroup Condition=\"Exists('{composed}')\"><DefineConstants>$(DefineConstants);FLAG</DefineConstants></PropertyGroup></Project>"
        );
        replace(&root.join("App/App.csproj"), "</Project>", &condition);
        fs::write(
            root.join("App/Flag.cs"),
            "#if FLAG\nclass Flag : Missing { }\n#endif",
        )
        .unwrap();
        let runs = count_msbuild(&root, "", "");
        assert!(bench.check(&root).0);
        let start = runs();
        fs::write(root.join("App").join(decomposed), "").unwrap();
        let same = root.join("App").join(composed).exists();
        let (ok, output) = bench.check(&root);
        assert_eq!(ok, !same, "{output}");
        assert_eq!(runs(), start + 1);
    });
}

/// Файл настроек в новой папке компилятор получает, только если рядом есть исходник.
#[test]
fn new_folder_brings_its_analyzer_config() {
    Bench::each(|bench| {
        let root = bench.worktree("tree");
        let folder = root.join("Core/Strict");
        fs::create_dir_all(&folder).unwrap();
        fs::write(
            folder.join(".editorconfig"),
            "[*.cs]\ndotnet_diagnostic.CS0169.severity = error\n",
        )
        .unwrap();
        assert!(bench.check(&root).0);
        fs::write(
            folder.join("Strict.cs"),
            "namespace Core; class Strict { int unused; }",
        )
        .unwrap();
        let (ok, output) = bench.check(&root);
        assert!(!ok && output.contains("error CS0169"), "{output}");
        fs::remove_file(folder.join("Strict.cs")).unwrap();
        assert!(bench.check(&root).0);
    });
}

/// Сборку, на которую ссылается проект, может положить в obj цель MSBuild. План у worktree общий, а obj у каждого свой.
#[test]
fn assembly_made_by_msbuild_reaches_every_worktree() {
    let copy = r#"<Target Name="Made" BeforeTargets="ResolveAssemblyReferences" Condition="'$(MSBuildProjectName)' == 'Core'">
    <Copy SourceFiles="$(MSBuildThisFileDirectory)Core/lib/Made.bin" DestinationFiles="$(IntermediateOutputPath)made/Made.dll" />
    <ItemGroup><Reference Include="$(MSBuildProjectDirectory)/$(IntermediateOutputPath)made/Made.dll" /></ItemGroup>
  </Target>"#;
    Bench::each(|bench| {
        let source = bench.worktree("source");
        fs::write(
            source.join("Core/Made.cs"),
            "namespace Made; public class Thing { }",
        )
        .unwrap();
        let build = bench.stock_build(&source);
        assert!(build.status.success(), "{}", text(&build));
        let library = source.join(format!("Core/bin/Debug/{}/Core.dll", bench.framework));

        let trees = ["first", "second"].map(|name| bench.worktree(name));
        for root in &trees {
            fs::create_dir_all(root.join("Core/lib")).unwrap();
            fs::copy(&library, root.join("Core/lib/Made.bin")).unwrap();
            fs::write(
                root.join("Core/Use.cs"),
                "namespace Core; class Use { Made.Thing? X => null; }",
            )
            .unwrap();
            let _ = count_msbuild(root, "Core", copy);
        }
        for root in &trees {
            let (ok, output) = bench.check(root);
            assert!(ok, "{output}");
        }
        // Второму worktree MSBuild не понадобился, и сборки в его obj нет.
        assert!(
            !trees[1]
                .join("Core/obj")
                .join("Debug")
                .join(bench.framework)
                .join("made")
                .exists()
        );
        fs::remove_dir_all(trees[0].join("Core/obj")).unwrap();
        fs::write(
            trees[0].join("Core/Another.cs"),
            "class Another : Made.Thing { }",
        )
        .unwrap();
        let (ok, output) = bench.check(&trees[0]);
        assert!(ok, "{output}");
    });
}

/// Имя пространства имён в точке входа xunit случайное. Полный план, сделанный заново, не должен менять ответ и трогать файл в obj.
#[test]
fn random_entry_point_does_not_change_the_plan() {
    let entry = r#"<Target Name="Entry" BeforeTargets="CoreCompile" Condition="'$(MSBuildProjectName)' == 'Core'">
    <WriteLinesToFile File="$(IntermediateOutputPath)XunitAutoGeneratedEntryPoint.cs" Overwrite="true" Lines="namespace Xunit.AutoGenerated._$([System.Guid]::NewGuid().ToString('N')) { internal class XunitAutoGeneratedEntryPoint { } }" />
    <ItemGroup><Compile Include="$(IntermediateOutputPath)XunitAutoGeneratedEntryPoint.cs" /></ItemGroup>
  </Target>"#;
    Bench::each(|bench| {
        let root = bench.worktree("tree");
        let runs = count_msbuild(&root, "Core", entry);
        let (ok, output) = bench.check(&root);
        assert!(ok, "{output}");
        // Свойство никто не читает, но план решения из-за него делается заново.
        replace(
            &root.join("Directory.Build.props"),
            "<Nullable>",
            "<Unused>1</Unused><Nullable>",
        );
        let (ok, output) = bench.check(&root);
        assert!(ok && output.contains("from cache 3"), "{output}");
        assert_eq!(runs(), 2);
        let own = root
            .join("Core/obj/Debug")
            .join(bench.framework)
            .join("XunitAutoGeneratedEntryPoint.cs");
        let name = fs::read_to_string(own).unwrap();
        assert!(
            name.contains("AutoGenerated._") && name.len() > 100,
            "{name}"
        );
    });
}

/// Каждый запуск MSBuild для проекта (пустое имя — для любого) дописывает строку в общий журнал рядом с worktree. Возвращает способ узнать число запусков.
fn count_msbuild(root: &Path, project: &str, extra: &str) -> impl Fn() -> usize {
    let targets = format!(
        r#"<Project>
  <Target Name="Count" BeforeTargets="CoreCompile" Condition="'{project}' == '' or '$(MSBuildProjectName)' == '{project}'">
    <WriteLinesToFile File="$(MSBuildThisFileDirectory)../msbuild.log" Lines="run" />
  </Target>
  {extra}
</Project>"#
    );
    fs::write(root.join("Directory.Build.targets"), targets).unwrap();
    let log = root.parent().unwrap().join("msbuild.log");
    move || fs::read_to_string(&log).unwrap_or_default().lines().count()
}

/// Разметку читает генератор Razor внутри компилятора, поэтому MSBuild после её правки не нужен.
#[test]
fn razor_edit_does_not_need_msbuild() {
    Bench::each(|bench| {
        let root = bench.worktree("tree");
        fs::write(
            root.join("App/App.csproj"),
            r#"<Project Sdk="Microsoft.NET.Sdk.Web"><ItemGroup><ProjectReference Include="../Core/Core.csproj" /></ItemGroup></Project>"#,
        )
        .unwrap();
        let page = root.join("App/Views/Page.cshtml");
        fs::create_dir_all(page.parent().unwrap()).unwrap();
        fs::write(&page, "<p>@DateTime.Now</p>\n").unwrap();
        let runs = count_msbuild(&root, "App", "");
        let (ok, output) = bench.check(&root);
        assert!(ok && runs() == 1, "{output}");

        fs::write(&page, "<p>@Missing.Now</p>\n").unwrap();
        let (ok, output) = bench.check(&root);
        assert!(
            !ok && output.contains("Page.cshtml") && output.contains("CS0103"),
            "{output}"
        );
        fs::write(&page, "<p>@DateTime.UtcNow</p>\n").unwrap();
        let (ok, output) = bench.check(&root);
        assert!(ok, "{output}");
        assert_eq!(runs(), 1);
    });
}

/// Код из схемы создаёт MSBuild: новая схема требует нового плана, но план для прежней остаётся и соседу, и после отката.
#[test]
fn each_codegen_input_keeps_its_own_plan() {
    let generate = r#"<Target Name="Generate" BeforeTargets="CoreCompile" Condition="'$(MSBuildProjectName)' == 'Core'">
    <PropertyGroup><SchemaName>$([System.IO.File]::ReadAllText('$(MSBuildProjectDirectory)/schema.txt').Trim())</SchemaName></PropertyGroup>
    <WriteLinesToFile File="$(IntermediateOutputPath)Schema.g.cs" Lines="public static class $(SchemaName) { }" Overwrite="true" />
    <ItemGroup><Compile Include="$(IntermediateOutputPath)Schema.g.cs" /></ItemGroup>
  </Target>"#;
    Bench::each(|bench| {
        let trees = ["first", "second"].map(|name| bench.worktree(name));
        let runs = trees.each_ref().map(|root| {
            fs::write(root.join("Core/schema.txt"), "Before").unwrap();
            fs::write(
                root.join("App/Use.cs"),
                "class Use { object X => typeof(Before); }",
            )
            .unwrap();
            count_msbuild(root, "Core", generate)
        });
        for root in &trees {
            let (ok, output) = bench.check(root);
            assert!(ok, "{output}");
        }
        assert_eq!(runs[0](), 1);

        fs::write(trees[1].join("Core/schema.txt"), "After").unwrap();
        let (ok, output) = bench.check(&trees[1]);
        assert!(!ok && output.contains("CS0246"), "{output}");
        assert_eq!(runs[0](), 2);

        // Соседу и откату MSBuild уже не нужен.
        let (ok, output) = bench.check(&trees[0]);
        assert!(ok, "{output}");
        fs::write(trees[1].join("Core/schema.txt"), "Before").unwrap();
        let (ok, output) = bench.check(&trees[1]);
        assert!(ok, "{output}");
        assert_eq!(runs[0](), 2);
    });
}

/// Проект может положить в атрибуты сборки полный путь. Длинную строку SDK разрезает, иногда посреди пути.
/// Режет он только строки короче 256 символов, поэтому добивка небольшая: путь к временной папке бывает длинным.
/// Результат всё равно общий, а файл в obj у каждого worktree свой.
#[test]
fn paths_in_assembly_attributes_stay_in_their_worktree() {
    let attributes = r#"<ItemGroup>
    <AssemblyAttribute Include="System.Reflection.AssemblyMetadataAttribute">
      <_Parameter1>Paths</_Parameter1>
      <_Parameter2>$([System.String]::new('$(MSBuildProjectDirectory)/').PadRight(70, 'x'))$(MSBuildProjectDirectory)$([System.String]::new('/').PadRight(10, 'y'))$(MSBuildProjectDirectory)</_Parameter2>
    </AssemblyAttribute>
  </ItemGroup>"#;
    Bench::each(|bench| {
        let trees = ["first", "second"].map(|name| bench.worktree(name));
        for root in &trees {
            let _ = count_msbuild(root, "Core", attributes);
        }
        let (ok, output) = bench.check(&trees[0]);
        assert!(ok, "{output}");
        let (ok, output) = bench.check(&trees[1]);
        assert!(
            ok && output.contains("projects 3, from cache 3"),
            "{output}"
        );

        let build = bench.stock_build(&trees[1]);
        assert!(build.status.success(), "{}", text(&build));
        let file = trees[1].join(format!(
            "Core/obj/Debug/{}/Core.AssemblyInfo.cs",
            bench.framework
        ));
        let before = fs::read_to_string(&file).unwrap();
        assert!(before.contains("\" +"), "SDK не разрезал строку: {before}");
        assert!(before.contains("second") && !before.contains("first"));
        let (ok, output) = bench.check(&trees[1]);
        assert!(ok, "{output}");
        assert_eq!(fs::read_to_string(&file).unwrap(), before);
    });
}

/// Подавители предупреждений обходят компиляцию в фоне. Обход не должен пережить проверку: её метаданные уже освобождены,
/// и воркер падал или отвечал ошибками, которых в коде нет. Гонка редкая, поэтому красных проверок много и сразу в четырёх worktree.
#[test]
fn suppressors_do_not_outlive_the_check() {
    let suppressor = r#"
[Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzer(Microsoft.CodeAnalysis.LanguageNames.CSharp)]
public sealed class Quiet : Microsoft.CodeAnalysis.Diagnostics.DiagnosticSuppressor
{
    public override System.Collections.Immutable.ImmutableArray<Microsoft.CodeAnalysis.SuppressionDescriptor> SupportedSuppressions { get; } =
        System.Collections.Immutable.ImmutableArray.Create(new Microsoft.CodeAnalysis.SuppressionDescriptor("Q1", "CS0169", "тест"));
    public override void ReportSuppressions(Microsoft.CodeAnalysis.Diagnostics.SuppressionAnalysisContext context) { }
}
"#;
    let mut broken: String = (0..400)
        .map(|i| format!("[assembly: System.Reflection.AssemblyMetadata(\"a{i}\", nameof(System.Xml.Linq.XElement))]\n"))
        .collect();
    broken += "class Broken { Missing _field; int _unused; }\n";
    Bench::each(|bench| {
        thread::scope(|scope| {
            for name in ["a", "b", "c", "d"] {
                let root = bench.worktree(name);
                let source = root.join("Gen/Gen.cs");
                let generator = fs::read_to_string(&source).unwrap() + suppressor;
                fs::write(&source, generator).unwrap();
                let broken = &broken;
                scope.spawn(move || {
                    for i in 0..60 {
                        fs::write(root.join("Core/Broken.cs"), format!("{broken}// {i}\n"))
                            .unwrap();
                        let output = bench
                            .command(common::dist_program(), &root.join("Core"))
                            .env("SFAH_PARALLEL", "8")
                            .arg("check")
                            .output()
                            .unwrap();
                        let output = text(&output);
                        assert!(
                            output.contains("1 errors,") && output.contains("CS0246"),
                            "{output}"
                        );
                    }
                });
            }
        });
        let log = fs::read_to_string(bench.temp.path().join("home/logs/daemon.log")).unwrap();
        assert!(!log.contains("повтор на новом воркере"), "{log}");
    });
}

/// Подавитель спрашивает семантическую модель: тело метода она связывает заново, ответ меняться не должен.
#[test]
fn suppressors_see_the_same_code_everywhere() {
    let suppressor = r#"
[Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzer(Microsoft.CodeAnalysis.LanguageNames.CSharp)]
public sealed class Quiet : Microsoft.CodeAnalysis.Diagnostics.DiagnosticSuppressor
{
    private static readonly Microsoft.CodeAnalysis.SuppressionDescriptor s_rule = new("Q1", "CS0219", "тест");
    public override System.Collections.Immutable.ImmutableArray<Microsoft.CodeAnalysis.SuppressionDescriptor> SupportedSuppressions { get; } =
        System.Collections.Immutable.ImmutableArray.Create(s_rule);
    public override void ReportSuppressions(Microsoft.CodeAnalysis.Diagnostics.SuppressionAnalysisContext context)
    {
        foreach (var diagnostic in context.ReportedDiagnostics)
        {
            var tree = diagnostic.Location.SourceTree!;
            var node = tree.GetRoot().FindNode(diagnostic.Location.SourceSpan);
            var symbol = Microsoft.CodeAnalysis.ModelExtensions.GetDeclaredSymbol(context.GetSemanticModel(tree), node);
            if (symbol is Microsoft.CodeAnalysis.ILocalSymbol { Type.SpecialType: Microsoft.CodeAnalysis.SpecialType.System_Int32 }
                && System.Linq.Enumerable.Contains(tree.Options.PreprocessorSymbolNames, "DEBUG"))
                context.ReportSuppression(Microsoft.CodeAnalysis.Diagnostics.Suppression.Create(s_rule, diagnostic));
        }
    }
}
"#;
    Bench::each(|bench| {
        let root = bench.worktree("tree");
        let source = root.join("Gen/Gen.cs");
        let generator = fs::read_to_string(&source).unwrap() + suppressor;
        fs::write(&source, generator).unwrap();
        let code = root.join("Core/Noise.cs");
        fs::write(
            &code,
            "static class Noise { static void M() { int quiet = 1; long loud = 1; } }\n",
        )
        .unwrap();
        let expect = |output: &Output, quiet: bool| {
            let output = text(output);
            assert!(
                output.contains("warning CS0219: The variable 'loud'"),
                "{output}"
            );
            assert_eq!(
                output.contains("warning CS0219: The variable 'quiet'"),
                !quiet,
                "{output}"
            );
        };
        let check = || {
            bench
                .command(
                    repository().join("artifacts/dist/bin/sfah"),
                    &root.join("Core"),
                )
                .env("SFAH_VERIFY_INCREMENTAL", "1")
                .args(["check", "-v"])
                .output()
                .unwrap()
        };
        expect(&check(), true);
        fs::write(
            &code,
            "static class Noise { static void M() { /* */ int quiet = 1; long loud = 1; } }\n",
        )
        .unwrap();
        let output = check();
        expect(&output, true);
        assert!(text(&output).contains("body   Core"), "{}", text(&output));

        // Без DEBUG подавитель молчит, хотя сам файл про этот символ не спрашивает.
        replace(
            &root.join("Directory.Build.props"),
            "<Nullable>",
            "<DefineConstants>OTHER</DefineConstants><DisableImplicitConfigurationDefines>true</DisableImplicitConfigurationDefines><Nullable>",
        );
        expect(&check(), false);
        replace(
            &root.join("Directory.Build.props"),
            "<DefineConstants>OTHER</DefineConstants><DisableImplicitConfigurationDefines>true</DisableImplicitConfigurationDefines>",
            "",
        );
        expect(&bench.stock_build(&root), true);
        for directory in ["bin", "obj/Debug"] {
            fs::remove_dir_all(root.join("Core").join(directory)).unwrap();
        }
        expect(&bench.build(&root, None), true);
    });
}

/// Копии сгенерированных файлов пишет только сборка, поэтому проверку они не должны лишать кэша.
#[test]
fn project_that_saves_generated_files_is_cached() {
    Bench::each(|bench| {
        let trees = ["first", "second"].map(|name| bench.worktree(name));
        for root in &trees {
            replace(
                &root.join("Directory.Build.props"),
                "<Nullable>",
                "<EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles><Nullable>",
            );
        }
        assert!(bench.check(&trees[0]).0);
        let (ok, output) = bench.check(&trees[1]);
        assert!(
            ok && output.contains("projects 3, from cache 3"),
            "{output}"
        );
    });
}

#[test]
fn single_project_is_checked_with_its_references() {
    Bench::each(|bench| {
        let (ok, output) = bench.check(&bench.worktree("tree").join("App"));
        assert!(ok && output.contains("projects 3"), "{output}");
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

/// Генератор, который видит пути: пишет их в `#line` внутри метода с лямбдами и await, как это делает Razor.
const PATHS_GENERATOR: &str = r##"using System.Linq;
using Microsoft.CodeAnalysis;

[Generator]
public sealed class PathGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterSourceOutput(context.CompilationProvider, static (output, compilation) =>
        {
            var path = compilation.SyntaxTrees.First(tree => tree.FilePath.EndsWith("Core.cs")).FilePath;
            output.AddSource("Paths.g.cs", $$"""
                namespace Core;
                public static class Mapped
                {
                    public static async System.Threading.Tasks.Task<int> Run(int seed)
                    {
                        var before = seed + 1;
                        System.Func<int, int> first = x => x + before; // {{path}}(5,1)
                #line 5 "{{path}}"
                        var middle = first(before);
                #line default
                        await System.Threading.Tasks.Task.Yield();
                #line 7 "{{path}}"
                        System.Func<int, int> second = x => { var inner = x * middle; return inner + before; };
                #line hidden
                        await System.Threading.Tasks.Task.Delay(0);
                        return second(middle);
                    }
                }
                file static class LocalInGenerated { public static int Value => 1; }
                """);
        });
}
"##;

impl Bench {
    /// Всё, что пишет компилятор: сборки, ссылочные сборки, PDB и документация.
    fn outputs(&self, root: &Path) -> Vec<(String, Vec<u8>)> {
        let mut files = Vec::new();
        for project in fs::read_dir(root).unwrap() {
            let project = project.unwrap().path();
            let folder = project.join("obj/Debug").join(self.framework);
            for folder in [folder.join("ref"), folder] {
                let Ok(entries) = fs::read_dir(&folder) else {
                    continue;
                };
                for path in entries.map(|entry| entry.unwrap().path()) {
                    if ["dll", "pdb", "xml"]
                        .iter()
                        .any(|kind| path.extension().is_some_and(|found| found == *kind))
                    {
                        files.push((
                            path.strip_prefix(root).unwrap().display().to_string(),
                            fs::read(&path).unwrap(),
                        ));
                    }
                }
            }
        }
        files.sort();
        assert!(!files.is_empty());
        files
    }

    /// Собирает решение в двух worktree с путями разной длины и сверяет второй со стоковым csc на том же месте.
    /// Возвращает, сколько его проектов не пришлось компилировать.
    fn build_in_second_worktree(&self, prepare: impl Fn(&Path)) -> String {
        self.build_in_worktree("the-second-worktree", prepare)
    }

    fn build_in_worktree(&self, second_name: &str, prepare: impl Fn(&Path)) -> String {
        let create = |name: &str| {
            let root = self.worktree(name);
            prepare(&root);
            root
        };
        let second = create(second_name);
        let output = self.stock_build(&second);
        assert!(output.status.success(), "{}", text(&output));
        let stock = self.outputs(&second);
        fs::remove_dir_all(&second).unwrap();

        let first = create("a");
        let output = self.build(&first, None);
        assert!(output.status.success(), "{}", text(&output));
        create(second_name);
        let output = self.build(&second, None);
        assert!(output.status.success(), "{}", text(&output));
        let ours = self.outputs(&second);
        let names = |files: &[(String, Vec<u8>)]| {
            files.iter().map(|file| file.0.clone()).collect::<Vec<_>>()
        };
        assert_eq!(names(&stock), names(&ours));
        let different: Vec<_> = stock
            .iter()
            .zip(&ours)
            .filter(|(stock, ours)| stock != ours)
            .map(|(stock, _)| &stock.0)
            .collect();
        assert!(
            different.is_empty(),
            "отличаются от стоковых: {different:?}"
        );
        let status = text(&self.sfah(&second, &["status"]));
        let line = status
            .lines()
            .find(|line| line.starts_with(&format!("{}: ", second.display())))
            .unwrap_or_else(|| panic!("{status}"));
        // Почему проект не перенесён, воркер пишет в журнал.
        let logs: String = fs::read_dir(self.temp.path().join("home/logs"))
            .unwrap()
            .map(|entry| entry.unwrap().path())
            .filter(|path| {
                path.file_name()
                    .unwrap()
                    .to_string_lossy()
                    .starts_with("roslyn")
            })
            .map(|path| fs::read_to_string(path).unwrap())
            .collect();
        format!(
            "{}\n{logs}\n{}",
            line.split("from cache ").nth(1).unwrap(),
            text(&output)
        )
    }
}

/// Пути второго worktree другой длины, и коммит у него свой, но заново он ничего не компилирует: в PDB, вложенных исходниках,
/// `#line`, именах file-типов, отметках ссылок, `CallerFilePath` и атрибутах пути и хеши заменяются, а сборки подписываются заново.
#[test]
fn second_worktree_reuses_the_build_and_matches_stock() {
    Bench::each(|bench| {
        let cached = bench.build_in_second_worktree(|root| {
            let commit = if root.ends_with("a") { "1" } else { "2" }.repeat(40);
            replace(
                &root.join("Directory.Build.props"),
                "<Nullable>",
                &format!("<SourceRevisionId>{commit}</SourceRevisionId><GenerateDocumentationFile>true</GenerateDocumentationFile><NoWarn>CS1591</NoWarn><Nullable>"),
            );
            fs::write(root.join("Gen/Paths.cs"), PATHS_GENERATOR).unwrap();
            fs::write(root.join("signing.snk"), include_bytes!("signing.snk")).unwrap();
            replace(
                &root.join("Core/Core.csproj"),
                "<ItemGroup>",
                "<PropertyGroup><SignAssembly>true</SignAssembly><AssemblyOriginatorKeyFile>../signing.snk</AssemblyOriginatorKeyFile></PropertyGroup><ItemGroup>",
            );
            fs::write(
                root.join("App/Where.cs"),
                "public static class Where { public static string Am(int i, [System.Runtime.CompilerServices.CallerFilePath] string path = \"\") => path; public static string I() => Am(1); }\n",
            )
            .unwrap();
            // Так тестовые проекты запоминают свою папку, например WebApplicationFactory.
            replace(
                &root.join("App/App.csproj"),
                "<ItemGroup>",
                "<ItemGroup><AssemblyMetadata Include=\"Folder\" Value=\"$(MSBuildProjectDirectory)/data\" /><AssemblyMetadata Include=\"Root\" Value=\"$(MSBuildProjectDirectory)\" />",
            );
            replace(&root.join("App/App.csproj"), "<OutputType>", "<DebugType>embedded</DebugType><EmbedAllSources>true</EmbedAllSources><OutputType>");
            fs::write(
                root.join("Core/Local.cs"),
                "namespace Core;\nfile sealed class Local { public int Value = 7; }\npublic static class UsesLocal\n{\n    private static readonly int[] s_table = [1, 2, 3, 4, 5, 6, 7, 8, 9];\n    public static int Get(int index)\n    {\n#line 100 \"virtual.txt\"\n        return new Local().Value + s_table[index];\n#line default\n    }\n}\n",
            )
            .unwrap();
        });
        assert!(
            cached.starts_with("3 of 3"),
            "{} из кэша {cached}",
            bench.sdk
        );
    });
}

/// PDB вложен в сборку сжатым, и байты зависят от того, какими частями он подан. Маленький PDB помещается в одну часть, поэтому методов много.
#[test]
fn second_worktree_reuses_a_large_embedded_pdb() {
    Bench::each(|bench| {
        let cached = bench.build_in_second_worktree(|root| {
            replace(&root.join("App/App.csproj"), "<OutputType>", "<DebugType>embedded</DebugType><OutputType>");
            let methods: String = (0..300)
                .map(|i| format!("    public static int M{i}(int x)\n    {{\n        var y = x + {i};\n        return y * {};\n    }}\n", i % 7))
                .collect();
            fs::write(root.join("App/Many.cs"), format!("public static class Many\n{{\n{methods}}}\n")).unwrap();
        });
        assert!(
            cached.starts_with("3 of 3"),
            "{} из кэша {cached}",
            bench.sdk
        );
    });
}

/// Настоящий Razor: номера тегов в созданном коде зависят от длины пути.
#[test]
fn second_worktree_reuses_razor_pages() {
    Bench::each(|bench| {
        let cached = bench.build_in_second_worktree(|root| {
            fs::write(root.join("Sample.slnx"), r#"<Solution><Project Path="Web/Web.csproj" /></Solution>"#).unwrap();
            for folder in ["App", "Core", "Gen"] {
                fs::remove_dir_all(root.join(folder)).unwrap();
            }
            let views = root.join("Web/Views");
            fs::create_dir_all(&views).unwrap();
            fs::write(root.join("Web/Web.csproj"), r#"<Project Sdk="Microsoft.NET.Sdk.Web" />"#).unwrap();
            fs::write(root.join("Web/Program.cs"), "public static class Program { public static void Main() { } }\n").unwrap();
            fs::write(root.join("Web/Shared.razor"), "@foreach (var item in new[] { 1, 2 })\n{\n    <p @onclick=\"() => _count += item\">@item @_count</p>\n}\n@code { private int _count; }\n").unwrap();
            fs::write(views.join("_ViewImports.cshtml"), "@addTagHelper *, Microsoft.AspNetCore.Mvc.TagHelpers\n@inject IServiceProvider Services\n").unwrap();
            for page in 0..12 {
                // Страницы разной длины: у части номеров меняется и число цифр.
                let forms = "<form asp-action=\"Save\" class=\"@name\"><a asp-action=\"@name\">@Services.GetHashCode()</a></form>\n".repeat(page * 3 + 1);
                fs::write(
                    views.join(format!("Page{page}.cshtml")),
                    format!("@{{ var name = \"n\"; Func<int, string> f = x => x + name; }}\n{forms}@f(1)\n@foreach (var c in name) {{ <script src=\"/x.js\" asp-append-version=\"true\"></script> }}\n"),
                )
                .unwrap();
            }
        });
        assert!(
            cached.starts_with("1 of 1"),
            "{} из кэша {cached}",
            bench.sdk
        );
    });
}

/// Путь попал в сам код App посреди строки, а в PDB Core вложен файл из `#line`, которого нет среди входов. Перенести такие сборки
/// точно нельзя, поэтому они компилируются, а Gen переносится.
#[test]
fn second_worktree_compiles_code_that_contains_its_path() {
    Bench::each(|bench| {
        let cached = bench.build_in_second_worktree(|root| {
            fs::write(root.join("Core/map.txt"), root.to_str().unwrap()).unwrap();
            replace(&root.join("Core/Core.csproj"), "<ItemGroup>", "<PropertyGroup><EmbedAllSources>true</EmbedAllSources></PropertyGroup><ItemGroup>");
            replace(&root.join("Core/Text.cs"), "    public static", "#line 1 \"map.txt\"\n    public static");
            // Код из obj, который склеивает путь с другой строкой.
            fs::create_dir_all(root.join("App/obj")).unwrap();
            fs::write(root.join("App/obj/Where.cs"), format!("public static class Where {{ public static string Am() => \"in \" + \"{}/x\"; }}\n", root.display())).unwrap();
            replace(&root.join("App/App.csproj"), "<ItemGroup>", "<ItemGroup><Compile Include=\"obj/Where.cs\" />");
        });
        assert!(
            cached.starts_with("1 of 3"),
            "{} из кэша {cached}",
            bench.sdk
        );
    });
}

/// Путь первого worktree и его коммит написаны в самих исходниках, а значит, во всех worktree одинаковы: в `#line`, в предупреждении
/// и в атрибуте. Заменять их путём второго нельзя.
#[test]
fn second_worktree_keeps_the_path_an_author_wrote() {
    keeps_the_path_an_author_wrote("the-second-worktree");
}

/// Worktree внутри основного: MSBuild передаёт компилятору и .editorconfig основного, хотя свой его отменил через root = true.
#[test]
fn second_worktree_inside_the_first_reuses_the_build() {
    Bench::each(|bench| {
        let cached = bench.build_in_worktree("a/.trees/second-worktree", |root| {
            fs::write(
                root.join(".editorconfig"),
                "root = true\n\n[*.cs]\ndotnet_diagnostic.CS0168.severity = warning\n",
            )
            .unwrap();
        });
        assert!(
            cached.starts_with("3 of 3"),
            "{} из кэша {cached}",
            bench.sdk
        );
    });
}

/// Путь с пробелом или не латиницей MSBuild передаёт компилятору в кавычках, а путь первого worktree — без них.
#[test]
fn second_worktree_with_a_quoted_path_reuses_the_build() {
    Bench::each(|bench| {
        let cached = bench.build_in_worktree("é ё/second-worktree", |_| {});
        assert!(
            cached.starts_with("3 of 3"),
            "{} из кэша {cached}",
            bench.sdk
        );
    });
}

/// Папка obj над самим worktree не делает его исходники созданными.
#[test]
fn second_worktree_under_obj_keeps_the_path_an_author_wrote() {
    keeps_the_path_an_author_wrote("obj/the-second-worktree");
}

fn keeps_the_path_an_author_wrote(second: &str) {
    Bench::each(|bench| {
        let first = common::real(bench.temp.path()).join("a");
        let answer = bench.build_in_worktree(second, |root| {
            let commit = if root.ends_with("a") { "1" } else { "2" }.repeat(40);
            replace(
                &root.join("Directory.Build.props"),
                "<Nullable>",
                &format!("<SourceRevisionId>{commit}</SourceRevisionId><Nullable>"),
            );
            fs::write(
                root.join("App/Grammar.cs"),
                format!(
                    "#warning in {0}/x\npublic static class Grammar\n{{\n    public static int Get(int x)\n    {{\n#line 10 \"{0}/grammar.y\"\n        return x + 1;\n#line default\n    }}\n}}\n",
                    first.display()
                ),
            )
            .unwrap();
            fs::write(
                root.join("Core/Version.cs"),
                format!("[assembly: System.Reflection.AssemblyMetadata(\"Base\", \"{}\")]\n", "1".repeat(40)),
            )
            .unwrap();
        });
        let message = format!("'in {}/x'", first.display());
        assert!(answer.contains(&message), "нет {message} в {answer}");
        // Gen переносится: в нём пути нет.
        assert!(answer.starts_with("1 of 3"), "{answer}");
    });
}

/// Константа с путём приходит в App из Core и совпадает с путём файла самого App. В App она стоит как строка, но заменять её нельзя.
#[test]
fn second_worktree_keeps_the_path_from_a_constant_of_another_project() {
    Bench::each(|bench| {
        let answer = bench.build_in_second_worktree(|root| {
            let first = root.with_file_name("a");
            fs::write(
                root.join("Core/Lib.cs"),
                format!("namespace Core;\npublic static class Lib {{ public const string Place = \"{}/App/Where.cs\"; }}\n", first.display()),
            )
            .unwrap();
            fs::write(root.join("App/Where.cs"), "public static class Where { public static string Am() => Core.Lib.Place; }\n").unwrap();
        });
        assert!(answer.starts_with("1 of 3"), "{answer}");
    });
}

/// Путь первого worktree целиком стоит в пути второго, а знак перед ним равен длине строки в атрибуте. Новое значение тогда содержит прежнее
/// вместе с байтом длины, и замена не кончалась. Нашло доказательство в verified/reuse.
#[test]
fn second_worktree_whose_path_ends_with_the_first_one_reuses_the_build() {
    Bench::each(|bench| {
        let first = common::real(bench.temp.path()).join("a");
        let folder = first.join("App").display().to_string();
        let file = format!(
            "{}.cs",
            "W".repeat(usize::from(b'd') - folder.len() - "/.cs".len())
        );
        let cached = bench.build_in_worktree(&format!("hold{}", first.display()), |root| {
            fs::write(
                root.join("App").join(&file),
                "public sealed class WhereAttribute([System.Runtime.CompilerServices.CallerFilePath] string path = \"\") : System.Attribute { public string Path => path; }\n[Where] public static class Marked;\n",
            )
            .unwrap();
        });
        assert!(
            cached.starts_with("3 of 3"),
            "{} из кэша {cached}",
            bench.sdk
        );
    });
}

/// Автор написал то же слово, которым кэш заменяет путь worktree.
#[test]
fn a_mark_that_an_author_wrote_is_not_a_place() {
    Bench::each(|bench| {
        let cached = bench.build_in_second_worktree(|root| {
            fs::write(root.join("Sample.slnx"), r#"<Solution><Project Path="Web/Web.csproj" /></Solution>"#).unwrap();
            for folder in ["App", "Core", "Gen"] {
                fs::remove_dir_all(root.join(folder)).unwrap();
            }
            fs::create_dir_all(root.join("Web/Views")).unwrap();
            fs::write(root.join("Web/Web.csproj"), r#"<Project Sdk="Microsoft.NET.Sdk.Web" />"#).unwrap();
            fs::write(root.join("Web/Program.cs"), "#warning in {sfah-root}/x\npublic static class Program { public static void Main() { } }\n").unwrap();
            fs::write(root.join("Web/Views/Page.cshtml"), "@{ var name = \"n\"; }\n<p>{sfah-root} @name</p>\n").unwrap();
        });
        assert!(cached.starts_with("0 of 1"), "{cached}");
        for name in ["the-second-worktree", "a", "a"] {
            let output = bench.check(&common::real(bench.temp.path()).join(name));
            assert!(output.1.contains("'in {sfah-root}/x'"), "{}", output.1);
        }
    });
}

/// `PathMap` скрывает корень от компилятора, но генератор его видит: путь из созданного файла попадает в код и в PDB,
/// и готовая сборка другому worktree не годится. Проект, у которого пути в созданных файлах нет, берётся из кэша.
#[test]
fn second_worktree_does_not_copy_a_path_that_path_map_missed() {
    Bench::each(|bench| {
        let answer = bench.build_in_second_worktree(|root| {
            replace(
                &root.join("Directory.Build.props"),
                "<Nullable>",
                "<PathMap>$(MSBuildThisFileDirectory)=/_/</PathMap><Nullable>",
            );
            fs::write(root.join("Gen/Paths.cs"), PATHS_GENERATOR).unwrap();
        });
        assert!(
            !answer.starts_with("0 of 3") && !answer.starts_with("3 of 3"),
            "{answer}"
        );
    });
}

/// `PathMap` заменяет папку, в которой лежат оба worktree: имя самого worktree остаётся в PDB, и соседу такая сборка не годится.
#[test]
fn second_worktree_does_not_copy_when_path_map_names_the_folder_above() {
    Bench::each(|bench| {
        let answer = bench.build_in_second_worktree(|root| {
            replace(
                &root.join("Directory.Build.props"),
                "<Nullable>",
                &format!(
                    "<PathMap>{}/=/_/</PathMap><Nullable>",
                    root.parent().unwrap().display()
                ),
            );
        });
        assert!(answer.starts_with("0 of 3"), "{answer}");
    });
}

/// Исходники называют второй worktree, полным путём и от своей папки. `PathMap` заменяет такой путь только в нём самом,
/// поэтому сборка первого, где он остался как есть, второму не годится.
#[test]
fn second_worktree_does_not_copy_when_its_own_path_is_in_the_source() {
    Bench::each(|bench| {
        let answer = bench.build_in_second_worktree(|root| {
            replace(
                &root.join("Directory.Build.props"),
                "<Nullable>",
                "<PathMap>$(MSBuildThisFileDirectory)=/_/</PathMap><Nullable>",
            );
            let second = root.with_file_name("the-second-worktree");
            for (file, path) in [
                ("Core/Full.cs", second.display().to_string()),
                ("App/Relative.cs", "../../the-second-worktree".to_owned()),
            ] {
                fs::write(
                    root.join(file),
                    format!("class Grammar\n{{\n    public static int Get(int x)\n    {{\n#line 10 \"{path}/grammar.y\"\n        return x + 1;\n#line default\n    }}\n}}\n"),
                )
                .unwrap();
            }
        });
        assert!(answer.starts_with("1 of 3"), "{answer}");
    });
}

/// Агенты держат worktree внутри репозитория, и MSBuild передаёт компилятору ещё и `.editorconfig` из папок над ним.
/// План такого worktree не годится самому репозиторию, где это его собственный файл, если корневой файл их не отменяет.
#[test]
fn worktree_inside_a_repository_sees_its_editorconfig() {
    Bench::each(|bench| {
        let settings = "[*.cs]\ndotnet_diagnostic.CS0219.severity = error\n";
        let create = |name: &str, config: Option<String>| {
            let root = bench.worktree(name);
            fs::write(
                root.join("Core/Unused.cs"),
                "class Unused { void Run() { int spare = 1; } }",
            )
            .unwrap();
            if let Some(config) = config {
                fs::write(root.join(".editorconfig"), config).unwrap();
            }
            root
        };
        let main = create("main", Some(settings.to_owned()));
        let inner = create("main/.trees/inner", None);
        let other = create("other", None);
        let (ok, output) = bench.check(&inner);
        assert!(!ok && output.contains("CS0219"), "{output}");
        let (ok, output) = bench.check(&other);
        assert!(ok, "{output}");
        let (ok, output) = bench.check(&main);
        assert!(
            !ok && output.contains("CS0219") && !output.contains("CS8700"),
            "{output}"
        );

        // С root = true верхний файл ничего не меняет, и результаты общие.
        let quiet = "root = true\n[*.cs]\ndotnet_diagnostic.CS0219.severity = none\n";
        for root in [&main, &inner] {
            fs::write(root.join(".editorconfig"), quiet).unwrap();
        }
        let (ok, output) = bench.check(&inner);
        assert!(ok, "{output}");
        let (ok, output) = bench.check(&main);
        assert!(ok && output.contains("from cache 3"), "{output}");
    });
}

#[test]
fn build_falls_back_to_stock_compiler() {
    Bench::each(|bench| {
        let root = bench.worktree("tree");
        let output = bench.build(&root, Some("/nonexistent"));
        assert!(output.status.success(), "{}", text(&output));
        assert!(text(&bench.sfah(&root, &["status"])).contains("not running"));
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
        common::kill(pid.parse().unwrap());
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

/// Диагностики о загрузке анализаторов без проекта, который дописывает MSBuild, и с путями от корня worktree.
fn loading(output: &str, root: &Path) -> Vec<String> {
    let prefix = format!("{}/", root.display());
    let mut lines: Vec<_> = output
        .lines()
        .filter(|line| line.contains(" CS803"))
        .map(|line| {
            let line = line.trim().trim_start_matches("CSC : ");
            let line = line.rfind(" [").map_or(line, |end| &line[..end]);
            line.replace(&prefix, "").replace("../", "")
        })
        .collect();
    lines.sort_unstable();
    lines.dedup();
    lines
}

/// Ссылки, с которыми собирается анализатор.
const ROSLYN: &str = r#"<ItemGroup><Reference Include="$(RoslynTargetsPath)/bincore/Microsoft.CodeAnalysis.dll" Private="false" /><Reference Include="$(RoslynTargetsPath)/bincore/Microsoft.CodeAnalysis.CSharp.dll" Private="false" /></ItemGroup>"#;

/// Анализатор, который падает при создании.
fn failing(name: &str) -> String {
    format!(
        r#"using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class {name} : DiagnosticAnalyzer
{{
    public {name}() => throw new System.InvalidOperationException("нарочно");
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray<DiagnosticDescriptor>.Empty;
    public override void Initialize(AnalysisContext context) {{ }}
}}
"#
    )
}

/// Анализатор положила в obj цель MSBuild, и у второго worktree его там нет. Сообщения называют тот же путь, что и csc.
#[test]
fn problems_of_an_analyzer_made_by_msbuild_name_its_own_path() {
    let made = r#"<Target Name="Made" BeforeTargets="CoreCompile" Condition="'$(MSBuildProjectName)' == 'Core'">
    <Copy SourceFiles="$(MSBuildThisFileDirectory)tools/Bad.dll;$(MSBuildThisFileDirectory)tools/Bad.pdb" DestinationFolder="$(IntermediateOutputPath)made" />
    <ItemGroup><Analyzer Include="$(MSBuildProjectDirectory)/$(IntermediateOutputPath)made/Bad.dll" /></ItemGroup>
  </Target>"#;
    Bench::each(|bench| {
        let tools = bench.worktree("tools");
        fs::create_dir_all(tools.join("Bad")).unwrap();
        fs::write(tools.join("Bad/Code.cs"), failing("Bad")).unwrap();
        fs::write(
            tools.join("Bad/Bad.csproj"),
            format!(r#"<Project Sdk="Microsoft.NET.Sdk">{ROSLYN}</Project>"#),
        )
        .unwrap();
        let output = bench.stock_build(&tools.join("Bad"));
        assert!(output.status.success(), "{}", text(&output));

        let trees = ["stock", "first", "second"].map(|name| {
            let root = bench.worktree(name);
            fs::create_dir_all(root.join("tools")).unwrap();
            for extension in ["dll", "pdb"] {
                let target = root.join("tools").join(format!("Bad.{extension}"));
                fs::write(target, bench.assembly(&tools, "Bad", extension)).unwrap();
            }
            let _ = count_msbuild(&root, "Core", made);
            root
        });
        let build = text(&bench.stock_build(&trees[0]));
        let expected = loading(&build, &trees[0]);
        assert!(
            expected.len() == 1 && expected[0].contains("Core/obj/Debug"),
            "{build}"
        );
        // Во втором раунде у второго worktree правка: ответ даёт корень, а не кэш.
        for round in 0..2 {
            for root in &trees[1..] {
                let (ok, output) = bench.check(root);
                assert!(ok && !output.contains("/cache/"), "{output}");
                assert_eq!(loading(&output, root), expected, "раунд {round}\n{output}");
                assert!(output.contains("Code.cs:line 7"), "{output}");
            }
            if round == 0 {
                replace(&trees[2].join("Core/Core.cs"), "hi {who}", "hello {who}");
            }
        }
        assert!(
            !trees[2]
                .join("Core/obj/Debug")
                .join(bench.framework)
                .join("made")
                .exists()
        );
    });
}

/// Анализатор без анализатора внутри, с падающим конструктором и не сборка вовсе: csc сообщает об этом ещё до проверки.
#[test]
fn analyzer_loading_problems_are_reported_like_csc() {
    Bench::each(|bench| {
        let write = |path: PathBuf, text: &str| {
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, text).unwrap();
        };
        let project =
            |content: &str| format!(r#"<Project Sdk="Microsoft.NET.Sdk">{content}</Project>"#);
        let tools = bench.worktree("tools");
        for (name, code) in [
            ("Bad", failing("Bad")),
            (
                "Odd",
                "[Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzer(\"C#\")] public sealed class Odd { }".to_owned(),
            ),
        ] {
            write(tools.join(name).join("Code.cs"), &code);
            write(tools.join(name).join(format!("{name}.csproj")), &project(ROSLYN));
            let output = bench.stock_build(&tools.join(name));
            assert!(output.status.success(), "{}", text(&output));
        }
        let tree = |name: &str| {
            let root = bench.worktree(name);
            for tool in ["Bad", "Odd"] {
                for extension in ["dll", "pdb"] {
                    let target = root.join("tools").join(format!("{tool}.{extension}"));
                    fs::create_dir_all(target.parent().unwrap()).unwrap();
                    fs::write(target, bench.assembly(&tools, tool, extension)).unwrap();
                }
            }
            write(root.join("tools/Broken.dll"), "не сборка");
            write(root.join("Own/Own.cs"), &failing("Own"));
            write(root.join("Own/Own.csproj"), &project(ROSLYN));
            write(
                root.join("Late/Late.cs"),
                "public static class Late { public static int M() => 1; }",
            );
            write(
                root.join("Late/Late.csproj"),
                &project(
                    r#"<PropertyGroup><Quiet /></PropertyGroup><ItemGroup><Analyzer Include="$(MSBuildProjectDirectory)/../tools/*.dll" /><ProjectReference Include="../Own/Own.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" /></ItemGroup>"#,
                ),
            );
            root
        };
        let set =
            |root: &Path, from: &str, to: &str| replace(&root.join("Late/Late.csproj"), from, to);
        let check = |root: &Path| {
            let output = bench
                .command(
                    repository().join("artifacts/dist/bin/sfah"),
                    &root.join("Late"),
                )
                .env("SFAH_VERIFY_INCREMENTAL", "1")
                .args(["check", "-v", "--limit", "0"])
                .output()
                .unwrap();
            let answer = text(&output);
            assert!(
                !answer.contains("differed") && !answer.contains("/analyzers/"),
                "{answer}"
            );
            (output.status.success(), loading(&answer, root), answer)
        };
        let (quiet, errors) = (
            "<NoWarn>$(NoWarn);CS8032;CS8033;CS8034</NoWarn>",
            "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>",
        );

        // Корень молчит, но помнит, что загрузилось не всё.
        let first = tree("first");
        set(&first, "<Quiet />", quiet);
        let (ok, found, answer) = check(&first);
        assert!(ok && found.is_empty(), "{answer}");

        let second = tree("second");
        set(&second, "<Quiet />", "<Quiet>1</Quiet>");
        let expected = loading(&text(&bench.stock_build(&second.join("Late"))), &second);
        for id in ["CS8032", "CS8033", "CS8034"] {
            assert!(
                expected.iter().any(|line| line.contains(id)),
                "{expected:?}"
            );
        }
        assert_eq!(expected.len(), 4, "{expected:?}");
        let (ok, found, answer) = check(&second);
        assert!(ok && answer.contains("body   Late"), "{answer}");
        assert_eq!(found, expected, "{answer}");
        assert!(
            answer.contains("Own..ctor() in ../Own/Own.cs:line 7"),
            "{answer}"
        );

        // Готовый ответ с диска, свой и чужой: пути каждый раз свои.
        let (ok, found, answer) = check(&second);
        assert!(ok && answer.contains("cache  Late"), "{answer}");
        assert_eq!(found, expected, "{answer}");
        let third = tree("third");
        set(&third, "<Quiet />", "<Quiet>1</Quiet>");
        let (ok, found, answer) = check(&third);
        assert!(ok && answer.contains("cache  Late"), "{answer}");
        assert_eq!(found, expected, "{answer}");
        assert!(
            answer.contains("Own..ctor() in ../Own/Own.cs:line 7"),
            "{answer}"
        );

        // Предупреждения стали ошибками: и у нового worktree при готовом корне, и повторно.
        set(&third, "<Quiet>1</Quiet>", errors);
        let build = bench.stock_build(&third.join("Late"));
        assert!(!build.status.success());
        let expected = loading(&text(&build), &third);
        assert!(
            expected.iter().all(|line| line.starts_with("error ")),
            "{expected:?}"
        );
        for _ in 0..2 {
            let (ok, found, answer) = check(&third);
            assert!(!ok, "{answer}");
            assert_eq!(found, expected, "{answer}");
        }
    });
}
