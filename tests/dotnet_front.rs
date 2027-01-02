//! Команды `dotnet build` и `dotnet test` через программу под именем dotnet: вывод и код выхода те же, что у настоящего dotnet,
//! а собирает движок. Нужен `artifacts/dist` (`mise run build`).
//! На macOS движки ещё не проверены, и там эти тесты запускаются отдельно: `cargo test --release --test dotnet_front -- --ignored`.
#![cfg(any(target_os = "linux", target_os = "macos"))]

mod common;

/// Библиотека слежки и переменная, которая её подключает.
const TRACER: (&str, &str) = if cfg!(target_os = "macos") {
    ("libsfah_trace.dylib", "DYLD_INSERT_LIBRARIES")
} else {
    ("libsfah_trace.so", "LD_PRELOAD")
};

use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;

use tempfile::TempDir;

struct Bench {
    temp: TempDir,
    home: &'static str,
}

impl Drop for Bench {
    fn drop(&mut self) {
        let _ = Command::new(common::dist_program())
            .arg("stop")
            .env("SFAH_HOME", self.home())
            .output();
    }
}

/// Вывод без времени и порядка: проекты собираются одновременно, и порядок строк случаен и у самого MSBuild.
fn lines(text: &str) -> Vec<String> {
    let mut lines: Vec<_> = text
        .lines()
        .filter(|line| !line.contains("Time Elapsed") && !line.contains("Duration:"))
        .map(str::to_owned)
        .collect();
    lines.sort();
    lines
}

impl Bench {
    fn home(&self) -> PathBuf {
        self.temp.path().join(self.home)
    }

    fn new() -> Self {
        let temp = tempfile::Builder::new()
            .prefix("sfah front")
            .tempdir()
            .unwrap();
        let bench = Self { temp, home: "sfah" };
        let sample = Path::new(env!("CARGO_MANIFEST_DIR")).join("packaging/sample");
        let status = Command::new("cp")
            .arg("-r")
            .args([&sample, &bench.root()])
            .status()
            .unwrap();
        assert!(status.success());
        bench.write(
            "global.json",
            r#"{ "sdk": { "version": "11.0.100", "rollForward": "disable" } }"#,
        );
        fs::create_dir(bench.temp.path().join("front")).unwrap();
        std::os::unix::fs::symlink(
            common::dist_program(),
            bench.temp.path().join("front/dotnet"),
        )
        .unwrap();
        for args in [
            &["init", "-q"][..],
            // Ключ подписи ждёт человека, а эти коммиты никуда не уходят.
            &["config", "commit.gpgsign", "false"],
            &["add", "-A"],
            &[
                "-c",
                "user.name=x",
                "-c",
                "user.email=x@localhost",
                "commit",
                "-qm",
                "sample",
            ],
        ] {
            let status = Command::new("git")
                .args(args)
                .current_dir(bench.root())
                .status();
            assert!(status.unwrap().success());
        }
        bench
    }

    fn root(&self) -> PathBuf {
        common::real(self.temp.path()).join("tree")
    }

    fn write(&self, file: &str, text: &str) {
        fs::write(self.root().join(file), text).unwrap();
    }

    fn log(&self) -> PathBuf {
        self.temp.path().join("log.tsv")
    }

    /// Код выхода и вывод команды. `front`: через подмену.
    fn run(&self, front: bool, cwd: &Path, args: &[&str]) -> (i32, String) {
        self.run_with(front, cwd, args, &[])
    }

    fn run_with(
        &self,
        front: bool,
        cwd: &Path,
        args: &[&str],
        variables: &[(&str, &str)],
    ) -> (i32, String) {
        let path = std::env::var("PATH").unwrap();
        let path = if front {
            format!("{}:{path}", self.temp.path().join("front").display())
        } else {
            path
        };
        let output = Command::new("sh")
            .args(["-c", r#"exec dotnet "$@" 2>&1"#, "sh"])
            .args(args)
            .current_dir(cwd)
            .env("PATH", path)
            .env("SFAH_HOME", self.home())
            .env("SFAH_BUILD_LOG", self.log())
            .env("SFAH_BUILD", "on")
            .env("SFAH_TRACE", self.temp.path().join("stages.tsv"))
            .env("MSBUILDDISABLENODEREUSE", "1")
            .envs(variables.iter().copied())
            .output()
            .unwrap();
        let text = String::from_utf8_lossy(&output.stdout).into_owned();
        (output.status.code().unwrap(), text)
    }

    /// Обе команды говорят одно и то же. Возвращает строку журнала о сборке через подмену.
    fn same(&self, args: &[&str]) -> String {
        let (code, stock) = self.run(false, &self.root(), args);
        let (served_code, served) = self.run(true, &self.root(), args);
        assert_eq!(code, served_code, "{stock}\n---\n{served}");
        assert_eq!(lines(&stock), lines(&served), "{args:?}");
        self.last()
    }

    /// Есть ли в каком-нибудь файле с этим именем внутри папки такой текст: в UTF-8 или, как у строк в сборке, в UTF-16.
    fn has(&self, folder: &str, name: &str, text: &str) -> bool {
        let wide: Vec<u8> = text.encode_utf16().flat_map(u16::to_le_bytes).collect();
        let mut folders = vec![self.root().join(folder)];
        while let Some(folder) = folders.pop() {
            for entry in fs::read_dir(folder).unwrap().map(Result::unwrap) {
                if entry.path().is_dir() {
                    folders.push(entry.path());
                } else if entry.file_name() == name {
                    let data = fs::read(entry.path()).unwrap();
                    let holds = |bytes: &[u8]| data.windows(bytes.len()).any(|part| part == bytes);
                    return holds(text.as_bytes()) || holds(&wide);
                }
            }
        }
        false
    }

    fn last(&self) -> String {
        let log = fs::read_to_string(self.log()).unwrap();
        log.lines().last().unwrap().to_owned()
    }
}

#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn the_engine_answers_like_dotnet() {
    let bench = Bench::new();
    // Первую сборку делают обе стороны с уже восстановленными пакетами: строки о восстановлении иначе разные.
    assert_eq!(bench.run(false, &bench.root(), &["restore"]).0, 0);
    let first = bench.same(&["build"]);
    assert!(first.contains("\tengine\t"), "{first}");
    let again = bench.same(&["build"]);
    assert!(again.ends_with("nothing changed"), "{again}");
    let quiet = bench.same(&["build", "-v", "q", "--nologo"]);
    assert!(quiet.ends_with("nothing changed"), "{quiet}");

    // Ошибка в проекте, от которого не зависит никто: остальные собраны, и их строки остаются.
    let program = fs::read_to_string(bench.root().join("App/Program.cs")).unwrap();
    bench.write("App/Program.cs", &format!("{program}\nclass {{"));
    let broken = bench.same(&["build"]);
    assert!(broken.contains("\tengine\t"), "{broken}");
    // И в том, от которого зависят остальные.
    bench.write("App/Program.cs", &program);
    let greeter = fs::read_to_string(bench.root().join("Core/Greeter.cs")).unwrap();
    bench.write("Core/Greeter.cs", &format!("{greeter}\nclass {{"));
    bench.same(&["build"]);
    bench.write("Core/Greeter.cs", &greeter);
    bench.same(&["build"]);
}

#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_test_sees_the_edit_before_it() {
    let bench = Bench::new();
    let (code, text) = bench.run(true, &bench.root(), &["test"]);
    assert_eq!(code, 0, "{text}");
    assert!(bench.last().contains("\tengine\t"), "{}", bench.last());
    let greeter = fs::read_to_string(bench.root().join("Core/Greeter.cs")).unwrap();
    bench.write("Core/Greeter.cs", &greeter.replace("hello, ", "bye, "));
    let (code, text) = bench.run(true, &bench.root(), &["test"]);
    assert_eq!(code, 1, "{text}");
    assert!(text.contains("Failed!") && text.contains("bye, "), "{text}");
    assert!(bench.last().contains("compiled 1"), "{}", bench.last());
    bench.write("Core/Greeter.cs", &greeter);
    let (code, text) = bench.run(true, &bench.root(), &["test", "--filter", "Greeter"]);
    assert_eq!(code, 0, "{text}");
}

/// Что движок не умеет, делает MSBuild, и журнал называет причину.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn an_unsupported_option_goes_to_msbuild() {
    let bench = Bench::new();
    let (code, text) = bench.run(
        true,
        &bench.root(),
        &["build", "App/App.csproj", "-o", "out"],
    );
    assert_eq!(code, 0, "{text}");
    assert!(bench.root().join("out/App.dll").is_file());
    let line = bench.last();
    assert!(
        line.contains("\tsfah\t") && line.ends_with("does not support: -o"),
        "{line}"
    );
}

/// Путь соседнего worktree, который написал автор, остаётся как есть: и в исходнике, и в файле, который сборка только копирует.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_new_worktree_keeps_the_place_an_author_wrote() {
    let bench = Bench::new();
    let git = |args: &[&str]| {
        let output = Command::new("git")
            .args(["-c", "user.name=x", "-c", "user.email=x@localhost"])
            .args(args)
            .current_dir(bench.root())
            .output()
            .unwrap();
        assert!(output.status.success(), "{output:?}");
    };
    let project = fs::read_to_string(bench.root().join("Core/Core.csproj")).unwrap();
    bench.write(
        "Core/Core.csproj",
        &project.replace(
            "</Project>",
            r#"  <ItemGroup><None Include="place.txt" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>
</Project>"#,
        ),
    );
    let build = |front: bool, root: &Path| {
        let (code, text) = bench.run(front, root, &["build"]);
        assert_eq!(code, 0, "{text}");
        [
            "Core/bin/Debug/net11.0/place.txt",
            "Core/bin/Debug/net11.0/Core.dll",
            "App/bin/Debug/net11.0/App.dll",
        ]
        .map(|file| fs::read(root.join(file)).unwrap())
    };
    for (name, written) in [
        ("path", bench.root().display().to_string()),
        ("nothing", String::new()),
    ] {
        bench.write("Core/place.txt", &written);
        bench.write(
            "Core/Place.cs",
            &format!("[assembly: System.Reflection.AssemblyMetadata(\"Place\", \"{written}\")]\n"),
        );
        git(&["add", "-A"]);
        git(&["commit", "-qm", name]);
        build(true, &bench.root());
        let second = common::real(bench.temp.path()).join(name);
        let place = second.display().to_string();
        git(&["worktree", "add", "-q", "--detach", &place]);
        let stock = build(false, &second);
        git(&["worktree", "remove", "--force", &place]);
        git(&["worktree", "add", "-q", "--detach", &place]);
        assert!(build(true, &second) == stock, "{name}: {}", bench.last());
    }
}

/// Агент в новом worktree собирает решение, а потом один проект с тестами. Обе сборки берут соседскую работу, хотя сосед после
/// сборки решения собирал тот же проект и переписал часть файлов, а здесь общие результаты уже лежат.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_new_worktree_builds_the_solution_and_then_one_project() {
    let bench = Bench::new();
    // Пустую папку среди исходников создаёт сама сборка, а git о ней не знает. Путь в длинных строках атрибутов разрезан на части.
    let project = fs::read_to_string(bench.root().join("Core/Core.csproj")).unwrap();
    bench.write(
        "Core/Core.csproj",
        &project.replace(
            "</Project>",
            r#"  <ItemGroup>
    <AssemblyMetadata Include="Asset" Value="$(MSBuildProjectDirectory)/a/long/path/which/CodeDom/cuts/into/pieces/of/eighty/characters/asset.js" />
  </ItemGroup>
  <Target Name="Folder" AfterTargets="Build"><MakeDir Directories="$(MSBuildProjectDirectory)/content" /></Target>
</Project>"#,
        ),
    );
    // Эта строка попадает ещё и в описание версии, вне метаданных.
    let project = fs::read_to_string(bench.root().join("App/App.csproj")).unwrap();
    bench.write(
        "App/App.csproj",
        &project.replace(
            "</Project>",
            r#"  <ItemGroup>
    <AssemblyAttribute Include="System.Reflection.AssemblyTrademarkAttribute"><_Parameter1>$(MSBuildProjectDirectory)/another/long/path/which/CodeDom/cuts/into/pieces/asset.js</_Parameter1></AssemblyAttribute>
  </ItemGroup>
</Project>"#,
        ),
    );
    // Список файлов для сервера: в нём путь папки и хеш, в который этот путь входит. Самих файлов в нём нет: их время в каждом worktree своё.
    fs::create_dir_all(bench.root().join("Pages/wwwroot")).unwrap();
    bench.write("Pages/wwwroot/.gitkeep", "");
    bench.write(
        "Pages/Pages.csproj",
        r#"<Project Sdk="Microsoft.NET.Sdk.Razor"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup><Content Remove="wwwroot/**" /></ItemGroup></Project>"#,
    );
    let solution = fs::read_to_string(bench.root().join("Sample.slnx")).unwrap();
    bench.write(
        "Sample.slnx",
        &solution.replace(
            "</Solution>",
            "  <Project Path=\"Pages/Pages.csproj\" />\n</Solution>",
        ),
    );
    let targets: [&[&str]; 2] = [&["build"], &["build", "Tests/Tests.csproj"]];
    let build = |front: bool, root: &Path, args: &[&str]| {
        let (code, text) = bench.run(front, root, args);
        assert_eq!(code, 0, "{text}");
    };
    let git = |args: &[&str]| {
        let status = Command::new("git")
            .args(args)
            .current_dir(bench.root())
            .status();
        assert!(status.unwrap().success());
    };
    git(&["add", "-A"]);
    git(&[
        "-c",
        "user.name=x",
        "-c",
        "user.email=x@localhost",
        "commit",
        "-qm",
        "folder",
    ]);
    for args in targets {
        build(true, &bench.root(), args);
    }
    // Память ResolveAssemblyReference могла остаться от любой из двух сборок.
    fs::write(
        bench
            .root()
            .join("Tests/obj/Debug/net11.0/Tests.csproj.AssemblyReference.cache"),
        "another build",
    )
    .unwrap();
    let second = common::real(bench.temp.path()).join("second");
    let place = second.display().to_string();
    let outputs = || {
        [
            "Core/bin/Debug/net11.0/Core.dll",
            "App/bin/Debug/net11.0/App.dll",
            "Tests/bin/Debug/net11.0/Core.dll",
            "Tests/bin/Debug/net11.0/Tests.dll",
            "Tests/bin/Debug/net11.0/Tests.pdb",
            "Tests/bin/Debug/net11.0/Tests.deps.json",
            "Tests/obj/Debug/net11.0/ref/Tests.dll",
            "Tests/obj/Debug/net11.0/Tests.AssemblyInfo.cs",
            "Pages/obj/Debug/net11.0/staticwebassets.build.json",
            "Pages/obj/Debug/net11.0/staticwebassets.build.json.cache",
        ]
        .map(|file| (file, fs::read(second.join(file)).unwrap()))
    };
    let greeter = fs::read_to_string(bench.root().join("Core/Greeter.cs")).unwrap();
    let edited = greeter.replace("hello, ", "bye, ");
    assert_ne!(edited, greeter);
    let mut answers = vec![];
    for front in [false, true] {
        git(&["worktree", "add", "-q", "--detach", &place]);
        let mut seen = vec![];
        for args in targets {
            build(front, &second, args);
            if front {
                let line = bench.last();
                assert!(line.contains("took the outputs of"), "{args:?}: {line}");
            }
            assert!(second.join("Core/content").is_dir());
            seen.push(outputs());
        }
        fs::write(second.join("Core/Greeter.cs"), &edited).unwrap();
        for args in targets {
            build(front, &second, args);
            seen.push(outputs());
        }
        answers.push(seen);
        git(&["worktree", "remove", "--force", &place]);
    }
    for (step, (stock, ours)) in answers[0].iter().zip(&answers[1]).enumerate() {
        for ((file, stock), (_, ours)) in stock.iter().zip(ours) {
            assert!(stock == ours, "build {step}: {file} differs");
        }
    }
}

