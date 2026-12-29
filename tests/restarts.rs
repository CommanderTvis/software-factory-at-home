//! Корни на диске: что остаётся от проверок, когда демон остановлен, и что бывает с испорченной записью.
//! Ответ каждый раз сравнивается с `sfah check --no-cache`. Набор говорит с воркером напрямую, поэтому только для Unix.
#![cfg(unix)]

use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::thread::sleep;
use std::time::{Duration, Instant, SystemTime};

use tempfile::TempDir;

const SDKS: [(&str, &str); 2] = [("10.0.404", "net10.0"), ("11.0.100", "net11.0")];

struct Bench {
    temp: TempDir,
    root: PathBuf,
    /// Воркер сам сверяет каждый ответ по корню с полной проверкой.
    verified: bool,
}

impl Drop for Bench {
    fn drop(&mut self) {
        let _ = self.command(&self.root, &["stop"]).output();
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

fn diagnostics(output: &str) -> Vec<&str> {
    let mut lines: Vec<_> = output
        .lines()
        .filter(|line| line.contains(" error ") || line.contains(" warning "))
        .collect();
    lines.sort_unstable();
    lines
}

impl Bench {
    /// Решение Root ← Direct ← Far, проверенное один раз, с записанными корнями.
    fn new((sdk, framework): (&str, &str), verified: bool) -> Bench {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().canonicalize().unwrap().join("tree");
        copy(
            &Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/layers"),
            &root,
        );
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
        let bench = Bench {
            temp,
            root,
            verified,
        };
        let (ok, output) = bench.run(&["check", "-v"]);
        assert!(ok, "{output}");
        bench.saved(3);
        bench
    }

    fn command(&self, root: &Path, args: &[&str]) -> Command {
        let mut command =
            Command::new(Path::new(env!("CARGO_MANIFEST_DIR")).join("artifacts/dist/bin/sfah"));
        command
            .args(args)
            .current_dir(root)
            .env("SFAH_HOME", self.temp.path().join("home"))
            .env("SFAH_MEMORY_MB", "1024")
            .env("SFAH_PARALLEL", "2");
        if self.verified {
            command.env("SFAH_VERIFY_INCREMENTAL", "1");
        }
        command
    }

    fn run_in(&self, root: &Path, args: &[&str]) -> (bool, String) {
        let output = self
            .command(root, args)
            .output()
            .expect("сначала mise run build");
        let text = String::from_utf8_lossy(&output.stdout).into_owned()
            + &String::from_utf8_lossy(&output.stderr);
        assert!(!text.contains("differed"), "{text}");
        (output.status.success(), text)
    }

    fn run(&self, args: &[&str]) -> (bool, String) {
        self.run_in(&self.root, args)
    }

    fn records(&self) -> Vec<PathBuf> {
        let Ok(entries) = fs::read_dir(self.temp.path().join("home/cache/roots")) else {
            return Vec::new();
        };
        let mut paths: Vec<_> = entries
            .map(|entry| entry.unwrap().path())
            .filter(|path| path.extension().is_none())
            .collect();
        paths.sort();
        paths
    }

    /// Корни пишутся после ответа.
    fn saved(&self, count: usize) {
        let started = Instant::now();
        while self.records().len() < count {
            assert!(
                started.elapsed() < Duration::from_secs(60),
                "записей {} из {count}",
                self.records().len()
            );
            sleep(Duration::from_millis(20));
        }
    }

    fn restart(&self) {
        let (ok, output) = self.run(&["stop"]);
        assert!(ok, "{output}");
    }

    /// Проверяет и сверяет с полной проверкой. Проекты из `bodies` должны быть проверены по корню с диска, остальные — нет.
    fn compare(&self, root: &Path, bodies: &[&str], expected: Option<&str>) {
        let quick = self.run_in(root, &["check", "-v"]);
        for project in ["Root", "Direct", "Far"] {
            assert_eq!(
                quick.1.contains(&format!("body   {project} ")),
                bodies.contains(&project),
                "{project}\n{}",
                quick.1
            );
        }
        assert_eq!(quick.0, expected.is_none(), "{}", quick.1);
        if let Some(expected) = expected {
            assert!(quick.1.contains(expected), "нет {expected}\n{}", quick.1);
        }
        let full = self.run_in(root, &["check", "--no-cache"]);
        assert_eq!(quick.0, full.0, "{}\n{}", quick.1, full.1);
        assert_eq!(diagnostics(&quick.1), diagnostics(&full.1));
    }

    fn replace(&self, file: &str, from: &str, to: &str) {
        let path = self.root.join(file);
        let content = fs::read_to_string(&path).unwrap();
        assert!(content.contains(from), "{from} нет в {file}");
        fs::write(&path, content.replacen(from, to, 1)).unwrap();
    }
}

#[test]
fn edits_after_a_restart() {
    for sdk in SDKS {
        for verified in [true, false] {
            let bench = Bench::new(sdk, verified);
            // Правка тела: ошибка, потом исправление. Корень каждый раз берётся с диска.
            bench.restart();
            bench.replace("Root/Api.cs", "=> text.Length;", "=> missing;");
            bench.compare(&bench.root, &["Root"], Some("CS0103"));
            bench.restart();
            bench.replace("Root/Api.cs", "=> missing;", "=> text.Length + 1;");
            bench.compare(&bench.root, &["Root"], None);
            // Правка объявления доходит до зависимых.
            bench.restart();
            bench.replace(
                "Root/Api.cs",
                "public static string Pick(object value)",
                "public static int Pick(object value)",
            );
            bench.replace("Root/Api.cs", "=> $\"object {value}\";", "=> 1;");
            bench.compare(&bench.root, &["Root", "Direct", "Far"], Some("CS1061"));
        }
    }
}

/// foreach зовёт GetEnumerator, которого нет в тексте. О том, что файл от него зависит, знает только запись.
#[test]
fn an_implicit_dependency_survives_a_restart() {
    for sdk in SDKS {
        for verified in [true, false] {
            let bench = Bench::new(sdk, verified);
            let numbers = "public class Numbers\n{\n    public IEnumerator<int> GetEnumerator() => throw new NotSupportedException();\n}\n";
            fs::write(bench.root.join("Root/Numbers.cs"), numbers).unwrap();
            fs::write(
                bench.root.join("Root/Sum.cs"),
                "public class Sum\n{\n    public static int Of(Numbers all)\n    {\n        var sum = 0;\n        foreach (var one in all)\n            sum += one;\n        return sum;\n    }\n}\n",
            )
            .unwrap();
            for number in 0..8 {
                fs::write(
                    bench.root.join(format!("Root/Other{number}.cs")),
                    format!("public class Other{number};\n"),
                )
                .unwrap();
            }
            // Новые файлы меняют больше половины проекта, поэтому корень строится заново. Прежние записи мешали бы дождаться новой.
            for record in bench.records() {
                fs::remove_file(record).unwrap();
            }
            bench.restart();
            let (ok, output) = bench.run(&["check"]);
            assert!(ok, "{output}");
            bench.saved(3);
            bench.restart();
            bench.replace("Root/Numbers.cs", "GetEnumerator", "Start");
            let (ok, output) = bench.run(&["check", "-v"]);
            assert!(!ok && output.contains("CS1579"), "{output}");
            assert!(output.contains("body   Root "), "{output}");
        }
    }
}

#[test]
fn another_worktree_after_a_restart() {
    for sdk in SDKS {
        let bench = Bench::new(sdk, true);
        bench.restart();
        let other = bench.root.with_file_name("other");
        copy(&bench.root, &other);
        let api = other.join("Root/Api.cs");
        let text = fs::read_to_string(&api).unwrap();
        fs::write(&api, text.replace("=> text.Length;", "=> missing;")).unwrap();
        // Первого worktree уже нет: всё нужное лежит в записи.
        fs::remove_dir_all(&bench.root).unwrap();
        bench.compare(&other, &["Root"], Some("CS0103"));
        fs::create_dir_all(&bench.root).unwrap();
    }
}

/// Файлы меняются до того, как запись сделана: в ней должно быть то, что видела проверка, или ничего.
#[test]
fn files_change_right_after_the_answer() {
    for sdk in SDKS {
        let bench = Bench::new(sdk, false);
        for round in 0..6 {
            bench.replace("Root/Api.cs", "=> 1;", "=> 1 + 0;");
            assert!(bench.run(&["check"]).0);
            bench.replace("Root/Api.cs", "=> 1 + 0", "=> missing");
            // Остановка застаёт воркер в разных местах записи.
            sleep(Duration::from_millis(round * 15));
            bench.restart();
            let quick = bench.run(&["check"]);
            assert!(!quick.0 && quick.1.contains("CS0103"), "{}", quick.1);
            bench.replace("Root/Api.cs", "=> missing;", "=> 1;");
            let quick = bench.run(&["check"]);
            assert!(quick.0, "{}", quick.1);
        }
    }
}

#[test]
fn a_damaged_record_means_a_full_check() {
    type Damage = fn(&mut Vec<u8>);
    let damages: [(&str, Damage); 4] = [
        ("байт в начале", |bytes| bytes[40] ^= 1),
        ("байт в конце", |bytes| {
            let last = bytes.len() - 1;
            bytes[last] ^= 1;
        }),
        ("половина", |bytes| bytes.truncate(bytes.len() / 2)),
        ("пусто", Vec::clear),
    ];
    let bench = Bench::new(SDKS[1], false);
    bench.replace("Root/Api.cs", "=> text.Length;", "=> missing;");
    let whole: Vec<_> = bench
        .records()
        .into_iter()
        .map(|path| (fs::read(&path).unwrap(), path))
        .collect();
    for (name, damage) in damages {
        bench.restart();
        for (bytes, path) in &whole {
            let mut bytes = bytes.clone();
            damage(&mut bytes);
            fs::write(path, bytes).unwrap();
        }
        // Готовые ответы убраны, иначе вторая и следующие проверки ничего бы не читали.
        fs::remove_dir_all(bench.temp.path().join("home/cache/results")).unwrap();
        println!("{name}");
        bench.compare(&bench.root, &[], Some("CS0103"));
    }
}

/// Полная проверка не читает корни и не пишет их.
#[test]
fn a_full_check_ignores_the_records() {
    let bench = Bench::new(SDKS[1], false);
    bench.restart();
    let old = SystemTime::UNIX_EPOCH + Duration::from_secs(1_700_000_000);
    let stamp = |path: &Path| {
        let file = fs::File::options().write(true).open(path).unwrap();
        file.set_modified(old).unwrap();
    };
    let records = bench.records();
    records.iter().for_each(|path| stamp(path));
    bench.replace("Root/Api.cs", "=> text.Length;", "=> missing;");
    let (ok, output) = bench.run(&["check", "--no-cache", "-v"]);
    assert!(
        !ok && output.contains("CS0103") && !output.contains("body "),
        "{output}"
    );
    bench.replace("Root/Api.cs", "=> missing;", "=> text.Length;");
    let (ok, output) = bench.run(&["check", "--no-cache", "-v"]);
    assert!(ok && !output.contains("body "), "{output}");
    bench.restart();
    assert_eq!(records, bench.records());
    for path in &records {
        // Взятая запись помечается временем, значит эти никто не брал.
        assert_eq!(fs::metadata(path).unwrap().modified().unwrap(), old);
    }
}

/// Настройки и ссылки входят в корень наравне с файлами.
#[test]
fn changed_settings_after_a_restart() {
    for sdk in SDKS {
        let bench = Bench::new(sdk, true);
        let compare = || {
            bench.restart();
            let quick = bench.run(&["check"]);
            let full = bench.run(&["check", "--no-cache"]);
            assert_eq!(quick.0, full.0, "{}\n{}", quick.1, full.1);
            assert_eq!(diagnostics(&quick.1), diagnostics(&full.1));
            quick
        };
        fs::write(
            bench.root.join(".editorconfig"),
            "root = true\n[*.cs]\ndotnet_diagnostic.CS0649.severity = error\n",
        )
        .unwrap();
        bench.replace(
            "Root/Api.cs",
            "public abstract class Base\n{",
            "public abstract class Base\n{\n    private int never; public int Never => never;",
        );
        let output = compare();
        assert!(!output.0 && output.1.contains("CS0649"), "{}", output.1);
        fs::remove_file(bench.root.join(".editorconfig")).unwrap();
        assert!(compare().0);
        bench.replace(
            "Root/Root.csproj",
            "</PropertyGroup>",
            "<TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup>",
        );
        let output = compare();
        assert!(!output.0 && output.1.contains("CS0649"), "{}", output.1);
    }
}

impl Bench {
    /// Корни измененного решения пишутся заново, а прежние записи не мешают этого дождаться.
    fn renew(&self, count: usize) {
        self.restart();
        for record in self.records() {
            fs::remove_file(record).unwrap();
        }
        let (ok, output) = self.run(&["check"]);
        assert!(ok, "{output}");
        self.saved(count);
        self.restart();
    }
}

/// На имя ссылается только документация из XML. Запись об этом должна пережить перезапуск.
#[test]
fn a_name_from_included_documentation_survives_a_restart() {
    for sdk in SDKS {
        let bench = Bench::new(sdk, true);
        let write = |file: &str, text: &str| fs::write(bench.root.join(file), text).unwrap();
        write(
            "Root/docs.xml",
            r#"<doc><a><summary><see cref="Target.One"/></summary></a></doc>"#,
        );
        write(
            "Root/Target.cs",
            "namespace Root; public static class Target { public static int One() => 1; }\n",
        );
        write(
            "Root/Documented.cs",
            "namespace Root;\n\n/// <include file=\"docs.xml\" path=\"doc/a/*\"/>\npublic static class Documented { }\n",
        );
        bench.replace(
            "Root/Root.csproj",
            "</PropertyGroup>",
            "<WarningsAsErrors>CS1574</WarningsAsErrors></PropertyGroup>",
        );
        bench.renew(3);
        bench.replace("Root/Target.cs", "One()", "Two()");
        let (ok, output) = bench.run(&["check", "-v"]);
        assert!(!ok && output.contains("CS1574"), "{output}");
        assert!(output.contains("body   Root "), "{output}");
    }
}

/// Первая проверка по корню с диска видит изменённый дополнительный файл. Когда его вернули, генератор должен получить прежний.
#[test]
fn a_restored_additional_file_is_not_replaced_by_the_changed_one() {
    const GENERATOR: &str = r#"
using System.Linq;
using Microsoft.CodeAnalysis;
[Generator]
public class Named : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterSourceOutput(context.AdditionalTextsProvider.Collect(), (output, texts) => output.AddSource("Named.cs",
            "namespace Root; public static class Named { public static int " + texts.Single().GetText().ToString().Trim() + "() => 1; }"));
}"#;
    for sdk in SDKS {
        let bench = Bench::new(sdk, false);
        let write = |file: &str, text: &str| {
            let path = bench.root.join(file);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, text).unwrap();
        };
        write("Gen/Gen.cs", GENERATOR);
        write("Gen/Gen.csproj", include_str!("sample/Gen/Gen.csproj"));
        write(
            "Layers.slnx",
            r#"<Solution><Project Path="Gen/Gen.csproj" /><Project Path="Root/Root.csproj" /><Project Path="Direct/Direct.csproj" /><Project Path="Far/Far.csproj" /></Solution>"#,
        );
        write("Root/name.txt", "One");
        write(
            "Root/UsesNamed.cs",
            "namespace Root; public static class UsesNamed { public static int Run() => Named.One(); }\n",
        );
        bench.replace(
            "Root/Root.csproj",
            "</Project>",
            r#"<ItemGroup><AdditionalFiles Include="name.txt" /><ProjectReference Include="../Gen/Gen.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" /></ItemGroup></Project>"#,
        );
        bench.renew(3);
        write("Root/name.txt", "Two");
        let (ok, output) = bench.run(&["check", "-v"]);
        assert!(!ok && output.contains("CS0117"), "{output}");
        write("Root/name.txt", "One");
        // Готовый ответ скрыл бы ошибку, поэтому меняется и тело.
        bench.replace("Root/Api.cs", "=> 1;", "=> 2;");
        let (ok, output) = bench.run(&["check", "-v"]);
        assert!(ok, "{output}");
        assert!(output.contains("body   Root "), "{output}");
        let (_, status) = bench.run(&["status"]);
        assert!(!status.contains("расхождени"), "{status}");
    }
}

