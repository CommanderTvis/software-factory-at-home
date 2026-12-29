//! Проверка правок: после каждой заново связываются только затронутые файлы, а ответ должен быть как у полной проверки.
//! С `SFAH_VERIFY_INCREMENTAL=1` воркер сам сверяет каждый такой ответ с полной проверкой без кэша, расхождение — ошибка.
//! Вдобавок каждый тест заканчивается сравнением с `sfah check --no-cache`.
//! Воркер на Windows тот же самый, а один из тестов сам говорит с ним через Unix-сокет, поэтому набор только для Unix.
#![cfg(unix)]

use std::fs;
use std::os::unix::net::UnixStream;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::time::{Duration, Instant};

use serde_json::{Value, json};
use tempfile::TempDir;

const SDKS: [(&str, &str); 2] = [("10.0.404", "net10.0"), ("11.0.100", "net11.0")];

struct Bench {
    temp: TempDir,
    root: PathBuf,
    sdk: String,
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
            assert!(!output.contains("body "), "{output}");
            scenario(&bench);
            let (quick, full) = (bench.run(&["check"]), bench.run(&["check", "--no-cache"]));
            assert_eq!(quick.0, full.0);
            assert_eq!(diagnostics(&quick.1), diagnostics(&full.1));
        }
    }

    fn new(sdk: &str, framework: &str) -> Bench {
        Bench::of("tests/layers", sdk, framework)
    }

    fn of(solution: &str, sdk: &str, framework: &str) -> Bench {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().canonicalize().unwrap().join("tree");
        copy(&repository().join(solution), &root);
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
        Bench {
            temp,
            root,
            sdk: sdk.into(),
        }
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
        assert!(!text.contains("differed"), "{text}");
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
                output.contains(&format!("body   {project} ")),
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
        assert!(output.contains("cache  Direct"), "{output}");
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

/// Операторы вне типов в библиотеке — ошибка, хотя сами по себе они верны.
#[test]
fn statements_outside_types_in_a_library() {
    Bench::each(|bench| {
        let (loose, more) = ("Root/Loose.cs", "Root/More.cs");
        fs::write(bench.root.join(loose), "// пусто\n").unwrap();
        fs::write(bench.root.join(more), "// пусто\n").unwrap();
        bench.check(true);
        let root = &["Root"][..];
        let statement = "System.Console.WriteLine();\n";
        bench.edit(
            loose,
            "// пусто\n",
            statement,
            root,
            &["CS8805", "Loose.cs"],
        );
        // Файл с ошибкой не тронут, а правка в другом.
        bench.edit("Root/Api.cs", "=> 1;", "=> 2;", root, &["CS8805"]);
        bench.edit(more, "// пусто\n", statement, &[], &["CS8802"]);
        bench.edit(loose, statement, "", &[], &["CS8805", "More.cs"]);
        bench.edit(more, statement, "", root, &[]);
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

/// Атрибуты сборки меняют то, что о её типах узнают зависимые, хотя сами типы прежние.
#[test]
fn assembly_attributes_reach_dependent_projects() {
    Bench::each(|bench| {
        let (root, direct) = ("Root/Friends.cs", "Direct/Friends.cs");
        let (compliant, other, friend) = (
            "[assembly: System.CLSCompliant(true)]\n",
            "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"Other\")]\n",
            "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"Direct\")]\n",
        );
        fs::write(
            bench.root.join(root),
            format!("{other}namespace Root; public class Plain; internal static class Hidden {{ public static int Get() => 1; }}\n"),
        )
        .unwrap();
        fs::write(
            bench.root.join(direct),
            format!("{compliant}namespace Direct; public class User {{ public void Take(Root.Plain plain) {{ }} }}\n"),
        )
        .unwrap();
        let output = bench.check(true);
        assert!(output.contains("CS3001"), "{output}");
        let output = bench.edit(root, other, &format!("{compliant}{other}"), &[], &[]);
        assert!(!output.contains("CS3001"), "{output}");
        bench.edit(root, compliant, "", &[], &[]);

        bench.edit(direct, "{ }", "{ Root.Hidden.Get(); }", &[], &["CS0122"]);
        bench.edit(root, other, friend, &[], &[]);
        bench.edit(root, friend, other, &[], &["CS0122"]);
    });
}

/// Когда кандидаты называются одинаково, компилятор добавляет, откуда каждый взят. Пути должны быть путями проекта, а не кэша.
#[test]
fn ambiguous_members_are_located_in_the_worktree() {
    Bench::each(|bench| {
        let twin = "namespace Twins; public static class Twin { public static int Get(this int value) => 1; }\n";
        fs::write(bench.root.join("Root/Twin.cs"), twin).unwrap();
        fs::write(bench.root.join("Direct/Twin.cs"), "// пусто\n").unwrap();
        fs::write(
            bench.root.join("Direct/Use.cs"),
            "using Twins; namespace Direct; static class Use { static int Run() => 1.Get(); }\n",
        )
        .unwrap();
        bench.check(true);
        let located = |output: &str, line: usize| {
            let output = output.replace('\\', "/");
            for place in [
                &format!("[Direct/Twin.cs({line})]"),
                "[Root/obj/Debug/net",
                "/ref/Root.dll]",
            ] {
                assert!(output.contains(place), "нет {place}\n{output}");
            }
        };
        let file = "Direct/Twin.cs";
        located(
            &bench.edit(file, "// пусто\n", twin, &["Direct"], &["CS0121"]),
            1,
        );
        // Файл с ошибкой не тронут, а место объявления сдвинулось.
        located(
            &bench.edit(file, "", "// выше\n", &["Direct"], &["CS0121"]),
            2,
        );
        // У зависимости другая ссылочная сборка, но спорный член прежний.
        located(
            &bench.edit(
                "Root/Api.cs",
                "int Spare()",
                "int Spare(int value = 0)",
                &["Direct"],
                &["CS0121"],
            ),
            2,
        );
    });
}

/// Меняется предок, а Direct называет только его наследника или член с его типом из той же сборки. Их объявления прежние.
#[test]
fn a_changed_base_reaches_files_that_name_only_its_heir() {
    Bench::each(|bench| {
        let write = |file: &str, text: &str| fs::write(bench.root.join(file), text).unwrap();
        write(
            "Root/Middle.cs",
            "namespace Root;\npublic interface ITagged;\npublic class Middle : ITagged;\n",
        );
        write(
            "Root/Leaf.cs",
            "namespace Root;\npublic sealed class Leaf : Middle;\npublic static class Box\n{\n    public static Middle One => new Leaf();\n}\n",
        );
        write(
            "Direct/ByHeir.cs",
            "namespace Direct;\npublic static class ByHeir\n{\n    public static Root.ITagged Take() => new Root.Leaf();\n}\n",
        );
        write(
            "Direct/ByMember.cs",
            "namespace Direct;\npublic static class ByMember\n{\n    public static Root.ITagged Take() => Root.Box.One;\n}\n",
        );
        bench.check(true);
        bench.edit(
            "Root/Middle.cs",
            "Middle : ITagged",
            "Middle",
            &["Root", "Direct"],
            &[
                "ByHeir.cs(4,42): error CS0029",
                "ByMember.cs(4,42): error CS0266",
            ],
        );
        bench.edit(
            "Root/Middle.cs",
            "class Middle",
            "class Middle : ITagged",
            &[],
            &[],
        );
    });
}

/// Правка тела в Root не меняет ссылочную сборку, и дальше него проверка не идёт.
#[test]
fn unchanged_reference_assembly_stops_the_check() {
    Bench::each(|bench| {
        let output = bench.edit("Root/Api.cs", "=> 1;", "=> 3;", &["Root"], &[]);
        assert!(
            output.contains("cache  Direct") && output.contains("cache  Far"),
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
            output.contains("cache  Root") && output.contains("cache  Far"),
            "{output}"
        );
    });
}

fn send(endpoint: &Path, message: &Value) -> Value {
    // Файл сокета появляется раньше, чем воркер начинает слушать: подключение в этот промежуток отклоняется.
    let started = Instant::now();
    let mut stream = loop {
        match UnixStream::connect(endpoint) {
            Ok(stream) => break stream,
            Err(error)
                if error.kind() == std::io::ErrorKind::ConnectionRefused
                    && started.elapsed() < Duration::from_secs(20) =>
            {
                std::thread::sleep(Duration::from_millis(20));
            }
            Err(error) => panic!("{}: {error}", endpoint.display()),
        }
    };
    let body = serde_json::to_vec(message).unwrap();
    let length = u32::try_from(body.len()).unwrap().to_le_bytes();
    std::io::Write::write_all(&mut stream, &[&length[..], &body].concat()).unwrap();
    let mut header = [0; 4];
    std::io::Read::read_exact(&mut stream, &mut header).unwrap();
    let mut answer = vec![0; u32::from_le_bytes(header) as usize];
    std::io::Read::read_exact(&mut stream, &mut answer).unwrap();
    serde_json::from_slice(&answer).unwrap()
}

/// Воркер без демона.
struct Worker {
    process: Child,
    endpoint: PathBuf,
    cache: PathBuf,
    root: PathBuf,
}

impl Worker {
    fn start(bench: &Bench) -> Worker {
        let sdk = &bench.sdk;
        let sdks = Command::new("dotnet").arg("--list-sdks").output().unwrap();
        let sdks = String::from_utf8(sdks.stdout).unwrap();
        let line = sdks.lines().find(|line| line.starts_with(sdk)).unwrap();
        let base = line.split(['[', ']']).nth(1).unwrap();
        let endpoint = bench.root.with_file_name("pipe");
        let cache = bench.root.with_file_name("cache");
        let process = Command::new("dotnet")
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
            .env("SFAH_VERIFY_INCREMENTAL", "1")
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
        Worker {
            process,
            endpoint,
            cache,
            root: bench.root.clone(),
        }
    }

    fn send(&self, message: &Value) -> Value {
        send(&self.endpoint, message)
    }

    fn check(&self, id: u64) -> Value {
        self.send(&json!({"op": "check", "id": id, "args": [], "target": "", "configuration": "Debug", "tempDir": "", "cwd": self.root, "root": self.root}))
    }

    fn stop(&mut self) {
        self.send(&json!({"op": "shutdown"}));
        self.process.wait().unwrap();
    }
}

/// Отменённый запрос отвечает сразу и ничего не оставляет в кэше. Здесь тест сам говорит с воркером вместо демона.
#[test]
fn cancelled_check_leaves_no_trace() {
    for (sdk, framework) in SDKS {
        let bench = Bench::new(sdk, framework);
        let mut worker = Worker::start(&bench);

        assert_eq!(
            worker.send(&json!({"op": "cancel", "id": 77}))["error"],
            Value::Null
        );
        std::thread::scope(|scope| {
            let running = scope.spawn(|| worker.check(1));
            // Первые секунды уходят на MSBuild, запрос точно ещё идёт.
            std::thread::sleep(Duration::from_millis(300));
            let cancelled = Instant::now();
            worker.send(&json!({"op": "cancel", "id": 1}));
            let answer = running.join().unwrap();
            assert!(
                answer["error"].as_str().unwrap().contains("cancelled"),
                "{answer}"
            );
            assert!(
                cancelled.elapsed() < Duration::from_secs(5),
                "запрос дошёл до конца"
            );
        });
        assert!(!worker.cache.join("plans").exists() && !worker.cache.join("results").exists());

        let answer = worker.check(2);
        assert_eq!(
            (&answer["exitCode"], &answer["error"]),
            (&json!(0), &Value::Null),
            "{answer}"
        );
        assert_eq!(answer["cachedProjects"], 0);
        worker.stop();
    }
}

/// При нехватке памяти у работающего воркера корни отдают прошлые результаты генераторов, но сами остаются: правка по-прежнему отвечает по корню.
#[test]
fn trimmed_roots_still_answer() {
    for (sdk, framework) in SDKS {
        let bench = Bench::of("fuzz/solution", sdk, framework);
        let mut worker = Worker::start(&bench);
        let green = |answer: &Value| {
            assert_eq!(
                (&answer["exitCode"], &answer["error"]),
                (&json!(0), &Value::Null),
                "{answer}"
            );
        };
        green(&worker.check(1));
        let before = worker.send(&json!({"op": "stats"}))["stats"].clone();
        let after = worker.send(&json!({"op": "trim"}))["stats"].clone();
        assert!(before["roots"].as_u64().unwrap() > 0, "{before}");
        assert_eq!(before["roots"], after["roots"], "{after}");

        // Первая правка запускает генератор заново, вторая берёт результаты первой. Каждую сверяет полная проверка.
        let path = bench.root.join("Core/Pricing.cs");
        let source = fs::read_to_string(&path).unwrap();
        for (id, name) in [(2, "First"), (3, "Second")] {
            let class = format!(
                "public sealed class {name} : Exception {{ public string Own => Names.Name{name}; }}"
            );
            fs::write(&path, format!("{source}\n{class}\n")).unwrap();
            green(&worker.check(id));
        }
        let last = worker.send(&json!({"op": "stats"}))["stats"].clone();
        assert!(
            last["rootChecks"].as_u64() > after["rootChecks"].as_u64(),
            "{last}"
        );
        assert_eq!(after["fullChecks"], last["fullChecks"], "{last}");

        // Свободный воркер по просьбе системы отдаёт и половину корней.
        let shed = worker.send(&json!({"op": "shed"}))["stats"].clone();
        assert!(
            shed["roots"].as_u64() < last["roots"].as_u64() && shed["roots"] != 0,
            "{shed}"
        );
        green(&worker.check(4));
        worker.stop();
    }
}

const GENERATOR_PROJECT: &str = r#"<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><Reference Include="$(RoslynTargetsPath)/bincore/Microsoft.CodeAnalysis.dll" Private="false" /><Reference Include="$(RoslynTargetsPath)/bincore/Microsoft.CodeAnalysis.CSharp.dll" Private="false" /></ItemGroup></Project>"#;

const WITH_GENERATOR: &str = r#"<Solution><Project Path="Gen/Gen.csproj" /><Project Path="Root/Root.csproj" /><Project Path="Direct/Direct.csproj" /><Project Path="Far/Far.csproj" /></Solution>"#;

/// Генератор вставляет в код содержимое `value.txt`. Файлы `hold` и `keep` останавливают его перед чтением и после.
const WAITING: &str = r#"
using System.IO;
using System.Threading;
using Microsoft.CodeAnalysis;

[Generator]
public sealed class Waiting : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterSourceOutput(context.AdditionalTextsProvider.Select(static (file, token) =>
        {
            Pause(file.Path, "hold");
            var text = file.GetText(token)!.ToString();
            Pause(file.Path, "keep");
            return text;
        }), static (output, text) => output.AddSource("Value.g.cs", $"static class Value {{ static int Get() => {text}; }}"));

    private static void Pause(string near, string name)
    {
        var gate = Path.Combine(Path.GetDirectoryName(near)!, name);
        if (File.Exists(gate))
            File.WriteAllText(gate + ".reached", "");
        while (File.Exists(gate))
            Thread.Sleep(10);
    }
}
"#;

/// Файл меняется во время проверки. Её ответ к новому содержимому не относится, и запоминать его нельзя:
/// ни когда файл остался другим, ни когда прежнее содержимое успели вернуть.
#[test]
fn inputs_changed_during_the_check_are_not_remembered() {
    for (sdk, framework) in SDKS {
        let bench = Bench::new(sdk, framework);
        let write = |file: &str, text: &str| {
            let path = bench.root.join(file);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, text).unwrap();
        };
        write("Gen/Gen.cs", WAITING);
        write("Gen/Gen.csproj", GENERATOR_PROJECT);
        write("Layers.slnx", WITH_GENERATOR);
        write(
            "Root/Root.csproj",
            r#"<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="../Gen/Gen.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" /><AdditionalFiles Include="value.txt" /></ItemGroup></Project>"#,
        );
        let file = |name: &str| bench.root.join("Root").join(name);
        let reached = |name: &str| {
            let (mark, started) = (file(&format!("{name}.reached")), Instant::now());
            while !mark.exists() {
                assert!(
                    started.elapsed() < Duration::from_secs(60),
                    "генератор не запустился"
                );
                std::thread::sleep(Duration::from_millis(10));
            }
            fs::remove_file(mark).unwrap();
        };
        let mut worker = Worker::start(&bench);

        // Проверка прочитала ошибку, и файл с ней остался. С прежним содержимым проект зелёный.
        write("Root/value.txt", "1");
        write("Root/hold", "");
        let answer = std::thread::scope(|scope| {
            let running = scope.spawn(|| worker.check(1));
            reached("hold");
            write("Root/value.txt", "\"x\"");
            fs::remove_file(file("hold")).unwrap();
            running.join().unwrap()
        });
        assert_eq!(answer["exitCode"], 1, "{answer}");
        write("Root/value.txt", "1");
        let answer = worker.check(2);
        assert_eq!(answer["exitCode"], 0, "{answer}");

        // Проверка прочитала верный файл, а до и после неё в нём ошибка.
        write("Root/value.txt", "\"y\"");
        write("Root/hold", "");
        write("Root/keep", "");
        std::thread::scope(|scope| {
            let running = scope.spawn(|| worker.check(3));
            reached("hold");
            write("Root/value.txt", "2");
            fs::remove_file(file("hold")).unwrap();
            reached("keep");
            write("Root/value.txt", "\"y\"");
            fs::remove_file(file("keep")).unwrap();
            running.join().unwrap()
        });
        let answer = worker.check(4);
        assert_eq!(answer["exitCode"], 1, "{answer}");
        let stats = worker.send(&json!({"op": "stats"}))["stats"].clone();
        assert_eq!(stats["mismatches"], 0, "{stats}");
        worker.stop();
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
        write("Gen/Gen.csproj", GENERATOR_PROJECT);
        write("Layers.slnx", WITH_GENERATOR);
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
        assert!(output.contains("body   Root"), "{output}");
    });
}

/// Генератор, который спрашивает символ каждого вызова и записывает, что вызвано и сколько раз.
const COUNTING: &str = r#"
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

[Generator]
public sealed class Counting : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var calls = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is InvocationExpressionSyntax,
            static (c, token) => c.SemanticModel.GetSymbolInfo(c.Node, token).Symbol?.ToDisplayString()).Collect();
        context.RegisterSourceOutput(calls, static (output, found) => output.AddSource("Counted.g.cs",
            "internal static class Counted { public const string Calls = \""
            + string.Join("; ", found.GroupBy(name => name ?? "?").OrderBy(g => g.Key, System.StringComparer.Ordinal).Select(g => g.Key + " " + g.Count()))
            + "\"; }"));
    }
}
"#;