/// xunit.v3 кладёт точку входа в пространство имён с хешем пути к ней. Готовая сборка другого worktree переносится, а не компилируется заново.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_test_project_of_xunit_v3_is_moved() {
    let bench = Bench::new();
    let project = fs::read_to_string(bench.root().join("Tests/Tests.csproj")).unwrap();
    let project = project
        .replace(
            r#""xunit" Version="2.9.2""#,
            r#""xunit.v3" Version="3.2.2""#,
        )
        .replace(
            r#"visualstudio" Version="2.8.2""#,
            r#"visualstudio" Version="3.1.5""#,
        )
        .replace("<IsPackable>", "<OutputType>Exe</OutputType><IsPackable>");
    bench.write("Tests/Tests.csproj", &project);
    // Имена из одного знака в куче имён указывают в конец других, а какие именно, зависит от хеша.
    let letters: String = ('A'..='Z')
        .chain('a'..='z')
        .map(|letter| {
            format!(
                "    public static {letter} Of{letter}<{letter}>({letter} _{letter}) => _{letter};\n    public static int {letter};\n"
            )
        })
        .collect();
    bench.write(
        "Tests/Letters.cs",
        &format!("static class Letters\n{{\n{letters}}}\n"),
    );
    // В имени file-типа стоит хеш пути файла, и порядок одноимённых типов в куче имён в каждом worktree свой.
    for index in 0..6 {
        bench.write(
            &format!("Tests/Local{index}.cs"),
            &format!("file class Local;\npublic class User{index} {{ public object Of() => new Local(); }}\n"),
        );
    }
    let git = |args: &[&str]| {
        let status = Command::new("git")
            .args(args)
            .current_dir(bench.root())
            .status();
        assert!(status.unwrap().success());
    };
    git(&["add", "-A"]);
    git(&[
        "-c",
        "user.name=x",
        "-c",
        "user.email=x@localhost",
        "commit",
        "-qm",
        "v3",
    ]);
    let stages = bench.temp.path().join("stages.tsv");
    let build = |front: bool, root: &Path| {
        let (code, text) = bench.run(front, root, &["build"]);
        assert_eq!(code, 0, "{text}");
    };
    build(true, &bench.root());
    for name in ["b", "second", "third tree", "a-fourth-worktree"] {
        let place = common::real(bench.temp.path()).join(name);
        let mut answers = vec![];
        for front in [false, true] {
            git(&[
                "worktree",
                "add",
                "-q",
                "--detach",
                &place.display().to_string(),
            ]);
            let _ = fs::remove_file(&stages);
            build(front, &place);
            answers.push(
                [
                    "bin/Debug/net11.0/Tests.dll",
                    "bin/Debug/net11.0/Tests.pdb",
                    "obj/Debug/net11.0/ref/Tests.dll",
                    "obj/Debug/net11.0/XunitAutoGeneratedEntryPoint.cs",
                ]
                .map(|file| (file, fs::read(place.join("Tests").join(file)).unwrap())),
            );
            git(&[
                "worktree",
                "remove",
                "--force",
                &place.display().to_string(),
            ]);
        }
        for ((file, stock), (_, ours)) in answers[0].iter().zip(&answers[1]) {
            assert!(stock == ours, "{name}: {file} differs");
        }
        // Компиляция дошла бы здесь до стадии built.
        let stages = fs::read_to_string(&stages).unwrap();
        let of_tests = |stage: &str| {
            stages
                .lines()
                .any(|line| line.contains("/Tests.dll\t") && line.contains(stage))
        };
        assert!(of_tests("\tkey\t"), "{name}: {stages}");
        assert!(!of_tests("\tbuilt\t"), "{name}: {stages}");
    }
}

/// У rustc свой malloc, и ещё до готовности он вызывает readlink. Слежка не должна просить у него память.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_program_with_its_own_malloc_is_traced() {
    let traces = tempfile::tempdir().unwrap();
    let workers = common::dist_program()
        .parent()
        .unwrap()
        .join("../libexec/sfah/workers");
    let tracer = fs::read_dir(workers)
        .unwrap()
        .map(|worker| worker.unwrap().path().join(TRACER.0))
        .find(|library| library.is_file())
        .unwrap();
    // На macOS программы timeout нет: зависший там тест остановит время всей проверки.
    let mut command = if cfg!(target_os = "macos") {
        Command::new("rustc")
    } else {
        Command::new("timeout")
    };
    if !cfg!(target_os = "macos") {
        command.args(["20", "rustc"]);
    }
    let output = command
        .arg("-vV")
        .env(TRACER.1, tracer)
        .env("SFAH_TRACE_DIR", traces.path())
        .output()
        .unwrap();
    assert!(output.status.success(), "{:?}", output.status);
    let is_seen = fs::read_dir(traces.path())
        .unwrap()
        .any(|file| fs::read(file.unwrap().path()).unwrap().starts_with(b"x"));
    assert!(is_seen);
}

/// Незнакомая задача работает в узле MSBuild рядом с задачами SDK. Отвечает она только за то, что читала сама: тогда правка кода остаётся
/// быстрой, а правка того, что она прочитала, доходит до её результата.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_foreign_task_answers_only_for_what_it_reads() {
    let bench = Bench::new();
    let task = common::real(bench.temp.path()).join("task");
    fs::create_dir(&task).unwrap();
    fs::write(
        task.join("Note.csproj"),
        r#"<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
  <ItemGroup><Reference Include="$(MSBuildToolsPath)/Microsoft.Build.Framework.dll" /><Reference Include="$(MSBuildToolsPath)/Microsoft.Build.Utilities.Core.dll" /></ItemGroup>
</Project>"#,
    )
    .unwrap();
    fs::write(
        task.join("Note.cs"),
        "public class ReadNote : Microsoft.Build.Utilities.Task { public string Path { get; set; } public string To { get; set; }
  public override bool Execute() { System.IO.File.WriteAllBytes(To, System.IO.File.ReadAllBytes(Path)); return true; } }",
    )
    .unwrap();
    let (code, text) = bench.run(false, &task, &["build"]);
    assert_eq!(code, 0, "{text}");
    let project = fs::read_to_string(bench.root().join("App/App.csproj")).unwrap();
    let core = "Core/bin/Debug/net11.0/Core.dll";
    for (read, is_quick) in [("App/note.txt", true), (core, false)] {
        bench.write("App/note.txt", "note");
        bench.write(
            "App/App.csproj",
            &project.replace(
                "</Project>",
                &format!(
                    r#"  <UsingTask TaskName="ReadNote" AssemblyFile="{}/bin/Debug/net11.0/Note.dll" />
  <Target Name="Note" AfterTargets="Build"><ReadNote Path="$(MSBuildProjectDirectory)/../{read}" To="$(OutDir)seen.bin" /></Target>
</Project>"#,
                    task.display()
                ),
            ),
        );
        let build = || {
            let (code, text) = bench.run(true, &bench.root(), &["build"]);
            assert_eq!(code, 0, "{text}");
            bench.last()
        };
        build();
        let greeter = fs::read_to_string(bench.root().join("Core/Greeter.cs")).unwrap();
        bench.write("Core/Greeter.cs", &greeter.replace("hello", "hello again"));
        let edited = build();
        assert_eq!(edited.contains("compiled 1"), is_quick, "{read}: {edited}");
        let seen = || {
            fs::read(bench.root().join("App/bin/Debug/net11.0/seen.bin")).unwrap()
                == fs::read(bench.root().join(read)).unwrap()
        };
        assert!(seen(), "{read}: {edited}");
        bench.write("App/note.txt", "another note");
        build();
        assert!(seen(), "{read}: {}", bench.last());
    }
}

/// Цель объявила результатом только отметку, а сама копирует файлы. После правки проекта она выполняется снова, и скопированное не
/// принимается за брошенное. Удалённый источник исчезает и из результатов, как при сборке с нуля.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_target_with_a_marker_runs_once() {
    let bench = Bench::new();
    let project = fs::read_to_string(bench.root().join("App/App.csproj")).unwrap();
    bench.write("App/one.data", "1");
    bench.write("App/two.data", "2");
    bench.write(
        "App/App.csproj",
        &project.replace(
            "</Project>",
            r#"  <Target Name="CopyData" AfterTargets="Build" Inputs="App.csproj" Outputs="$(IntermediateOutputPath)data.copied">
    <ItemGroup><Data Include="*.data" /></ItemGroup>
    <Copy SourceFiles="@(Data)" DestinationFolder="$(OutDir)data" SkipUnchangedFiles="true" />
    <Touch Files="$(IntermediateOutputPath)data.copied" AlwaysCreate="true" />
  </Target>
</Project>"#,
        ),
    );
    let build = || {
        let (code, text) = bench.run(true, &bench.root(), &["build"]);
        assert_eq!(code, 0, "{text}");
        bench.last()
    };
    let copied = |name: &str| {
        let folder = bench.root().join("App/bin/Debug/net11.0/data");
        folder.join(name).exists()
    };
    build();
    let core = fs::read_to_string(bench.root().join("Core/Core.csproj")).unwrap();
    bench.write("Core/Core.csproj", &format!("{core}<!-- edited -->\n"));
    let edited = build();
    assert!(
        edited.contains("ran the targets") && !edited.contains("from empty folders"),
        "{edited}"
    );
    assert!(copied("one.data") && copied("two.data"));
    fs::remove_file(bench.root().join("App/two.data")).unwrap();
    let removed = build();
    assert!(copied("one.data") && !copied("two.data"), "{removed}");
}

const PLAIN: &str = r#"<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>"#;

/// Есть ли в файле такая строка программы: в метаданных они лежат в UTF-16.
fn holds(path: &Path, text: &str) -> bool {
    let wide: Vec<u8> = text.encode_utf16().flat_map(u16::to_le_bytes).collect();
    fs::read(path)
        .unwrap()
        .windows(wide.len())
        .any(|it| it == wide)
}

/// Меняет содержимое, а время записи возвращает прежнее.
fn rewrite(path: &Path, content: &str) {
    let time = fs::metadata(path).unwrap().modified().unwrap();
    fs::write(path, content).unwrap();
    let file = fs::File::options().write(true).open(path).unwrap();
    file.set_modified(time).unwrap();
}

