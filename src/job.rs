//! Работа `sfah test` в отдельном процессе: собрать, запустить тесты, записать вывод и итог.

use std::fs::{self, File};
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::mpsc::{Receiver, RecvTimeoutError, channel};
use std::time::{Duration, Instant};
use std::{env, thread};

use serde::Deserialize;
use std::collections::BTreeMap;

use crate::csharp::Sdk;
use crate::protocol::Request;
use crate::report::{self, Report};
use crate::test::{self, EXIT_TESTS_FAILED, Job, Outcome, Started, Task};
use crate::{EXIT_ERRORS, EXIT_FAILED, client, link};

/// Проект с тестами и свойства, по которым `dotnet test` выбирает, как их запустить.
#[derive(Clone, Debug, Deserialize)]
struct TestProject {
    project: PathBuf,
    framework: String,
    values: BTreeMap<String, String>,
}

impl TestProject {
    fn value(&self, name: &str) -> &str {
        self.values.get(name).map_or("", String::as_str)
    }
    fn is(&self, name: &str) -> bool {
        self.value(name).eq_ignore_ascii_case("true")
    }
    fn name(&self) -> String {
        let name = self
            .project
            .file_stem()
            .unwrap_or_default()
            .to_string_lossy();
        format!("{name} ({})", self.framework)
    }
}

/// Ответ того, кто собирает: договор один и у быстрого пути, и у любого, кто его заменит.
#[derive(Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct Built {
    status: String,
    reason: String,
    output: String,
    tests: Vec<TestProject>,
    compiled: Vec<String>,
    projects: usize,
    copied: usize,
    stages: BTreeMap<String, f64>,
}

/// Окончательный ответ на сборку, файлы которой уже на месте: его задерживают анализаторы.
type Verdict = Receiver<Result<Built, String>>;

struct Work {
    job: Job,
    task: Task,
    sdk: Sdk,
    output: File,
    /// В коде нашлась ошибка, и тесты, которые уже идут, никому не нужны.
    stopped: AtomicBool,
}

pub fn run(directory: &Path) -> io::Result<()> {
    let job = Job(directory.to_path_buf());
    let task: Task = serde_json::from_slice(&fs::read(job.task())?)?;
    // Отметка снимается до чтения исходников: правка, сделанная позже, работу обесценит.
    let started = Started {
        pid: std::process::id(),
        stamp: test::stamp(&task.root),
        environment: test::environment(),
    };
    Job::write(&job.started(), &serde_json::to_vec(&started)?)?;
    watch(Job(directory.to_path_buf()));

    let mut output = File::options().append(true).open(job.output())?;
    let sdk = Sdk::find(task.target.parent().unwrap_or(&task.target));
    let code = match sdk {
        Ok(sdk) => {
            let work = Work {
                output: output.try_clone()?,
                job: Job(directory.to_path_buf()),
                task,
                sdk,
                stopped: AtomicBool::new(false),
            };
            work.run()
        }
        Err(error) => Err(error),
    };
    let code = code.unwrap_or_else(|error| {
        let next = crate::advice::next(&error).unwrap_or("dotnet test");
        let _ = writeln!(output, "sfah: {error}\nnext: {next}");
        EXIT_FAILED
    });
    Job::write(&job.outcome(), &serde_json::to_vec(&Outcome { code })?)
}

/// Ищет ли код приложения среди своих аргументов те, что передаёт только `dotnet test`. Так выбирает способ запуска xUnit v3.
/// Строки .NET хранит в UTF-16.
fn looks_for_caller(assembly: &[u8]) -> bool {
    ["--server", "--internal-msbuild-node"]
        .iter()
        .any(|option| {
            let wide: Vec<u8> = option.encode_utf16().flat_map(u16::to_le_bytes).collect();
            assembly.windows(wide.len()).any(|part| part == wide)
        })
}

/// Работа, ответа которой давно никто не ждёт, завершается вместе со всем, что запустила.
fn watch(job: Job) {
    thread::spawn(move || {
        while !job.is_abandoned() {
            thread::sleep(Duration::from_secs(5));
        }
        #[cfg(unix)]
        // SAFETY: группу завёл этот процесс, в ней только он и то, что он запустил.
        unsafe {
            libc::kill(0, libc::SIGKILL)
        };
        std::process::exit(1);
    });
}

impl Work {
    fn say(&self, text: &str) {
        let _ = (&self.output).write_all(text.as_bytes());
    }

    fn stage(&self, text: &str) {
        let _ = Job::write(&self.job.stage(), text.as_bytes());
    }

