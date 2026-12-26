//! Стыки: настоящий CLI, настоящий демон, настоящий воркер и MSBuild вместе. Нужен собранный `artifacts/dist`.
//! Компиляцию останавливает в нужном месте генератор из самого решения: пока есть файл `hold`, он ждёт.

mod common;

use std::env::consts::EXE_SUFFIX;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Output, Stdio};
use std::thread;
use std::time::{Duration, Instant};

use serde_json::Value;
use tempfile::TempDir;

const SDKS: [(&str, &str); 2] = [("10.0.404", "net10.0"), ("11.0.100", "net11.0")];
const PATIENCE: Duration = Duration::from_secs(90);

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

fn finish(child: Child) -> (Option<i32>, String) {
    let output = child.wait_with_output().unwrap();
    (output.status.code(), text(&output))
}

fn until(what: &str, mut condition: impl FnMut() -> bool) {
    let started = Instant::now();
    while !condition() {
        assert!(started.elapsed() < PATIENCE, "не дождались: {what}");
        thread::sleep(Duration::from_millis(20));
    }
}

fn alive(pid: u64) -> bool {
    common::alive(u32::try_from(pid).unwrap())
}

fn replace(path: &Path, from: &str, to: &str) {
    let content = fs::read_to_string(path).unwrap();
    assert!(content.contains(from), "{from} нет в {}", path.display());
    fs::write(path, content.replace(from, to)).unwrap();
}

/// Worktree, чей генератор умеет ждать.
struct Tree {
    root: PathBuf,
    hold: PathBuf,
    reached: PathBuf,
    /// Появление этого файла пропускает одну ждущую компиляцию.
    pass: PathBuf,
}

impl Tree {
    /// Следующая компиляция Core остановится внутри воркера.
    fn hold(&self) {
        let _ = fs::remove_file(&self.reached);
        fs::write(&self.hold, "").unwrap();
    }

    fn wait_held(&self) {
        until("компиляция дошла до генератора", || self.reached.exists());
    }

    fn release(&self) {
        fs::remove_file(&self.hold).unwrap();
    }
}

struct Bench {
    temp: TempDir,
    parallel: &'static str,
    memory: &'static str,
}

impl Drop for Bench {
    fn drop(&mut self) {
        let _ = self.sfah(self.temp.path(), &["stop"]).output();
    }
}

impl Bench {
    fn new(parallel: &'static str, memory: &'static str) -> Self {
        let bench = Self {
            temp: tempfile::tempdir().unwrap(),
            parallel,
            memory,
        };
        let bin = bench.temp.path().join("bin");
        fs::create_dir_all(&bin).unwrap();
        // Своя копия программы: её можно обновить, не трогая dist.
        let program = bin.join(format!("sfah{EXE_SUFFIX}"));
        fs::copy(common::dist_program(), &program).expect("сначала mise run build");
        common::install_shim(&program, &bin.join(common::shim()));
        bench
    }

    fn path(&self, name: &str) -> PathBuf {
        common::real(self.temp.path()).join(name)
    }