/// Ссылку переводят на другой файл той же длины, созданный в тот же миг: различает их только inode.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_link_to_another_file_of_the_same_age_is_compiled() {
    let bench = Bench::new();
    let folder = bench.root().join("Links");
    fs::create_dir_all(folder.join("shared")).unwrap();
    bench.write("Links/Links.csproj", &format!(r#"{PLAIN}<ItemGroup><Compile Remove="shared/**" /><None Include="Data.txt" CopyToOutputDirectory="PreserveNewest" /></ItemGroup></Project>"#));
    let time = std::time::SystemTime::now() - std::time::Duration::from_secs(3600);
    let write = |name: &str, text: &str| {
        let path = folder.join("shared").join(name);
        fs::write(&path, text).unwrap();
        fs::File::options()
            .write(true)
            .open(&path)
            .unwrap()
            .set_modified(time)
            .unwrap();
        path
    };
    // Время изменения записи задать нельзя, поэтому пара создаётся, пока оно не совпадёт. У APFS оно идёт по наносекундам и не совпадает.
    let twins = |name: &str, first: &str, second: &str| {
        use std::os::unix::fs::MetadataExt;
        for _ in 0..1000 {
            let (a, b) = (
                write(&format!("A{name}"), first),
                write(&format!("B{name}"), second),
            );
            let (a, b) = (fs::metadata(a).unwrap(), fs::metadata(b).unwrap());
            if cfg!(target_os = "macos")
                || (a.ctime(), a.ctime_nsec()) == (b.ctime(), b.ctime_nsec())
            {
                return;
            }
        }
        panic!("the clock of this file system is too fine");
    };
    let code = |n: u32| {
        format!("public static class Code {{ public static string Value => \"link-000{n}\"; }}\n")
    };
    twins("Code.cs", &code(1), &code(2));
    twins("Data.txt", "data-1", "data-2");
    for name in ["Code.cs", "Data.txt"] {
        std::os::unix::fs::symlink(format!("shared/A{name}"), folder.join(name)).unwrap();
    }
    std::thread::sleep(std::time::Duration::from_secs(2));
    let arguments = ["build", "Links/Links.csproj"];
    let (exit, text) = bench.run(true, &bench.root(), &arguments);
    assert_eq!(exit, 0, "{text}");
    for name in ["Code.cs", "Data.txt"] {
        fs::remove_file(folder.join(name)).unwrap();
        std::os::unix::fs::symlink(format!("shared/B{name}"), folder.join(name)).unwrap();
    }
    let (exit, text) = bench.run(true, &bench.root(), &arguments);
    assert_eq!(exit, 0, "{text}");
    let output = folder.join("bin/Debug/net11.0");
    assert!(
        holds(&output.join("Links.dll"), "link-0002"),
        "{}",
        bench.last()
    );
    assert_eq!(
        fs::read_to_string(output.join("Data.txt")).unwrap(),
        "data-2"
    );
}

/// Переменные сеанса в ключ сборки не входят, пока их не называет проект. А назвав, получает своё значение и тогда, когда движок запустил
/// другой сеанс.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_session_variable_that_a_project_names_is_an_input() {
    let bench = Bench::new();
    let folder = bench.root().join("Session");
    fs::create_dir(&folder).unwrap();
    bench.write("Session/Session.csproj", &format!("{PLAIN}</Project>"));
    bench.write("Session/Code.cs", "public static class Code { public static string Value =>\n#if LOUD\n\"loud\"\n#else\n\"plain\"\n#endif\n; }\n");
    let build = |variables: &[(&str, &str)]| {
        let (code, text) = bench.run_with(
            true,
            &bench.root(),
            &["build", "Session/Session.csproj"],
            variables,
        );
        assert_eq!(code, 0, "{text}");
        let output = folder.join("bin/Debug/net11.0/Session.dll");
        let loud = holds(&output, "loud");
        assert_ne!(loud, holds(&output, "plain"));
        loud
    };
    assert!(!build(&[("TERM", "plain")]));
    assert!(!build(&[("TERM", "loud")]));
    assert!(bench.last().contains("nothing changed"), "{}", bench.last());
    // Правка называет переменную, а процесс с целями запущен ещё с прежним значением.
    for (name, condition) in [
        ("TERM", "'$(term)' == 'loud'"),
        (
            "CLAUDE_MODE",
            "'$([System.Environment]::GetEnvironmentVariable(\"CLAUDE_MODE\"))' == 'loud'",
        ),
        ("AI_AGENT", "'$(AI_AGENT)' == 'loud'"),
    ] {
        let condition = condition.replace('"', "&quot;");
        bench.write("Session/Session.csproj", &format!(r#"{PLAIN}<PropertyGroup Condition="{condition}"><DefineConstants>$(DefineConstants);LOUD</DefineConstants></PropertyGroup></Project>"#));
        for _ in 0..2 {
            assert!(build(&[(name, "loud")]), "{name}: {}", bench.last());
            assert!(!build(&[(name, "plain")]), "{name}: {}", bench.last());
        }
        build(&[(name, "plain")]);
        assert!(bench.last().contains("nothing changed"), "{}", bench.last());
    }
}

/// Файл вне worktree изменили, а время записи вернули: менять его время движок не вправе, но и цели такой правки не видят.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn an_edit_outside_that_keeps_length_and_time_is_built() {
    for is_ignored in [true, false] {
        let bench = Bench::new();
        // Без .gitignore движок не вправе удалять результаты.
        if !is_ignored {
            fs::remove_file(bench.root().join(".gitignore")).unwrap();
        }
        let (folder, outside) = (
            bench.root().join("Inner"),
            bench.temp.path().join("outside"),
        );
        fs::create_dir(&folder).unwrap();
        fs::create_dir(&outside).unwrap();
        let code = |n: u32| {
            format!(
                "public static class Outside {{ public static string Value => \"outside-000{n}\"; }}\n"
            )
        };
        let rules = |level: &str| format!("[*.cs]\ndotnet_diagnostic.CS0219.severity = {level}\n");
        let above = bench.temp.path().join(".editorconfig");
        fs::write(outside.join("Outside.cs"), code(1)).unwrap();
        fs::write(outside.join("data.txt"), "data-1").unwrap();
        fs::write(&above, rules("none   ")).unwrap();
        // Свой файл с root = true закрыл бы тот, что выше.
        let _ = fs::remove_file(bench.root().join(".editorconfig"));
        bench.write(
        "Inner/Code.cs",
        "public static class Code { public static int Run() { int assigned = 1; return 42; } }\n",
    );
        bench.write("Inner/Inner.csproj", &format!(r#"{PLAIN}<ItemGroup><Compile Include="../../outside/Outside.cs" /><None Include="../../outside/data.txt" Link="data.txt" CopyToOutputDirectory="PreserveNewest" /></ItemGroup></Project>"#));
        let arguments = ["build", "Inner/Inner.csproj"];
        let (exit, text) = bench.run(true, &bench.root(), &arguments);
        assert_eq!(exit, 0, "{text}");
        assert!(!text.contains("CS0219"), "{text}");
        rewrite(&outside.join("Outside.cs"), &code(2));
        rewrite(&outside.join("data.txt"), "data-2");
        rewrite(&above, &rules("warning"));
        let time = fs::metadata(&above).unwrap().modified().unwrap();
        let (exit, text) = bench.run(true, &bench.root(), &arguments);
        assert_eq!(exit, 0, "{text}");
        assert!(text.contains("warning CS0219"), "{text}");
        let output = folder.join("bin/Debug/net11.0");
        assert!(
            holds(&output.join("Inner.dll"), "outside-0002"),
            "{}",
            bench.last()
        );
        assert_eq!(
            fs::read_to_string(output.join("data.txt")).unwrap(),
            "data-2"
        );
        assert_eq!(fs::metadata(&above).unwrap().modified().unwrap(), time);
    }
}

/// Убранный target framework не мешает собрать остальные движком: о его компиляции помнит прошлая запись, а файлов её уже нет.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_project_that_lost_a_framework_is_built_by_the_engine() {
    let bench = Bench::new();
    fs::create_dir(bench.root().join("Many")).unwrap();
    let project = |frameworks: &str| {
        format!(
            r#"<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>{frameworks}<ImplicitUsings>enable</ImplicitUsings><LangVersion>latest</LangVersion><GenerateDocumentationFile>true</GenerateDocumentationFile><NoWarn>$(NoWarn);CS1591</NoWarn></PropertyGroup></Project>"#
        )
    };
    bench.write(
        "Many/Code.cs",
        "public static class Code { public static int X => 1; }\n",
    );
    for frameworks in [
        "<TargetFrameworks>net10.0;net11.0</TargetFrameworks>",
        "<TargetFramework>net11.0</TargetFramework>",
    ] {
        bench.write("Many/Many.csproj", &project(frameworks));
        let (exit, text) = bench.run(true, &bench.root(), &["build", "Many/Many.csproj"]);
        assert_eq!(exit, 0, "{text}");
        assert!(bench.last().contains("\tengine\t"), "{}", bench.last());
        // Папку убранного стирает и сам движок, когда собирает с пустых папок, и пользователь.
        let _ = fs::remove_dir_all(bench.root().join("Many/obj/Debug/net10.0"));
    }
}

/// Перевод, добавленный после сборки, попадает в deps.json, как при сборке с нуля. Стоковая повторная сборка его там не пишет.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_new_translation_is_listed_among_the_dependencies() {
    for is_ignored in [true, false] {
        let bench = Bench::new();
        // Без .gitignore движок не вправе удалять результаты.
        if !is_ignored {
            fs::remove_file(bench.root().join(".gitignore")).unwrap();
        }
        let folder = bench.root().join("Words");
        fs::create_dir(&folder).unwrap();
        bench.write("Words/Words.csproj", &format!("{PLAIN}</Project>"));
        bench.write(
            "Words/Code.cs",
            "public static class Code { public static int X => 1; }\n",
        );
        let resource = |text: &str| {
            format!(
                r#"<root><resheader name="resmimetype"><value>text/microsoft-resx</value></resheader><resheader name="version"><value>2.0</value></resheader><resheader name="reader"><value>System.Resources.ResXResourceReader, System.Windows.Forms</value></resheader><resheader name="writer"><value>System.Resources.ResXResourceWriter, System.Windows.Forms</value></resheader><data name="A"><value>{text}</value></data></root>"#
            )
        };
        let list = || {
            let (exit, text) = bench.run(true, &bench.root(), &["build", "Words/Words.csproj"]);
            assert_eq!(exit, 0, "{text}");
            assert!(bench.last().contains("\tengine\t"), "{}", bench.last());
            fs::read_to_string(folder.join("bin/Debug/net11.0/Words.deps.json")).unwrap()
        };
        bench.write("Words/Strings.resx", &resource("one"));
        assert!(!list().contains("Words.resources.dll"));
        bench.write("Words/Strings.fr.resx", &resource("un"));
        let found = list();
        assert!(found.contains("fr/Words.resources.dll"), "{found}");
        fs::remove_file(folder.join("Strings.fr.resx")).unwrap();
        assert!(!list().contains("Words.resources.dll"));
    }
}

/// Компиляции, которые пишут один файл разом, не портят его и не запоминают чужой: тексты у них разной длины, и короткий поверх длинного
/// оставил бы хвост.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn compilations_that_write_one_file_at_once_do_not_mix_it() {
    const COUNT: usize = 8;
    let bench = Bench::new();
    let mut all = String::new();
    for n in 0..COUNT {
        let folder = format!("P{n}");
        fs::create_dir(bench.root().join(&folder)).unwrap();
        bench.write(
            &format!("{folder}/{folder}.csproj"),
            r#"<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><DocumentationFile>../bin/all.xml</DocumentationFile></PropertyGroup></Project>"#,
        );
        let members: String = (0..=n * 400)
            .map(|m| {
                format!(
                    "/// <summary>The value number {m}</summary>\npublic const int V{m} = {m};\n"
                )
            })
            .collect();
        bench.write(
            &format!("{folder}/Code.cs"),
            &format!("/// <summary>All</summary>\npublic static class C{n} {{\n{members}}}\n"),
        );
        all.push_str(&format!(r#"<Project Path="{folder}/{folder}.csproj" />"#));
    }
    bench.write("All.slnx", &format!("<Solution>{all}</Solution>"));
    // Текст одного проекта целиком.
    let owner = || {
        let text = fs::read_to_string(bench.root().join("bin/all.xml")).unwrap();
        let n = (0..COUNT)
            .find(|n| text.contains(&format!("<name>P{n}</name>")))
            .unwrap();
        assert_eq!(text.matches("<member ").count(), n * 400 + 2, "P{n}");
        assert_eq!(text.matches("</doc>").count(), 1, "P{n}");
        assert!(text.trim_end().ends_with("</doc>"), "P{n}");
        n
    };
    let (code, text) = bench.run(true, &bench.root(), &["build", "All.slnx"]);
    assert_eq!(code, 0, "{text}");
    owner();
    // Каждый по одному: теперь ответ даёт хранилище.
    for n in 0..COUNT {
        fs::remove_dir_all(bench.root().join(format!("P{n}/obj"))).unwrap();
        fs::remove_dir_all(bench.root().join("bin")).unwrap();
        let project = format!("P{n}/P{n}.csproj");
        let (code, text) = bench.run(true, &bench.root(), &["build", &project]);
        assert_eq!(code, 0, "{text}");
        assert_eq!(owner(), n);
    }
}

/// Две компиляции пишут один файл, как все target framework YamlDotNet с общим DocumentationFile. Остаётся он от той, что началась позже,
/// и после правки тоже, хотя первая здесь намного дольше.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_file_of_two_compilations_is_left_by_the_same_one_after_an_edit() {
    let bench = Bench::new();
    let project = |rest: &str| {
        format!(
            r#"<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><DocumentationFile>../bin/all.xml</DocumentationFile></PropertyGroup>
<ItemGroup><Compile Include="../Shared.cs" />{rest}</ItemGroup></Project>"#
        )
    };
    for folder in ["First", "Second"] {
        fs::create_dir(bench.root().join(folder)).unwrap();
    }
    bench.write("First/First.csproj", &project(""));
    // Только порядок: чужую сборку второй проект не читает.
    bench.write(
        "Second/Second.csproj",
        &project(
            r#"<ProjectReference Include="../First/First.csproj" ReferenceOutputAssembly="false" SkipGetTargetFrameworkProperties="true" />"#,
        ),
    );
    let methods: String = (0..6000)
        .map(|n| format!("/// <summary>{n}</summary>\npublic static int M{n}(int x) => System.Linq.Enumerable.Range(0, x).Select(y => y + {n}).Sum();\n"))
        .collect();
    bench.write(
        "First/Large.cs",
        &format!("using System.Linq;\n/// <summary>Large</summary>\npublic static class Large {{\n{methods}}}\n"),
    );
    let shared = "/// <summary>Shared</summary>\npublic static class Shared { /// <summary>Value</summary>\npublic static int Value => 1; }\n";
    bench.write("Shared.cs", shared);
    bench.write(
        "First/Only.cs",
        "internal static class Only { public static int Value => 1; }\n",
    );
    let left = || fs::read_to_string(bench.root().join("bin/all.xml")).unwrap();
    let arguments = ["build", "Second/Second.csproj"];
    let (code, text) = bench.run(true, &bench.root(), &arguments);
    assert_eq!(code, 0, "{text}");
    assert!(left().contains("<name>Second</name>"));
    bench.write("Shared.cs", &shared.replace("=> 1", "=> 2"));
    let (code, text) = bench.run(true, &bench.root(), &arguments);
    assert_eq!(code, 0, "{text}");
    assert!(bench.last().contains("compiled 2"), "{}", bench.last());
    assert!(left().contains("<name>Second</name>"));
    // Этот файл читает только первая, но без второй в общем файле остался бы её текст.
    bench.write(
        "First/Only.cs",
        "internal static class Only { public static int Value => 2; }\n",
    );
    let (code, text) = bench.run(true, &bench.root(), &arguments);
    assert_eq!(code, 0, "{text}");
    assert!(bench.last().contains("compiled 2"), "{}", bench.last());
    assert!(left().contains("<name>Second</name>"));
}

/// Папка пакетов внутри репозитория, как у Hangfire: память задачи о пакетах хранит полные пути. В новом worktree её не оказывалось вовсе.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_new_worktree_with_its_own_packages_gets_the_memory_of_the_package_task() {
    let bench = Bench::new();
    let packages = PathBuf::from(std::env::var("HOME").unwrap()).join(".nuget/packages");
    bench.write(
        "NuGet.config",
        &format!(
            r#"<configuration>
  <config><add key="globalPackagesFolder" value="packages" /></config>
  <packageSources><clear /><add key="local" value="{}" /></packageSources>
</configuration>"#,
            packages.display()
        ),
    );
    bench.write(".gitignore", "bin/\nobj/\npackages/\n");
    let project = fs::read_to_string(bench.root().join("Core/Core.csproj")).unwrap();
    bench.write(
        "Core/Core.csproj",
        &project.replace(
            "</Project>",
            r#"<ItemGroup><PackageReference Include="xunit.abstractions" Version="2.0.3" /></ItemGroup></Project>"#,
        ),
    );
    let git = |args: &[&str]| {
        let output = Command::new("git")
            .args(["-c", "user.name=x", "-c", "user.email=x@localhost"])
            .args(args)
            .current_dir(bench.root())
            .output()
            .unwrap();
        assert!(output.status.success(), "{output:?}");
    };
    git(&["add", "-A"]);
    git(&["commit", "-qm", "packages"]);
    let build = |front, folder: &Path| {
        let (code, text) = bench.run(front, folder, &["build", "Core/Core.csproj"]);
        assert_eq!(code, 0, "{text}");
    };
    build(true, &bench.root());
    let second = common::real(bench.temp.path()).join("a longer second worktree");
    git(&[
        "worktree",
        "add",
        "-q",
        "--detach",
        &second.display().to_string(),
    ]);
    build(true, &second);
    assert!(
        bench.last().contains("took the outputs of"),
        "{}",
        bench.last()
    );
    // Перед содержимым стоят подпись, версия и хеш входов.
    let memory = second.join("Core/obj/Debug/net11.0/Core.assets.cache");
    let ours = fs::read(&memory).unwrap();
    fs::remove_file(&memory).unwrap();
    build(false, &second);
    let stock = fs::read(&memory).unwrap();
    let place = second.display().to_string();
    assert!(String::from_utf8_lossy(&stock).contains(&place));
    assert_eq!(
        String::from_utf8_lossy(&ours[40..]),
        String::from_utf8_lossy(&stock[40..])
    );
}