/// Тела следующих файлов связываются заранее, пока генератор разбирает прошлые. Ответ не должен об этом знать: воркер
/// сверяет его с проверкой, где заранее ничего не связано, а список вызовов виден в предупреждении.
#[test]
fn bodies_bound_ahead_of_a_generator_change_nothing() {
    Bench::each(|bench| {
        let write = |file: &str, text: &str| {
            let path = bench.root.join(file);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, text).unwrap();
        };
        write("Gen/Gen.cs", COUNTING);
        write("Gen/Gen.csproj", GENERATOR_PROJECT);
        write("Layers.slnx", WITH_GENERATOR);
        write(
            "Root/Root.csproj",
            r#"<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="../Gen/Gen.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" /></ItemGroup></Project>"#,
        );
        write(
            "Root/Many/Target.cs",
            "namespace Many;\ninternal static class Target\n{\n    public static int Take(int x) => x;\n    public static int Take(string x) => x.Length;\n    public static T Pass<T>(System.Func<T> f) => f();\n}\n",
        );
        for i in 0..40 {
            // Вложенные вызовы, лямбды, инициализатор поля и файл без вызовов. Лишний using виден только в полном ответе.
            let body = if i % 7 == 6 {
                "public int Value => 1;".to_owned()
            } else {
                format!(
                    "private readonly int _start = Target.Take({i});\n    public int Value => _start + Target.Take(Target.Pass(() => Target.Take(\"{i}\")));\n    public int Other() {{ int Local() => Target.Take({i}); return Local(); }}"
                )
            };
            write(
                &format!("Root/Many/File{i:02}.cs"),
                &format!(
                    "using System.Text;\n\nnamespace Many;\n\ninternal sealed class File{i:02}\n{{\n    {body}\n}}\n"
                ),
            );
        }
        // Текст предупреждения — сам список, поэтому он сравнивается целиком.
        write(
            "Root/Many/Show.cs",
            "namespace Many;\ninternal static class Show\n{\n    [System.Obsolete(Counted.Calls)] public static int Old => 1;\n    public static int Use => Old;\n}\n",
        );
        let shown = |output: &str, expected: &[&str]| {
            let line = output
                .lines()
                .find(|line| line.contains("CS0618"))
                .unwrap_or_else(|| panic!("нет CS0618\n{output}"));
            for call in expected {
                assert!(line.contains(call), "нет {call}\n{line}");
            }
        };
        let (int, text, pass) = (
            "Many.Target.Take(int)",
            "Many.Target.Take(string)",
            "Many.Target.Pass<int>(System.Func<int>)",
        );
        // Из 40 файлов 5 без вызовов. В остальных Take(int) трижды.
        let output = bench.check(true);
        shown(
            &output,
            &[
                &format!("{int} 105;"),
                &format!("{text} 35"),
                &format!("{pass} 35;"),
            ],
        );
        // Вызов появился в файле, где их не было.
        let output = bench.edit(
            "Root/Many/File20.cs",
            "public int Value",
            "public int More => Target.Take(\"more\");\n    public int Value",
            &["Root"],
            &[],
        );
        shown(&output, &[&format!("{text} 36")]);
        // Перегрузка, которую выбирают все файлы сразу.
        let output = bench.edit(
            "Root/Many/Target.cs",
            "Take(string x) => x.Length",
            "Take(object x) => 0",
            &[],
            &[],
        );
        shown(&output, &["Many.Target.Take(object) 36"]);
        // Ошибка в теле, которое уже связывали заранее.
        bench.edit(
            "Root/Many/File39.cs",
            "Target.Take(39); return",
            "Target.Take(39, 1); return",
            &[],
            &["CS1501"],
        );
        bench.edit(
            "Root/Many/File39.cs",
            "Target.Take(39, 1); return",
            "Target.Take(39); return",
            &[],
            &[],
        );
    });
}