    fn tree(&self, name: &str, (sdk, framework): (&str, &str)) -> Tree {
        let root = self.path(name);
        copy(&repository().join("tests/sample"), &root);
        fs::write(root.join(".git"), "gitdir: elsewhere").unwrap();
        fs::write(
            root.join("global.json"),
            format!(r#"{{"sdk":{{"version":"{sdk}"}}}}"#),
        )
        .unwrap();
        fs::write(
            root.join("Directory.Build.props"),
            format!("<Project><PropertyGroup><TargetFramework>{framework}</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>"),
        )
        .unwrap();
        let [hold, reached, pass] =
            ["hold", "reached", "pass"].map(|kind| self.path(&format!("{name}.{kind}")));
        let wait = format!(
            r#"{{
        context.RegisterSourceOutput(context.CompilationProvider, static (output, _) =>
        {{
            while (System.IO.File.Exists(@"{}"))
            {{
                System.IO.File.WriteAllText(@"{}", "");
                if (System.IO.File.Exists(@"{}"))
                {{
                    System.IO.File.Delete(@"{}");
                    break;
                }}
                System.Threading.Thread.Sleep(20);
                output.CancellationToken.ThrowIfCancellationRequested();
            }}
        }});
        context.RegisterPostInitializationOutput"#,
            hold.display(),
            reached.display(),
            pass.display(),
            pass.display()
        );
        let generator = root.join("Gen/Gen.cs");
        replace(
            &generator,
            "=>\n        context.RegisterPostInitializationOutput",
            &wait,
        );
        replace(&generator, "{ } }\"));", "{ } }\"));\n    }");
        Tree {
            root,
            hold,
            reached,
            pass,
        }
    }

    fn environment<'a>(&self, command: &'a mut Command, cwd: &Path) -> &'a mut Command {
        command
            .current_dir(cwd)
            .env("SFAH_HOME", self.path("home"))
            .env(
                "SFAH_WORKERS",
                repository().join("artifacts/dist/libexec/sfah/workers"),
            )
            .env("SFAH_MEMORY_MB", self.memory)
            .env("SFAH_PARALLEL", self.parallel)
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
    }

    fn sfah(&self, cwd: &Path, args: &[&str]) -> Command {
        let mut command = Command::new(self.path(&format!("bin/sfah{EXE_SUFFIX}")));
        self.environment(command.args(args), cwd);
        command
    }

    fn start_check(&self, tree: &Tree) -> Child {
        self.sfah(&tree.root, &["check"]).spawn().unwrap()
    }

    fn check(&self, tree: &Tree) -> (Option<i32>, String) {
        finish(self.start_check(tree))
    }

    /// `dotnet build` с подменой csc, подключённой параметром: настройки пользователя не меняются.
    fn start_build(&self, tree: &Tree) -> Child {
        let targets = self.path("bin/sfah.targets");
        let content = include_str!("../src/sfah.targets")
            .replace("{directory}", &self.path("bin").to_string_lossy())
            .replace("{shim}", &common::shim());
        fs::write(&targets, content).unwrap();
        let mut command = Command::new("dotnet");
        command.args(["build", "-m:2", "-nodeReuse:false", "-p:SfahLinked=true"]);
        command.arg(format!(
            "-p:CustomAfterMicrosoftCommonTargets={}",
            targets.display()
        ));
        self.environment(&mut command, &tree.root).spawn().unwrap()
    }

    fn status(&self) -> Value {
        let output = self
            .sfah(self.temp.path(), &["status", "--json"])
            .output()
            .unwrap();
        serde_json::from_slice::<Value>(&output.stdout).unwrap()["daemon"].clone()
    }

    fn active(&self) -> u64 {
        self.status()["workers"].as_array().map_or(0, |workers| {
            workers.iter().map(|w| w["active"].as_u64().unwrap()).sum()
        })
    }

    fn log(&self) -> String {
        fs::read_to_string(self.path("home/logs/daemon.log")).unwrap_or_default()
    }

    /// Сервер MSBuild живёт отдельно от того, кто его запустил, и узнаётся по унаследованному SFAH_HOME.
    fn has_msbuild_server(&self) -> bool {
        let home = format!("SFAH_HOME={}", self.path("home").display());
        common::processes().iter().any(|(command, environment)| {
            command.contains("nodemode:8") && environment.contains(&home)
        })
    }

    /// Процессы, которые знают об этой папке: демон, воркеры, их MSBuild.
    fn processes(&self) -> Vec<String> {
        let home = self.path("home").to_string_lossy().into_owned();
        common::processes()
            .into_iter()
            .map(|(command, _)| command)
            .filter(|command| command.contains(&home))
            .collect()
    }
}

fn each(parallel: &'static str, test: impl Fn(&Bench, (&str, &str))) {
    for sdk in SDKS {
        test(&Bench::new(parallel, "1024"), sdk);
    }
}