/// Несколько новых worktree сразу, а готового рядом ещё нет: цели выполняются один раз, остальные дожидаются и берут готовое.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn new_worktrees_at_once_run_the_targets_only_once() {
    let bench = Bench::new();
    let places: Vec<_> = (0..4)
        .map(|number| common::real(bench.temp.path()).join(format!("agent{number}")))
        .collect();
    for place in &places {
        let status = Command::new("git")
            .args(["worktree", "add", "-q", "--detach"])
            .arg(place)
            .current_dir(bench.root())
            .status();
        assert!(status.unwrap().success());
    }
    std::thread::scope(|scope| {
        for place in &places {
            scope.spawn(|| {
                let (code, text) = bench.run(true, place, &["build"]);
                assert_eq!(code, 0, "{text}");
            });
        }
    });
    let log = fs::read_to_string(bench.log()).unwrap();
    let count = |what: &str| log.lines().filter(|line| line.contains(what)).count();
    assert_eq!(count("ran the targets"), 1, "{log}");
    assert_eq!(count("took the outputs of"), 3, "{log}");
}

/// Восстановление нашим движком: тот же вывод, код выхода и файлы, что у `dotnet restore`.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn restore_answers_like_dotnet() {
    let bench = Bench::new();
    let time = |text: String| {
        let mut lines: Vec<_> = text
            .lines()
            // Неудачное восстановление повторяет сам dotnet, и об этом сказано в stderr.
            .filter(|line| !line.starts_with("Software Factory at Home:"))
            .map(|line| line.split(" (in ").next().unwrap().to_owned())
            .collect();
        lines.sort();
        lines
    };
    let clean = || {
        for project in ["App", "Core", "Tests"] {
            let _ = fs::remove_dir_all(bench.root().join(project).join("obj"));
        }
    };
    let files = || {
        [
            "project.assets.json",
            "project.nuget.cache",
            "Tests.csproj.nuget.g.props",
        ]
        .map(|file| fs::read_to_string(bench.root().join("Tests/obj").join(file)).unwrap())
    };
    let project = fs::read_to_string(bench.root().join("Core/Core.csproj")).unwrap();
    let with = |package: &str| {
        project.replace(
            "</Project>",
            &format!(
                "  <ItemGroup><PackageReference Include=\"{package}\" /></ItemGroup>\n</Project>"
            ),
        )
    };
    for (name, text) in [
        ("as is", project.clone()),
        ("a warning", with("Newtonsoft.Json\" Version=\"12.0.2")),
        ("an error", with("Sfah.No.Such.Package\" Version=\"1.0.0")),
    ] {
        bench.write("Core/Core.csproj", &text);
        for args in [&["restore"][..], &["restore", "Tests", "-v", "q"]] {
            clean();
            let mut stock = vec![];
            let mut ours = vec![];
            for (front, answers) in [(false, &mut stock), (true, &mut ours)] {
                clean();
                for _ in 0..2 {
                    let (code, text) = bench.run(front, &bench.root(), args);
                    answers.push((code, time(text), files()));
                }
            }
            assert_eq!(stock, ours, "{name}: {args:?}");
            let by = if name == "an error" {
                "\tstock\t"
            } else {
                "\tengine\t"
            };
            let last = bench.last();
            assert!(last.contains(by), "{last}");
        }
    }
}

/// Файл, который сборка копирует и сама же компилирует. Правка копировалась, а компиляция не повторялась: программа оставалась прежней,
/// и следующие сборки говорили, что ничего не изменилось. Нашло доказательство в verified/reuse.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_copied_source_is_compiled_again() {
    let bench = Bench::new();
    let project = fs::read_to_string(bench.root().join("App/App.csproj")).unwrap();
    bench.write(
        "App/App.csproj",
        &project.replace(
            "</Project>",
            r#"  <Target Name="TakeText" BeforeTargets="CoreCompile">
    <Copy SourceFiles="Text.template" DestinationFiles="$(IntermediateOutputPath)Text.g.cs" />
    <ItemGroup><Compile Include="$(IntermediateOutputPath)Text.g.cs" /></ItemGroup>
  </Target>
</Project>"#,
        ),
    );
    for word in ["first-word", "second-word", "third-word"] {
        bench.write(
            "App/Text.template",
            &format!("static class Text {{ public const string Value = \"{word}\"; }}\n"),
        );
        let (code, text) = bench.run(true, &bench.root(), &["build"]);
        assert_eq!(code, 0, "{text}");
        assert!(bench.last().contains("\tengine\t"), "{}", bench.last());
        assert!(bench.has("App/bin", "App.dll", word), "{}", bench.last());
    }
}

/// Правка заставила компилятор прочесть файл, о котором запись не знала: следующая правка этого файла терялась.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_file_first_read_after_an_edit_is_watched() {
    let bench = Bench::new();
    let project = fs::read_to_string(bench.root().join("Core/Core.csproj")).unwrap();
    bench.write("Core/Core.csproj", &project.replacen("</Project>", "  <PropertyGroup><GenerateDocumentationFile>true</GenerateDocumentationFile><NoWarn>$(NoWarn);CS1591</NoWarn></PropertyGroup>\n</Project>", 1));
    bench.write(
        "Core/Noted.cs",
        "/// <summary>plain</summary>\npublic class Noted;\n",
    );
    bench.write(
        "Core/notes.xml",
        "<notes><summary>first-note</summary></notes>\n",
    );
    let build = || {
        let (code, text) = bench.run(true, &bench.root(), &["build"]);
        assert_eq!(code, 0, "{text}");
        assert!(bench.last().contains("\tengine\t"), "{}", bench.last());
    };
    build();
    bench.write(
        "Core/Noted.cs",
        "/// <include file='notes.xml' path='notes/*'/>\npublic class Noted;\n",
    );
    build();
    for word in ["second-note", "third-note"] {
        bench.write(
            "Core/notes.xml",
            &format!("<notes><summary>{word}</summary></notes>\n"),
        );
        build();
        assert!(bench.has("Core/bin", "Core.xml", word), "{}", bench.last());
    }
}

/// Ключ подписи назван атрибутом в исходнике, и компилятор читает его сам. Правка такого ключа терялась.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_signing_key_named_in_the_source_is_watched() {
    let bench = Bench::new();
    let build = || {
        let (code, text) = bench.run(true, &bench.root(), &["build"]);
        assert_eq!(code, 0, "{text}\n{}", bench.last());
    };
    let key = bench.root().join("Core/key.snk");
    let signed = "[assembly: System.Reflection.AssemblyKeyFile(\"key.snk\")]\n";
    fs::write(&key, include_bytes!("signing.snk")).unwrap();
    bench.write("Core/Signed.cs", signed);
    build();
    let assembly = || fs::read(find(&bench.root().join("Core/bin"), "Core.dll").unwrap()).unwrap();
    // Открытая часть ключа лежит в сборке целиком.
    let holds = |key: &[u8]| {
        let modulus = &key[20..20 + 128];
        assembly()
            .windows(modulus.len())
            .any(|part| part == modulus)
    };
    let keys: [&[u8]; 2] = [include_bytes!("signing.snk"), include_bytes!("other.snk")];
    assert!(holds(keys[0]));
    fs::write(&key, keys[1]).unwrap();
    build();
    assert!(holds(keys[1]), "{}", bench.last());
    // Удаления не замечает и сам MSBuild: ключа нет среди входов его цели.
    fs::remove_file(&key).unwrap();
    build();
    fs::write(&key, keys[0]).unwrap();
    build();
    assert!(holds(keys[0]), "{}", bench.last());
}

fn find(folder: &Path, name: &str) -> Option<PathBuf> {
    fs::read_dir(folder).unwrap().find_map(|entry| {
        let path = entry.unwrap().path();
        if path.is_dir() {
            find(&path, name)
        } else {
            path.ends_with(name).then_some(path)
        }
    })
}

/// Правка той же длины, после которой вернули прежнее время записи: так делают `touch -r`, `cp -p` и распаковка архивов.
/// Воркер узнавал содержимое по длине и этому времени и доставал из кэша прежнюю сборку.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn an_edit_that_keeps_length_and_time_is_compiled() {
    let bench = Bench::new();
    let old = std::time::SystemTime::now() - std::time::Duration::from_secs(3600);
    for word in ["first-word", "other-word", "third-word"] {
        bench.write(
            "Core/Word.cs",
            &format!("public static class Word {{ public static string Value => \"{word}\"; }}\n"),
        );
        let file = fs::File::options()
            .write(true)
            .open(bench.root().join("Core/Word.cs"))
            .unwrap();
        file.set_modified(old).unwrap();
        let (code, text) = bench.run(true, &bench.root(), &["build"]);
        assert_eq!(code, 0, "{text}");
        assert!(bench.last().contains("\tengine\t"), "{}", bench.last());
        assert!(bench.has("Core/bin", "Core.dll", word), "{}", bench.last());
    }
}

