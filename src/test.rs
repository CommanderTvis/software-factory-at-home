//! `sfah test`: правка, сборка без MSBuild, тесты.
//!
//! Работу делает отдельный процесс (`job.rs`), а команда показывает его вывод. У инструментов агента есть свой предел времени, а у кэша
//! запросов языковой модели — свой. Поэтому команда отвечает чуть раньше предела, работа продолжается, и такая же команда её подхватывает.

use std::env;
use std::fs::{self, File};
use std::io::{self, Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode, Stdio};
use std::thread::sleep;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use clap::Args;
use serde::{Deserialize, Serialize};

use crate::advice::advise;
use crate::{csharp, paths};

/// Тесты нашли ошибку.
pub const EXIT_TESTS_FAILED: u8 = 3;
/// Предел времени вышел, работа продолжается.
pub const EXIT_RUNNING: u8 = 4;

/// Bash в Claude Code по умолчанию прерывает команду через две минуты.
const TOOL_TIMEOUT: u64 = 120;
/// Кэш запросов модели живёт пять минут. Больше четырёх команда не ждёт, даже если инструмент разрешает.
const LONGEST: u64 = 240;
/// Запас на то, чтобы ответ успел дойти.
const MARGIN: u64 = 10;
/// Сколько работа идёт без единого клиента.
const ABANDONED: Duration = Duration::from_secs(600);

#[derive(Args, Clone, Debug, Default, Serialize, Deserialize)]
pub struct TestArgs {
    /// Test project, solution, folder or a file of the project
    #[arg(value_name = "PATH", help_heading = "Arguments")]
    pub path: Option<PathBuf>,
    /// Run only the tests that match, in the syntax of dotnet test
    #[arg(long, value_name = "EXPRESSION", help_heading = "Options")]
    pub filter: Option<String>,
    /// Build configuration, Debug by default
    #[arg(
        short,
        long,
        default_value = "Debug",
        hide_default_value = true,
        value_name = "NAME",
        help_heading = "Options"
    )]
    pub configuration: String,
    /// Run the tests of one target framework
    #[arg(short, long, value_name = "TFM", help_heading = "Options")]
    pub framework: Option<String>,
    /// Set an MSBuild property for the build
    #[arg(
        short,
        long = "property",
        value_name = "NAME=VALUE",
        help_heading = "Options"
    )]
    pub property: Vec<String>,
    /// Test logger, as in dotnet test
    #[arg(short, long, value_name = "LOGGER", help_heading = "Options")]
    pub logger: Vec<String>,
    /// Settings file for the test run
    #[arg(short, long, value_name = "FILE", help_heading = "Options")]
    pub settings: Option<PathBuf>,
    /// Folder for the results of loggers
    #[arg(long, value_name = "FOLDER", help_heading = "Options")]
    pub results_directory: Option<PathBuf>,
    /// List the tests instead of running them
    #[arg(short = 't', long, help_heading = "Options")]
    pub list_tests: bool,
    /// Answer after this many seconds even if the work goes on [default 110, or 10 less than BASH_DEFAULT_TIMEOUT_MS, at most 240]
    #[arg(long, value_name = "SECONDS", help_heading = "Options")]
    pub deadline: Option<u64>,
    /// Build with dotnet build
    #[arg(long, help_heading = "Options")]
    pub no_cache: bool,
    /// Show what was built and the time of each stage
    #[arg(short, long, help_heading = "Options")]
    pub verbose: bool,
    /// Arguments for the test runner
    #[arg(last = true, value_name = "ARGS", help_heading = "Arguments")]
    pub rest: Vec<String>,
}

/// Задание для отдельного процесса.
#[derive(Serialize, Deserialize)]
pub struct Task {
    pub args: TestArgs,
    pub target: PathBuf,
    pub root: PathBuf,
    pub cwd: PathBuf,
}

/// Чем кончилась работа. Появляется последним.
#[derive(Serialize, Deserialize)]
pub struct Outcome {
    pub code: u8,
}

/// Что известно о начатой работе.
#[derive(Default, Serialize, Deserialize)]
pub struct Started {
    pub pid: u32,
    /// Состояние исходников перед началом. Пустое: сравнивать не с чем, и работу подхватывать нельзя.
    pub stamp: String,
    /// Окружение, с которым запущены тесты: с другим ответ мог бы быть другим.
    #[serde(default)]
    pub environment: String,
}

/// Файлы одной работы.
pub struct Job(pub PathBuf);