    fn run(&self) -> io::Result<u8> {
        let began = Instant::now();
        let (built, verdict) = match self.build()? {
            Step::Ready(built, verdict) => (built, verdict),
            Step::Over(code) => return Ok(code),
        };
        let took = began.elapsed();
        let tests = self.chosen(&built);
        if tests.is_empty() {
            self.say(&format!(
                "sfah: {} has no tests to run\nnext: name a test project, for example sfah test tests/App.Tests\n",
                self.shown(&self.task.target)
            ));
            return Ok(EXIT_FAILED);
        }
        let began = Instant::now();
        let (code, answer) = thread::scope(|scope| {
            let answer = verdict.map(|verdict| {
                scope.spawn(move || {
                    let answer = verdict
                        .recv()
                        .unwrap_or_else(|_| Err("the build ended without an answer".into()));
                    let is_ready = answer.as_ref().is_ok_and(|built| built.status == "ready");
                    self.stopped.store(!is_ready, Ordering::Relaxed);
                    answer
                })
            });
            let code = self.test_all(&tests);
            self.stage("waiting for the analyzers");
            (code, answer.and_then(|answer| answer.join().ok()))
        });
        let tested = began.elapsed();
        if let Some(answer) = answer {
            match self.settle(answer)? {
                Settled::Ready => {}
                Settled::Over(code) => return Ok(code),
                Settled::Again => return self.run_after_loss(),
            }
        }
        let code = code?;
        self.say(&format!(
            "{}; build {:.1} s, tests {:.1} s\n",
            summary(code),
            took.as_secs_f64(),
            tested.as_secs_f64()
        ));
        Ok(code)
    }

    /// Что решили анализаторы о сборке, на которой тесты уже прошли.
    fn settle(&self, answer: Result<Built, String>) -> io::Result<Settled> {
        let reason = match answer {
            Ok(built) if built.status == "ready" => {
                self.accept(&built);
                return Ok(Settled::Ready);
            }
            Ok(built) if built.status == "errors" => {
                self.say("sfah: the analyzers found errors, so the tests above do not count\n");
                test::note("built", &self.task.root, "");
                return Ok(Settled::Over(self.errors(&built.output)));
            }
            Ok(built) => built.reason,
            Err(error) => error,
        };
        test::note("handed over", &self.task.root, &reason);
        self.say(&format!(
            "sfah: the tests above do not count, building again with dotnet build: {reason}\n"
        ));
        Ok(Settled::Again)
    }

    /// Ответ потерян, когда файлы уже лежали на месте. Что в них успели проверить, неизвестно, поэтому MSBuild собирает всё заново.
    fn run_after_loss(&self) -> io::Result<u8> {
        self.stopped.store(false, Ordering::Relaxed);
        match self.build_with_msbuild(false, true)? {
            Step::Over(code) => Ok(code),
            Step::Ready(built, _) => {
                let tests: Vec<_> = self.chosen(&built);
                let code = self.test_all(&tests)?;
                self.say(&format!("{}\n", summary(code)));
                Ok(code)
            }
        }
    }

    fn accept(&self, built: &Built) {
        test::note("built", &self.task.root, "");
        self.warn(&built.output);
        if self.task.args.verbose {
            self.say(&describe(built));
        }
    }

