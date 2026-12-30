//! Частичная проверка: когда MSBuild не может подготовить часть проектов, `sfah check`
//! проверяет остальные, выводит вердикт по ним и называет пропущенные проекты с ошибками MSBuild.

mod common;

use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Command, Output};

use tempfile::TempDir;

const SDK: (&str, &str) = ("10.0.404", "net10.0");

fn repository() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR"))
}

fn stdout(output: &Output) -> String {
    String::from_utf8_lossy(&output.stdout).into_owned()
}

fn text(output: &Output) -> String {
    stdout(output) + &String::from_utf8_lossy(&output.stderr)
}

struct Bench {
    temp: TempDir,
    program: PathBuf,
}

impl Drop for Bench {
    fn drop(&mut self) {
        let _ = self
            .command(&self.program, self.temp.path())
            .arg("stop")
            .output();
    }
}

impl Bench {
    fn dist() -> Self {
        let temp = tempfile::Builder::new()
            .prefix("sfah-partial-")
            .tempdir()
            .unwrap();
        fs::create_dir(temp.path().join("user")).unwrap();
        Self {
            temp,
            program: common::dist_program(),
        }
    }

    fn path(&self) -> PathBuf {
        common::real(self.temp.path())
    }

    fn command(&self, program: &Path, cwd: &Path) -> Command {
        let home = self.path().join("user");
        let mut command = Command::new(program);
        command
            .current_dir(cwd)
            .env("HOME", &home)
            .env("USERPROFILE", &home)
            .env("XDG_DATA_HOME", home.join(".local/share"))
            .env_remove("CLAUDE_CONFIG_DIR")
            .env("SFAH_HOME", self.path().join("sfah"))
            .env("SFAH_MEMORY_MB", "1024")
            .env("SFAH_PARALLEL", "1");
        command
    }

    fn sfah(&self, cwd: &Path, args: &[&str]) -> Output {
        self.command(&self.program, cwd)
            .args(args)
            .output()
            .expect("сначала mise run build")
    }

