//! Проверка правок: после каждой заново связываются только затронутые файлы, а ответ должен быть как у полной проверки.
//! С `SFAH_VERIFY_INCREMENTAL=1` воркер сам сверяет каждый такой ответ с полной проверкой без кэша, расхождение — ошибка.
//! Вдобавок каждый тест заканчивается сравнением с `sfah check --no-cache`.
//! Воркер на Windows тот же самый, а один из тестов сам говорит с ним через Unix-сокет, поэтому набор только для Unix.
#![cfg(unix)]

use std::fs;
use std::os::unix::net::UnixStream;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};

use serde_json::{Value, json};
use tempfile::TempDir;

const SDKS: [(&str, &str); 2] = [("10.0.404", "net10.0"), ("11.0.100", "net11.0")];

struct Bench {
    temp: TempDir,
    root: PathBuf,
}

impl Drop for Bench {
    fn drop(&mut self) {
        let _ = self.command(&["stop"]).output();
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

/// Диагностики без порядка и без строки с итогом: в ней время.
fn diagnostics(output: &str) -> Vec<&str> {
    let mut lines: Vec<_> = output
        .lines()
        .filter(|line| line.contains(" error ") || line.contains(" warning "))
        .collect();
    lines.sort_unstable();
    lines
}

impl Bench {
    /// Прогоняет сценарий для каждого SDK на решении Root ← Direct ← Far, уже проверенном один раз.
    fn each(scenario: impl Fn(&Bench)) {
        for (sdk, framework) in SDKS {
            let bench = Bench::new(sdk, framework);
            let output = bench.check(true);
            assert!(!output.contains("тела"), "{output}");
            scenario(&bench);
            let (quick, full) = (bench.run(&["check"]), bench.run(&["check", "--no-cache"]));
            assert_eq!(quick.0, full.0);
            assert_eq!(diagnostics(&quick.1), diagnostics(&full.1));
        }
    }

    fn new(sdk: &str, framework: &str) -> Bench {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().canonicalize().unwrap().join("tree");
        copy(&repository().join("tests/layers"), &root);
        fs::write(root.join(".git"), "gitdir: elsewhere").unwrap();
        fs::write(
            root.join("global.json"),
            format!(r#"{{"sdk":{{"version":"{sdk}"}}}}"#),
        )
        .unwrap();
        let properties = format!(
            "<Project><PropertyGroup><TargetFramework>{framework}</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>"
        );
        fs::write(root.join("Directory.Build.props"), properties).unwrap();
        Bench { temp, root }
    }

    fn command(&self, args: &[&str]) -> Command {
        let mut command = Command::new(repository().join("artifacts/dist/bin/sfah"));
        command
            .args(args)
            .current_dir(&self.root)
            .env("SFAH_HOME", self.temp.path().join("home"))
            .env("SFAH_MEMORY_MB", "1024")
            .env("SFAH_PARALLEL", "1")
            .env("SFAH_VERIFY_INCREMENTAL", "1");
        command
    }

    fn run(&self, args: &[&str]) -> (bool, String) {
        let output = self.command(args).output().expect("сначала mise run build");
        let text = String::from_utf8_lossy(&output.stdout).into_owned()
            + &String::from_utf8_lossy(&output.stderr);
        assert!(!text.contains("разошлась"), "{text}");
        (output.status.success(), text)
    }

    fn check(&self, expected: bool) -> String {
        let (ok, output) = self.run(&["check", "-v"]);
        assert_eq!(ok, expected, "{output}");
        output
    }

    /// Правит файл и проверяет решение. Проекты из `bodies` должны быть проверены как правка, без полной проверки.
    fn edit(&self, file: &str, from: &str, to: &str, bodies: &[&str], errors: &[&str]) -> String {
        let path = self.root.join(file);
        let content = fs::read_to_string(&path).unwrap();
        assert!(content.contains(from), "{from} нет в {file}");
        fs::write(&path, content.replacen(from, to, 1)).unwrap();
        let output = self.check(errors.is_empty());
        for project in bodies {
            assert!(
                output.contains(&format!("тела  {project} ")),
                "{project} проверен не как правка\n{output}"
            );
        }
        for error in errors {
            assert!(output.contains(error), "нет {error}\n{output}");
        }
        output
    }
}

#[test]
fn edits_inside_bodies() {
    Bench::each(|bench| {
        let api = "Root/Api.cs";
        let root = &["Root"][..];
        let output = bench.edit(api, "=> 1;", "=> 1; // один", root, &[]);
        assert!(output.contains("кэш   Direct"), "{output}");
        bench.edit(api, "=> 1;", "=> 2;", root, &[]);
        bench.edit(api, "=> 2;", "=> \"2\";", root, &["CS0029"]);
        // Та же ошибка во второй раз не должна пропасть.
        bench.edit(api, "=> \"2\";", "=>  \"2\";", root, &["CS0029"]);
        bench.edit(api, "=>  \"2\";", "=> 2", root, &["CS1002"]);
        let output = bench.edit(api, "=> 2", "{ int unused = 1; return 2; }", root, &[]);
        assert!(output.contains("CS0219"), "{output}");
        // Правка отменена: результат тот же, что у первой проверки.
        fs::copy(
            repository().join("tests/layers").join(api),
            bench.root.join(api),
        )
        .unwrap();
        assert!(bench.check(true).contains("from cache 3"));
    });
}

#[test]
fn edits_of_usings() {
    Bench::each(|bench| {
        let api = "Root/Api.cs";
        let root = &["Root"][..];
        bench.edit(api, "using System.Text;\n", "", root, &["CS0246"]);
        bench.edit(
            api,
            "namespace Root;",
            "using System.Text;\nnamespace Root;",
            &[],
            &[],
        );
        bench.edit(
            api,
            "namespace Root;",
            "using System.Reflection;\nnamespace Root;",
            root,
            &[],
        );
        // Сигнатура перестаёт связываться из-за using.
        bench.edit(
            api,
            "public static int Spare() => 1;",
            "public static StringBuilder? Spare() => null;",
            root,
            &[],
        );
        bench.edit(api, "using System.Text;\n", "", root, &["CS0246"]);
    });
}

#[test]
fn fields_become_used_and_unused() {
    Bench::each(|bench| {
        let fields = "Root/Fields.cs";
        let root = &["Root"][..];
        let output = bench.edit(fields, "=> idle;", "=> 0;", root, &[]);
        assert!(output.contains("CS0414"), "{output}");
        let output = bench.edit(fields, "int idle = 1;", "int idle;", root, &[]);
        assert!(output.contains("CS0169"), "{output}");
        let output = bench.edit(fields, "=> 0;", "=> idle;", root, &[]);
        assert!(output.contains("CS0649"), "{output}");
        let output = bench.edit(fields, "int idle;", "int idle = 2;", root, &[]);
        assert!(!output.contains("Counter.idle"), "{output}");

        // О поле другого файла судят все его читатели и писатели.
        assert!(output.contains("Slot.value"), "{output}");
        let output = bench.edit(
            fields,
            "++total;",
            "++total + new Slot { value = 1 }.value;",
            &[],
            &[],
        );
        assert!(!output.contains("Slot.value"), "{output}");
        let output = bench.edit(
            "Root/Api.cs",
            "=> 1;",
            "{ new Slot().value = 1; return 1; }",
            &[],
            &[],
        );
        assert!(!output.contains("Slot.value"), "{output}");
        bench.edit(fields, " + new Slot { value = 1 }.value", "", &[], &[]);
        let output = bench.edit(
            "Root/Api.cs",
            "{ new Slot().value = 1; return 1; }",
            "=> 1;",
            &[],
            &[],
        );
        assert!(output.contains("CS0649"), "{output}");
    });
}

#[test]
fn member_changes_reach_unchanged_files() {
    Bench::each(|bench| {
        let api = "Root/Api.cs";
        let root = &["Root"][..];
        // Все диагностики в Users.cs, который не менялся.
        let output = bench.edit(
            api,
            "public static int Spare() => 1;",
            "public static int Added() => 1;",
            root,
            &[],
        );
        assert!(
            output.contains("CS1574"),
            "нет предупреждения о cref\n{output}"
        );
        bench.edit(
            api,
            "int Measure(string",
            "int Length(string",
            root,
            &["CS0117", "Users.cs"],
        );
        bench.edit(api, "int Length(string", "int Measure(string", &[], &[]);
        bench.edit(
            api,
            "int Measure(string text) => text.Length",
            "string Measure(string text) => text",
            root,
            &["CS0029", "Users.cs"],
        );
        bench.edit(
            api,
            "string Measure(string text) => text",
            "int Measure(string text) => text.Length",
            &[],
            &[],
        );
        bench.edit(
            api,
            "public static int Measure(string text) => text.Length;",
            "",
            root,
            &["CS0117", "Users.cs"],
        );
        bench.edit(
            api,
            "public static int Added",
            "public static int Measure(string text) => 1; public static int Added",
            root,
            &[],
        );
        // Новая перегрузка подходит лучше, и тип результата другой.
        bench.edit(
            api,
            "public static int Added",
            "internal static int Pick(string value) => 1; public static int Added",
            root,
            &["CS1061", "Users.cs"],
        );
    });
}

#[test]
fn partial_types_are_checked_together() {
    Bench::each(|bench| {
        let (first, second) = ("Root/Parts.First.cs", "Root/Parts.Second.cs");
        let root = &["Root"][..];
        let output = bench.edit(second, "=> shared = value;", "{ }", root, &[]);
        assert!(
            output.contains("CS0649") && output.contains("Parts.First.cs"),
            "{output}"
        );
        bench.edit(second, "{ }", "=> shared = value;", &[], &[]);
        bench.edit(
            first,
            "int shared;",
            "string shared = \"\";",
            root,
            &["CS0029", "Parts.Second.cs"],
        );
        bench.edit(first, "string shared = \"\";", "int shared;", &[], &[]);
        bench.edit(
            second,
            "void Write(int value)",
            "int Read()",
            root,
            &["CS0111"],
        );
    });
}

#[test]
fn api_changes_reach_dependent_projects() {
    Bench::each(|bench| {
        let api = "Root/Api.cs";
        // Не ломает никого: ссылочная сборка Direct прежняя, но Far ссылается и на Root.
        let output = bench.edit(
            api,
            "int Spare()",
            "int Spare(int value = 0)",
            &["Root", "Direct", "Far"],
            &[],
        );
        assert!(output.contains("from cache 0"), "{output}");

        // Ломает только Far, который видит член Root через тип из Direct.
        let output = bench.edit(
            api,
            "string Inherited()",
            "string Renamed()",
            &["Root", "Direct", "Far"],
            &["CS1061", "Far.cs"],
        );
        assert!(!output.contains("Direct.cs"), "{output}");
        bench.edit(api, "string Renamed()", "string Inherited()", &[], &[]);

        // Молча меняет выбранную перегрузку: Quiet.cs собирается и с ней, а Derived.Name уже нет.
        let output = bench.edit(
            api,
            "public static int Spare",
            "public static int Pick(int value) => value; public static int Spare",
            &["Direct"],
            &["CS1061", "Direct.cs"],
        );
        assert!(!output.contains("Quiet.cs"), "{output}");
        bench.edit(
            "Direct/Direct.cs",
            "Api.Pick(4).PadLeft(9)",
            "Api.Pick(4).ToString()",
            &["Direct"],
            &[],
        );

        // Значение константы входит в её объявление, и пользователи проверяются с новым.
        bench.edit(
            api,
            "public static int Spare",
            "public const byte Limit = 1; public static int Spare",
            &["Root", "Direct", "Far"],
            &[],
        );
        bench.edit(
            "Far/Far.cs",
            "public static string Run",
            "public static byte Edge = Root.Api.Limit; public static string Run",
            &["Far"],
            &[],
        );
        bench.edit(
            api,
            "const byte Limit = 1",
            "const int Limit = 1000",
            &["Root", "Direct", "Far"],
            &["CS0031", "Far.cs"],
        );
    });
}

/// Правка тела в Root не меняет ссылочную сборку, и дальше него проверка не идёт.
#[test]
fn unchanged_reference_assembly_stops_the_check() {
    Bench::each(|bench| {
        let output = bench.edit("Root/Api.cs", "=> 1;", "=> 3;", &["Root"], &[]);
        assert!(
            output.contains("кэш   Direct") && output.contains("кэш   Far"),
            "{output}"
        );
        // Direct меняется внутри, Far остаётся в кэше.
        let output = bench.edit(
            "Direct/Direct.cs",
            "PadLeft(9)",
            "PadRight(9)",
            &["Direct"],
            &[],
        );
        assert!(
            output.contains("кэш   Root") && output.contains("кэш   Far"),
            "{output}"
        );
    });
}

fn send(endpoint: &Path, message: &Value) -> Value {
    let mut stream = UnixStream::connect(endpoint).unwrap();
    let body = serde_json::to_vec(message).unwrap();
    let length = u32::try_from(body.len()).unwrap().to_le_bytes();
    std::io::Write::write_all(&mut stream, &[&length[..], &body].concat()).unwrap();
    let mut header = [0; 4];
    std::io::Read::read_exact(&mut stream, &mut header).unwrap();
    let mut answer = vec![0; u32::from_le_bytes(header) as usize];
    std::io::Read::read_exact(&mut stream, &mut answer).unwrap();
    serde_json::from_slice(&answer).unwrap()
}

/// Отменённый запрос отвечает сразу и ничего не оставляет в кэше. Здесь тест сам говорит с воркером вместо демона.
#[test]
fn cancelled_check_leaves_no_trace() {
    for (sdk, framework) in SDKS {
        let bench = Bench::new(sdk, framework);
        let sdks = Command::new("dotnet").arg("--list-sdks").output().unwrap();
        let sdks = String::from_utf8(sdks.stdout).unwrap();
        let line = sdks.lines().find(|line| line.starts_with(sdk)).unwrap();
        let base = line.split(['[', ']']).nth(1).unwrap();
        let (endpoint, cache) = (
            bench.root.with_file_name("pipe"),
            bench.root.with_file_name("cache"),
        );
        let mut worker = Command::new("dotnet")
            .arg(repository().join(format!(
                "artifacts/dist/libexec/sfah/workers/roslyn-{sdk}/sfah-worker-roslyn.dll"
            )))
            .args([
                "--roslyn",
                &format!("{base}/{sdk}/Roslyn/bincore"),
                "--sdk",
                sdk,
                "--dotnet",
                "dotnet",
            ])
            .args(["--parallel", "1", "--memory", "1073741824"])
            .arg("--pipe")
            .arg(&endpoint)
            .arg("--cache")
            .arg(&cache)
            .stdin(Stdio::piped())
            .spawn()
            .unwrap();
        let started = Instant::now();
        while !endpoint.exists() {
            assert!(
                started.elapsed() < Duration::from_secs(20),
                "воркер не запустился"
            );
            std::thread::sleep(Duration::from_millis(20));
        }

        let check = |id: u64| {
            send(
                &endpoint,
                &json!({"op": "check", "id": id, "args": [], "target": "", "configuration": "Debug", "tempDir": "", "cwd": bench.root, "root": bench.root}),
            )
        };
        assert_eq!(
            send(&endpoint, &json!({"op": "cancel", "id": 77}))["error"],
            Value::Null
        );
        std::thread::scope(|scope| {
            let running = scope.spawn(|| check(1));
            // Первые секунды уходят на MSBuild, запрос точно ещё идёт.
            std::thread::sleep(Duration::from_millis(300));
            let cancelled = Instant::now();
            send(&endpoint, &json!({"op": "cancel", "id": 1}));
            let answer = running.join().unwrap();
            assert!(
                answer["error"].as_str().unwrap().contains("отменён"),
                "{answer}"
            );
            assert!(
                cancelled.elapsed() < Duration::from_secs(5),
                "запрос дошёл до конца"
            );
        });
        assert!(!cache.join("plans").exists() && !cache.join("results").exists());

        let answer = check(2);
        assert_eq!(
            (&answer["exitCode"], &answer["error"]),
            (&json!(0), &Value::Null),
            "{answer}"
        );
        assert_eq!(answer["cachedProjects"], 0);
        send(&endpoint, &json!({"op": "shutdown"}));
        worker.wait().unwrap();
    }
}

/// Генератор, который перехватывает каждый вызов `Measure` и выбирает замену по параметрам разбора файла.
const INTERCEPTING: &str = r#"
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

[Generator]
public sealed class Intercepting : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var calls = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "Measure" } },
            static (c, token) => (Location: c.SemanticModel.GetInterceptableLocation((InvocationExpressionSyntax)c.Node, token),
                IsText: !c.Node.SyntaxTree.Options.PreprocessorSymbolNames.Contains("BROKEN"))).Collect();
        context.RegisterSourceOutput(calls, static (output, found) =>
        {
            if (found.All(call => call.Location is null))
                return;
            var text = new StringBuilder("""
                namespace System.Runtime.CompilerServices
                {
                    [global::System.AttributeUsage(global::System.AttributeTargets.Method, AllowMultiple = true)]
                    file sealed class InterceptsLocationAttribute(int version, string data) : global::System.Attribute { }
                }
                namespace Made
                {
                    file static class Interceptors
                    {

                """);
            foreach (var (call, index) in found.Select((call, index) => (call, index)).Where(pair => pair.call.Location is not null))
                text.AppendLine($"{call.Location!.GetInterceptsLocationAttributeSyntax()} public static int M{index}({(call.IsText ? "string" : "long")} text) => {index};");
            output.AddSource("Intercepted.g.cs", text.Append("}}").ToString());
        });
    }
}
"#;