impl Job {
    pub fn task(&self) -> PathBuf {
        self.0.join("task.json")
    }
    pub fn started(&self) -> PathBuf {
        self.0.join("started.json")
    }
    pub fn output(&self) -> PathBuf {
        self.0.join("output.log")
    }
    pub fn stage(&self) -> PathBuf {
        self.0.join("stage")
    }
    pub fn outcome(&self) -> PathBuf {
        self.0.join("outcome.json")
    }
    /// Клиент обновляет этот файл, пока ждёт.
    fn client(&self) -> PathBuf {
        self.0.join("client")
    }
    /// Сколько байт вывода уже показано.
    fn shown(&self) -> PathBuf {
        self.0.join("shown")
    }

    fn read<T: for<'a> Deserialize<'a>>(path: &Path) -> Option<T> {
        serde_json::from_slice(&fs::read(path).ok()?).ok()
    }

    /// Файл появляется сразу целиком.
    pub fn write(path: &Path, content: &[u8]) -> io::Result<()> {
        let partial = path.with_extension("partial");
        fs::write(&partial, content)?;
        fs::rename(partial, path)
    }

    /// Идёт ли работа. Замок держит стандартный ввод её процесса, поэтому номер процесса, доставшийся другому, никого не обманет.
    fn is_running(&self) -> bool {
        File::open(self.lock()).is_ok_and(|file| {
            matches!(
                file.try_lock_shared(),
                Err(std::fs::TryLockError::WouldBlock)
            )
        })
    }
    fn lock(&self) -> PathBuf {
        self.0.join("lock")
    }

    pub fn is_abandoned(&self) -> bool {
        fs::metadata(self.client())
            .and_then(|metadata| metadata.modified())
            .is_ok_and(|time| time.elapsed().is_ok_and(|age| age > ABANDONED))
    }
}

/// Окружение процесса без того, что меняется от вызова к вызову и до тестов не доходит.
pub fn environment() -> String {
    const PASSING: [&str; 8] = [
        "_",
        "PWD",
        "OLDPWD",
        "SHLVL",
        "TRACEPARENT",
        "SFAH_TEST_DEADLINE",
        "BASH_DEFAULT_TIMEOUT_MS",
        "BASH_MAX_TIMEOUT_MS",
    ];
    let mut pairs: Vec<_> = env::vars_os()
        .filter(|(name, _)| !PASSING.iter().any(|passing| name == passing))
        .map(|(name, value)| format!("{}={}", name.to_string_lossy(), value.to_string_lossy()))
        .collect();
    pairs.sort_unstable();
    paths::digest(&[&pairs.join("\0")])
}

/// Состояние исходников worktree: имена, размеры и время записи всего, что видит git.
pub fn stamp(root: &Path) -> String {
    let Ok(listed) = Command::new("git")
        .args(["ls-files", "-z", "-co", "--exclude-standard"])
        .current_dir(root)
        .stderr(Stdio::null())
        .output()
    else {
        return String::new();
    };
    if !listed.status.success() {
        return String::new();
    }
    let head = Command::new("git")
        .args(["rev-parse", "HEAD"])
        .current_dir(root)
        .stderr(Stdio::null())
        .output()
        .map(|output| String::from_utf8_lossy(&output.stdout).into_owned())
        .unwrap_or_default();
    let mut names: Vec<_> = listed.stdout.split(|byte| *byte == 0).collect();
    names.sort_unstable();
    names.dedup();
    let mut text = head;
    for name in names {
        let name = String::from_utf8_lossy(name);
        let state = fs::symlink_metadata(root.join(name.as_ref())).ok();
        let time = state
            .as_ref()
            .and_then(|state| state.modified().ok())
            .and_then(|time| time.duration_since(UNIX_EPOCH).ok())
            .map_or(0, |time| time.as_nanos());
        text.push_str(&format!(
            "{name}\t{time}\t{}\n",
            state.map_or(0, |state| state.len())
        ));
    }
    paths::digest(&[&text])
}

fn deadline(args: &TestArgs) -> Duration {
    let from_env = |name: &str| env::var(name).ok().and_then(|value| value.parse().ok());
    let seconds = args
        .deadline
        .or_else(|| from_env("SFAH_TEST_DEADLINE"))
        .unwrap_or_else(|| {
            let tool = from_env("BASH_DEFAULT_TIMEOUT_MS").map_or(TOOL_TIMEOUT, |ms| ms / 1000);
            tool.saturating_sub(MARGIN).clamp(5, LONGEST)
        });
    Duration::from_secs(seconds)
}