/// Проект со своим генератором компилирует помощник со средой выполнения, и адрес его сокета обязан уместиться в 107 байт. Однажды он не умещался,
/// каждую такую компиляцию молча делал стоковый csc, а сборка не запоминалась.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_long_home_compiles_a_project_with_its_own_generator() {
    let mut bench = Bench::new();
    bench.home = "a home whose path is much too long for the address of a unix socket, and then some more of it/sfah";
    fs::create_dir_all(bench.home()).unwrap();
    fs::create_dir_all(bench.root().join("Generator")).unwrap();
    bench.write(
        "Generator/Generator.csproj",
        r#"<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
  <ItemGroup><Reference Include="$(RoslynTargetsPath)/bincore/Microsoft.CodeAnalysis.dll" /></ItemGroup></Project>"#,
    );
    bench.write(
        "Generator/Generator.cs",
        "using Microsoft.CodeAnalysis; [Generator] public class Names : IIncrementalGenerator { public void Initialize(IncrementalGeneratorInitializationContext context) => context.RegisterPostInitializationOutput(c => c.AddSource(\"Made.g.cs\", \"class Made { }\")); }",
    );
    let project = fs::read_to_string(bench.root().join("Core/Core.csproj")).unwrap();
    bench.write(
        "Core/Core.csproj",
        &project.replace(
            "</Project>",
            r#"<ItemGroup><ProjectReference Include="../Generator/Generator.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" /></ItemGroup></Project>"#,
        ),
    );
    bench.write(
        "Core/UsesMade.cs",
        "class UsesMade { Made made = new(); public override string ToString() => made.ToString()!; }",
    );
    let (code, text) = bench.run(true, &bench.root(), &["build", "Core/Core.csproj"]);
    assert_eq!(code, 0, "{text}");
    let log = fs::read_to_string(bench.home().join("logs/daemon.log")).unwrap();
    assert!(!log.contains("ошибка"), "{log}");
    let (code, text) = bench.run(true, &bench.root(), &["build", "Core/Core.csproj"]);
    assert_eq!(code, 0, "{text}");
    assert!(bench.last().contains("nothing changed"), "{}", bench.last());
}

/// Когда демон не отвечает, компилирует стоковый csc без слежки. Его входы известны из команды, и сборку это забывать не заставляет.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_build_that_fell_back_to_the_stock_compiler_is_remembered() {
    let bench = Bench::new();
    let (code, text) = bench.run(true, &bench.root(), &["build"]);
    assert_eq!(code, 0, "{text}");
    let run = bench.home().join("run");
    let daemon = fs::read_dir(&run)
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .find(|path| {
            path.extension() == Some("sock".as_ref())
                && path.file_name().unwrap().to_string_lossy().starts_with('d')
        })
        .unwrap();
    let greeter = fs::read_to_string(bench.root().join("Core/Greeter.cs")).unwrap();
    bench.write(
        "Core/Greeter.cs",
        &format!("{greeter}\nclass Added {{ }}\n"),
    );
    // Отметка живёт недолго, а новый файл проекта заставляет выполнить цели.
    bench.write("Directory.Build.props", "<Project />");
    let log = || fs::read_to_string(bench.home().join("logs/daemon.log")).unwrap();
    let compiled = log().matches("] compile ").count();
    fs::write(daemon.with_extension("failed"), "planted").unwrap();
    let (code, text) = bench.run(true, &bench.root(), &["build"]);
    assert_eq!(code, 0, "{text}");
    assert!(bench.last().contains("ran the targets"), "{}", bench.last());
    assert_eq!(log().matches("] compile ").count(), compiled);
    bench.same(&["build"]);
    assert!(bench.last().contains("nothing changed"), "{}", bench.last());
    // И после такой сборки правка видна.
    bench.write(
        "Core/Greeter.cs",
        &format!("{greeter}\nclass Another {{ }}\n"),
    );
    bench.same(&["build"]);
}

/// Проекты вычисляются в папке, из которой вызвали сборку: от неё зависит, станет ли обратная черта в аргументе функции прямой.
/// Из корня и из папки проекта одно и то же условие даёт разные ответы, и повторять один вместо другого нельзя.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_condition_with_a_backslash_depends_on_the_folder_of_the_call() {
    let bench = Bench::new();
    bench.write(
        "Directory.Build.targets",
        r#"<Project><PropertyGroup>
  <DefineConstants Condition="$(MSBuildProjectFullPath.StartsWith('$(MSBuildThisFileDirectory)Core\'))">$(DefineConstants);SLASH</DefineConstants>
</PropertyGroup></Project>"#,
    );
    bench.write(
        "Core/Slash.cs",
        "#if SLASH\n#warning a slash\n#else\n#warning a backslash\n#endif\n",
    );
    // Иначе строки о пакетах были бы разными: восстанавливает их только первая из двух сборок.
    let (code, text) = bench.run(false, &bench.root(), &["restore"]);
    assert_eq!(code, 0, "{text}");
    for (folder, project, expected) in [
        (bench.root(), "Core/Core.csproj", "a slash"),
        (bench.root().join("Core"), "Core.csproj", "a backslash"),
        (bench.root(), "Core/Core.csproj", "a slash"),
    ] {
        let arguments = ["build", project, "--no-incremental"];
        let (code, stock) = bench.run(false, &folder, &arguments);
        assert_eq!(code, 0, "{stock}");
        assert!(stock.contains(expected), "{stock}");
        let (code, ours) = bench.run(true, &folder, &arguments);
        assert_eq!(code, 0, "{ours}");
        assert_eq!(lines(&ours), lines(&stock));
    }
}

/// Тип параметра, который проект не назвал, MSBuild узнаёт отражением из конструкторов атрибута, поэтому в машинном коде они должны остаться.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn an_assembly_attribute_takes_the_types_of_its_constructor() {
    let bench = Bench::new();
    let project = fs::read_to_string(bench.root().join("Core/Core.csproj")).unwrap();
    bench.write(
        "Core/Core.csproj",
        &project.replace(
            "</Project>",
            r#"<ItemGroup>
  <AssemblyAttribute Include="System.Runtime.InteropServices.ComVisibleAttribute"><_Parameter1>false</_Parameter1></AssemblyAttribute>
  <AssemblyAttribute Include="System.CLSCompliantAttribute"><_Parameter1>false</_Parameter1></AssemblyAttribute>
</ItemGroup></Project>"#,
        ),
    );
    let made = |ours| {
        let (code, text) = bench.run(
            ours,
            &bench.root(),
            &["build", "Core/Core.csproj", "--no-incremental"],
        );
        assert_eq!(code, 0, "{text}");
        let folder = bench.root().join("Core/obj/Debug");
        let framework = fs::read_dir(&folder)
            .unwrap()
            .next()
            .unwrap()
            .unwrap()
            .path();
        fs::read_to_string(framework.join("Core.AssemblyInfo.cs")).unwrap()
    };
    let stock = made(false);
    assert!(stock.contains("ComVisibleAttribute(false)"), "{stock}");
    assert_eq!(made(true), stock);
}

/// Команда, которую стоковая сборка выполняет каждый раз. По записи её ответ не повторяется, если он мог бы измениться: проверка без файлов,
/// время, переменная сеанса. Среде выполнения верят после двух одинаковых запусков.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_command_whose_answer_may_change_runs_in_every_build() {
    let bench = Bench::new();
    let project = fs::read_to_string(bench.root().join("Core/Core.csproj")).unwrap();
    let runs = common::real(bench.temp.path()).join("runs");
    let file = "$(IntermediateOutputPath)answer.txt";
    for (name, command, repeats) in [
        ("a check", "true".to_owned(), 3),
        ("the time", format!("date +%s%N &gt; {file}"), 3),
        ("a session", format!("echo $CLAUDECODE &gt; {file}"), 3),
        ("a runtime", format!("dotnet --version &gt; {file}"), 2),
        ("a constant", format!("cat Greeter.cs &gt; {file}"), 1),
        // Прочитать библиотеку тестов как ссылку ещё не значит запустить тесты.
        (
            "a reader of a test library",
            format!(
                "cat $(NuGetPackageRoot)xunit.extensibility.core/*/lib/*/xunit.core.dll &gt; {file}"
            ),
            1,
        ),
    ] {
        bench.write(
            "Core/Core.csproj",
            &project.replace(
                "</Project>",
                &format!(
                    "  <Target Name=\"Ask\" AfterTargets=\"Build\"><Exec Command=\"echo x &gt;&gt; &quot;{}&quot;; {command}\" /></Target>\n</Project>",
                    runs.display()
                ),
            ),
        );
        let _ = fs::remove_file(&runs);
        for number in 1..=3 {
            let (code, text) = bench.run(true, &bench.root(), &["build"]);
            assert_eq!(code, 0, "{text}");
            assert!(bench.last().contains("\tengine\t"), "{}", bench.last());
            let count = fs::read_to_string(&runs).unwrap().lines().count();
            // На macOS /bin/sh не прослеживается, поэтому любая цель без Inputs/Outputs выполняется в каждой сборке.
            let expected = if cfg!(target_os = "macos") {
                number
            } else {
                repeats.min(number)
            };
            assert_eq!(count, expected, "{name}: {}", bench.last());
        }
    }
}

/// Тесты, которые запускает сама сборка. Прежний ответ не показывается как новый: повтор сборки молчит, если молчит и стоковая, а в новом
/// worktree и у цели без объявленных входов тесты идут снова.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn tests_that_a_build_runs_are_never_answered_from_a_record() {
    let bench = Bench::new();
    let runs = common::real(bench.temp.path()).join("runs");
    bench.write(
        "Tests/Counted.cs",
        &format!(
            "public class Counted {{ [Xunit.Fact] public void Runs() => System.IO.File.AppendAllText(\"{}\", \"x\"); }}\n",
            runs.display()
        ),
    );
    let count = || fs::read_to_string(&runs).unwrap_or_default().len();
    let project = fs::read_to_string(bench.root().join("Tests/Tests.csproj")).unwrap();
    let git = |args: &[&str]| {
        let output = Command::new("git")
            .args(["-c", "user.name=x", "-c", "user.email=x@localhost"])
            .args(args)
            .current_dir(bench.root())
            .output()
            .unwrap();
        assert!(output.status.success(), "{output:?}");
    };
    let test = r#"<Exec Command="dotnet vstest &quot;$(TargetPath)&quot;" />"#;
    let second = common::real(bench.temp.path()).join("second");
    for (name, target) in [
        (
            "declared",
            format!(
                r#"<Target Name="Try" AfterTargets="Build" Inputs="$(TargetPath)" Outputs="$(IntermediateOutputPath)tests.passed">{test}<Touch Files="$(IntermediateOutputPath)tests.passed" AlwaysCreate="true" /></Target>"#
            ),
        ),
        (
            "always",
            format!(r#"<Target Name="Try" AfterTargets="Build">{test}</Target>"#),
        ),
    ] {
        bench.write(
            "Tests/Tests.csproj",
            &project.replace("</Project>", &format!("{target}\n</Project>")),
        );
        git(&["add", "-A"]);
        git(&["commit", "-qm", name]);
        // Число запусков и видно ли «Passed» после каждой сборки: первой, повторной, в новом worktree и повторной там.
        let mut answers = vec![];
        for front in [false, true] {
            git(&["clean", "-qfdx"]);
            git(&[
                "worktree",
                "add",
                "-q",
                "--detach",
                &second.display().to_string(),
            ]);
            let mut seen = vec![];
            for place in [bench.root(), bench.root(), second.clone(), second.clone()] {
                let before = count();
                let (code, text) = bench.run(front, &place, &["build"]);
                assert_eq!(code, 0, "{text}");
                if front {
                    assert!(bench.last().contains("\tengine\t"), "{}", bench.last());
                }
                seen.push((
                    count() - before,
                    text.contains("Passed!") || text.contains("Test Run Successful"),
                ));
            }
            git(&[
                "worktree",
                "remove",
                "--force",
                &second.display().to_string(),
            ]);
            answers.push(seen);
        }
        let log = fs::read_to_string(bench.log()).unwrap();
        assert_eq!(answers[0], answers[1], "{name}: {log}");
        assert_eq!(answers[0][0], (1, true), "{name}");
    }
}

/// Файл, который появился в проекте, пока шла сборка: она его не видела, а запись о ней называла его уже известным.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_file_added_during_a_build_is_compiled_by_the_next_one() {
    let bench = Bench::new();
    let project = fs::read_to_string(bench.root().join("Core/Core.csproj")).unwrap();
    bench.write(
        "Core/Core.csproj",
        &project.replacen(
            "</Project>",
            r#"  <Target Name="Slow" AfterTargets="CoreCompile">
    <Touch Files="$(IntermediateOutputPath)compiled.txt" AlwaysCreate="true" />
    <Exec Command="sleep 3" />
  </Target>
</Project>"#,
            1,
        ),
    );
    let root = bench.root();
    let late = std::thread::spawn(move || {
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(120);
        while !has_file(&root.join("Core/obj"), "compiled.txt") {
            assert!(std::time::Instant::now() < deadline);
            std::thread::sleep(std::time::Duration::from_millis(20));
        }
        fs::write(
            root.join("Core/Late.cs"),
            "public static class Late { public static string Value => \"late-word\"; }\n",
        )
        .unwrap();
    });
    let (code, text) = bench.run(true, &bench.root(), &["build"]);
    assert_eq!(code, 0, "{text}");
    late.join().unwrap();
    assert!(!bench.has("Core/bin", "Core.dll", "late-word"));
    let (code, text) = bench.run(true, &bench.root(), &["build"]);
    assert_eq!(code, 0, "{text}");
    assert!(bench.last().contains("\tengine\t"), "{}", bench.last());
    assert!(
        bench.has("Core/bin", "Core.dll", "late-word"),
        "{}",
        bench.last()
    );
}

fn has_file(folder: &Path, name: &str) -> bool {
    fs::read_dir(folder)
        .into_iter()
        .flatten()
        .flatten()
        .any(|entry| {
            entry.file_name() == name || entry.path().is_dir() && has_file(&entry.path(), name)
        })
}

/// Строка `sfah status` о движке сборки.
fn engine_line(bench: &Bench) -> String {
    let status = Command::new(common::dist_program())
        .arg("status")
        .env("SFAH_HOME", bench.home())
        .output()
        .unwrap();
    String::from_utf8_lossy(&status.stdout)
        .lines()
        .find(|line| line.contains("build engine"))
        .unwrap_or_default()
        .trim()
        .to_owned()
}