#[test]
fn killed_client_stops_the_worker_and_leaves_no_result() {
    each("1", |bench, sdk| {
        let tree = bench.tree("tree", sdk);
        tree.hold();
        let mut client = bench.start_check(&tree);
        tree.wait_held();
        let worker = bench.status()["workers"][0]["pid"].clone();
        client.kill().unwrap();
        client.wait().unwrap();
        // Файл hold на месте: генератор прервала отмена, а не конец ожидания.
        until("отмена в воркере", || bench.active() == 0);
        tree.release();

        // Готов был только Gen, Core и App считаются заново. Воркер тот же, место свободно.
        let (code, output) = bench.check(&tree);
        assert_eq!(code, Some(0), "{output}");
        assert!(output.contains("projects 3, from cache 1"), "{output}");
        assert_eq!(bench.status()["workers"][0]["pid"], worker);

        // Отменённая проверка правки с ошибкой не остаётся ни базой, ни результатом.
        replace(
            &tree.root.join("Core/Text.cs"),
            "value?.Length ?? 0",
            "\"0\"",
        );
        tree.hold();
        let mut client = bench.start_check(&tree);
        tree.wait_held();
        client.kill().unwrap();
        client.wait().unwrap();
        until("отмена в воркере", || bench.active() == 0);
        tree.release();
        let (code, output) = bench.check(&tree);
        assert!(code == Some(1) && output.contains("CS0029"), "{output}");
        replace(
            &tree.root.join("Core/Text.cs"),
            "\"0\"",
            "value?.Length ?? 0",
        );
        let (code, output) = bench.check(&tree);
        assert_eq!(code, Some(0), "{output}");
        assert_eq!(bench.status()["workers"][0]["stats"]["mismatches"], 0);
    });
}

/// Второй worktree ждёт, пока MSBuild первого подготовит общий план. Его отмена не ждёт чужого MSBuild.
#[test]
fn cancelled_check_does_not_wait_for_msbuild_of_another() {
    each("1", |bench, sdk| {
        let (first, second) = (bench.tree("first", sdk), bench.tree("second", sdk));
        let (hold, reached) = (bench.path("msbuild.hold"), bench.path("msbuild.reached"));
        let (hold_path, reached_path) = (hold.display(), reached.display());
        // Команда из нескольких строк выполняется как один файл .cmd, поэтому в ней работают метки.
        let command = if cfg!(windows) {
            format!(
                "type nul &gt; {reached_path}&#xD;&#xA;:wait&#xD;&#xA;ping -n 2 127.0.0.1 &gt;nul&#xD;&#xA;if exist {hold_path} goto wait"
            )
        } else {
            format!("touch {reached_path}; while [ -e {hold_path} ]; do sleep 0.05; done")
        };
        // Генератор в них разный, но план от содержимого исходников не зависит и у обоих один.
        for tree in [&first, &second] {
            fs::write(
                tree.root.join("Directory.Build.targets"),
                format!(
                    "<Project><Target Name=\"Hold\" BeforeTargets=\"SfahCapture\"><Exec Command=\"{command}\" /></Target></Project>"
                ),
            )
            .unwrap();
        }
        fs::write(&hold, "").unwrap();
        let mut running = bench.start_check(&first);
        until("MSBuild запущен", || reached.exists());
        let mut waiting = bench.start_check(&second);
        until("второй запрос в воркере", || {
            bench.active() == 2
        });
        waiting.kill().unwrap();
        waiting.wait().unwrap();
        until("отмена ожидания", || bench.active() == 1);
        running.kill().unwrap();
        running.wait().unwrap();
        until("отмена MSBuild", || bench.active() == 0);
        until("завершение MSBuild", || {
            !bench
                .processes()
                .iter()
                .any(|command| command.contains("SfahCapture"))
        });
        assert!(!bench.path("home/cache/plans").exists());

        fs::remove_file(&hold).unwrap();
        let (code, output) = bench.check(&second);
        assert_eq!(code, Some(0), "{output}");

        // Готовый план не ждёт соседа, который пересчитывает такой же.
        fs::write(&hold, "").unwrap();
        fs::remove_file(&reached).unwrap();
        let mut refresh = bench
            .sfah(&first.root, &["check", "--no-cache"])
            .spawn()
            .unwrap();
        until("MSBuild запущен снова", || reached.exists());
        let (code, output) = bench.check(&second);
        assert_eq!(code, Some(0), "{output}");
        refresh.kill().unwrap();
        refresh.wait().unwrap();
        fs::remove_file(&hold).unwrap();
    });
}