    fn chosen<'a>(&self, built: &'a Built) -> Vec<&'a TestProject> {
        let framework = self.task.args.framework.as_ref();
        // Проект с тестами может ссылаться на другой такой же, а dotnet test запускает только названный.
        let target = self
            .task
            .target
            .extension()
            .is_some_and(|name| name.to_string_lossy().ends_with("proj"))
            .then_some(&self.task.target);
        built
            .tests
            .iter()
            .filter(|test| target.is_none_or(|target| *target == test.project))
            .filter(|test| framework.is_none_or(|framework| *framework == test.framework))
            .collect()
    }

    fn shown(&self, path: &Path) -> String {
        report::relative(&path.to_string_lossy(), &self.task.cwd, &self.task.root)
    }

    // Сборка

    fn request(&self, op: &str) -> Option<Request> {
        let directory = self.task.target.parent().unwrap_or(&self.task.target);
        let variables = env::vars_os().filter_map(|(name, value)| {
            Some(format!(
                "variable:{}={}",
                name.into_string().ok()?,
                value.into_string().ok()?
            ))
        });
        let properties = self
            .task
            .args
            .property
            .iter()
            .map(|property| format!("property:{property}"));
        Some(Request {
            op: op.into(),
            worker: Some(self.sdk.worker()?),
            cwd: directory.to_string_lossy().into_owned(),
            root: self.task.root.to_string_lossy().into_owned(),
            target: self.task.target.to_string_lossy().into_owned(),
            configuration: self.task.args.configuration.clone(),
            args: variables.chain(properties).collect(),
            lib_dir: env::var("LIB").ok(),
            ..Request::default()
        })
    }

    /// Готовые папки сборки или код, с которым команда закончится.
    fn build(&self) -> io::Result<Step> {
        self.stage("building the changed projects");
        let reason = if self.task.args.no_cache {
            "--no-cache".to_owned()
        } else {
            let answer = self
                .request("prepare")
                .ok_or_else(|| {
                    format!("sfah has no compiler for .NET SDK {} yet", self.sdk.version)
                })
                .and_then(|request| self.prepare(request));
            match answer {
                Ok((built, Some(verdict))) => return Ok(Step::Ready(built, Some(verdict))),
                Ok((built, _)) if built.status == "ready" => {
                    self.accept(&built);
                    return Ok(Step::Ready(built, None));
                }
                Ok((built, _)) if built.status == "errors" => {
                    test::note("built", &self.task.root, "");
                    return Ok(Step::Over(self.errors(&built.output)));
                }
                Ok((built, _)) => built.reason,
                Err(error) => error,
            }
        };
        test::note("handed over", &self.task.root, &reason);
        self.say(&format!("sfah: building with dotnet build: {reason}\n"));
        self.build_with_msbuild(false, false)
    }

    /// Ждёт сборку или хотя бы её файлы: тогда вторым приходит то, откуда появится окончательный ответ.
    fn prepare(&self, request: Request) -> Result<(Built, Option<Verdict>), String> {
        let early = self.job.0.join("early.json");
        let _ = fs::remove_file(&early);
        let request = Request {
            temp_dir: self.job.0.to_string_lossy().into_owned(),
            ..request
        };
        let (sender, answer) = channel();
        thread::spawn(move || {
            let _ = sender.send(ask(&request));
        });
        loop {
            match answer.recv_timeout(Duration::from_millis(3)) {
                Ok(answer) => return answer.map(|built| (built, None)),
                Err(RecvTimeoutError::Disconnected) => {
                    return Err("the build ended without an answer".into());
                }
                Err(RecvTimeoutError::Timeout) => {}
            }
            if let Ok(text) = fs::read(&early) {
                let built = serde_json::from_slice(&text).map_err(|error| error.to_string())?;
                return Ok((built, Some(answer)));
            }
        }
    }

    /// Предупреждения и ошибки в том же виде, что у `sfah check`.
    fn report(&self, output: &str) -> Report {
        let mut report = Report::default();
        report.add(output, &[], &self.task.cwd, &self.task.root);
        report.sort();
        report
    }

    fn warn(&self, output: &str) {
        // MSBuild печатает ещё и ход сборки, а здесь нужны только сообщения о коде.
        let warnings: String = output
            .lines()
            .filter(|line| line.contains(": warning "))
            .map(|line| format!("{line}\n"))
            .collect();
        if self.task.args.verbose && !warnings.is_empty() {
            self.say(&self.report(&warnings).text(report::LIMIT));
        }
    }

    fn errors(&self, output: &str) -> u8 {
        let report = self.report(output);
        self.say(&report.text(report::LIMIT));
        let (errors, warnings) = report.counts();
        self.say(&format!(
            "errors in the code: {errors} errors, {warnings} warnings; the tests did not run\n"
        ));
        EXIT_ERRORS
    }

    /// Обычная сборка. Она записывается, чтобы следующая обошлась без MSBuild.
    ///
    /// `again`: первая сборка записалась не целиком. `anew`: тому, что лежит в папках, верить нельзя.
    fn build_with_msbuild(&self, again: bool, anew: bool) -> io::Result<Step> {
        self.stage("dotnet build");
        let folder = self.job.0.join("log");
        let _ = fs::remove_dir_all(&folder);
        fs::create_dir_all(&folder)?;
        let args = &self.task.args;
        let mut command = Command::new(&self.sdk.dotnet);
        command
            .arg("build")
            .arg(&self.task.target)
            .args(["-nologo", "-verbosity:minimal", "-tl:off"])
            .arg(format!("-property:Configuration={}", args.configuration))
            .args(args.property.iter().map(|p| format!("-property:{p}")))
            .args(anew.then_some("--no-incremental"))
            .current_dir(&self.task.cwd)
            .stdin(Stdio::null());
        let worker = self.sdk.worker();
        if let Some(worker) = &worker {
            // Логгер загружает сам MSBuild, и ему нужна сборка с IL, даже если воркер работает в машинном коде.
            let library = if worker.args[0] == "exec" {
                PathBuf::from(&worker.args[1])
            } else {
                Path::new(&worker.program).with_file_name("sfah-worker-roslyn.dll")
            };
            let targets = library.with_file_name("sfah-record.targets");
            command
                .arg(format!(
                    "-logger:Sfah.Worker.BuildRecorder,{};{}",
                    library.display(),
                    folder.join("build.json").display()
                ))
                .env("MSBUILDLOGTASKINPUTS", "1")
                // Подмена csc передаёт отметку воркеру, и тот запоминает компиляцию. CscEnvironment получают не все задачи Csc.
                .env("SFAH_RECORD", "1")
                // Сервер MSBuild живёт дольше сборки и держал бы логгер прежней версии sfah.
                .env("DOTNET_CLI_USE_MSBUILD_SERVER", "0")
                .env("CustomAfterMicrosoftCommonTargets", &targets)
                .env(
                    "CustomAfterMicrosoftCommonCrossTargetingTargets",
                    library.with_file_name("sfah-record-cross.targets"),
                )
                .env("SfahRecordDir", &folder)
                .env("SfahRecordShim", link::shim()?);
        }
        let output = command.output()?;
        let text = String::from_utf8_lossy(&output.stdout).into_owned()
            + &String::from_utf8_lossy(&output.stderr);
        if !output.status.success() {
            let report = self.report(&text);
            if report.has_code_errors() {
                return Ok(Step::Over(self.errors(&text)));
            }
            self.say(&text);
            self.say("sfah: dotnet build failed, the tests did not run\n");
            return Ok(Step::Over(EXIT_FAILED));
        }
        // Вторая сборка того же кода повторила бы те же предупреждения.
        if !again {
            self.warn(&text);
        }

        self.stage("reading the log of dotnet build");
        let recorded = self
            .request("record")
            .ok_or_else(|| format!("sfah has no compiler for .NET SDK {} yet", self.sdk.version))
            .and_then(|mut request| {
                // Воркер видел дерево прямо перед этой сборкой и узнает, какие файлы в нём появились от неё.
                if !again && !anew && !self.task.args.no_cache {
                    request.args.push("asked".into());
                }
                ask(&Request {
                    temp_dir: folder.to_string_lossy().into_owned(),
                    no_cache: again,
                    ..request
                })
            });
        match recorded {
            Ok(built) if built.status == "again" && !again => self.build_with_msbuild(true, false),
            Ok(built) => {
                if built.status != "ready" {
                    test::note("not recorded", &self.task.root, &built.reason);
                    self.say(&format!(
                        "sfah: the next run needs dotnet build too: {}\n",
                        built.reason
                    ));
                }
                if built.tests.is_empty() && built.projects == 0 {
                    return self.unknown(&built.reason);
                }
                Ok(Step::Ready(built, None))
            }
            Err(error) => {
                test::note("not recorded", &self.task.root, &error);
                self.unknown(&error)
            }
        }
    }

    /// Собрано, но чем запускать тесты, неизвестно: их запустит сам `dotnet test`.
    fn unknown(&self, reason: &str) -> io::Result<Step> {
        self.say(&format!("sfah: running dotnet test --no-build: {reason}\n"));
        let code = self.dotnet_test(&self.task.target, "", &self.output)?;
        Ok(Step::Over(code))
    }

    // Тесты

    fn test_all(&self, tests: &[&TestProject]) -> io::Result<u8> {
        self.stage("running the tests");
        if let [only] = tests {
            return self.test(only, 0, &self.output);
        }
        // Вывод проектов не перемешивается: каждый пишет в свой файл, а показываются они по порядку.
        let parallel = thread::available_parallelism().map_or(2, |cores| (cores.get() / 2).max(1));
        let next = AtomicUsize::new(0);
        let codes = Mutex::new(vec![None; tests.len()]);
        thread::scope(|scope| -> io::Result<()> {
            for _ in 0..parallel.min(tests.len()) {
                scope.spawn(|| {
                    loop {
                        let index = next.fetch_add(1, Ordering::Relaxed);
                        let Some(test) = tests.get(index) else {
                            break;
                        };
                        let path = self.job.0.join(format!("output-{index}.log"));
                        let code = File::create(&path)
                            .and_then(|output| self.test(test, index, &output))
                            .unwrap_or_else(|error| {
                                let _ = fs::write(&path, format!("sfah: {error}\n"));
                                EXIT_FAILED
                            });
                        if let Ok(mut codes) = codes.lock() {
                            codes[index] = Some(code);
                        }
                    }
                });
            }
            for (index, test) in tests.iter().enumerate() {
                while codes.lock().is_ok_and(|codes| codes[index].is_none()) {
                    thread::sleep(Duration::from_millis(10));
                }
                self.say(&format!("== {}\n", test.name()));
                self.say(&String::from_utf8_lossy(&fs::read(
                    self.job.0.join(format!("output-{index}.log")),
                )?));
            }
            Ok(())
        })?;
        let codes: Vec<_> = codes
            .into_inner()
            .unwrap_or_default()
            .into_iter()
            .map(|code| code.unwrap_or(EXIT_FAILED))
            .collect();
        // В решении фильтр обычно задевает не все проекты, и пустой проект ошибкой не считается, если тесты нашлись в другом.
        let ran = codes
            .iter()
            .any(|code| matches!(*code, 0 | EXIT_TESTS_FAILED));
        Ok(if codes.contains(&EXIT_TESTS_FAILED) {
            EXIT_TESTS_FAILED
        } else if codes.contains(&EXIT_FAILED) || !ran {
            EXIT_FAILED
        } else {
            0
        })
    }

    fn test(&self, test: &TestProject, index: usize, output: &File) -> io::Result<u8> {
        let platform = test.is("IsTestingPlatformApplication");
        let wanted =
            runs_on_platform(&self.task.target) || test.is("TestingPlatformDotnetTestSupport");
        let directory = test.project.parent().unwrap_or(&self.task.cwd);
        let coverage = !test.value("VSTestOther").is_empty() || test.is("CollectCoverage");
        // Профиль запуска читает только dotnet test, который сам запускает приложения.
        let profile = if platform && runs_on_platform(&self.task.target) {
            Profile::of(directory)
        } else {
            Some(Profile::default())
        };
        // Такое приложение без аргументов dotnet test запускает не платформу, а что-то своё: с другими параметрами и кодами выхода.
        let is_choosy = wanted
            && platform
            && looks_for_caller(&fs::read(test.value("TargetPath")).unwrap_or_default());
        if coverage || profile.is_none() || is_choosy || wanted && !platform {
            let reason = if coverage {
                "the project sets options of the test run"
            } else if profile.is_none() {
                "launchSettings.json asks for something else than running the project"
            } else if is_choosy {
                "the application itself looks who started it"
            } else {
                "the project is not an application of Microsoft.Testing.Platform"
            };
            test::note("dotnet test", &self.task.root, reason);
            writeln!(&*output, "sfah: running dotnet test --no-build: {reason}")?;
            return self.dotnet_test(&test.project, &test.framework, output);
        }
        if wanted {
            self.test_on_platform(test, directory, &profile.unwrap_or_default(), output)
        } else {
            self.test_on_vstest(test, index, directory, output)
        }
    }

    /// Приложение Microsoft.Testing.Platform запускается само.
    fn test_on_platform(
        &self,
        test: &TestProject,
        directory: &Path,
        profile: &Profile,
        output: &File,
    ) -> io::Result<u8> {
        let args = &self.task.args;
        let mut command = Command::new(&self.sdk.dotnet);
        command.arg("exec").arg(test.value("TargetPath"));
        command.args(&profile.args).envs(&profile.variables);
        // dotnet test запускает приложение там, где вызвали его самого, а задача MSBuild — в папке проекта.
        let place = test.value("RunWorkingDirectory");
        let directory = if !runs_on_platform(&self.task.target) {
            directory.to_path_buf()
        } else if place.is_empty() {
            command.env("DOTNET_CLI_TEST_COMMAND_WORKING_DIRECTORY", &self.task.cwd);
            self.task.cwd.clone()
        } else {
            directory.join(place)
        };
        command.args(split(test.value("TestingPlatformCommandLineArguments")));
        if let Some(filter) = &args.filter {
            command.arg("--filter").arg(filter);
        }
        if let Some(settings) = &args.settings {
            command.arg("--settings").arg(self.task.cwd.join(settings));
        }
        if let Some(folder) = &args.results_directory {
            command
                .arg("--results-directory")
                .arg(self.task.cwd.join(folder));
        }
        if args.list_tests {
            command.arg("--list-tests");
        }
        command.args(&args.rest);
        let status = self.spawn(command, &directory, output)?;
        Ok(match status {
            Some(0) => 0,
            Some(2) => EXIT_TESTS_FAILED,
            Some(8) => {
                writeln!(&*output, "sfah: no tests ran")?;
                EXIT_FAILED
            }
            code => {
                let code = code.map_or("a signal".to_owned(), |code| format!("code {code}"));
                writeln!(&*output, "sfah: the test application ended with {code}")?;
                EXIT_FAILED
            }
        })
    }

    /// То же, что делает задача VSTestTask, только без MSBuild вокруг неё.
    fn test_on_vstest(
        &self,
        test: &TestProject,
        index: usize,
        directory: &Path,
        output: &File,
    ) -> io::Result<u8> {
        let args = &self.task.args;
        let results = self.job.0.join(format!("results-{index}.trx"));
        let mut command = Command::new(&self.sdk.dotnet);
        command
            .arg("exec")
            .arg(self.sdk.directory().join("vstest.console.dll"))
            .arg(test.value("TargetPath"));
        let settings = args.settings.as_ref().map_or_else(
            || {
                let own = test.value("VSTestSetting");
                let own = if own.is_empty() {
                    test.value("RunSettingsFilePath")
                } else {
                    own
                };
                (!own.is_empty()).then(|| directory.join(own))
            },
            |settings| Some(self.task.cwd.join(settings)),
        );
        if let Some(settings) = settings {
            command.arg(format!("--settings:{}", settings.display()));
        }
        for adapter in test
            .value("VSTestTestAdapterPath")
            .split(';')
            .filter(|path| !path.is_empty())
        {
            command.arg(format!("--testAdapterPath:{adapter}"));
        }
        command.arg(format!(
            "--framework:{}",
            test.value("TargetFrameworkMoniker")
        ));
        let platform = test.value("PlatformTarget");
        if !platform.is_empty() && !platform.eq_ignore_ascii_case("AnyCPU") {
            command.arg(format!("--platform:{platform}"));
        }
        if let Some(filter) = &args.filter {
            command.arg(format!("--testCaseFilter:{filter}"));
        }
        if args.list_tests {
            command.arg("--listTests");
        }
        let loggers: Vec<_> = test
            .value("VSTestLogger")
            .split(';')
            .filter(|logger| !logger.is_empty() && args.logger.is_empty())
            .chain(args.logger.iter().map(String::as_str))
            .collect();
        if !loggers
            .iter()
            .any(|logger| logger.to_lowercase().starts_with("console"))
        {
            command.arg("--logger:Console;Verbosity=minimal");
        }
        for logger in loggers {
            command.arg(format!("--logger:{logger}"));
        }
        if !args.list_tests {
            command.arg(format!("--logger:trx;LogFileName={}", results.display()));
        }
        if let Some(folder) = &args.results_directory {
            command.arg(format!(
                "--ResultsDirectory:{}",
                self.task.cwd.join(folder).display()
            ));
        }
        if !args.rest.is_empty() {
            command.arg("--").args(&args.rest);
        }
        let status = self.spawn(command, directory, output)?;
        if args.list_tests {
            return Ok(if status == Some(0) { 0 } else { EXIT_FAILED });
        }
        // Код vstest один и для упавшего теста, и для упавшего процесса, поэтому решает файл с результатами.
        let text = fs::read_to_string(&results).unwrap_or_default();
        Ok(match (Counters::parse(&text), status) {
            (Some(counters), _) if counters.failed > 0 => EXIT_TESTS_FAILED,
            (Some(counters), Some(0)) if counters.total > 0 => 0,
            (Some(counters), Some(0)) if counters.total == 0 => {
                writeln!(&*output, "sfah: no tests ran")?;
                EXIT_FAILED
            }
            (None, Some(0)) => {
                writeln!(&*output, "sfah: no tests ran")?;
                EXIT_FAILED
            }
            (_, code) => {
                writeln!(&*output, "sfah: the test host ended with {code:?}")?;
                EXIT_FAILED
            }
        })
    }

    /// Последнее средство: `dotnet test` сам выбирает, чем запускать.
    fn dotnet_test(&self, target: &Path, framework: &str, output: &File) -> io::Result<u8> {
        let args = &self.task.args;
        let mut command = Command::new(&self.sdk.dotnet);
        command.arg("test");
        if runs_on_platform(target) {
            command.arg(if target.extension().is_some_and(|e| e == "csproj") {
                "--project"
            } else {
                "--solution"
            });
        }
        command
            .arg(target)
            .args(["--no-build", "-c", &args.configuration]);
        if !framework.is_empty() {
            command.args(["-f", framework]);
        }
        if let Some(filter) = &args.filter {
            command.arg("--filter").arg(filter);
        }
        if let Some(settings) = &args.settings {
            command.arg("--settings").arg(self.task.cwd.join(settings));
        }
        if let Some(folder) = &args.results_directory {
            command
                .arg("--results-directory")
                .arg(self.task.cwd.join(folder));
        }
        if args.list_tests {
            command.arg("--list-tests");
        }
        command.args(args.logger.iter().flat_map(|logger| ["--logger", logger]));
        command.args(args.property.iter().map(|p| format!("-p:{p}")));
        if !args.rest.is_empty() {
            command.arg("--").args(&args.rest);
        }
        let path = self.job.0.join("dotnet-test.log");
        let own = File::create(&path)?;
        let status = self.spawn(command, &self.task.cwd, &own)?;
        let text = String::from_utf8_lossy(&fs::read(&path)?).into_owned();
        (&*output).write_all(text.as_bytes())?;
        Ok(match status {
            Some(0)
                if text.contains("No test matches the given testcase filter")
                    && !text.contains("Passed!") =>
            {
                EXIT_FAILED
            }
            Some(0) => 0,
            Some(2) if runs_on_platform(target) => EXIT_TESTS_FAILED,
            Some(1) if text.contains("Failed!") => EXIT_TESTS_FAILED,
            _ => EXIT_FAILED,
        })
    }

    fn spawn(
        &self,
        mut command: Command,
        directory: &Path,
        output: &File,
    ) -> io::Result<Option<i32>> {
        command
            .current_dir(directory)
            .env("DOTNET_HOST_PATH", &self.sdk.dotnet)
            .env("DOTNET_NOLOGO", "1")
            .stdin(Stdio::null())
            .stdout(output.try_clone()?)
            .stderr(output.try_clone()?);
        // Эти переменные ставит dotnet test. По ним testhost ищет dotnet, а тесты, которые сами вызывают MSBuild, — его файлы.
        let sdk = self.sdk.directory();
        command
            .env("MSBuildSDKsPath", sdk.join("Sdks"))
            .env("MSBuildExtensionsPath", &sdk)
            .env("MSBUILDFAILONDRIVEENUMERATINGWILDCARD", "1");
        if let Some(root) = self.sdk.dotnet.parent() {
            let machine = if cfg!(target_arch = "aarch64") {
                "DOTNET_ROOT_ARM64"
            } else {
                "DOTNET_ROOT_X64"
            };
            command.env("DOTNET_ROOT", root).env(machine, root);
        }
        let mut child = command.spawn()?;
        loop {
            if let Some(status) = child.try_wait()? {
                return Ok(status.code());
            }
            if self.stopped.load(Ordering::Relaxed) {
                // testhost следит за vstest.console и завершается вместе с ним.
                child.kill()?;
                child.wait()?;
                return Err(io::Error::other("the tests were stopped"));
            }
            thread::sleep(Duration::from_millis(3));
        }
    }
}