const NATIVE: &str = "build engine: native code";

#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn only_foreign_tasks_need_the_runtime() {
    if !common::has_native_code() {
        return;
    }
    let bench = Bench::new();
    assert_eq!(bench.run(false, &bench.root(), &["restore"]).0, 0);
    let own = bench.same(&["build"]);
    assert!(own.contains("\tengine\t"), "{own}");
    assert_eq!(engine_line(&bench), NATIVE);

    // Задача из собственной сборки: её выполняет процесс со средой выполнения, остальное остаётся в машинном коде.
    let tasks = bench.temp.path().join("tasks");
    fs::create_dir(&tasks).unwrap();
    fs::write(
        tasks.join("Tasks.csproj"),
        r#"<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>net11.0;netstandard2.0</TargetFrameworks></PropertyGroup><ItemGroup><PackageReference Include="Microsoft.Build.Utilities.Core" Version="17.14.28" ExcludeAssets="runtime" /></ItemGroup></Project>"#,
    )
    .unwrap();
    fs::write(
        tasks.join("Shout.cs"),
        r#"public class Shout : Microsoft.Build.Utilities.Task
{
    [Microsoft.Build.Framework.Output] public string Loud { get; set; } = "";
    public string Text { get; set; } = "";
    public override bool Execute() { Loud = Text.ToUpperInvariant(); return true; }
}"#,
    )
    .unwrap();
    let (code, output) = bench.run(false, &tasks, &["build"]);
    assert_eq!(code, 0, "{output}");
    // MSBuild без загрузки сборки гадает, для какой она среды, и для netstandard ошибается.
    for framework in ["netstandard2.0", "net11.0"] {
        let assembly = tasks.join(format!("bin/Debug/{framework}/Tasks.dll"));
        let using = format!(
            r#"<UsingTask TaskName="Shout" AssemblyFile="{}" /><Target Name="Say" AfterTargets="Build"><Shout Text="a foreign task"><Output TaskParameter="Loud" PropertyName="Loud" /></Shout><Message Importance="high" Text="$(Loud)" /></Target>"#,
            assembly.display()
        );
        bench.write(
            "Directory.Build.targets",
            &format!("<Project>{using}</Project>"),
        );
        assert!(bench.same(&["build"]).contains("\tengine\t"));
        let said = engine_line(&bench);
        assert!(
            said.starts_with(NATIVE) && said.contains("tasks of Tasks") && !said.contains("whole"),
            "{framework}: {said}"
        );
    }

    // Задачу, которую MSBuild компилирует на ходу, тоже выполняет процесс со средой выполнения.
    bench.write(
        "Directory.Build.targets",
        r#"<Project>
  <UsingTask TaskName="Whisper" TaskFactory="RoslynCodeTaskFactory" AssemblyFile="$(MSBuildToolsPath)/Microsoft.Build.Tasks.Core.dll">
    <ParameterGroup><Text Required="true" /></ParameterGroup>
    <Task><Code Type="Fragment" Language="cs">Log.LogMessage(MessageImportance.High, Text.ToLowerInvariant());</Code></Task>
  </UsingTask>
  <Target Name="Say" AfterTargets="Build"><Whisper Text="AN INLINE TASK" /></Target>
</Project>"#,
    );
    assert!(bench.same(&["build"]).contains("\tengine\t"));
    let said = engine_line(&bench);
    assert!(
        said.starts_with(NATIVE)
            && said.contains("tasks of inline code")
            && !said.contains("whole"),
        "{said}"
    );
}

#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_build_that_failed_in_native_code_is_repeated_with_the_runtime() {
    if !common::has_native_code() {
        return;
    }
    let bench = Bench::new();
    assert_eq!(bench.run(false, &bench.root(), &["restore"]).0, 0);
    // Воркер наследует переменную от первой команды.
    let mut start = Command::new(common::dist_program());
    start
        .args(["build"])
        .current_dir(bench.root())
        .env("SFAH_HOME", bench.home())
        .env("SFAH_NATIVE_FAULT", "1");
    let output = start.output().unwrap();
    assert!(output.status.success(), "{output:?}");
    let said = engine_line(&bench);
    assert!(
        said.contains("whole builds: a pretended failure (1)"),
        "{said}"
    );
    bench.same(&["build"]);
}

/// Условия, которые автор написал для пути нового worktree: целиком и для его части. У соседа они не выполнены, и его результаты сюда не
/// годятся. Нашло доказательство: перенос верен, только если место не решает ничего, кроме путей в тексте.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_setting_for_the_path_of_the_new_worktree_is_kept() {
    let bench = Bench::new();
    let git = |args: &[&str]| {
        let output = Command::new("git")
            .args(["-c", "user.name=x", "-c", "user.email=x@localhost"])
            .args(args)
            .current_dir(bench.root())
            .output()
            .unwrap();
        assert!(output.status.success(), "{output:?}");
    };
    bench.write(
        "Core/Where.cs",
        "public static class Where\n{\n#if SECOND\n    public static string Value => \"new-place\";\n#else\n    public static string Value => \"old-place\";\n#endif\n}\n",
    );
    let folder = common::real(bench.temp.path());
    for (name, condition) in [
        (
            "whole",
            format!(
                "'$(MSBuildThisFileDirectory)' == '{}/whole/'",
                folder.display()
            ),
        ),
        (
            "partly",
            "$(MSBuildProjectDirectory.Contains('/partly/'))".to_owned(),
        ),
    ] {
        bench.write(
            "Directory.Build.props",
            &format!(
                r#"<Project>
  <PropertyGroup Condition="{condition}">
    <DefineConstants>$(DefineConstants);SECOND</DefineConstants>
  </PropertyGroup>
</Project>
"#
            ),
        );
        git(&["add", "-A"]);
        git(&["commit", "-qm", name]);
        let (code, text) = bench.run(true, &bench.root(), &["build"]);
        assert_eq!(code, 0, "{text}");
        assert!(bench.has("Core/bin", "Core.dll", "old-place"), "{name}");
        let second = folder.join(name);
        git(&[
            "worktree",
            "add",
            "-q",
            "--detach",
            &second.display().to_string(),
        ]);
        let (code, text) = bench.run(true, &second, &["build"]);
        assert_eq!(code, 0, "{text}");
        assert!(
            bench.has(&format!("../{name}/Core/bin"), "Core.dll", "new-place"),
            "{name}: {}",
            bench.last()
        );
    }
}

/// MSBuild ищет Directory.Build.props и над репозиторием. Новый worktree лежит в другой папке, и над ним стоит другой файл.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_file_above_the_new_worktree_is_seen() {
    let bench = Bench::new();
    bench.write(
        "Core/Where.cs",
        "public static class Where\n{\n#if SECOND\n    public static string Value => \"new-place\";\n#else\n    public static string Value => \"old-place\";\n#endif\n}\n",
    );
    let git = |args: &[&str]| {
        let output = Command::new("git")
            .args(["-c", "user.name=x", "-c", "user.email=x@localhost"])
            .args(args)
            .current_dir(bench.root())
            .output()
            .unwrap();
        assert!(output.status.success(), "{output:?}");
    };
    git(&["add", "-A"]);
    git(&["commit", "-qm", "where"]);
    let (code, text) = bench.run(true, &bench.root(), &["build"]);
    assert_eq!(code, 0, "{text}");
    assert!(bench.has("Core/bin", "Core.dll", "old-place"));
    let folder = common::real(bench.temp.path()).join("settings");
    fs::create_dir(&folder).unwrap();
    fs::write(folder.join("Directory.Build.props"), "<Project><PropertyGroup><DefineConstants>$(DefineConstants);SECOND</DefineConstants></PropertyGroup></Project>\n").unwrap();
    let second = folder.join("second");
    git(&[
        "worktree",
        "add",
        "-q",
        "--detach",
        &second.display().to_string(),
    ]);
    let (code, text) = bench.run(true, &second, &["build"]);
    assert_eq!(code, 0, "{text}");
    assert!(
        bench.has("../settings/second/Core/bin", "Core.dll", "new-place"),
        "{}",
        bench.last()
    );
}

/// Проект берёт файл рядом с репозиторием по относительному пути. У worktree в другой папке рядом лежит другое.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_file_beside_the_new_worktree_is_its_own() {
    let bench = Bench::new();
    let git = |args: &[&str]| {
        let output = Command::new("git")
            .args(["-c", "user.name=x", "-c", "user.email=x@localhost"])
            .args(args)
            .current_dir(bench.root())
            .output()
            .unwrap();
        assert!(output.status.success(), "{output:?}");
    };
    bench.write(
        "Core/Where.cs",
        "public static class Where\n{\n#if SECOND\n    public static string Value => \"new-place\";\n#else\n    public static string Value => \"old-place\";\n#endif\n}\n",
    );
    let project = fs::read_to_string(bench.root().join("Core/Core.csproj")).unwrap();
    bench.write(
        "Core/Core.csproj",
        &project.replace(
            "</Project>",
            r#"  <Import Project="../../common/common.props" Condition="Exists('../../common/common.props')" />
</Project>"#,
        ),
    );
    git(&["add", "-A"]);
    git(&["commit", "-qm", "beside"]);
    let temp = common::real(bench.temp.path());
    fs::create_dir(temp.join("common")).unwrap();
    fs::write(temp.join("common/common.props"), "<Project />\n").unwrap();
    let (code, text) = bench.run(true, &bench.root(), &["build"]);
    assert_eq!(code, 0, "{text}");
    assert!(bench.has("Core/bin", "Core.dll", "old-place"));
    let folder = temp.join("other");
    fs::create_dir_all(folder.join("common")).unwrap();
    fs::write(folder.join("common/common.props"), "<Project><PropertyGroup><DefineConstants>$(DefineConstants);SECOND</DefineConstants></PropertyGroup></Project>\n").unwrap();
    let second = folder.join("second");
    git(&[
        "worktree",
        "add",
        "-q",
        "--detach",
        &second.display().to_string(),
    ]);
    let (code, text) = bench.run(true, &second, &["build"]);
    assert_eq!(code, 0, "{text}");
    assert!(
        bench.has("../other/second/Core/bin", "Core.dll", "new-place"),
        "{}",
        bench.last()
    );
}

/// Сборка, которая стоит, не ждёт вечно: процесс с целями и его дети завершаются, и сборку заканчивает стоковый MSBuild, без повторов в движке.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_build_that_stands_still_is_finished_by_msbuild() {
    let bench = Bench::new();
    assert_eq!(bench.run(false, &bench.root(), &["restore"]).0, 0);
    let project = fs::read_to_string(bench.root().join("Core/Core.csproj")).unwrap();
    let runs = common::real(bench.temp.path()).join("runs");
    bench.write(
        "Core/Core.csproj",
        &project.replace(
            "</Project>",
            &format!(
                "  <Target Name=\"Wait\" AfterTargets=\"Build\"><Exec Command=\"echo x &gt;&gt; &quot;{}&quot;; sleep 20\" /></Target>\n</Project>",
                runs.display()
            ),
        ),
    );
    // Воркер берёт срок из окружения первой команды.
    let stuck = [("SFAH_ENGINE_STUCK_SECONDS", "4")];
    let started = std::time::Instant::now();
    let (code, text) = bench.run_with(true, &bench.root(), &["build"], &stuck);
    assert_eq!(code, 0, "{text}");
    let said = bench.last();
    assert!(said.contains("the build did not move for 4 s"), "{said}");
    // Цель начали двое: оборванный движок и стоковый MSBuild.
    assert_eq!(fs::read_to_string(&runs).unwrap().lines().count(), 2);
    assert!(started.elapsed().as_secs() < 120, "{:?}", started.elapsed());
}

/// Clear после удаления файлов в папке из .gitignore убирает и сами пустые папки (включая битые ссылки в .bin):
/// иначе цель с Condition="!Exists('...node_modules')" решает, что папка уже на месте, и больше не запускается.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn clear_removes_empty_ignored_directories() {
    let bench = Bench::new();
    bench.write(".gitignore", "bin/\nobj/\nnode_modules/\n");
    bench.write("App/stamp.txt", "v1\n");
    let project = fs::read_to_string(bench.root().join("App/App.csproj")).unwrap();
    bench.write(
        "App/App.csproj",
        &project.replace(
            "</Project>",
            r#"  <Target Name="EnsureAssets" BeforeTargets="Build" Condition="!Exists('ClientApp/node_modules')">
    <Exec Command="mkdir -p ClientApp/node_modules/pkg/bin ClientApp/node_modules/.bin ClientApp/node_modules/empty &amp;&amp; printf 'tool\n' &gt; ClientApp/node_modules/pkg/bin/tool.js &amp;&amp; ln -sf ../pkg/bin/tool.js ClientApp/node_modules/.bin/tool" />
  </Target>
  <Target Name="Stamp" AfterTargets="Build">
    <Exec Command="cp stamp.txt &quot;$(OutDir)stamp.txt&quot;" />
  </Target>
</Project>"#,
        ),
    );
    let build = || {
        let (code, text) = bench.run(true, &bench.root(), &["build"]);
        assert_eq!(code, 0, "{text}");
        bench.last()
    };
    let tool = bench
        .root()
        .join("App/ClientApp/node_modules/pkg/bin/tool.js");
    let link = bench.root().join("App/ClientApp/node_modules/.bin/tool");
    build();
    assert!(tool.is_file(), "tool missing after first build");
    assert!(link.exists(), "symlink missing after first build");

    // Правка запускает цели заново; EnsureAssets пропускается из-за существующей папки, её файлы становятся leftovers и срабатывает Clear.
    // На macOS /bin/sh не прослеживается, поэтому движок не видел записей в node_modules и повтора с пустых папок может не быть.
    bench.write("App/stamp.txt", "v2\n");
    let second = build();
    if !cfg!(target_os = "macos") {
        assert!(
            second.contains("from empty folders"),
            "expected Clear retry on leftovers: {second}"
        );
    }
    assert!(
        tool.is_file(),
        "tool missing after Clear left empty node_modules: {second}"
    );
    assert!(
        link.exists(),
        "symlink missing after Clear left empty node_modules: {second}"
    );
}