#[test]
fn stop_ends_the_check_and_lets_the_build_finish_with_stock_csc() {
    each("2", |bench, sdk| {
        let (checked, built) = (bench.tree("checked", sdk), bench.tree("built", sdk));
        checked.hold();
        built.hold();
        let build = bench.start_build(&built);
        built.wait_held();
        let check = bench.start_check(&checked);
        checked.wait_held();
        let status = bench.status();
        let pids = [&status["pid"], &status["workers"][0]["pid"]].map(|pid| pid.as_u64().unwrap());

        let output = text(&bench.sfah(&checked.root, &["stop"]).output().unwrap());
        assert!(output.contains("the daemon is stopped"), "{output}");
        // Соединение закрывается чуть раньше, чем система заканчивает процесс.
        let started = Instant::now();
        while pids.iter().any(|pid| alive(*pid)) {
            assert!(
                started.elapsed() < Duration::from_secs(1),
                "процессы остались"
            );
            thread::sleep(Duration::from_millis(5));
        }
        let (code, output) = finish(check);
        assert!(
            code == Some(2) && output.contains("the daemon is stopped"),
            "{output}"
        );
        built.release();
        checked.release();
        let (code, output) = finish(build);
        assert_eq!(code, Some(0), "{output}");
        assert!(
            built.root.join("App/bin/Debug").is_dir(),
            "сборка не дошла до App"
        );

        let (code, output) = bench.check(&checked);
        assert_eq!(code, Some(0), "{output}");
        assert!(output.contains("projects 3, from cache 1"), "{output}");
    });
}

/// Пока большая сборка стоит, проверка соседнего worktree проходит, `doctor` отвечает, а `status` всё это показывает.
#[test]
fn check_doctor_and_status_during_a_build() {
    each("2", |bench, sdk| {
        let (built, checked) = (bench.tree("built", sdk), bench.tree("checked", sdk));
        built.hold();
        let build = bench.start_build(&built);
        built.wait_held();

        let (code, output) = bench.check(&checked);
        assert_eq!(code, Some(0), "{output}");
        let doctor = text(
            &bench
                .sfah(&checked.root, &["doctor", "--json"])
                .output()
                .unwrap(),
        );
        assert!(
            doctor.contains("the daemon and the worker start"),
            "{doctor}"
        );
        assert!(!bench.has_msbuild_server(), "doctor оставил сервер MSBuild");

        // Сборка держит место, проверка в работе: ещё одна сборка ждёт в очереди.
        replace(
            &checked.root.join("Core/Core.cs"),
            "hi {who}",
            "hello {who}",
        );
        checked.hold();
        let check = bench.start_check(&checked);
        checked.wait_held();
        let third = bench.tree("third", sdk);
        let queued = bench.start_build(&third);
        until("очередь", || bench.status()["queued"] == 1);
        let status = text(&bench.sfah(&third.root, &["status"]).output().unwrap());
        for line in [
            "queue: 2 running, 1 waiting (0 of them checks)".to_owned(),
            "requests running: 2".to_owned(),
            format!("{}: requests 1, projects from cache", built.root.display()),
            format!(
                "{}: requests 1, projects from cache 0 of 3, 1 running, 0 waiting",
                checked.root.display()
            ),
            format!("{}: requests 0, 0 running, 1 waiting", third.root.display()),
        ] {
            assert!(status.contains(&line), "нет «{line}»\n{status}");
        }
        checked.release();
        built.release();
        for child in [check, build, queued] {
            let (code, output) = finish(child);
            assert_eq!(code, Some(0), "{output}");
        }
        let status = bench.status();
        assert_eq!(
            (&status["running"], &status["queued"]),
            (&0.into(), &0.into())
        );
    });
}

/// Одно место на всё: проверки и сборки многих worktree сразу не блокируют друг друга ни в демоне, ни в воркере.
#[test]
fn one_slot_serves_checks_and_builds_together() {
    each("1", |bench, sdk| {
        let trees: Vec<_> = (0..4)
            .map(|index| bench.tree(&format!("tree{index}"), sdk))
            .collect();
        let builds: Vec<_> = trees.iter().map(|tree| bench.start_build(tree)).collect();
        let checks: Vec<_> = trees.iter().map(|tree| bench.start_check(tree)).collect();
        for child in checks.into_iter().chain(builds) {
            let (code, output) = finish(child);
            assert_eq!(code, Some(0), "{output}");
        }
        assert!(!bench.log().contains("отказ"), "{}", bench.log());
        assert_eq!(bench.active(), 0);
    });
}

