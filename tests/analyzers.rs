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
/// Вместо места, которого у диагностики нет, MSBuild пишет CSC.
fn normalize(line: &str, root: &Path) -> String {
    let line = line.trim();
    let line = line
        .strip_prefix("CSC : ")
        .unwrap_or(line)
        .replace(&format!("{}/", root.display()), "");
    match line.rsplit_once(" [") {
        Some((head, tail)) if tail.ends_with("proj]") => head.to_owned(),
        _ => line,
    }
}

fn diagnostics(output: &str, root: &Path) -> BTreeSet<String> {
    output
        .lines()
        .filter(|line| {
            line.contains(": warning ") || line.contains(": error ") || line.starts_with("warning ")
        })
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
            .env("SFAH_TRACE", self.trace())
            .env("SFAH_VERIFY_INCREMENTAL", "1");
        command
    }

    fn trace(&self) -> PathBuf {
        self.temp.path().join("trace.tsv")
    }

    /// Проверяет после правки внутри тел: ответ тот же, что у сборки, и анализаторы Lib повторены не все.
    /// Возвращает ответ и тех, кому понадобился весь проект.
    fn after_body_edit(&self, root: &Path) -> (String, String) {
        fs::write(self.trace(), "").unwrap();
        let output = self.same_as_build(root);
        let trace = fs::read_to_string(self.trace()).unwrap();
        let whole = trace
            .lines()
            .map(|line| line.split('\t').collect::<Vec<_>>())
            .find(|line| line[0] == "redone" && line[1].ends_with("/Lib.dll"))
            .unwrap_or_else(|| panic!("анализаторы Lib повторены целиком\n{output}"));
        (output, whole[2].to_owned())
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

const PARTS: [(&str, &str); 4] = [
    (
        "Lib/Base.cs",
        "namespace Lib;\n\npublic class Base\n{\n    public int Zero()\n    {\n        return GetHashCode();\n    }\n}\n\npublic class Late\n{\n    public int Own() => GetHashCode();\n}\n",
    ),
    (
        "Lib/Child.cs",
        "namespace Lib;\n\npublic class Child : Late\n{\n    public int Call() => Zeros.Get(3);\n}\n",
    ),
    (
        "Lib/Zeros.cs",
        "namespace Lib;\n\npublic static class Zeros\n{\n    public static int Get(int value)\n    {\n        return value;\n    }\n}\n",
    ),
    (
        "Lib/Pair.One.cs",
        "namespace Lib;\n\npublic partial class Pair\n{\n    private readonly int _first = 1;\n    private readonly int _second = 2;\n\n    public int First() => _first;\n}\n",
    ),
];

fn plant_parts(root: &Path) {
    for (file, text) in PARTS {
        fs::write(root.join(file), text).unwrap();
    }
    fs::write(
        root.join("Lib/Pair.Two.cs"),
        "namespace Lib;\n\npublic partial class Pair\n{\n    public int Second()\n    {\n        return _second;\n    }\n}\n",
    )
    .unwrap();
}

#[test]
fn body_edits_repeat_only_what_they_touch() {
    Bench::each(|bench| {
        let root = &bench.root;
        plant_parts(root);
        let first = bench.same_as_build(root);
        has(
            &first,
            &["XX0005", "is on line 11", "XX0007"],
            &["XX0004", "XX0006"],
        );

        // Нарушение появляется и пропадает в самом файле. Итоги, которым нужны тела, считаются целиком, а остальные нет.
        bench.edit(
            root,
            "Lib/Store.cs",
            "=> value;",
            "=> new Child().Call() + value;",
        );
        let (output, whole) = bench.after_body_edit(root);
        has(&output, &["XX0007"], &["XX0004"]);
        has(
            &whole,
            &["Rules.RepeatedText"],
            &[
                "Rules.SlowCalls",
                "Rules.TypeNames",
                "Rules.UnusedFields",
                "Rules.BaseLines",
            ],
        );

        // Тело вызванного метода лежит в другом файле.
        bench.edit(
            root,
            "Lib/Zeros.cs",
            "return value;",
            "throw new InvalidOperationException();",
        );
        let (output, whole) = bench.after_body_edit(root);
        has(&output, &["Lib/Child.cs", "'Get' throws"], &[]);
        has(&whole, &["Rules.ThrowingCalls"], &["Rules.SlowCalls"]);
        bench.edit(
            root,
            "Lib/Zeros.cs",
            "throw new InvalidOperationException();",
            "return value + 1;",
        );
        has(&bench.after_body_edit(root).0, &[], &["XX0004"]);
        // Файл с вызовом анализатор уже видел, а в этом нарушение появляется снова.
        bench.edit(
            root,
            "Lib/Zeros.cs",
            "return value + 1;",
            "throw new InvalidOperationException(\"no\");",
        );
        has(&bench.after_body_edit(root).0, &["'Get' throws"], &[]);

        // Правка сдвигает чужое объявление, а с ним и текст сообщения в нетронутом файле.
        bench.edit(
            root,
            "Lib/Base.cs",
            "return GetHashCode();",
            "var hash = GetHashCode();\n        return hash;",
        );
        let (output, whole) = bench.after_body_edit(root);
        has(&output, &["is on line 12"], &["is on line 11"]);
        has(&whole, &["Rules.BaseLines"], &["Rules.SlowCalls"]);

        // Поле из одной части типа используется в другой.
        bench.edit(root, "Lib/Pair.Two.cs", "return _second;", "return 2;");
        has(
            &bench.after_body_edit(root).0,
            &["Lib/Pair.One.cs", "'_second' is not used"],
            &[],
        );
        bench.edit(root, "Lib/Pair.One.cs", "=> _first;", "=> _second;");
        has(
            &bench.after_body_edit(root).0,
            &["'_first' is not used"],
            &["'_second' is not used"],
        );

        // Сообщение по символам стоит в правленом файле и сдвигается вместе с ним, а от других правок не зависит.
        bench.edit(
            root,
            "Lib/Store.cs",
            "public class legacyRow;",
            "// one more line\npublic class legacyRow;",
        );
        let (output, whole) = bench.after_body_edit(root);
        has(&output, &["Lib/Store.cs(13,14): warning XX0007"], &[]);
        has(&whole, &["Rules.ManyTypes"], &["Rules.SlowCalls"]);
        bench.edit(
            root,
            "Lib/Zeros.cs",
            "throw new",
            "// one more line\n        throw new",
        );
        has(
            &bench.after_body_edit(root).1,
            &["Rules.RepeatedText"],
            &["Rules.ManyTypes"],
        );

        // Ошибка компилятора в теле идёт первой и анализаторы не скрывает.
        bench.edit(root, "Lib/Pair.Two.cs", "return 2;", "return \"two\";");
        has(
            &bench.after_body_edit(root).0,
            &["CS0029", "XX0005", "'_first' is not used"],
            &[],
        );
        let output = bench
            .sfah(root, &["check", "--limit", "0"])
            .output()
            .unwrap();
        let output = String::from_utf8_lossy(&output.stdout).into_owned();
        assert!(output.find("CS0029") < output.find("XX00"), "{output}");
        bench.edit(root, "Lib/Pair.Two.cs", "return \"two\";", "return 4;");
        has(&bench.after_body_edit(root).0, &["XX0005"], &["CS0029"]);
    });
}

#[test]
fn declarations_crashes_and_restarts_do_not_lose_diagnostics() {
    Bench::each(|bench| {
        let root = &bench.root;
        plant_parts(root);
        bench.same_as_build(root);

        // Объявление меняет ответ в других файлах.
        bench.edit(
            root,
            "Lib/Zeros.cs",
            "public static int Get",
            "[Slow]\n    public static int Get",
        );
        has(&bench.same_as_build(root), &["Lib/Child.cs", "XX0002"], &[]);

        // Сохранённое переживает перезапуск демона.
        assert!(bench.sfah(root, &["stop"]).status().unwrap().success());
        bench.edit(root, "Lib/Zeros.cs", "return value;", "return value + 0;");
        has(
            &bench.after_body_edit(root).0,
            &["Lib/Child.cs", "XX0002", "XX0005"],
            &[],
        );

        // Второе дерево с правкой в теле берёт ответ первого и чинит только своё.
        let second = root.with_file_name("second");
        bench.create(&second);
        plant_parts(&second);
        bench.edit(
            &second,
            "Lib/Zeros.cs",
            "public static int Get",
            "[Slow]\n    public static int Get",
        );
        bench.edit(&second, "Lib/Pair.Two.cs", "return _second;", "return 2;");
        has(
            &bench.after_body_edit(&second).0,
            &["Lib/Child.cs", "XX0002", "'_second' is not used"],
            &[],
        );

        // Упавший анализатор не оставляет ответа, на который можно опереться.
        bench.edit(
            root,
            "Lib/Pair.Two.cs",
            "return _second;",
            "return Crash() + _second;\n        static int Crash() => 1;",
        );
        has(&bench.same_as_build(root), &["AD0001", "XX0002"], &[]);
        bench.edit(
            root,
            "Lib/Pair.Two.cs",
            "return Crash() + _second;\n        static int Crash() => 1;",
            "return 2;",
        );
        has(
            &bench.same_as_build(root),
            &["XX0002", "'_second' is not used"],
            &["AD0001"],
        );
    });
}

const REVIEWED: [(&str, &str); 6] = [
    (
        "Lib/Saved.cs",
        "using System.Runtime.Serialization;\n\nnamespace Lib;\n\n[Serializable]\npublic class Saved\n{\n    public string Path { get; set; } = \"\";\n\n    [OnDeserialized]\n    private void After(StreamingContext context) => Cleaner.Clean(Path);\n}\n",
    ),
    (
        "Lib/Cleaner.cs",
        "namespace Lib;\n\npublic static class Cleaner\n{\n    public static void Clean(string path)\n    {\n        GC.KeepAlive(path);\n    }\n}\n",
    ),
    (
        "Lib/Numbers.One.cs",
        "namespace Lib;\n\npublic static partial class Numbers\n{\n    private static IList<int> Make() => new List<int> { 1 };\n\n    private static int Run(Func<IList<int>> make) => make().Count;\n}\n",
    ),
    (
        "Lib/Numbers.Two.cs",
        "namespace Lib;\n\npublic static partial class Numbers\n{\n    public static int Count()\n    {\n        return Make().Count + Run(() => new List<int>());\n    }\n}\n",
    ),
    (
        "Lib/Small.One.cs",
        "namespace small\n{\n    public class One\n    {\n        public static int Get() => 1;\n    }\n}\n",
    ),
    (
        "Lib/Small.Two.cs",
        "namespace small\n{\n    public class Two\n    {\n        public static int Get() => Made3.Made.Get();\n    }\n}\n\nnamespace Lib\n{\n    public class WantsShuffled;\n}\n",
    ),
];

/// Без анализаторов, которым нужны все тела, повторяются только правленые файлы, в том числе для проверенных анализаторов из SDK.
#[test]
fn reviewed_analyzers_repeat_only_the_edited_file() {
    Bench::each(|bench| {
        let root = &bench.root;
        for (file, text) in REVIEWED {
            fs::write(root.join(file), text).unwrap();
        }
        // Итогу XX0003 нужны все тела.
        bench.properties(root, "<NoWarn>$(NoWarn);XX0003</NoWarn>");
        bench.edit(
            root,
            ".editorconfig",
            "[*.cs]",
            "[*.cs]\ndotnet_diagnostic.CA1859.severity = warning\ndotnet_diagnostic.CA5360.severity = warning",
        );
        let first = bench.same_as_build(root);
        has(
            &first,
            &[
                "Lib/Numbers.One.cs(5,",
                "CA1859",
                "Lib/Small.One.cs(1,",
                "Lib/Small.Two.cs(1,",
                "XX0009",
            ],
            &["CA5360"],
        );

        // Метод стал делегатом в другой части типа.
        bench.edit(
            root,
            "Lib/Numbers.Two.cs",
            "Run(() => new List<int>())",
            "Run(Make)",
        );
        let (output, whole) = bench.after_body_edit(root);
        has(&output, &["XX0009"], &["CA1859"]);
        assert_eq!(whole, "");
        bench.edit(root, "Lib/Numbers.Two.cs", "Run(Make)", "1");
        let (output, whole) = bench.after_body_edit(root);
        has(&output, &["Lib/Numbers.One.cs(5,", "CA1859"], &[]);
        assert_eq!(whole, "");

        // Опасный вызов появляется за два файла от сообщения.
        bench.edit(
            root,
            "Lib/Cleaner.cs",
            "GC.KeepAlive(path);",
            "File.Delete(path);",
        );
        let (output, whole) = bench.after_body_edit(root);
        has(&output, &["Lib/Saved.cs", "CA5360"], &[]);
        has(
            &whole,
            &["DoNotCallDangerousMethodsInDeserialization"],
            &["UseConcreteTypeAnalyzer"],
        );
        bench.edit(
            root,
            "Lib/Cleaner.cs",
            "File.Delete(path);",
            "GC.KeepAlive(path + 1);",
        );
        has(&bench.after_body_edit(root).0, &["CA1859"], &["CA5360"]);

        // Новый процесс пишет созданный файл в другом порядке, и это не повод считать всё заново.
        assert!(bench.sfah(root, &["stop"]).status().unwrap().success());
        bench.edit(root, "Lib/Small.One.cs", "=> 1;", "=> 2;");
        let (output, _) = bench.after_body_edit(root);
        has(
            &output,
            &["Lib/Small.One.cs(1,", "Lib/Small.Two.cs(1,", "CA1859"],
            &["CA5360"],
        );

        // Настройка расширяет CA1859 до видных членов: их называют и другие файлы.
        bench.edit(
            root,
            ".editorconfig",
            "[*.cs]",
            "[*.cs]\ndotnet_code_quality.api_surface = all",
        );
        bench.same_as_build(root);
        bench.edit(root, "Lib/Small.One.cs", "=> 2;", "=> 3;");
        has(
            &bench.after_body_edit(root).1,
            &["UseConcreteTypeAnalyzer"],
            &[],
        );
    });
}

/// Собран ли воркер в машинном коде. Без него проверкам ниже нечего проверять, а задача CI, которая его собирает, следит, что он есть.
fn has_native_worker() -> bool {
    let workers = repository().join("artifacts/dist/libexec/sfah/workers");
    let found = SDKS.iter().all(|(sdk, _)| {
        let folder = workers.join(format!("roslyn-{sdk}"));
        folder
            .join(format!(
                "sfah-worker-native{}",
                std::env::consts::EXE_SUFFIX
            ))
            .is_file()
    });
    if !found {
        eprintln!("воркера в машинном коде нет, проверка пропущена");
    }
    found
}

/// Строка `sfah status` о машинном коде: сколько компиляций ушло среде выполнения и почему.
fn native_line(bench: &Bench) -> String {
    let status = bench.sfah(&bench.root, &["status"]).output().unwrap();
    String::from_utf8_lossy(&status.stdout)
        .lines()
        .find(|line| line.contains("native code"))
        .unwrap_or_default()
        .trim()
        .to_owned()
}

/// Убирает анализатор, который решение собирает для себя.
fn without_rules(root: &Path) {
    for project in ["App/App.csproj", "Lib/Lib.csproj"] {
        let path = root.join(project);
        let text = fs::read_to_string(&path).unwrap();
        let own = text
            .lines()
            .filter(|line| !line.contains("Rules.csproj"))
            .collect::<Vec<_>>()
            .join("\n");
        fs::write(&path, own).unwrap();
    }
}

const TRIMMED: &str = r#"<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <IsAotCompatible>true</IsAotCompatible>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <EnableRequestDelegateGenerator>true</EnableRequestDelegateGenerator>
    <EnableConfigurationBindingGenerator>true</EnableConfigurationBindingGenerator>
    <InterceptorsPreviewNamespaces>$(InterceptorsPreviewNamespaces);Microsoft.AspNetCore.Http.Generated;Microsoft.Extensions.Configuration.Binder.SourceGeneration</InterceptorsPreviewNamespaces>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
  </ItemGroup>
</Project>
"#;

/// Нарушения для ILLink.RoslynAnalyzer и работа для каждого генератора из пакетов .NET.
const REFLECTION: &str = r#"using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lib;

public static partial class Reflection
{
    public static object? Make(string name) => Activator.CreateInstance(Type.GetType(name)!);

    public static Type Many(Type one) => typeof(List<>).MakeGenericType(one);

    public static object? Method(Type type) => type.GetMethod("Name");

    [RequiresUnreferencedCode("reads everything")]
    public static void Read() { }

    public static void Call() => Read();

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "tests")]
    public static void Quiet() => Read();

    [GeneratedRegex("a+[bc]d")]
    public static partial Regex Letters();

    [LoggerMessage(1, LogLevel.Information, "saved {Count}")]
    public static partial void Saved(ILogger log, int count);

    [LibraryImport("c", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int puts(string text);

    public static void Map(WebApplication app) => app.MapGet("/{id}", (int id) => $"{id}");

    public static Limits? Bind(IConfiguration settings) => settings.Get<Limits>();
}

public sealed class Limits
{
    [Range(1, 9)]
    public int Count { get; set; }
}

[OptionsValidator]
public sealed partial class LimitsValidator : IValidateOptions<Limits>;

[JsonSerializable(typeof(Limits))]
public sealed partial class LimitsJson : JsonSerializerContext;
"#;

/// Библиотека, готовая к NativeAOT, и прежние версии .NET берут анализаторы и генераторы из пакетов, а не из SDK. Их версии тоже скомпилированы
/// вместе с воркером, под другими именами, и это нигде не должно быть видно: ни в сообщениях, ни в созданном коде.
/// Генератор привязки настроек находит `InterceptableLocation` и его методы отражением: ILC не должен их выбросить.
#[test]
fn trimmable_libraries_and_older_frameworks_stay_in_native_code() {
    if !has_native_worker() {
        return;
    }
    Bench::each(|bench| {
        let root = &bench.root;
        without_rules(root);
        fs::write(root.join("Lib/Lib.csproj"), TRIMMED).unwrap();
        fs::write(root.join("Lib/Reflection.cs"), REFLECTION).unwrap();
        let mut current = "net8.0";
        for framework in ["net8.0", "net9.0", "net10.0", "net11.0"] {
            bench.edit(root, "Lib/Lib.csproj", current, framework);
            current = framework;
            let output = bench.same_as_build(root);
            has(
                &output,
                &[
                    "warning IL2026",
                    "warning IL2057",
                    "warning IL2070",
                    "IL3050",
                ],
                &["AD0001", "CS8785", "CS8032"],
            );
            let verify = bench.sfah(root, &["verify"]).output().unwrap();
            let text = String::from_utf8_lossy(&verify.stdout).into_owned()
                + &String::from_utf8_lossy(&verify.stderr);
            assert!(verify.status.success(), "{framework}\n{text}");
            assert_eq!(native_line(bench), "native code", "{framework}");
            if framework == bench.framework {
                break;
            }
        }
    });
}

#[test]
fn only_foreign_analyzers_need_the_runtime() {
    if !has_native_worker() {
        return;
    }
    Bench::each(|bench| {
        let root = &bench.root;
        // Анализаторы самого SDK скомпилированы вместе с воркером, и нарушение находят они.
        without_rules(root);
        bench.edit(root, "Lib/Orders.cs", "public string Name()", "private int Twice(int v) => v * 2;\n\n    public int Four() => Twice(2);\n\n    public string Name()");
        has(&bench.same_as_build(root), &["CA1822"], &[]);
        assert_eq!(native_line(bench), "native code");

        fs::copy(
            repository().join("tests/analyzers/Lib/Lib.csproj"),
            root.join("Lib/Lib.csproj"),
        )
        .unwrap();
        bench.edit(
            root,
            "Lib/Store.cs",
            "public static int Save",
            "[Slow]\n    public static int Save",
        );
        has(&bench.same_as_build(root), &["CA1822", "XX0002"], &[]);
        has(
            &native_line(bench),
            &["compilations needed the .NET runtime:", " Rules"],
            &["failed in native code"],
        );
    });
}

#[test]
fn a_failure_in_native_code_is_repeated_with_the_runtime() {
    if !has_native_worker() {
        return;
    }
    Bench::each(|bench| {
        let root = &bench.root;
        let check = bench
            .sfah(root, &["check", "--limit", "0"])
            .env("SFAH_NATIVE_FAULT", "1")
            .output()
            .unwrap();
        let text = String::from_utf8_lossy(&check.stdout).into_owned();
        assert!(check.status.success(), "{text}");
        has(&text, &[], &["AD0001", "CS8785", "SFAH_NATIVE_FAULT"]);
        has(
            &native_line(bench),
            &["failed in native code: InvalidOperationException"],
            &[],
        );
    });
}