/// Задача EnsureHotReloadBrowserToolsKey (Microsoft.NET.Sdk.Web на .NET 11) пишет закрытый ключ Hot Reload через File.WriteAllBytes,
/// не проверяя его существование и не перечисляя папку HotReload. На macOS SystemNative_Open зовёт open$NOCANCEL: без его перехвата
/// слежка не видит файл, и быстрый путь нового worktree его не копирует.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn a_new_worktree_copies_the_hot_reload_key_pair() {
    let bench = Bench::new();
    let git = |args: &[&str]| {
        let output = Command::new("git")
            .args(["-c", "user.name=x", "-c", "user.email=x@localhost"])
            .args(args)
            .current_dir(bench.root())
            .output()
            .unwrap();
        assert!(output.status.success(), "{output:?}");
    };
    bench.write(
        "App/App.csproj",
        r#"<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
"#,
    );
    bench.write(
        "App/Program.cs",
        "var app = WebApplication.CreateBuilder(args).Build();\napp.MapGet(\"/\", () => \"ok\");\napp.Run();\n",
    );
    git(&["add", "-A"]);
    git(&["commit", "-qm", "web"]);

    let (code, text) = bench.run(true, &bench.root(), &["build", "App/App.csproj"]);
    assert_eq!(code, 0, "{text}");
    let first = bench.last();
    assert!(first.contains("\tengine\t"), "{first}");
    let private = "App/obj/Debug/net11.0/HotReload/browser-tools-key.private.json";
    let public = "App/obj/Debug/net11.0/HotReload/browser-tools-key.public.json";
    let expected_private = fs::read(bench.root().join(private)).unwrap();
    let expected_public = fs::read(bench.root().join(public)).unwrap();

    let (code, text) = bench.run(true, &bench.root(), &["build", "App/App.csproj"]);
    assert_eq!(code, 0, "{text}");
    assert!(
        bench.last().ends_with("nothing changed"),
        "{}",
        bench.last()
    );

    let second = common::real(bench.temp.path()).join("second");
    let place = second.display().to_string();
    git(&["worktree", "add", "-q", "--detach", &place]);
    let (code, text) = bench.run(true, &second, &["build", "App/App.csproj"]);
    assert_eq!(code, 0, "{text}");
    let moved = bench.last();
    assert!(
        moved.contains("\tengine\t") && moved.contains("took the outputs of "),
        "{moved}"
    );
    assert_eq!(
        fs::read(second.join(private)).unwrap_or_default(),
        expected_private,
        "missing or different {private} in new worktree: {moved}"
    );
    assert_eq!(
        fs::read(second.join(public)).unwrap_or_default(),
        expected_public,
        "missing or different {public} in new worktree: {moved}"
    );
    git(&["worktree", "remove", "--force", &place]);
}

/// Статически слинкованная программа не подгружает LD_PRELOAD, как /bin/sh на macOS: движок сохраняет запись как непрослеженную,
/// никогда не отвечает ею сам, но передаёт её в Execute с CompileAll=false, чтобы MSBuild пропускал неизменённые проекты и цели.
#[test]
#[cfg(target_os = "linux")]
fn opaque_program_keeps_builds_incremental() {
    let bench = Bench::new();
    let tool = common::real(bench.temp.path()).join("opaque-tool");
    let source = common::real(bench.temp.path()).join("opaque-tool.c");
    fs::write(
        &source,
        r#"#include <stdio.h>
int main(int argc, char **argv) {
    if (argc < 2) return 2;
    FILE *log = fopen(argv[1], "a");
    if (!log) return 3;
    fputs("x\n", log);
    fclose(log);
    if (argc >= 4) {
        FILE *in = fopen(argv[2], "rb");
        FILE *out = fopen(argv[3], "wb");
        if (!in || !out) return 4;
        char buf[4096];
        size_t n;
        while ((n = fread(buf, 1, sizeof(buf), in)) > 0)
            fwrite(buf, 1, n, out);
        fclose(in);
        fclose(out);
    }
    return 0;
}
"#,
    )
    .unwrap();
    let compiled = Command::new("cc")
        .args(["-static", "-O2"])
        .arg(&source)
        .arg("-o")
        .arg(&tool)
        .output()
        .unwrap();
    assert!(
        compiled.status.success(),
        "cc -static failed: {}",
        String::from_utf8_lossy(&compiled.stderr)
    );

    let always_log = common::real(bench.temp.path()).join("always.log");
    let declared_log = common::real(bench.temp.path()).join("declared.log");
    let core_project = fs::read_to_string(bench.root().join("Core/Core.csproj")).unwrap();
    bench.write(
        "Core/Core.csproj",
        &core_project.replace(
            "</Project>",
            &format!(
                r#"  <Target Name="AlwaysOpaque" AfterTargets="Build">
    <Exec Command="&quot;{tool}&quot; &quot;{always}&quot; &gt; &quot;$(IntermediateOutputPath)always.seen&quot;" />
  </Target>
  <Target Name="DeclaredOpaque" AfterTargets="Build" Inputs="stamp.in;$(TargetPath)" Outputs="$(IntermediateOutputPath)stamp.out">
    <Exec Command="&quot;{tool}&quot; &quot;{declared}&quot; stamp.in &quot;$(IntermediateOutputPath)stamp.out&quot;" />
  </Target>
</Project>"#,
                tool = tool.display(),
                always = always_log.display(),
                declared = declared_log.display(),
            ),
        ),
    );
    bench.write(
        "Core/Extra.cs",
        "namespace Core;\npublic static class Extra { public const string Mark = \"extra-present\"; }\n",
    );
    bench.write("Core/stamp.in", "s1\n");
    let git = |args: &[&str]| {
        let output = Command::new("git")
            .args(["-c", "user.name=x", "-c", "user.email=x@localhost"])
            .args(args)
            .current_dir(bench.root())
            .output()
            .unwrap();
        assert!(output.status.success(), "{output:?}");
    };
    git(&["add", "-A"]);
    git(&["commit", "-qm", "opaque"]);

    let count = |file: &Path| fs::read_to_string(file).unwrap_or_default().lines().count();
    let mtime = |file: &Path| fs::metadata(file).ok().and_then(|m| m.modified().ok());
    let second = common::real(bench.temp.path()).join("second");
    let mut results = vec![];
    for front in [false, true] {
        git(&["checkout", "-q", "HEAD", "--", "."]);
        git(&["clean", "-qfdx"]);
        let _ = fs::remove_file(&always_log);
        let _ = fs::remove_file(&declared_log);
        git(&[
            "worktree",
            "add",
            "-q",
            "--detach",
            &second.display().to_string(),
        ]);

        let core_dll = bench.root().join("Core/obj/Debug/net11.0/Core.dll");
        let app_dll = bench.root().join("App/obj/Debug/net11.0/App.dll");
        let stamp_out = bench.root().join("Core/obj/Debug/net11.0/stamp.out");
        let mut steps = vec![];
        let mut step = |name: &str, place: &Path, expect_cached: bool| {
            let a0 = count(&always_log);
            let d0 = count(&declared_log);
            let c0 = mtime(&core_dll);
            let p0 = mtime(&app_dll);
            let (code, text) = bench.run(front, place, &["build"]);
            assert_eq!(code, 0, "{name} (front={front}): {text}");
            if front {
                let line = bench.last();
                assert!(line.contains("\tengine\t"), "{name}: {line}");
                assert!(
                    line.contains("ran the targets"),
                    "{name}: opaque record must never answer by itself: {line}"
                );
                if expect_cached {
                    assert!(
                        line.contains("it is not known what this program reads:"),
                        "{name}: expected opaque earlier record: {line}"
                    );
                }
            }
            let stamp = fs::read_to_string(&stamp_out).unwrap_or_default();
            let has_extra = bench.has("Core/bin", "Core.dll", "extra-present");
            let has_app_v2 = bench.has("App/bin", "App.dll", "app-v2-word");
            steps.push((
                name.to_owned(),
                count(&always_log) - a0,
                count(&declared_log) - d0,
                mtime(&core_dll) != c0,
                mtime(&app_dll) != p0,
                stamp,
                has_extra,
                has_app_v2,
            ));
        };

        step("first", &bench.root(), false);
        step("nothing", &bench.root(), true);

        let app = fs::read_to_string(bench.root().join("App/Program.cs")).unwrap();
        bench.write(
            "App/Program.cs",
            &format!("{app}\n// app-v2\nConsole.WriteLine(\"app-v2-word\");\n"),
        );
        step("edit-app", &bench.root(), true);

        bench.write("Core/stamp.in", "s2\n");
        step("edit-declared-input", &bench.root(), true);

        fs::remove_file(bench.root().join("Core/Extra.cs")).unwrap();
        step("delete-source", &bench.root(), true);

        step("worktree-first", &second, false);
        step("worktree-nothing", &second, true);

        git(&[
            "worktree",
            "remove",
            "--force",
            &second.display().to_string(),
        ]);
        results.push(steps);
    }

    assert_eq!(results[0], results[1], "stock vs engine mismatch");
    // Явно убеждаемся, что цели и компиляции действительно вели себя инкрементально.
    assert_eq!(results[1][0].1, 1, "first: always runs");
    assert_eq!(results[1][0].2, 1, "first: declared runs");
    assert_eq!(results[1][1].1, 1, "nothing: always runs");
    assert_eq!(results[1][1].2, 0, "nothing: declared skipped");
    assert!(
        !results[1][1].3 && !results[1][1].4,
        "nothing: no dll rebuilt"
    );
    assert_eq!(results[1][2].2, 0, "edit-app: declared skipped");
    assert!(
        !results[1][2].3 && results[1][2].4,
        "edit-app: only App rebuilt"
    );
    assert!(results[1][2].7, "edit-app: App.dll updated");
    assert_eq!(results[1][3].2, 1, "edit-declared-input: declared ran");
    assert!(!results[1][3].3, "edit-declared-input: Core not recompiled");
    assert_eq!(
        results[1][3].5, "s2\n",
        "edit-declared-input: stamp.out updated"
    );
    assert_eq!(
        results[1][4].2, 1,
        "delete-source: declared ran after Core recompile"
    );
    assert!(results[1][4].3, "delete-source: Core recompiled");
    assert!(
        !results[1][4].6,
        "delete-source: Extra removed from Core.dll"
    );
    assert_eq!(results[1][5].1, 1, "worktree-first: always runs");
    assert_eq!(results[1][5].2, 1, "worktree-first: declared runs");
    assert_eq!(results[1][6].1, 1, "worktree-nothing: always runs");
    assert_eq!(results[1][6].2, 0, "worktree-nothing: declared skipped");

    // Подмена исходника файлом с тем же временем записи и длиной: Prepare должен обновить его время, чтобы цели пересобрали Core.
    let greeter_path = bench.root().join("Core/Greeter.cs");
    let greeter = fs::read_to_string(&greeter_path).unwrap();
    let original_mtime = fs::metadata(&greeter_path).unwrap().modified().unwrap();
    let replaced = greeter.replace("hello", "howdy");
    assert_eq!(replaced.len(), greeter.len());
    fs::write(&greeter_path, &replaced).unwrap();
    fs::File::options()
        .write(true)
        .open(&greeter_path)
        .unwrap()
        .set_modified(original_mtime)
        .unwrap();
    let d0 = count(&declared_log);
    let (code, text) = bench.run(true, &bench.root(), &["build"]);
    assert_eq!(code, 0, "same-mtime replace: {text}");
    assert!(
        bench.has("Core/bin", "Core.dll", "howdy"),
        "same-mtime edit missed: {}",
        bench.last()
    );
    assert_eq!(
        count(&declared_log) - d0,
        1,
        "declared target did not rerun after same-mtime Core edit"
    );

    // Переключение на прежний коммит с более старым временем файла: Prepare должен обновить время и пересобрать Core.
    git(&["checkout", "-q", "-B", "other"]);
    git(&["add", "-A"]);
    git(&["commit", "-qm", "howdy"]);
    git(&["checkout", "-q", "HEAD~1"]);
    let old_time = std::time::SystemTime::now() - std::time::Duration::from_secs(3600);
    fs::File::options()
        .write(true)
        .open(&greeter_path)
        .unwrap()
        .set_modified(old_time)
        .unwrap();
    let d0 = count(&declared_log);
    let (code, text) = bench.run(true, &bench.root(), &["build"]);
    assert_eq!(code, 0, "branch switch old mtime: {text}");
    assert!(
        bench.has("Core/bin", "Core.dll", "hello") && !bench.has("Core/bin", "Core.dll", "howdy"),
        "branch switch with old mtime missed: {}",
        bench.last()
    );
    assert_eq!(
        count(&declared_log) - d0,
        1,
        "declared target did not rerun after branch switch"
    );
}