#[test]
fn intercepted_calls_follow_the_edits() {
    Bench::each(|bench| {
        let write = |file: &str, text: &str| {
            let path = bench.root.join(file);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, text).unwrap();
        };
        write("Gen/Gen.cs", INTERCEPTING);
        write(
            "Gen/Gen.csproj",
            r#"<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><Reference Include="$(RoslynTargetsPath)/bincore/Microsoft.CodeAnalysis.dll" Private="false" /><Reference Include="$(RoslynTargetsPath)/bincore/Microsoft.CodeAnalysis.CSharp.dll" Private="false" /></ItemGroup></Project>"#,
        );
        write(
            "Layers.slnx",
            r#"<Solution><Project Path="Gen/Gen.csproj" /><Project Path="Root/Root.csproj" /><Project Path="Direct/Direct.csproj" /><Project Path="Far/Far.csproj" /></Solution>"#,
        );
        let project = |defines: &str| {
            write(
                "Root/Root.csproj",
                &format!(
                    r#"<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><InterceptorsNamespaces>Made</InterceptorsNamespaces><DefineConstants>{defines}</DefineConstants></PropertyGroup><ItemGroup><ProjectReference Include="../Gen/Gen.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" /></ItemGroup></Project>"#
                ),
            );
        };
        project("FIRST");
        // Новый воркер начинает с корня, где перехватчики уже есть.
        assert!(bench.run(&["stop"]).0);
        bench.check(true);

        let (users, api, root) = ("Root/Users.cs", "Root/Api.cs", &["Root"][..]);
        // Вызов сдвинулся, перехватчик привязан к новому тексту.
        bench.edit(users, "=> Api.Measure", "=> 1 + Api.Measure", root, &[]);
        // Правка в стороне, перехват прежний.
        bench.edit(api, "=> 1;", "=> 2;", root, &[]);
        // Перехватчик появился ещё в одном файле и исчез в первом.
        bench.edit(api, "=> 2;", "=> Api.Measure(\"x\");", root, &[]);
        bench.edit(users, "Api.Measure(\"text\")", "4", root, &[]);
        // Подпись вызванного метода разошлась с перехватчиком, виноват сгенерированный файл.
        bench.edit(
            api,
            "Measure(string text) => text.Length",
            "Measure(object text) => 0",
            &[],
            &["CS9144"],
        );
        bench.edit(
            api,
            "Measure(object text) => 0",
            "Measure(string text) => text.Length + 1",
            root,
            &[],
        );
        // Тексты не менялись, но генератор прочёл параметры разбора.
        project("FIRST;BROKEN");
        let output = bench.check(false);
        assert!(output.contains("CS9144"), "{output}");
        project("FIRST;OTHER");
        let output = bench.check(true);
        assert!(output.contains("тела  Root"), "{output}");
    });
}

