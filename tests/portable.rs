//! Путь worktree в `[assembly: AssemblyMetadata]` базового проекта: зависимые берутся из кэша, пока этого пути никто не видит.

use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::thread::sleep;
use std::time::Duration;

use tempfile::TempDir;

const SDKS: [(&str, &str); 2] = [("10.0.404", "net10.0"), ("11.0.100", "net11.0")];

/// Цель, которая перед компиляцией создаёт файл с атрибутом, как это делает Sentry.
const STAMP: &str = r#"
  <Target Name="Stamp" BeforeTargets="CoreCompile">
    <ItemGroup><Stamp Include="System.Reflection.AssemblyMetadataAttribute"><_Parameter1>Dir</_Parameter1><_Parameter2>$(ProjectDir)</_Parameter2></Stamp></ItemGroup>
    <WriteCodeFragment Language="C#" OutputFile="$(IntermediateOutputPath)Stamp.cs" AssemblyAttributes="@(Stamp)" />
    <ItemGroup><Compile Include="$(IntermediateOutputPath)Stamp.cs" /></ItemGroup>
  </Target>"#;

/// Генератор App: пока в пути нет слова second, молчит, а иначе добавляет код с ошибкой.
const GENERATOR: &str = r#"
using System.Linq;
using Microsoft.CodeAnalysis;
[Generator]
public class Reader : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterSourceOutput(context.CompilationProvider, (output, compilation) =>
        {
            READ
            if (value.Contains("second"))
                output.AddSource("Bad.cs", "class Bad { Missing field; }");
        });
}"#;

/// Анализатор App: молчит, пока в пути нет слова second, а иначе это ошибка сборки.
const ANALYZER: &str = r#"
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public class Reader : DiagnosticAnalyzer
{
    static readonly DiagnosticDescriptor Rule = new("XX9001", "Path", "Path is seen", "Test", DiagnosticSeverity.Error, true);
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationAction(end =>
        {
            var compilation = end.Compilation;
            READ
            if (value.Contains("second"))
                end.ReportDiagnostic(Diagnostic.Create(Rule, Location.None));
        });
    }
}"#;

struct Bench {
    temp: TempDir,
    sdk: &'static str,
    /// Свойства всех проектов дерева.
    properties: &'static str,
}

impl Drop for Bench {
    fn drop(&mut self) {
        let _ = self.command(self.temp.path(), &["stop"]).output();
    }
}

impl Bench {
    fn new(sdk: &'static str) -> Bench {
        Bench {
            temp: tempfile::tempdir().unwrap(),
            sdk,
            properties: "",
        }
    }

    /// Без анализаторов SDK: они читают атрибуты ссылок, и ответ с ними в другой worktree не переносится.
    fn without_analyzers(sdk: &'static str) -> Bench {
        let mut bench = Bench::new(sdk);
        bench.properties = "<RunAnalyzers>false</RunAnalyzers>";
        bench
    }

    fn command(&self, root: &Path, args: &[&str]) -> Command {
        let mut command =
            Command::new(Path::new(env!("CARGO_MANIFEST_DIR")).join("artifacts/dist/bin/sfah"));
        command
            .args(args)
            .current_dir(root)
            .env("SFAH_HOME", self.temp.path().join("home"))
            .env("SFAH_MEMORY_MB", "1024");
        command
    }

    fn check(&self, root: &Path, args: &[&str]) -> (bool, String) {
        let output = self
            .command(root, args)
            .output()
            .expect("сначала mise run build");
        let text = String::from_utf8_lossy(&output.stdout).into_owned()
            + &String::from_utf8_lossy(&output.stderr);
        (output.status.success(), text)
    }