/// Генератор из решения сам пользуется генератором, а цель MSBuild пишет в код полный путь проекта. Во втором worktree
/// генератор выходит той же сборкой, путь на ответ не влияет, и проверять там нечего.
#[test]
fn fresh_worktree_takes_everything_from_the_cache() {
    const NAMING: &str = r#"
using Microsoft.CodeAnalysis;

[Generator]
public sealed class Naming : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterPostInitializationOutput(static output => output.AddSource("Made.g.cs", "static class Made { public static string Name() => \"Named\"; }"));
}
"#;
    const USING: &str = r#"
using Microsoft.CodeAnalysis;

[Generator]
public sealed class Using : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterPostInitializationOutput(static output => output.AddSource("Used.g.cs", $"static class {Made.Name()} {{ }}"));
}
"#;
    for (sdk, framework) in SDKS {
        let bench = Bench::new(sdk, framework);
        let write = |file: &str, text: &str| {
            let path = bench.root.join(file);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, text).unwrap();
        };
        let analyzer = |project: &str| {
            format!(
                r#"<ItemGroup><ProjectReference Include="../{project}/{project}.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" /></ItemGroup></Project>"#
            )
        };
        write("Inner/Inner.cs", NAMING);
        write("Inner/Inner.csproj", GENERATOR_PROJECT);
        write("Gen/Gen.cs", USING);
        write(
            "Gen/Gen.csproj",
            &GENERATOR_PROJECT.replace("</Project>", &analyzer("Inner")),
        );
        write(
            "Layers.slnx",
            &WITH_GENERATOR.replace(
                "<Solution>",
                r#"<Solution><Project Path="Inner/Inner.csproj" />"#,
            ),
        );
        write(
            "Root/Root.csproj",
            // Так Aspire записывает в код путь проекта.
            &format!(
                r#"<Project Sdk="Microsoft.NET.Sdk"><Target Name="WritePath" BeforeTargets="CoreCompile"><WriteLinesToFile File="$(IntermediateOutputPath)Place.g.cs" Lines="static class Place {{ public static string Path => @&quot;$(MSBuildProjectDirectory)&quot;%3B }}" Overwrite="true" /><ItemGroup><Compile Include="$(IntermediateOutputPath)Place.g.cs" /></ItemGroup></Target>{}"#,
                analyzer("Gen")
            ),
        );
        let second = bench.root.with_file_name("second");
        copy(&bench.root, &second);
        bench.check(true);
        let output = bench
            .command(&["check", "-v"])
            .current_dir(&second)
            .output()
            .unwrap();
        let output = String::from_utf8(output.stdout).unwrap();
        assert!(output.contains("projects 5, from cache 5"), "{output}");
    }
}