/// Чем кончилась сборка.
enum Step {
    /// Файлы на месте. Второе есть, если анализаторы ещё не закончили.
    Ready(Built, Option<Verdict>),
    /// Тесты не нужны: код, с которым закончится команда.
    Over(u8),
}

enum Settled {
    Ready,
    Over(u8),
    Again,
}

fn ask(request: &Request) -> Result<Built, String> {
    let response = client::request(request).map_err(|error| error.to_string())?;
    match response.error {
        Some(error) => Err(error),
        None => serde_json::from_str(&response.output).map_err(|error| error.to_string()),
    }
}

fn summary(code: u8) -> &'static str {
    match code {
        0 => "passed",
        EXIT_TESTS_FAILED => "tests failed",
        _ => "the tests could not run",
    }
}

fn describe(built: &Built) -> String {
    let stages: Vec<_> = built
        .stages
        .iter()
        .map(|(name, time)| format!("{name} {time:.0} ms"))
        .collect();
    format!(
        "sfah: projects {}, compiled {}{}, files copied {}; {}\n",
        built.projects,
        built.compiled.len(),
        if built.compiled.is_empty() {
            String::new()
        } else {
            format!(" ({})", built.compiled.join(", "))
        },
        built.copied,
        stages.join(", ")
    )
}