/// Соседний worktree поставил в очередь воркера много проектов сразу. Проверка одной правки не ждёт их всех.
#[test]
fn many_ready_projects_do_not_starve_a_neighbour() {
    const PROJECTS: usize = 12;
    each("1", |bench, sdk| {
        let (small, big) = (bench.tree("small", sdk), bench.tree("big", sdk));
        let (code, output) = bench.check(&small);
        assert_eq!(code, Some(0), "{output}");
        let mut solution = String::from("<Solution>");
        for index in 0..PROJECTS {
            let project = big.root.join(format!("Lib{index}/Lib{index}.csproj"));
            fs::create_dir_all(project.parent().unwrap()).unwrap();
            fs::copy(big.root.join("Core/Core.csproj"), &project).unwrap();
            replace(&project, "<EmbeddedResource Include=\"message.txt\" />", "");
            solution += &format!("<Project Path=\"Lib{index}/Lib{index}.csproj\" />");
        }
        solution += "<Project Path=\"Gen/Gen.csproj\" /></Solution>";
        fs::write(big.root.join("Sample.slnx"), solution).unwrap();

        big.hold();
        let mut running = bench.start_check(&big);
        big.wait_held();
        replace(&small.root.join("Core/Core.cs"), "hi {who}", "hello {who}");
        let mut quick = bench.start_check(&small);
        let mut passed = 0;
        while quick.try_wait().unwrap().is_none() {
            assert!(passed < PROJECTS / 2, "проверка ждёт проекты соседа");
            // Проверке нужно время, чтобы дойти до очереди воркера.
            thread::sleep(Duration::from_secs(2));
            fs::write(&big.pass, "").unwrap();
            passed += 1;
        }
        assert!(
            running.try_wait().unwrap().is_none(),
            "соседняя проверка уже закончилась"
        );
        let (code, output) = finish(quick);
        assert_eq!(code, Some(0), "{output}");
        big.release();
        let (code, output) = finish(running);
        assert_eq!(code, Some(0), "{output}");
    });
}

/// Каждый воркер по отдельности помещается в бюджет, а вдвоём они выше: демон вытесняет кэш или останавливает свободный.
#[test]
fn two_workers_fit_one_budget() {
    let bench = Bench::new("1", "260");
    let trees = SDKS.map(|sdk| bench.tree(sdk.1, sdk));
    for step in 0..3 {
        thread::scope(|scope| {
            for tree in &trees {
                replace(
                    &tree.root.join("Core/Core.cs"),
                    "hi {who}",
                    &format!("{step} hi {{who}}"),
                );
                let bench = &bench;
                scope.spawn(move || {
                    let (code, output) = bench.check(tree);
                    assert_eq!(code, Some(0), "{output}\n{}", bench.log());
                });
            }
        });
    }
    until("память в бюджете", || {
        let status = bench.status();
        status["overBudget"] == false
            && status["memoryUsed"].as_u64() <= status["memoryBudget"].as_u64()
    });
    let log = bench.log();
    assert!(
        log.contains("кэш вытеснен") || log.contains("освобождает память"),
        "{log}"
    );
}

/// Программу обновили посреди проверки: старый демон доводит её до конца, новый в это время работает с тем же кэшем.
#[test]
fn upgrade_during_a_check() {
    each("1", |bench, sdk| {
        let (old_tree, new_tree) = (bench.tree("old", sdk), bench.tree("new", sdk));
        old_tree.hold();
        let check = bench.start_check(&old_tree);
        old_tree.wait_held();
        let old = bench.status()["pid"].as_u64().unwrap();

        common::upgrade(
            &common::dist_program(),
            &bench.path(&format!("bin/sfah{EXE_SUFFIX}")),
        );
        let (code, output) = bench.check(&new_tree);
        assert_eq!(code, Some(0), "{output}");
        assert_ne!(bench.status()["pid"].as_u64().unwrap(), old);
        assert!(alive(old), "старый демон бросил проверку");

        old_tree.release();
        let (code, output) = finish(check);
        assert_eq!(code, Some(0), "{output}");
        until("выход старого демона", || !alive(old));
        let (code, output) = bench.check(&old_tree);
        assert!(
            code == Some(0) && output.contains("from cache 3"),
            "результат старого демона не виден новому\n{output}"
        );
    });
}