/// Ключ подписи лежал в папке, которой больше нет, а подписать нужно ссылочную сборку соседа.
#[test]
fn a_signed_project_in_another_worktree_after_a_restart() {
    for sdk in SDKS {
        let bench = Bench::new(sdk, true);
        fs::write(
            bench.root.join("signing.snk"),
            include_bytes!("signing.snk"),
        )
        .unwrap();
        bench.replace("Root/Root.csproj", "</PropertyGroup>", "<SignAssembly>true</SignAssembly><AssemblyOriginatorKeyFile>../signing.snk</AssemblyOriginatorKeyFile></PropertyGroup>");
        bench.renew(3);
        let other = bench.root.with_file_name("other");
        copy(&bench.root, &other);
        fs::remove_dir_all(&bench.root).unwrap();
        let api = other.join("Root/Api.cs");
        let text = fs::read_to_string(&api).unwrap();
        fs::write(&api, text.replace("Spare()", "Spare(int value = 0)")).unwrap();
        bench.compare(&other, &["Root", "Direct", "Far"], None);
        fs::create_dir_all(&bench.root).unwrap();
    }
}

/// Путь первого worktree написан в исходнике. Во втором предупреждение должно назвать его же, хотя проверка идёт по корню первого.
#[test]
fn an_authored_path_stays_as_written() {
    for sdk in SDKS {
        for restart in [false, true] {
            let bench = Bench::new(sdk, false);
            let warning = format!("#warning see {}/notes\n", bench.root.display());
            fs::write(bench.root.join("Root/Noted.cs"), &warning).unwrap();
            bench.renew(1);
            if !restart {
                bench.replace("Root/Api.cs", "=> 1;", "=> 3;");
                assert!(bench.run(&["check"]).0);
            }
            let other = bench.root.with_file_name("other");
            copy(&bench.root, &other);
            let api = other.join("Root/Api.cs");
            let text = fs::read_to_string(&api).unwrap();
            fs::write(&api, text.replace("=> text.Length;", "=> text.Length + 1;")).unwrap();
            let quick = bench.run_in(&other, &["check"]);
            let full = bench.run_in(&other, &["check", "--no-cache"]);
            assert_eq!(diagnostics(&quick.1), diagnostics(&full.1), "{restart}");
            assert!(
                quick.1.contains(&format!("{}/notes", bench.root.display())),
                "{}",
                quick.1
            );
        }
    }
}