/// `<include` в обычном комментарии и в строке ни на что не влияет: у проекта остаётся корень, а второй раз ответ берётся из кэша.
#[test]
fn text_that_looks_like_an_include_keeps_the_root() {
    Bench::each(|bench| {
        fs::write(
            bench.root.join("Root/Talk.cs"),
            r#"namespace Root;

// Здесь описан элемент <include file="absent.xml" path="a"/>.
public static class Talk { public static string Tag() => "<include file='absent.xml' path='a'/>"; }
"#,
        )
        .unwrap();
        bench.check(true);
        let output = bench.check(true);
        assert!(output.contains("cache  Root "), "{output}");
        let talk = "Root/Talk.cs";
        bench.edit(talk, "описан", "назван", &["Root"], &[]);
        bench.edit("Root/Api.cs", "=> 1;", "=> \"\";", &["Root"], &["CS0029"]);
        bench.edit("Root/Api.cs", "=> \"\";", "=> 2;", &["Root"], &[]);
    });
}

/// Набор правил из командной строки включает другой, и уровни диагностик берутся из обоих. В аргументах назван только первый.
#[test]
fn an_included_rule_set_is_an_input() {
    Bench::each(|bench| {
        let write = |file: &str, text: &str| fs::write(bench.root.join(file), text).unwrap();
        write(
            "Root/main.ruleset",
            r#"<RuleSet Name="Main" ToolsVersion="15.0"><Include Path="inner.ruleset" Action="Default" /></RuleSet>"#,
        );
        write(
            "Root/inner.ruleset",
            r#"<RuleSet Name="Inner" ToolsVersion="15.0"><Rules AnalyzerId="Microsoft.CodeAnalysis.CSharp" RuleNamespace="Microsoft.CodeAnalysis.CSharp"><Rule Id="CS0219" Action="Warning" /></Rules></RuleSet>"#,
        );
        write(
            "Root/Unused.cs",
            "namespace Root; public static class Unused { public static void Run() { int unused = 1; } }\n",
        );
        write(
            "Root/Root.csproj",
            r#"<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><CodeAnalysisRuleSet>main.ruleset</CodeAnalysisRuleSet></PropertyGroup></Project>"#,
        );
        bench.check(true);
        assert!(bench.check(true).contains("cache  Root "));
        let (warning, error) = ("Action=\"Warning\"", "Action=\"Error\"");
        bench.edit("Root/inner.ruleset", warning, error, &[], &["CS0219"]);
        bench.edit("Root/inner.ruleset", error, warning, &[], &[]);
        // Набора, которого нет, компилятор не замечает, а когда он появится, прочтёт.
        fs::rename(
            bench.root.join("Root/inner.ruleset"),
            bench.root.join("Root/later.ruleset"),
        )
        .unwrap();
        bench.check(true);
        bench.edit("Root/later.ruleset", warning, error, &[], &[]);
        fs::rename(
            bench.root.join("Root/later.ruleset"),
            bench.root.join("Root/inner.ruleset"),
        )
        .unwrap();
        assert!(bench.check(false).contains("CS0219"));
    });
}