/// Что профиль из `launchSettings.json` добавляет к запуску приложения с тестами.
#[derive(Debug, Default, PartialEq)]
struct Profile {
    args: Vec<String>,
    variables: BTreeMap<String, String>,
}

impl Profile {
    /// `None`: такой запуск повторит только `dotnet test`.
    fn of(directory: &Path) -> Option<Self> {
        match fs::read_to_string(directory.join("Properties/launchSettings.json")) {
            Ok(text) => Self::parse(&text, |name| env::var(name).ok()),
            Err(error) if error.kind() == io::ErrorKind::NotFound => Some(Self::default()),
            Err(_) => None,
        }
    }

    /// Берётся первый профиль, который запускает сам проект, как это делает SDK.
    fn parse(text: &str, variable: impl Fn(&str) -> Option<String>) -> Option<Self> {
        let settings: serde_json::Value = serde_json::from_str(&plain_json(text)).ok()?;
        let profiles = settings.get("profiles")?.as_object()?;
        let known = |profile: &&serde_json::Value| {
            let command = profile.get("commandName").and_then(|name| name.as_str());
            command.is_some_and(|name| ["Project", "Executable"].contains(&name))
        };
        let Some(profile) = profiles.values().find(known) else {
            return Some(Self::default());
        };
        if profile["commandName"] != "Project" {
            return None;
        }
        let variables = profile
            .get("environmentVariables")
            .and_then(|variables| variables.as_object())
            .into_iter()
            .flatten()
            .map(|(name, value)| Some((name.clone(), expand(value.as_str()?, &variable))))
            .collect::<Option<_>>()?;
        let args = profile
            .get("commandLineArgs")
            .map_or(Some(""), |args| args.as_str())?;
        // Обратную черту и одинарные кавычки SDK разбирает по своим правилам.
        (!args.contains(['\\', '\'', '%'])).then(|| Self {
            args: split(args),
            variables,
        })
    }
}