    /// Lib ← App. `read` — как генератор App узнаёт путь, None — без генератора.
    fn tree(&self, name: &str, framework: &str, lib: &str, read: Option<&str>) -> PathBuf {
        let root = self.temp.path().canonicalize().unwrap().join(name);
        let write = |path: &str, text: &str| {
            let path = root.join(path);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, text).unwrap();
        };
        write(".git", "gitdir: elsewhere");
        write(
            "global.json",
            &format!(r#"{{"sdk":{{"version":"{}"}}}}"#, self.sdk),
        );
        write(
            "Directory.Build.props",
            &format!(
                "<Project><PropertyGroup><TargetFramework>{framework}</TargetFramework>{}</PropertyGroup></Project>",
                self.properties
            ),
        );
        write(
            "Lib/Lib.csproj",
            &format!("<Project Sdk=\"Microsoft.NET.Sdk\">{STAMP}</Project>"),
        );
        write("Lib/Lib.cs", lib);
        let generator = read.map_or("", |_| {
            r#"<ProjectReference Include="../Gen/Gen.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />"#
        });
        write(
            "App/App.csproj",
            &format!(
                r#"<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="../Lib/Lib.csproj" />{generator}</ItemGroup></Project>"#
            ),
        );
        write(
            "App/App.cs",
            "public class App { public static int Run() => Lib.Count(); }",
        );
        let mut projects =
            String::from(r#"<Project Path="App/App.csproj" /><Project Path="Lib/Lib.csproj" />"#);
        if let Some(read) = read {
            let project = fs::read_to_string(
                Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/sample/Gen/Gen.csproj"),
            )
            .unwrap();
            write("Gen/Gen.csproj", &project);
            // Код с атрибутом анализатора вместо генератора занимает то же место в решении.
            let source = if read.starts_with("/*analyzer*/") {
                ANALYZER
            } else {
                GENERATOR
            };
            write("Gen/Gen.cs", &source.replace("READ", read));
            projects += r#"<Project Path="Gen/Gen.csproj" />"#;
        }
        write("Tree.slnx", &format!("<Solution>{projects}</Solution>"));
        root
    }
}

const LIB: &str = "public class Lib { public static int Count() { return 1; } }";
const EDITED: &str = "public class Lib { public static int Count() { return 2; } }";

fn is_cached(output: &str, project: &str) -> bool {
    output.contains(&format!("cache  {project} "))
}

#[test]
fn dependents_are_reused_when_only_the_path_differs() {
    for (sdk, framework) in SDKS {
        let bench = Bench::without_analyzers(sdk);
        let first = bench.tree("first", framework, LIB, None);
        let (ok, output) = bench.check(&first, &["check", "-v"]);
        assert!(ok, "{output}");
        let second = bench.tree("second", framework, EDITED, None);
        let (ok, output) = bench.check(&second, &["check", "-v"]);
        assert!(ok, "{output}");
        assert!(is_cached(&output, "App"), "{output}");
        assert!(!is_cached(&output, "Lib"), "{output}");
        // Объявление изменилось: общее у сборок уже другое.
        fs::write(second.join("Lib/Lib.cs"), "public class Lib { }").unwrap();
        let (ok, output) = bench.check(&second, &["check", "-v"]);
        assert!(!ok && output.contains("CS0117"), "{output}");
    }
}

/// Путь в константе зависимый проект видит, и от него зависит ответ.
#[test]
fn a_path_elsewhere_is_not_ignored() {
    for (sdk, framework) in SDKS {
        let bench = Bench::new(sdk);
        for name in ["first", "second"] {
            let constant = bench.temp.path().canonicalize().unwrap().join(name);
            let lib = format!(
                "public class Lib {{ public const string Dir = @\"{}\"; public static int Count() => 1; }}",
                constant.display()
            );
            let root = bench.tree(name, framework, &lib, None);
            let (ok, output) = bench.check(&root, &["check", "-v"]);
            assert!(ok, "{output}");
            assert!(!is_cached(&output, "App"), "{name}\n{output}");
        }
    }
}

/// Генератор прочитал атрибут, и ответ зависит от пути. Готовый ответ соседа был бы ложным зелёным.
#[test]
fn a_generator_that_reads_the_path_gets_its_own() {
    let symbol = r#"var value = string.Concat(compilation.SourceModule.ReferencedAssemblySymbols.Where(a => a.Name == "Lib")
                .SelectMany(a => a.GetAttributes()).SelectMany(a => a.ConstructorArguments).Select(a => a.Value as string));"#;
    let raw = r#"var value = string.Concat(compilation.References.OfType<PortableExecutableReference>()
                .Where(r => r.FilePath.Replace('\\', '/').Contains("/cache/objects/"))
                .Select(r => System.Text.Encoding.UTF8.GetString(System.IO.File.ReadAllBytes(r.FilePath))));"#;
    for (sdk, framework) in SDKS {
        for read in [symbol, raw] {
            let bench = Bench::new(sdk);
            let first = bench.tree("first", framework, LIB, Some(read));
            let (ok, output) = bench.check(&first, &["check", "-v"]);
            assert!(ok, "{output}");
            // Записи на диск идут и после ответа.
            sleep(Duration::from_millis(500));
            let second = bench.tree("second", framework, EDITED, Some(read));
            let (ok, output) = bench.check(&second, &["check", "-v"]);
            assert!(!ok && output.contains("CS0246"), "{output}");
        }
    }
}

/// Генератор, который ссылок не касается, готовому ответу не мешает.
#[test]
fn a_generator_that_ignores_the_path_does_not_stop_reuse() {
    for (sdk, framework) in SDKS {
        let bench = Bench::without_analyzers(sdk);
        let read = Some(r#"var value = compilation.AssemblyName ?? "";"#);
        let first = bench.tree("first", framework, LIB, read);
        let (ok, output) = bench.check(&first, &["check", "-v"]);
        assert!(ok, "{output}");
        sleep(Duration::from_millis(500));
        let second = bench.tree("second", framework, EDITED, read);
        let (ok, output) = bench.check(&second, &["check", "-v"]);
        assert!(ok, "{output}");
        assert!(is_cached(&output, "App"), "{output}");
    }
}

/// То же с анализатором: он читает путь при проверке, и готовый зелёный ответ соседа скрыл бы его ошибку.
#[test]
fn an_analyzer_that_reads_the_path_gets_its_own() {
    let symbol = r#"/*analyzer*/var value = string.Concat(compilation.SourceModule.ReferencedAssemblySymbols.Where(a => a.Name == "Lib")
                .SelectMany(a => a.GetAttributes()).SelectMany(a => a.ConstructorArguments).Select(a => a.Value as string));"#;
    let raw = r#"/*analyzer*/var value = string.Concat(compilation.References.OfType<PortableExecutableReference>()
                .Where(r => r.FilePath.Replace('\\', '/').Contains("/cache/objects/"))
                .Select(r => System.Text.Encoding.UTF8.GetString(System.IO.File.ReadAllBytes(r.FilePath))));"#;
    for (sdk, framework) in SDKS {
        for read in [symbol, raw] {
            let mut bench = Bench::new(sdk);
            // Без анализаторов SDK: иначе ответ не перенёсся бы из-за них, а не из-за этого.
            bench.properties = "<EnableNETAnalyzers>false</EnableNETAnalyzers>";
            let first = bench.tree("first", framework, LIB, Some(read));
            let (ok, output) = bench.check(&first, &["check", "-v"]);
            assert!(ok, "{output}");
            sleep(Duration::from_millis(500));
            let second = bench.tree("second", framework, EDITED, Some(read));
            let (ok, output) = bench.check(&second, &["check", "-v"]);
            assert!(!ok && output.contains("XX9001"), "{output}");
        }
    }
}