/// Ключ подписи назван атрибутом в исходнике, и в аргументах компилятора его нет.
#[test]
fn a_signing_key_named_in_the_source_is_an_input() {
    Bench::each(|bench| {
        let key = bench.root.join("Root/key.snk");
        fs::write(&key, include_bytes!("signing.snk")).unwrap();
        fs::write(
            bench.root.join("Root/Signed.cs"),
            "[assembly: System.Reflection.AssemblyKeyFile(\"key.snk\")]\n",
        )
        .unwrap();
        bench.check(true);
        fs::remove_file(&key).unwrap();
        assert!(bench.check(false).contains("CS7027"));
    });
}

/// Автор назвал в `#line` файл полным путём своего worktree. Соседу тот же исходник даёт тот же путь, а не его собственный.
#[test]
fn a_path_in_a_line_directive_stays_in_a_checked_answer() {
    Bench::each(|bench| {
        fs::write(
            bench.root.join("Root/Named.cs"),
            format!(
                "#line 5 \"{}/Root/Real.cs\"\n#warning named\n",
                bench.root.display()
            ),
        )
        .unwrap();
        let second = bench.root.with_file_name("second");
        copy(&bench.root, &second);
        bench.check(true);
        let check = |args: &[&str]| {
            let output = bench.command(args).current_dir(&second).output().unwrap();
            String::from_utf8(output.stdout).unwrap()
        };
        let (cached, full) = (check(&["check"]), check(&["check", "--no-cache"]));
        assert!(full.contains("CS1030"), "{full}");
        assert_eq!(diagnostics(&cached), diagnostics(&full));
    });
}