#[test]
fn worktrees_differ_from_one_root() {
    let bench = Bench::new(SDKS[1].0, SDKS[1].1);
    bench.check(true);
    let other = |name: &str, change: &dyn Fn(&Path)| {
        let root = bench.temp.path().canonicalize().unwrap().join(name);
        copy(&bench.root, &root);
        change(&root);
        let at = |args: &[&str]| {
            let output = bench.command(args).current_dir(&root).output().unwrap();
            let text = String::from_utf8_lossy(&output.stdout).into_owned()
                + &String::from_utf8_lossy(&output.stderr);
            assert!(!text.contains("разошлась"), "{name}: {text}");
            (output.status.success(), text)
        };
        let quick = at(&["check", "-v"]);
        assert!(quick.1.contains("тела  Root"), "{name}: {}", quick.1);
        let full = at(&["check", "--no-cache"]);
        assert_eq!(quick.0, full.0, "{name}");
        assert_eq!(diagnostics(&quick.1), diagnostics(&full.1), "{name}");
        quick.1
    };
    let property = |text: &'static str| {
        move |root: &Path| {
            let path = root.join("Root/Root.csproj");
            let project = fs::read_to_string(&path).unwrap();
            fs::write(
                path,
                project.replacen("</PropertyGroup>", &format!("{text}</PropertyGroup>"), 1),
            )
            .unwrap();
        }
    };
    other(
        "symbol",
        &property("<DefineConstants>$(DefineConstants);UNUSED</DefineConstants>"),
    );
    other("silence", &property("<NoWarn>$(NoWarn);CS0649</NoWarn>"));
    other("optimized", &property("<Optimize>true</Optimize>"));
    other("added", &|root| {
        fs::write(
            root.join("Root/Added.cs"),
            "namespace Root; public static class Added { public static int One() => Api.Spare(); }",
        )
        .unwrap();
    });
    let output = other("removed", &|root| {
        fs::remove_file(root.join("Root/Parts.Second.cs")).unwrap();
    });
    assert!(output.contains("CS0649"), "{output}");
    let output = other("broken", &|root| {
        fs::remove_file(root.join("Root/Api.cs")).unwrap();
    });
    assert!(output.contains("CS0103"), "{output}");

    let status = bench.run(&["status"]).1;
    assert!(status.contains("roots 3,"), "{status}");
    assert!(status.contains("checks by a root "), "{status}");

    // Корень живёт дольше worktree, в котором его проверили.
    fs::rename(&bench.root, bench.temp.path().join("gone")).unwrap();
    let path = bench.temp.path().canonicalize().unwrap();
    fs::rename(path.join("gone"), path.join("elsewhere")).unwrap();
    let output = bench
        .command(&["check", "-v"])
        .current_dir(path.join("elsewhere"))
        .output()
        .unwrap();
    assert!(output.status.success());
    fs::rename(path.join("elsewhere"), &bench.root).unwrap();
}