    fn sample(&self, name: &str) -> PathBuf {
        let root = self.path().join(name);
        copy(&repository().join("tests/sample"), &root);
        let (sdk, framework) = SDK;
        fs::write(
            root.join("Directory.Build.props"),
            format!(
                "<Project><PropertyGroup><TargetFramework>{framework}</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>"
            ),
        )
        .unwrap();
        fs::write(
            root.join("global.json"),
            format!(r#"{{"sdk":{{"version":"{sdk}"}}}}"#),
        )
        .unwrap();
        fs::write(root.join(".git"), "gitdir: elsewhere").unwrap();
        root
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

fn add_project(root: &Path, name: &str, csproj: &str, source: &str) {
    let dir = root.join(name);
    fs::create_dir_all(&dir).unwrap();
    fs::write(dir.join(format!("{name}.csproj")), csproj).unwrap();
    fs::write(dir.join(format!("{name}.cs")), source).unwrap();
    let slnx_path = root.join("Sample.slnx");
    let slnx = fs::read_to_string(&slnx_path).unwrap();
    let entry = format!("  <Project Path=\"{name}/{name}.csproj\" />\n");
    let updated = slnx.replace("</Solution>", &format!("{entry}</Solution>"));
    fs::write(&slnx_path, updated).unwrap();
}

/// Два проекта падают в целях MSBuild до компиляции; три остальных проверяются и получают чистый вердикт,
/// код завершения 2, в выводе нет совета `--no-cache`, оба пропущенных проекта названы с ошибкой MSBuild.
#[test]
fn two_unprepared_projects_are_named_and_the_rest_get_a_clean_verdict() {
    let bench = Bench::dist();
    let root = bench.sample("target-fail-clean");
    add_project(
        &root,
        "BrokenA",
        r#"<Project Sdk="Microsoft.NET.Sdk">
  <Target Name="NeedSchema" BeforeTargets="CoreCompile">
    <Error Text="generated/Schema.cs is missing; build Tools/Codegen.csproj first" />
  </Target>
</Project>"#,
        "public static class BrokenA {}\n",
    );
    add_project(
        &root,
        "BrokenB",
        r#"<Project Sdk="Microsoft.NET.Sdk">
  <Target Name="NeedNative" BeforeTargets="BeforeCompile">
    <Error Text="native/engine.so is missing; build the native library first" />
  </Target>
</Project>"#,
        "public static class BrokenB {}\n",
    );

    let output = bench.sfah(&root, &["check"]);
    let out = stdout(&output);
    let all = text(&output);
    assert_eq!(output.status.code(), Some(2), "{all}");
    assert!(
        out.contains("partial check: 3 checked (0 errors, 0 warnings), 2 skipped"),
        "{out}"
    );
    assert!(out.contains("projects 3"), "{out}");
    assert!(
        !out.contains("no errors"),
        "must never look like success: {out}"
    );
    assert!(
        !all.contains("--no-cache"),
        "must not advise --no-cache: {all}"
    );
    assert!(
        out.contains(&common::native("BrokenA/BrokenA.csproj"))
            && out.contains("generated/Schema.cs is missing"),
        "{out}"
    );
    assert!(
        out.contains(&common::native("BrokenB/BrokenB.csproj"))
            && out.contains("native/engine.so is missing"),
        "{out}"
    );
    assert!(
        out.contains("next: build what the MSBuild errors require first"),
        "{out}"
    );
    assert!(
        out.contains("repository is not linked: dotnet build uses stock csc; run: sfah link"),
        "{out}"
    );

    let json_out = bench.sfah(&root, &["check", "--json"]);
    assert_eq!(json_out.status.code(), Some(2), "{}", text(&json_out));
    let answer: serde_json::Value = serde_json::from_slice(&json_out.stdout).unwrap();
    assert_eq!(answer["exitCode"], 2, "{answer}");
    assert_eq!(answer["projects"], 3, "{answer}");
    assert_eq!(answer["errors"], 0, "{answer}");
    assert_eq!(answer["warnings"], 0, "{answer}");
    let skipped = answer["skipped"].as_array().unwrap();
    assert_eq!(skipped.len(), 2, "{answer}");
    assert_eq!(
        skipped[0]["project"],
        common::native("BrokenA/BrokenA.csproj")
    );
    assert!(
        skipped[0]["reason"]
            .as_str()
            .unwrap()
            .contains("generated/Schema.cs is missing")
    );
    assert_eq!(
        skipped[1]["project"],
        common::native("BrokenB/BrokenB.csproj")
    );
    assert!(
        skipped[1]["reason"]
            .as_str()
            .unwrap()
            .contains("native/engine.so is missing")
    );
    assert!(
        !answer["hint"].as_str().unwrap().contains("--no-cache"),
        "{answer}"
    );
}

/// Когда у проверенных проектов есть ошибки компиляции, они печатаются вместе с пропущенными проектами,
/// но код завершения остаётся 2, а не 1.
#[test]
fn compile_errors_in_prepared_projects_are_reported_alongside_unprepared_ones() {
    let bench = Bench::dist();
    let root = bench.sample("target-fail-with-errors");
    add_project(
        &root,
        "BrokenA",
        r#"<Project Sdk="Microsoft.NET.Sdk">
  <Target Name="NeedSchema" BeforeTargets="CoreCompile">
    <Error Text="generated/Schema.cs is missing; build Tools/Codegen.csproj first" />
  </Target>
</Project>"#,
        "public static class BrokenA {}\n",
    );
    add_project(
        &root,
        "BrokenB",
        r#"<Project Sdk="Microsoft.NET.Sdk">
  <Target Name="NeedNative" BeforeTargets="BeforeCompile">
    <Error Text="native/engine.so is missing; build the native library first" />
  </Target>
</Project>"#,
        "public static class BrokenB {}\n",
    );
    fs::write(
        root.join("Core/Bad.cs"),
        "class Bad { int x = \"wrong\"; }\n",
    )
    .unwrap();

    let output = bench.sfah(&root, &["check"]);
    let out = stdout(&output);
    let all = text(&output);
    assert_eq!(output.status.code(), Some(2), "{all}");
    assert!(out.contains("CS0029"), "{out}");
    assert!(out.contains("partial check: 3 checked (1 errors,"), "{out}");
    assert!(out.contains("2 skipped"), "{out}");
    assert!(
        out.contains(&common::native("BrokenA/BrokenA.csproj")),
        "{out}"
    );
    assert!(
        out.contains(&common::native("BrokenB/BrokenB.csproj")),
        "{out}"
    );
    assert!(!all.contains("--no-cache"), "{all}");

    let json_out = bench.sfah(&root, &["check", "--json"]);
    assert_eq!(json_out.status.code(), Some(2), "{}", text(&json_out));
    let answer: serde_json::Value = serde_json::from_slice(&json_out.stdout).unwrap();
    assert_eq!(answer["exitCode"], 2, "{answer}");
    assert_eq!(answer["projects"], 3, "{answer}");
    assert_eq!(answer["errors"], 1, "{answer}");
    assert_eq!(answer["skipped"].as_array().unwrap().len(), 2, "{answer}");
}

/// Два проекта не оцениваются из-за отсутствующих Import (restore падает до SfahCapture);
/// sfah исключает их и зависящий от них проект, проверяет три остальных и называет все три пропущенных.
#[test]
fn missing_import_in_two_projects_still_checks_the_rest_via_solution_filter() {
    let bench = Bench::dist();
    let root = bench.sample("missing-import");
    add_project(
        &root,
        "BrokenA",
        r#"<Project Sdk="Microsoft.NET.Sdk">
  <Import Project="../artifacts/generated-a.props" />
</Project>"#,
        "public static class BrokenA {}\n",
    );
    add_project(
        &root,
        "BrokenB",
        r#"<Project Sdk="Microsoft.NET.Sdk">
  <Import Project="../artifacts/generated-b.props" />
</Project>"#,
        "public static class BrokenB {}\n",
    );
    add_project(
        &root,
        "Consumer",
        r#"<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <ProjectReference Include="../BrokenA/BrokenA.csproj" />
  </ItemGroup>
</Project>"#,
        "public static class Consumer { public static void Use() => _ = typeof(BrokenA); }\n",
    );

    let output = bench.sfah(&root, &["check"]);
    let out = stdout(&output);
    let all = text(&output);
    assert_eq!(output.status.code(), Some(2), "{all}");
    assert!(
        out.contains("partial check: 3 checked (0 errors, 0 warnings), 3 skipped"),
        "{out}"
    );
    assert!(
        !out.contains("CS0006"),
        "dependent must be skipped, not fail with CS0006: {out}"
    );
    assert!(!out.contains("no errors"), "{out}");
    assert!(!all.contains("--no-cache"), "{all}");
    assert!(
        out.contains(&common::native("BrokenA/BrokenA.csproj")) && out.contains("MSB4019"),
        "{out}"
    );
    assert!(
        out.contains(&common::native("BrokenB/BrokenB.csproj"))
            && out.contains("generated-b.props"),
        "{out}"
    );
    assert!(
        out.contains(&common::native("Consumer/Consumer.csproj")) && out.contains("depends on"),
        "{out}"
    );
}

/// Зависящий от неподготовленного проекта пропускается, а после создания недостающего файла в artifacts/
/// обычный `sfah check` (без `--no-cache`) сразу проходит с кодом 0.
#[test]
fn dependent_is_skipped_and_plain_recheck_recovers_without_no_cache() {
    let bench = Bench::dist();
    let root = bench.sample("recover-without-no-cache");
    add_project(
        &root,
        "BrokenA",
        r#"<Project Sdk="Microsoft.NET.Sdk">
  <Target Name="NeedGenerated" BeforeTargets="CoreCompile" Condition="!Exists('$(MSBuildThisFileDirectory)../artifacts/ready.txt')">
    <Error Text="artifacts/ready.txt is missing; run the generator first" />
  </Target>
</Project>"#,
        "public static class BrokenA {}\n",
    );
    add_project(
        &root,
        "Consumer",
        r#"<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <ProjectReference Include="../BrokenA/BrokenA.csproj" />
  </ItemGroup>
</Project>"#,
        "public static class Consumer { public static void Use() => _ = typeof(BrokenA); }\n",
    );

    let first = bench.sfah(&root, &["check"]);
    let out = stdout(&first);
    assert_eq!(first.status.code(), Some(2), "{}", text(&first));
    assert!(
        out.contains("partial check: 3 checked (0 errors, 0 warnings), 2 skipped"),
        "{out}"
    );
    assert!(!out.contains("CS0006"), "{out}");
    assert!(!text(&first).contains("--no-cache"), "{}", text(&first));
    assert!(
        out.contains(&common::native("Consumer/Consumer.csproj")) && out.contains("depends on"),
        "{out}"
    );

    // Создаём недостающий файл в artifacts/ (Snapshot его не отслеживает) и повторяем обычный sfah check.
    fs::create_dir_all(root.join("artifacts")).unwrap();
    fs::write(root.join("artifacts/ready.txt"), "ok\n").unwrap();

    let second = bench.sfah(&root, &["check"]);
    assert_eq!(second.status.code(), Some(0), "{}", text(&second));
    let out2 = stdout(&second);
    assert!(
        out2.contains("no errors") && out2.contains("projects 5"),
        "{out2}"
    );
}

/// Один проект не восстанавливается в NuGet (NU1101), второй падает в цели MSBuild:
/// на первом проходе restore останавливается до SfahCapture, но повтор через .slnf проверяет три остальных проекта.
#[test]
fn restore_failure_in_one_project_still_checks_the_rest_via_solution_filter() {
    let bench = Bench::dist();
    let root = bench.sample("restore-and-target-fail");
    add_project(
        &root,
        "BrokenRestore",
        r#"<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <PackageReference Include="Sfah.No.Such.Package.PartialCheck" Version="1.0.0" />
  </ItemGroup>
</Project>"#,
        "public static class BrokenRestore {}\n",
    );
    add_project(
        &root,
        "BrokenTarget",
        r#"<Project Sdk="Microsoft.NET.Sdk">
  <Target Name="NeedGenerated" BeforeTargets="CoreCompile">
    <Error Text="generated/Proto.cs is missing; build Proto tool first" />
  </Target>
</Project>"#,
        "public static class BrokenTarget {}\n",
    );

    let output = bench.sfah(&root, &["check"]);
    let out = stdout(&output);
    let all = text(&output);
    assert_eq!(output.status.code(), Some(2), "{all}");
    assert!(
        out.contains("partial check: 3 checked (0 errors, 0 warnings), 2 skipped"),
        "{out}"
    );
    assert!(!out.contains("no errors"), "{out}");
    assert!(!all.contains("--no-cache"), "{all}");
    assert!(
        out.contains(&common::native("BrokenRestore/BrokenRestore.csproj"))
            && out.contains("NU1101"),
        "{out}"
    );
    assert!(
        out.contains(&common::native("BrokenTarget/BrokenTarget.csproj"))
            && out.contains("generated/Proto.cs is missing"),
        "{out}"
    );
}

/// Сначала решение проходит чисто и план кэшируется; затем правка одного .csproj ломает подготовку в MSBuild.
/// Обновление плана проверяет остальные проекты, называет сломанный и зависящий от него с кодом 2 и без `--no-cache`.
#[test]
fn incremental_plan_update_after_breaking_project_file_gives_partial_verdict() {
    let bench = Bench::dist();
    let root = bench.sample("incremental-partial");
    add_project(
        &root,
        "Extra",
        r#"<Project Sdk="Microsoft.NET.Sdk" />"#,
        "public static class Extra {}\n",
    );
    add_project(
        &root,
        "Consumer",
        r#"<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <ProjectReference Include="../Extra/Extra.csproj" />
  </ItemGroup>
</Project>"#,
        "public static class Consumer { public static void Use() => _ = typeof(Extra); }\n",
    );

    let clean = bench.sfah(&root, &["check"]);
    assert_eq!(clean.status.code(), Some(0), "{}", text(&clean));
    assert!(stdout(&clean).contains("projects 5"), "{}", stdout(&clean));

    // Ломаем Extra.csproj так, что MSBuild не сможет его подготовить.
    fs::write(
        root.join("Extra/Extra.csproj"),
        r#"<Project Sdk="Microsoft.NET.Sdk">
  <Target Name="NeedTool" BeforeTargets="CoreCompile">
    <Error Text="generated/Extra.g.cs is missing; run codegen first" />
  </Target>
</Project>"#,
    )
    .unwrap();

    let partial = bench.sfah(&root, &["check"]);
    let out = stdout(&partial);
    let all = text(&partial);
    assert_eq!(partial.status.code(), Some(2), "{all}");
    assert!(
        out.contains("partial check: 3 checked (0 errors, 0 warnings), 2 skipped"),
        "{out}"
    );
    assert!(!out.contains("no errors"), "{out}");
    assert!(!all.contains("--no-cache"), "{all}");
    assert!(
        out.contains(&common::native("Extra/Extra.csproj"))
            && out.contains("generated/Extra.g.cs is missing"),
        "{out}"
    );
    assert!(
        out.contains(&common::native("Consumer/Consumer.csproj")) && out.contains("depends on"),
        "{out}"
    );
}

#[test]
fn skill_documents_exit_code_2_partial_check() {
    let skill =
        fs::read_to_string(repository().join("skills/software-factory-at-home/SKILL.md")).unwrap();
    assert!(skill.contains("not for all projects"), "{skill}");
    assert!(skill.contains("never a success"), "{skill}");
    assert!(skill.contains("do not retry with `--no-cache`"), "{skill}");
}