/// Настоящий `<include>` читает файл, которого нет в аргументах компилятора. Ответ меняется вместе с ним, а корень у проекта есть.
#[test]
fn included_documentation_is_an_input() {
    Bench::each(|bench| {
        let write = |file: &str, text: &str| fs::write(bench.root.join(file), text).unwrap();
        let good = r#"<doc><a><summary>Зовёт <see cref="Target"/>.</summary></a><b><include file="more.xml" path="doc/c/*"/></b></doc>"#;
        let more = r#"<doc><c><remarks>См. <see cref="Target.One"/>.</remarks></c></doc>"#;
        write("Root/docs.xml", good);
        write("Root/more.xml", more);
        write(
            "Root/Target.cs",
            "namespace Root; public static class Target { public static int One() => 1; }\n",
        );
        write(
            "Root/Documented.cs",
            r#"namespace Root;

/// <include file="docs.xml" path="doc/a/*"/>
/// <include file="docs.xml" path="doc/b/*"/>
public static class Documented { }
"#,
        );
        write(
            "Root/Root.csproj",
            r#"<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><GenerateDocumentationFile>true</GenerateDocumentationFile><NoWarn>$(NoWarn);CS1591</NoWarn><WarningsAsErrors>CS1574;CS1589</WarningsAsErrors></PropertyGroup></Project>"#,
        );
        bench.check(true);
        assert!(bench.check(true).contains("cache  Root "));
        let (api, root) = ("Root/Api.cs", &["Root"][..]);
        bench.edit(api, "=> 1;", "=> 2;", root, &[]);

        // Файл документации изменился, исчез и вернулся. Второй из них включён первым.
        bench.edit(
            "Root/docs.xml",
            "\"Target\"",
            "\"Absent\"",
            &[],
            &["CS1574"],
        );
        bench.edit("Root/docs.xml", "\"Absent\"", "\"Target\"", &[], &[]);
        bench.edit(
            "Root/more.xml",
            "Target.One",
            "Target.Two",
            &[],
            &["CS1574"],
        );
        write("Root/more.xml", more);
        bench.check(true);
        fs::remove_file(bench.root.join("Root/docs.xml")).unwrap();
        let output = bench.check(false);
        assert!(output.contains("CS1589"), "{output}");
        write("Root/docs.xml", good);
        bench.check(true);

        // На имя ссылается только документация из XML: в исходниках его нет. Корень с прежним файлом уже вытеснен, нужен новый.
        bench.edit(api, "=> 2;", "=> 3;", &[], &[]);
        let target = "Root/Target.cs";
        bench.edit(target, "One()", "Two()", root, &["CS1574"]);
        bench.edit(target, "Two()", "One()", &[], &[]);

        // Корень проверен в соседней папке, и там файл уже другой. Читать нужно свой.
        let other = bench.temp.path().canonicalize().unwrap().join("other");
        copy(&bench.root, &other);
        write("Root/docs.xml", "<doc><a><see cref=\"Absent\"/></a></doc>");
        let documented = other.join("Root/Documented.cs");
        let text = fs::read_to_string(&documented).unwrap();
        fs::write(&documented, text + "// правка\n").unwrap();
        let output = bench
            .command(&["check", "-v"])
            .current_dir(&other)
            .output()
            .unwrap();
        let text = String::from_utf8_lossy(&output.stdout);
        assert!(output.status.success(), "{text}");
        assert!(text.contains("body   Root "), "{text}");
        write("Root/docs.xml", good);
    });
}