pub fn run(args: &TestArgs, selected: &csharp::Selection) -> io::Result<ExitCode> {
    let began = Instant::now();
    let deadline = deadline(args);
    let cwd = env::current_dir()?;
    let task = Task {
        args: args.clone(),
        target: selected.target.clone(),
        root: csharp::root(&selected.target),
        cwd: cwd.clone(),
    };
    let tests = paths::home()?.join("tests");
    // Предел и подробность вывода работу не меняют.
    let same = TestArgs {
        deadline: None,
        verbose: false,
        path: None,
        ..args.clone()
    };
    let key = paths::digest(&[
        &task.target.to_string_lossy(),
        &cwd.to_string_lossy(),
        &serde_json::to_string(&same)?,
    ]);
    let job = Job(tests.join(key));
    if let Some(notice) = resume(&job, &task.root) {
        println!("{notice}");
    } else {
        sweep(&tests);
        start(&job, &task)?;
    }
    follow(&job, &task, began, deadline)
}

/// Продолжает прежнюю работу: она ещё идёт или её ответ не показан, а исходники и окружение с её начала те же. Возвращает строку о том, когда
/// шли тесты: прежний ответ не должен выглядеть новым.
fn resume(job: &Job, root: &Path) -> Option<String> {
    let started = Job::read::<Started>(&job.started())?;
    // Ответ, который уже показан целиком, второй раз не повторяется: повтор команды — новый запуск тестов.
    let is_shown = job.0.join("answered").exists();
    let is_running = job.is_running();
    let is_useful = !is_shown
        && !started.stamp.is_empty()
        && started.environment == environment()
        && started.stamp == stamp(root);
    let age = |path: PathBuf| {
        let time = fs::metadata(path).and_then(|metadata| metadata.modified());
        time.ok().and_then(|time| time.elapsed().ok())
    };
    // Работа могла закончиться после проверки выше: решает её итог, а не замок.
    if is_useful && let Some(ended) = age(job.outcome()) {
        // База данных, сеть и часы за это время могли измениться.
        return (ended < ABANDONED).then(|| {
            format!(
                "sfah: the tests did not run again. This is the unseen answer of the run that an earlier command started; it ended {} s ago",
                ended.as_secs()
            )
        });
    }
    if is_useful && is_running {
        return Some(format!(
            "sfah: picked up the run that an earlier command started {} s ago; it is still going",
            age(job.started()).unwrap_or_default().as_secs()
        ));
    }
    if is_running {
        stop(job, started.pid);
    }
    None
}

/// Работы, которые давно никому не нужны.
fn sweep(tests: &Path) {
    let Ok(entries) = fs::read_dir(tests) else {
        return;
    };
    for entry in entries.flatten() {
        let old = entry
            .metadata()
            .and_then(|metadata| metadata.modified())
            .is_ok_and(|time| time.elapsed().is_ok_and(|age| age > ABANDONED * 6));
        if old && !Job(entry.path()).is_running() {
            let _ = fs::remove_dir_all(entry.path());
        }
    }
}

fn start(job: &Job, task: &Task) -> io::Result<()> {
    let _ = fs::remove_dir_all(&job.0);
    paths::private_dir(&job.0)?;
    fs::write(job.client(), "")?;
    fs::write(job.output(), "")?;
    fs::write(job.task(), serde_json::to_vec(task)?)?;
    let lock = File::create(job.lock())?;
    lock.lock()?;
    let mut command = Command::new(paths::program()?);
    command
        .arg("test-job")
        .arg(&job.0)
        .current_dir(&task.cwd)
        .stdin(lock)
        .stdout(Stdio::null())
        .stderr(File::create(job.0.join("stderr.log"))?);
    // Работа переживает команду, поэтому сигналы терминала и инструмента агента до неё не доходят.
    #[cfg(unix)]
    {
        use std::os::unix::process::CommandExt;
        command.process_group(0);
    }
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        use windows_sys::Win32::System::Threading::{CREATE_NEW_PROCESS_GROUP, CREATE_NO_WINDOW};
        command.creation_flags(CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP);
    }
    let child = command.spawn()?;
    // Пока процесс сам не записал о себе больше, его уже можно остановить.
    let started = Started {
        pid: child.id(),
        ..Started::default()
    };
    if !job.started().exists() {
        Job::write(&job.started(), &serde_json::to_vec(&started)?)?;
    }
    Ok(())
}