/// `%ИМЯ%` внутри значения. Неизвестное имя остаётся как есть.
fn expand(text: &str, variable: impl Fn(&str) -> Option<String>) -> String {
    let mut parts = text.split('%');
    let mut result = parts.next().unwrap_or_default().to_owned();
    let mut rest: Vec<_> = parts.collect();
    rest.reverse();
    while let Some(name) = rest.pop() {
        match variable(name).filter(|_| !rest.is_empty() && !name.is_empty()) {
            Some(value) => {
                result.push_str(&value);
                result.push_str(rest.pop().unwrap_or_default());
            }
            None => {
                result.push('%');
                result.push_str(name);
            }
        }
    }
    result
}

/// SDK разрешает в своих файлах JSON комментарии и запятую в конце списка.
fn plain_json(text: &str) -> String {
    let mut result = String::with_capacity(text.len());
    let mut rest = text.trim_start_matches('\u{feff}');
    let mut comma = None;
    while let Some(c) = rest.chars().next() {
        let length = match c {
            '"' => {
                let mut escaped = false;
                let end = rest[1..].find(|c| {
                    let is_end = c == '"' && !escaped;
                    escaped = c == '\\' && !escaped;
                    is_end
                });
                end.map_or(rest.len(), |end| end + 2)
            }
            '/' if rest.starts_with("//") => {
                rest = rest.find('\n').map_or("", |end| &rest[end..]);
                continue;
            }
            '/' if rest.starts_with("/*") => {
                rest = rest.find("*/").map_or("", |end| &rest[end + 2..]);
                continue;
            }
            c => c.len_utf8(),
        };
        if c == ',' {
            comma = Some(result.len());
        } else if !c.is_whitespace() {
            if let (Some(at), ']' | '}') = (comma, c) {
                result.remove(at);
            }
            comma = None;
        }
        result.push_str(&rest[..length]);
        rest = &rest[length..];
    }
    result
}