/// Генератор даёт своим `file`-типам случайные имена. Другим проектам они не видны, поэтому правка тела их не касается,
/// а ответ по корню не расходится с полным.
#[test]
fn random_names_of_file_types_stay_inside_the_project() {
    const RANDOM: &str = r#"
using System;
using Microsoft.CodeAnalysis;

[Generator]
public sealed class RandomNames : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterSourceOutput(context.CompilationProvider, static (output, _) => output.AddSource(
            "Random.g.cs", $$"""namespace OnlyFiles { file static class R{{Guid.NewGuid():N}} { static readonly int[] s_all = { 1 }; public static int Get() => s_all[0]; } }"""));
}
"#;
    Bench::each(|bench| {
        let write = |file: &str, text: &str| {
            let path = bench.root.join(file);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, text).unwrap();
        };
        write("Gen/Gen.cs", RANDOM);
        write("Gen/Gen.csproj", GENERATOR_PROJECT);
        write("Layers.slnx", WITH_GENERATOR);
        write(
            "Root/Root.csproj",
            r#"<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="../Gen/Gen.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" /></ItemGroup></Project>"#,
        );
        // Само пространство имён видно и снаружи.
        write("Direct/Spaces.cs", "using OnlyFiles;\n");
        assert!(bench.run(&["stop"]).0);
        bench.check(true);

        let (api, root) = ("Root/Api.cs", &["Root"][..]);
        bench.edit(api, "=> 1;", "=> 2;", root, &[]);
        bench.edit(api, "=> 2;", "=> \"\";", root, &["CS0029"]);
        bench.edit(api, "=> \"\";", "=> 3;", root, &[]);
        let (_, status) = bench.run(&["status"]);
        assert!(!status.contains("расхождений"), "{status}");
    });
}