fn follow(job: &Job, task: &Task, began: Instant, deadline: Duration) -> io::Result<ExitCode> {
    let mut shown: u64 = fs::read_to_string(job.shown())
        .ok()
        .and_then(|text| text.trim().parse().ok())
        .unwrap_or(0);
    let mut output = File::open(job.output())?;
    let mut touched = Instant::now();
    let mut lost = false;
    loop {
        let outcome = Job::read::<Outcome>(&job.outcome());
        output.seek(SeekFrom::Start(shown))?;
        let mut text = Vec::new();
        output.read_to_end(&mut text)?;
        if !text.is_empty() {
            let mut stdout = io::stdout().lock();
            stdout.write_all(&text)?;
            stdout.flush()?;
            shown += text.len() as u64;
            let _ = fs::write(job.shown(), shown.to_string());
        }
        if let Some(outcome) = outcome {
            let _ = fs::write(job.0.join("answered"), "");
            return Ok(ExitCode::from(outcome.code));
        }
        if lost {
            let errors = fs::read_to_string(job.0.join("stderr.log")).unwrap_or_default();
            let _ = fs::write(job.0.join("answered"), "");
            return Err(advise(
                format!("the test run stopped without an answer {}", errors.trim()),
                "sfah test again, and if that does not help, dotnet test",
            ));
        }
        // Итог мог появиться между двумя проверками, поэтому решает следующий круг.
        lost = !job.is_running();
        if began.elapsed() >= deadline {
            count_deadline(task);
            let stage = fs::read_to_string(job.stage()).unwrap_or_default();
            println!(
                "sfah: still running after {} s, now: {}. This is not a result.\nnext: run the same command again, it picks this run up as long as no file changes",
                deadline.as_secs(),
                if stage.is_empty() { "starting" } else { &stage }
            );
            return Ok(ExitCode::from(EXIT_RUNNING));
        }
        if touched.elapsed() > Duration::from_secs(1) {
            touched = Instant::now();
            let _ = fs::write(job.client(), "");
        }
        sleep(Duration::from_millis(5));
    }
}

/// Возвраты по пределу считаются: каждый из них — недостаток, а не ответ.
fn count_deadline(task: &Task) {
    note("deadline", &task.root, "the work did not end in time");
}

/// Строка в `logs/tests.tsv`: время, что случилось, где и почему.
pub fn note(what: &str, root: &Path, why: &str) {
    let write = || -> io::Result<()> {
        let logs = paths::home()?.join("logs");
        paths::private_dir(&logs)?;
        let seconds = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map_or(0, |time| time.as_secs());
        let why = why.replace(['\t', '\n', '\r'], " ");
        writeln!(
            File::options()
                .create(true)
                .append(true)
                .open(logs.join("tests.tsv"))?,
            "{seconds}\t{what}\t{}\t{why}",
            root.display()
        )
    };
    // Счёт нужен людям, а не тестам: без него ответ тот же.
    let _ = write();
}

/// Сколько раз `sfah test` ответил, собрал сам, отдал сборку MSBuild и не успел, и самые частые причины.
pub fn describe() -> String {
    let Ok(text) = paths::home().and_then(|home| fs::read_to_string(home.join("logs/tests.tsv")))
    else {
        return String::new();
    };
    let mut counts = std::collections::BTreeMap::<&str, usize>::new();
    let mut reasons = std::collections::HashMap::<&str, usize>::new();
    for parts in text
        .lines()
        .map(|line| line.split('\t').collect::<Vec<_>>())
    {
        if let [_, what, _, why] = parts[..] {
            *counts.entry(what).or_default() += 1;
            if what == "handed over" {
                *reasons.entry(why).or_default() += 1;
            }
        }
    }
    if counts.is_empty() {
        return String::new();
    }
    let total = |what: &str| counts.get(what).copied().unwrap_or(0);
    let mut lines = format!(
        "sfah test: built without MSBuild {}, handed over to dotnet build {}, returned at the deadline {}\n",
        total("built"),
        total("handed over"),
        total("deadline")
    );
    let mut reasons: Vec<_> = reasons.into_iter().collect();
    reasons.sort_by(|a, b| b.1.cmp(&a.1).then(a.0.cmp(b.0)));
    for (why, count) in reasons.into_iter().take(5) {
        lines.push_str(&format!("  handed over {count}: {why}\n"));
    }
    lines
}

/// Останавливает работу вместе со всем, что она запустила.
fn stop(job: &Job, pid: u32) {
    #[cfg(unix)]
    if let Ok(pid) = i32::try_from(pid)
        && pid > 1
    {
        // SAFETY: замок держит процесс этой работы, значит, номер принадлежит ей, а группу завела она сама.
        unsafe { libc::kill(-pid, libc::SIGKILL) };
    }
    #[cfg(windows)]
    let _ = Command::new("taskkill")
        .args(["/T", "/F", "/PID", &pid.to_string()])
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .status();
    let began = Instant::now();
    while job.is_running() && began.elapsed() < Duration::from_secs(10) {
        sleep(Duration::from_millis(5));
    }
}
