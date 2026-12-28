//! `sfah check` сообщает то же, что `dotnet build`: диагностики компилятора и анализаторов после настроек из `.editorconfig`,
//! подавителей, `#pragma`, `TreatWarningsAsErrors` и `RunAnalyzers`. Каждый шаг сверяется со стоковой сборкой того же кода.
#![cfg(unix)]

use std::collections::BTreeSet;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;

use tempfile::TempDir;

const SDKS: [(&str, &str); 2] = [("10.0.404", "net10.0"), ("11.0.100", "net11.0")];

struct Bench {
    temp: TempDir,
    root: PathBuf,
    sdk: &'static str,
    framework: &'static str,
}

impl Drop for Bench {
    fn drop(&mut self) {
        let _ = self.sfah(&self.root, &["stop"]).output();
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

/// Строка `путь(строка,столбец): severity КОД: текст` без корня worktree и без проекта, который дописывает MSBuild.
fn normalize(line: &str, root: &Path) -> String {
    let line = line.trim().replace(&format!("{}/", root.display()), "");
    match line.rsplit_once(" [") {
        Some((head, tail)) if tail.ends_with("proj]") => head.to_owned(),
        _ => line,
    }
}

fn diagnostics(output: &str, root: &Path) -> BTreeSet<String> {
    output
        .lines()
        .filter(|line| line.contains(": warning ") || line.contains(": error "))
        .map(|line| normalize(line, root))
        .collect()
}

impl Bench {
    fn each(scenario: impl Fn(&Bench)) {
        for (sdk, framework) in SDKS {
            let temp = tempfile::tempdir().unwrap();
            let root = temp.path().canonicalize().unwrap().join("tree");
            let bench = Bench {
                temp,
                root,
                sdk,
                framework,
            };
            bench.create(&bench.root);
            scenario(&bench);
        }
    }

    fn create(&self, root: &Path) {
        copy(&repository().join("tests/analyzers"), root);
        fs::write(root.join(".git"), "gitdir: elsewhere").unwrap();
        fs::write(
            root.join("global.json"),
            format!(r#"{{"sdk":{{"version":"{}"}}}}"#, self.sdk),
        )
        .unwrap();
        self.properties(root, "");
    }

    fn properties(&self, root: &Path, extra: &str) {
        let properties = format!(
            "<Project><PropertyGroup><TargetFramework>{}</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><EnforceCodeStyleInBuild>true</EnforceCodeStyleInBuild>{extra}</PropertyGroup></Project>",
            self.framework
        );
        fs::write(root.join("Directory.Build.props"), properties).unwrap();
    }

    fn edit(&self, root: &Path, file: &str, from: &str, to: &str) {
        let path = root.join(file);
        let content = fs::read_to_string(&path).unwrap();
        assert!(content.contains(from), "{from} нет в {file}");
        fs::write(&path, content.replacen(from, to, 1)).unwrap();
    }

    fn sfah(&self, root: &Path, args: &[&str]) -> Command {
        let mut command = Command::new(repository().join("artifacts/dist/bin/sfah"));
        command
            .args(args)
            .current_dir(root)
            .env("SFAH_HOME", self.temp.path().join("home"))
            .env("SFAH_VERIFY_INCREMENTAL", "1");
        command
    }

    /// Проверяет и собирает стоковым `dotnet build`: код ответа и диагностики должны совпасть. Возвращает их.
    fn same_as_build(&self, root: &Path) -> String {
        let check = self
            .sfah(root, &["check", "--limit", "0"])
            .output()
            .expect("сначала mise run build");
        let checked = String::from_utf8_lossy(&check.stdout).into_owned()
            + &String::from_utf8_lossy(&check.stderr);
        assert!(!checked.contains("разошлась"), "{checked}");
        let build = Command::new("dotnet")
            .args(["build", "--no-incremental", "-nodeReuse:false", "-nologo"])
            .args(["-p:SfahDisabled=true", "-p:UseSharedCompilation=false"])
            .current_dir(root)
            .output()
            .unwrap();
        let built = String::from_utf8_lossy(&build.stdout).into_owned();
        assert_eq!(
            check.status.success(),
            build.status.success(),
            "\nsfah check:\n{checked}\ndotnet build:\n{built}"
        );
        assert_eq!(
            diagnostics(&checked, root),
            diagnostics(&built, root),
            "\nsfah check:\n{checked}\ndotnet build:\n{built}"
        );
        diagnostics(&checked, root)
            .into_iter()
            .collect::<Vec<_>>()
            .join("\n")
    }
}

fn has(output: &str, expected: &[&str], absent: &[&str]) {
    for part in expected {
        assert!(output.contains(part), "нет {part}\n{output}");
    }
    for part in absent {
        assert!(!output.contains(part), "лишнее {part}\n{output}");
    }
}

#[test]
fn planted_violations_are_reported_as_by_the_build() {
    Bench::each(|bench| {
        let root = &bench.root;
        let clean = bench.same_as_build(root);
        has(&clean, &[], &["XX000", ": error "]);

        // Синтаксис, символ из другого файла, конец компиляции, анализатор SDK и стиль кода.
        bench.edit(
            root,
            "Lib/Orders.cs",
            "public class Orders",
            "public class orders2;\n\npublic class Orders",
        );
        has(
            &bench.same_as_build(root),
            &["XX0001"],
            &["XX0002", "legacyRow"],
        );
        bench.edit(
            root,
            "Lib/Store.cs",
            "public static int Save",
            "[Slow]\n    public static int Save",
        );
        has(
            &bench.same_as_build(root),
            &["Lib/Orders.cs", "XX0002"],
            &[],
        );
        bench.edit(root, "Lib/Store.cs", "\"store\"", "\"orders\"");
        has(&bench.same_as_build(root), &["XX0003"], &[]);
        bench.edit(root, "Lib/Orders.cs", "public string Name()", "private int Twice(int v) => v * 2;\n\n    public int Four() => Twice(2);\n\n    public string Name()");
        has(&bench.same_as_build(root), &["CA1822"], &[]);
        bench.edit(
            root,
            "App/Program.cs",
            "var orders = new Orders();",
            "var orders = new Orders();\nConsole.WriteLine(Store.Save(2));",
        );
        has(&bench.same_as_build(root), &["App/Program.cs"], &[]);

        // Правка тела в файле без нарушений не теряет чужие.
        bench.edit(root, "Lib/Store.cs", "=> value;", "=> value + 0;");
        has(
            &bench.same_as_build(root),
            &["XX0001", "XX0002", "XX0003", "CA1822"],
            &[],
        );

        // #pragma и SuppressMessage из другого файла.
        bench.edit(
            root,
            "Lib/Orders.cs",
            "public class orders2;",
            "#pragma warning disable XX0001\npublic class orders2;\n#pragma warning restore XX0001",
        );
        has(&bench.same_as_build(root), &["XX0002"], &["XX0001"]);
        fs::write(
            root.join("Lib/Quiet.cs"),
            "[assembly: System.Diagnostics.CodeAnalysis.SuppressMessage(\"Tests\", \"XX0003\")]\n",
        )
        .unwrap();
        has(&bench.same_as_build(root), &["XX0002"], &["XX0003"]);

        // После ошибки в Lib сборка не доходит до App, а проверка доходит, поэтому нарушение в App убрано.
        bench.edit(
            root,
            "App/Program.cs",
            "\nConsole.WriteLine(Store.Save(2));",
            "",
        );
        // Ошибка компилятора в теле не скрывает анализаторы, а в объявлении скрывает их, как у сборки.
        bench.edit(
            root,
            "Lib/Orders.cs",
            "_count += value;",
            "_count += \"one\";",
        );
        has(&bench.same_as_build(root), &["CS0029", "XX0002"], &[]);
        bench.edit(
            root,
            "Lib/Orders.cs",
            "_count += \"one\";",
            "_count += value;",
        );
        bench.edit(
            root,
            "Lib/Orders.cs",
            "private int _count;",
            "private int _count;\n    private Missing? _missing;",
        );
        has(&bench.same_as_build(root), &["CS0246"], &["XX0002"]);
    });
}

#[test]
fn settings_and_analyzer_updates_change_the_answer() {
    Bench::each(|bench| {
        let root = &bench.root;
        bench.edit(
            root,
            "Lib/Store.cs",
            "public static int Save",
            "[Slow]\n    public static int Save",
        );
        has(&bench.same_as_build(root), &["warning XX0002"], &[]);

        bench.edit(
            root,
            ".editorconfig",
            "[*.cs]",
            "[*.cs]\ndotnet_diagnostic.XX0002.severity = error",
        );
        has(&bench.same_as_build(root), &["error XX0002"], &[]);
        bench.edit(
            root,
            ".editorconfig",
            "XX0002.severity = error",
            "XX0002.severity = none",
        );
        has(&bench.same_as_build(root), &[], &["XX0002"]);
        bench.edit(
            root,
            ".editorconfig",
            "dotnet_diagnostic.XX0002.severity = none\n",
            "",
        );
        has(&bench.same_as_build(root), &["warning XX0002"], &[]);

        bench.properties(root, "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>");
        has(&bench.same_as_build(root), &["error XX0002"], &[]);
        bench.properties(root, "<RunAnalyzers>false</RunAnalyzers>");
        has(&bench.same_as_build(root), &[], &["XX0002"]);
        bench.properties(root, "");
        has(&bench.same_as_build(root), &["warning XX0002"], &[]);

        // Новая версия анализатора: его сообщения лежат в ресурсах.
        bench.edit(
            root,
            "Rules/Messages.resx",
            "'{0}' is slow",
            "'{0}' is very slow",
        );
        has(&bench.same_as_build(root), &["is very slow"], &[]);
    });
}

#[test]
fn another_worktree_gets_its_own_answer() {
    Bench::each(|bench| {
        let root = &bench.root;
        bench.edit(
            root,
            "Lib/Store.cs",
            "public static int Save",
            "[Slow]\n    public static int Save",
        );
        has(&bench.same_as_build(root), &["XX0002"], &[]);

        let second = root.with_file_name("second");
        bench.create(&second);
        has(&bench.same_as_build(&second), &[], &["XX0002"]);
        bench.edit(
            &second,
            "Lib/Orders.cs",
            "public class Orders",
            "public class second;\n\npublic class Orders",
        );
        has(&bench.same_as_build(&second), &["XX0001"], &["XX0002"]);
        has(&bench.same_as_build(root), &["XX0002"], &["XX0001"]);
    });
}