/// `global.json` просит `dotnet test` запускать тесты через Microsoft.Testing.Platform.
fn runs_on_platform(target: &Path) -> bool {
    target
        .ancestors()
        .skip(1)
        .map(|folder| folder.join("global.json"))
        .find(|path| path.is_file())
        .and_then(|path| fs::read_to_string(path).ok())
        .and_then(|text| serde_json::from_str::<serde_json::Value>(&plain_json(&text)).ok())
        .is_some_and(|settings| settings["test"]["runner"] == "Microsoft.Testing.Platform")
}

/// Аргументы из свойства MSBuild: пробелы разделяют, кавычки объединяют.
fn split(text: &str) -> Vec<String> {
    let (mut parts, mut current, mut quoted, mut started) =
        (Vec::new(), String::new(), false, false);
    for c in text.chars() {
        match c {
            '"' => {
                quoted = !quoted;
                started = true;
            }
            c if c.is_whitespace() && !quoted => {
                if started {
                    parts.push(std::mem::take(&mut current));
                }
                started = false;
            }
            c => {
                current.push(c);
                started = true;
            }
        }
    }
    if started {
        parts.push(current);
    }
    parts
}

#[derive(Debug, PartialEq)]
struct Counters {
    total: u64,
    failed: u64,
}

impl Counters {
    fn parse(trx: &str) -> Option<Self> {
        let counters = trx.split("<Counters ").nth(1)?.split('>').next()?;
        let number = |name: &str| -> Option<u64> {
            counters
                .split(' ')
                .find_map(|part| part.strip_prefix(name)?.strip_prefix("=\""))?
                .split('"')
                .next()?
                .parse()
                .ok()
        };
        Some(Self {
            total: number("total")?,
            failed: number("failed")? + number("error")? + number("timeout")? + number("aborted")?,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn counts_come_from_the_summary() {
        let trx = r#"<ResultSummary outcome="Failed"><Counters total="11" executed="11" passed="9" failed="2" error="0" timeout="0" aborted="0" />"#;
        assert_eq!(
            Counters::parse(trx),
            Some(Counters {
                total: 11,
                failed: 2
            })
        );
        assert_eq!(Counters::parse("<TestRun>"), None);
    }

    #[test]
    fn the_first_profile_of_the_project_is_used() {
        let text = r#"{ // comment
            "profiles": { "Web": { "commandName": "IISExpress" },
            "Run": { "commandName": "Project", "commandLineArgs": "--a \"b c\"", "applicationUrl": "http://localhost",
                "environmentVariables": { "ONE": "x%HOME%y", "TWO": "50%", /* no */ "THREE": "%NO%", }, },
            "Another": { "commandName": "Project", "commandLineArgs": "--other" } } }"#;
        let home = |name: &str| (name == "HOME").then(|| "/h".to_owned());
        let profile = Profile::parse(text, home);
        let Some(profile) = profile else {
            panic!("the profile was refused");
        };
        assert_eq!(profile.args, ["--a", "b c"]);
        let variables: Vec<_> = profile
            .variables
            .iter()
            .map(|(name, value)| format!("{name}={value}"))
            .collect();
        assert_eq!(variables, ["ONE=x/hy", "THREE=%NO%", "TWO=50%"]);
        let other = r#"{ "profiles": { "A": { "commandName": "Executable" } } }"#;
        assert_eq!(Profile::parse(other, home), None);
        let none = r#"{ "profiles": { "A": { "commandName": "Docker" } } }"#;
        assert_eq!(Profile::parse(none, home), Some(Profile::default()));
    }

    #[test]
    fn arguments_keep_quoted_spaces() {
        assert_eq!(split(r#"--a  "b c" --d="e f""#), ["--a", "b c", "--d=e f"]);
        assert!(split("  ").is_empty());
    }
}