/// План обновляется отдельно от проверки, а вместе они должны обойтись без полной проверки хоть одного проекта.
#[test]
fn changes_of_the_file_set_are_answered_by_the_root() {
    Bench::each(|bench| {
        let by_root = |what: &str, green: bool, plan: &str| {
            let output = bench.check(green);
            assert!(output.contains("body   Root "), "{what}\n{output}");
            // Вместо «кэш» и «тела» у проекта, проверенного целиком, пробелы.
            assert!(!output.contains("ms         "), "{what}\n{output}");
            assert!(
                output.contains(&format!("project plan ({plan})")),
                "{what}\n{output}"
            );
            output
        };
        let own = "updated without MSBuild";
        let file = |name: &str| bench.root.join("Root").join(name);
        // Чтобы отличия не набрали половину файлов сами по себе.
        for number in 0..8 {
            let class = format!("namespace Root; class Other{number} {{ public int Get() => 1; }}");
            fs::write(file(&format!("Other{number}.cs")), class).unwrap();
        }
        assert!(bench.run(&["stop"]).0);
        // Быстрый воркер успел записать прежний корень, и новые файлы были бы отличиями от него.
        let _ = fs::remove_dir_all(bench.temp.path().join("home/cache/roots"));
        bench.check(true);
        // Объявления те же, но файл встал раньше других, а с ним и его тип в ссылочной сборке.
        fs::rename(file("Other7.cs"), file("Another.cs")).unwrap();
        by_root("файл встал на другое место", true, own);
        fs::rename(file("Another.cs"), file("Other7.cs")).unwrap();
        let added = "namespace Root; public static class Added { public static int One() => 1; }";
        fs::write(file("Added.cs"), added).unwrap();
        by_root("новый файл", true, own);
        fs::create_dir(file("Deep")).unwrap();
        fs::rename(file("Added.cs"), file("Deep/Moved.cs")).unwrap();
        by_root("переезд", true, own);
        // Статический конструктор нового типа другим файлам не виден, а внутри partial-типа он меняет предупреждения соседней части.
        fs::write(
            file("Table.cs"),
            "namespace Root; static class Table { static readonly int[] s_all = [1]; public static int Get() => s_all[0]; }",
        )
        .unwrap();
        by_root("новый тип со статическим полем", true, own);
        fs::write(
            file("Halves.First.cs"),
            "namespace Root; partial class Halves { static string s_name; public static int Get() => s_name.Length; }",
        )
        .unwrap();
        let output = by_root("поле без значения", true, own);
        assert!(output.contains("CS8618"), "{output}");
        fs::write(
            file("Halves.Second.cs"),
            "namespace Root; partial class Halves { static Halves() => s_name = \"\"; }",
        )
        .unwrap();
        let output = by_root("статический конструктор в другой части", true, own);
        assert!(!output.contains("CS8618"), "{output}");
        for name in ["Table.cs", "Halves.First.cs", "Halves.Second.cs"] {
            fs::remove_file(file(name)).unwrap();
        }
        fs::write(
            file("Wrong.cs"),
            added.replace("Added", "Wrong").replace("=> 1", "=> \"\""),
        )
        .unwrap();
        let output = by_root("новый файл с ошибкой", false, own);
        assert!(output.contains("CS0029"), "{output}");
        fs::remove_file(file("Wrong.cs")).unwrap();
        fs::remove_file(file("Parts.Second.cs")).unwrap();
        by_root("удаление", true, own);

        let project = file("Root.csproj");
        let content = fs::read_to_string(&project).unwrap();
        for property in [
            "<NoWarn>$(NoWarn);CS0649</NoWarn>",
            "<DefineConstants>$(DefineConstants);UNUSED</DefineConstants>",
        ] {
            let edited = content.replacen(
                "</PropertyGroup>",
                &format!("{property}</PropertyGroup>"),
                1,
            );
            assert_ne!(content, edited);
            fs::write(&project, edited).unwrap();
            by_root(property, true, "updated, MSBuild: Root");
        }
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
            assert!(!text.contains("differed"), "{name}: {text}");
            (output.status.success(), text)
        };
        let quick = at(&["check", "-v"]);
        assert!(quick.1.contains("body   Root"), "{name}: {}", quick.1);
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