/// Детерминированная команда без выходных файлов (например, очистка лишних сборок) пропускается при неизменных входах
/// и при правке тела метода. Все четыре нарочные ошибки правила обязаны ловиться: возврат удалённого файла, смена списка,
/// смена самой программы и появление обращения к часам. Если цели всё же нужны одному проекту, выполняются цели лишь его.
#[test]
#[cfg(target_os = "linux")]
fn deterministic_cleaner_command_skips_when_unchanged_and_catches_planted_mistakes() {
    let bench = Bench::new();
    // Отдельная управляемая утилита очистки вне Sample.slnx: только читает список и удаляет лишние файлы.
    let tool_src = bench.temp.path().join("cleaner-src");
    fs::create_dir_all(&tool_src).unwrap();
    fs::write(
        tool_src.join("Cleaner.csproj"),
        r#"<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
"#,
    )
    .unwrap();
    let tools_dir = bench.root().join("Tools");
    fs::create_dir_all(&tools_dir).unwrap();
    let build_tool = |program_cs: &str, first: bool| {
        fs::write(tool_src.join("Program.cs"), program_cs).unwrap();
        let (code, text) = bench.run(false, &tool_src, &["build", "-v", "q", "-nologo"]);
        assert_eq!(code, 0, "tool build failed:\n{text}");
        let bin = tool_src.join("bin/Debug/net11.0");
        fs::copy(bin.join("Cleaner.dll"), tools_dir.join("Cleaner.dll")).unwrap();
        if first {
            fs::copy(
                bin.join("Cleaner.runtimeconfig.json"),
                tools_dir.join("Cleaner.runtimeconfig.json"),
            )
            .unwrap();
            fs::copy(
                bin.join("Cleaner.deps.json"),
                tools_dir.join("Cleaner.deps.json"),
            )
            .unwrap();
        }
    };
    let pure_cleaner = r#"
var folder = args[0];
var listFile = args[1];
var keep = new HashSet<string>(File.ReadAllLines(listFile), StringComparer.Ordinal);
foreach (var file in Directory.GetFiles(folder, "*.extra"))
{
    var name = Path.GetFileName(file);
    if (!keep.Contains(name))
        File.Delete(file);
}
"#;
    build_tool(pure_cleaner, true);

    bench.write("App/keep.txt", "keep.extra\n");
    let app_csproj = fs::read_to_string(bench.root().join("App/App.csproj")).unwrap();
    bench.write(
        "App/App.csproj",
        &app_csproj.replace(
            "</Project>",
            "  <Target Name=\"CleanExtras\" AfterTargets=\"Build\"><Exec Command=\"dotnet &quot;$(MSBuildThisFileDirectory)../Tools/Cleaner.dll&quot; &quot;$(OutDir)&quot; &quot;$(MSBuildThisFileDirectory)keep.txt&quot;\" /></Target>\n</Project>",
        ),
    );
    let tests_runs = common::real(bench.temp.path()).join("tests-runs");
    let tests_csproj = fs::read_to_string(bench.root().join("Tests/Tests.csproj")).unwrap();
    bench.write(
        "Tests/Tests.csproj",
        &tests_csproj.replace(
            "</Project>",
            &format!(
                "  <Target Name=\"NoteTests\" AfterTargets=\"Build\"><Exec Command=\"echo x &gt;&gt; &quot;{}&quot;; cat &quot;$(MSBuildProjectFullPath)&quot; &gt; &quot;$(IntermediateOutputPath)note.txt&quot;\" /></Target>\n</Project>",
                tests_runs.display()
            ),
        ),
    );

    let out_dir = bench.root().join("App/bin/Debug/net11.0");
    fs::create_dir_all(&out_dir).unwrap();
    fs::write(out_dir.join("stale.extra"), "drop").unwrap();
    fs::write(out_dir.join("keep.extra"), "stay").unwrap();
    fs::write(out_dir.join("second.extra2"), "v2").unwrap();

    // 1. Первая сборка: очистка удаляет stale.extra и оставляет keep.extra.
    let (code, text) = bench.run(true, &bench.root(), &["build", "Sample.slnx"]);
    assert_eq!(code, 0, "{text}");
    assert!(!out_dir.join("stale.extra").exists());
    assert!(out_dir.join("keep.extra").exists());
    let tests_after_first = fs::read_to_string(&tests_runs).unwrap().lines().count();
    assert_eq!(tests_after_first, 1);

    // 2. Повторная сборка без правок: nothing changed (цели и очистка не запускаются).
    let (code, text) = bench.run(true, &bench.root(), &["build", "Sample.slnx"]);
    assert_eq!(code, 0, "{text}");
    assert!(
        bench.last().ends_with("nothing changed"),
        "expected nothing changed, got: {}",
        bench.last()
    );

    // 3. Правка тела метода в Core: компиляция и копирование без запуска целей.
    let greeter = bench.root().join("Core/Greeter.cs");
    let greeter_src = fs::read_to_string(&greeter).unwrap();
    fs::write(&greeter, greeter_src.replace("hello,", "hi,")).unwrap();
    let (code, text) = bench.run(true, &bench.root(), &["build", "Sample.slnx"]);
    assert_eq!(code, 0, "{text}");
    assert!(
        bench.last().contains("compiled 1,"),
        "expected quick edit, got: {}",
        bench.last()
    );
    assert_eq!(
        fs::read_to_string(&tests_runs).unwrap().lines().count(),
        tests_after_first,
        "Tests targets should not run on method body edit"
    );

    // 4. Возврат удалённого файла: ловятся изменения и выполняются цели только App (1 из 3 проектов).
    fs::write(out_dir.join("stale.extra"), "came back").unwrap();
    let (code, text) = bench.run(true, &bench.root(), &["build", "Sample.slnx"]);
    assert_eq!(code, 0, "{text}");
    assert!(
        bench.last().contains("ran the targets for 1 of 3 projects"),
        "expected partial rerun of 1 of 3 projects, got: {}",
        bench.last()
    );
    assert!(!out_dir.join("stale.extra").exists());
    assert_eq!(
        fs::read_to_string(&tests_runs).unwrap().lines().count(),
        tests_after_first,
        "Tests targets must not run when only App needs targets"
    );

    // 5. Изменение входного списка keep.txt: ловится и удаляет keep.extra, перезапуская только App.
    bench.write("App/keep.txt", "other.extra\n");
    let (code, text) = bench.run(true, &bench.root(), &["build", "Sample.slnx"]);
    assert_eq!(code, 0, "{text}");
    assert!(
        bench.last().contains("ran the targets for 1 of 3 projects"),
        "expected partial rerun on input list change, got: {}",
        bench.last()
    );
    assert!(!out_dir.join("keep.extra").exists());
    assert_eq!(
        fs::read_to_string(&tests_runs).unwrap().lines().count(),
        tests_after_first
    );

    // 6. Изменение самой программы Cleaner.dll: ловится и удаляет second.extra2, перезапуская только App.
    let cleaner_v2 = r#"
var folder = args[0];
var listFile = args[1];
var keep = new HashSet<string>(File.ReadAllLines(listFile), StringComparer.Ordinal);
foreach (var file in Directory.GetFiles(folder, "*.extra").Concat(Directory.GetFiles(folder, "*.extra2")))
{
    var name = Path.GetFileName(file);
    if (!keep.Contains(name))
        File.Delete(file);
}
"#;
    build_tool(cleaner_v2, false);
    let (code, text) = bench.run(true, &bench.root(), &["build", "Sample.slnx"]);
    assert_eq!(code, 0, "{text}");
    assert!(
        bench.last().contains("ran the targets for 1 of 3 projects"),
        "expected partial rerun on cleaner binary change, got: {}",
        bench.last()
    );
    assert!(!out_dir.join("second.extra2").exists());
    assert_eq!(
        fs::read_to_string(&tests_runs).unwrap().lines().count(),
        tests_after_first
    );

    // 7. Программа начинает спрашивать время: следующая пустая сборка обязана снова выполнить цели только App.
    let clock_cleaner = r#"
var folder = args[0];
var listFile = args[1];
var now = DateTime.UtcNow.Ticks;
var keep = new HashSet<string>(File.ReadAllLines(listFile), StringComparer.Ordinal);
foreach (var file in Directory.GetFiles(folder, "*.extra"))
{
    var name = Path.GetFileName(file);
    if (now > 0 && !keep.Contains(name))
        File.Delete(file);
}
"#;
    build_tool(clock_cleaner, false);
    let (code, text) = bench.run(true, &bench.root(), &["build", "Sample.slnx"]);
    assert_eq!(code, 0, "{text}");
    let (code, text) = bench.run(true, &bench.root(), &["build", "Sample.slnx"]);
    assert_eq!(code, 0, "{text}");
    assert!(
        bench.last().contains("ran the targets for 1 of 3 projects"),
        "clock-asking cleaner must rerun only App on nothing-changed build, got: {}",
        bench.last()
    );
    assert_eq!(
        fs::read_to_string(&tests_runs).unwrap().lines().count(),
        tests_after_first
    );

    // 8. Нарочные ошибки: каждая обязана сломать проверку, доказывая, что тест проверяет именно это правило.
    let run_fault = |fault: &str,
                     program: &str,
                     setup: &dyn Fn(),
                     mutate: &dyn Fn(),
                     check_missed: &dyn Fn(&str)| {
        let fault_home = bench.temp.path().join(format!("sfah-fault-{fault}"));
        let home_str = fault_home.display().to_string();
        build_tool(program, false);
        setup();
        let vars = [
            ("SFAH_HOME", home_str.as_str()),
            ("SFAH_ENGINE_FAULT", fault),
        ];
        let (code, text) = bench.run_with(true, &bench.root(), &["build", "Sample.slnx"], &vars);
        assert_eq!(code, 0, "fault {fault} initial build:\n{text}");
        mutate();
        let (code, text) = bench.run_with(true, &bench.root(), &["build", "Sample.slnx"], &vars);
        assert_eq!(code, 0, "fault {fault} second build:\n{text}");
        check_missed(&bench.last());
        let _ = Command::new(common::dist_program())
            .arg("stop")
            .env("SFAH_HOME", &fault_home)
            .output();
    };

    run_fault(
        "clean-reappear",
        pure_cleaner,
        &|| {
            bench.write("App/keep.txt", "keep.extra\n");
            fs::write(out_dir.join("stale.extra"), "drop").unwrap();
        },
        &|| {
            fs::write(out_dir.join("stale.extra"), "came back").unwrap();
        },
        &|last| {
            assert!(
                last.ends_with("nothing changed") && out_dir.join("stale.extra").exists(),
                "clean-reappear fault should miss reappearing file: {last}"
            );
            let _ = fs::remove_file(out_dir.join("stale.extra"));
        },
    );

    run_fault(
        "clean-list",
        pure_cleaner,
        &|| {
            bench.write("App/keep.txt", "keep.extra\n");
            fs::write(out_dir.join("keep.extra"), "stay").unwrap();
        },
        &|| {
            bench.write("App/keep.txt", "other.extra\n");
        },
        &|last| {
            assert!(
                last.ends_with("nothing changed") && out_dir.join("keep.extra").exists(),
                "clean-list fault should miss input list change: {last}"
            );
        },
    );

    run_fault(
        "clean-program",
        pure_cleaner,
        &|| {
            bench.write("App/keep.txt", "keep.extra\n");
            fs::write(out_dir.join("second.extra2"), "v2").unwrap();
        },
        &|| {
            build_tool(cleaner_v2, false);
        },
        &|last| {
            assert!(
                last.ends_with("nothing changed") && out_dir.join("second.extra2").exists(),
                "clean-program fault should miss cleaner binary change: {last}"
            );
        },
    );

    run_fault(
        "clean-clock",
        clock_cleaner,
        &|| {
            bench.write("App/keep.txt", "keep.extra\n");
        },
        &|| {},
        &|last| {
            assert!(
                last.ends_with("nothing changed"),
                "clean-clock fault should wrongly skip clock-asking cleaner: {last}"
            );
        },
    );
}

/// Новый файл одного проекта подходит под шаблон другого, который на него не ссылается и до сих пор ничего там не находил: частичный запуск
/// целей его бы не заметил. А незнакомая программа без выходных файлов выполняется каждый раз: о службе, к которой она обратилась, файлы молчат.
#[test]
#[cfg_attr(target_os = "macos", ignore = "движки на macOS ещё не проверены")]
fn partial_targets_leave_no_reader_behind() {
    let bench = Bench::new();
    let tests = fs::read_to_string(bench.root().join("Tests/Tests.csproj")).unwrap();
    bench.write(
        "Tests/Tests.csproj",
        &tests.replace(
            "</Project>",
            "  <ItemGroup><None Include=\"../App/*.note\" CopyToOutputDirectory=\"PreserveNewest\" LinkBase=\"notes\" /></ItemGroup>\n</Project>",
        ),
    );
    let build = || {
        let (code, text) = bench.run(true, &bench.root(), &["build", "Sample.slnx"]);
        assert_eq!(code, 0, "{text}");
        bench.last()
    };
    build();
    bench.write("App/late.note", "late");
    let last = build();
    let copy = bench.root().join("Tests/bin/Debug/net11.0/notes/late.note");
    assert!(copy.exists(), "{last}");
    assert!(build().ends_with("nothing changed"), "{}", bench.last());

    let app = fs::read_to_string(bench.root().join("App/App.csproj")).unwrap();
    bench.write(
        "App/App.csproj",
        &app.replace(
            "</Project>",
            "  <Target Name=\"Ask\" AfterTargets=\"Build\"><Exec Command=\"cat &quot;$(MSBuildProjectFullPath)&quot;\" StandardOutputImportance=\"low\" /></Target>\n</Project>",
        ),
    );
    build();
    let last = build();
    assert!(last.contains("ran the targets"), "{last}");
}
