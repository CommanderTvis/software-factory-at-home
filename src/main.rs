//! sfah: один демон компиляции на всю машину с кэшем, общим для всех git worktree.

mod advice;
mod channel;
mod client;
mod csharp;
mod daemon;
mod link;
mod machine;
mod paths;
mod protocol;
mod queue;
mod relief;
mod report;
mod repository;

use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode};
use std::{env, io};

use clap::{Args, Parser, Subcommand};
use serde_json::json;

use advice::advise;
use csharp::{Replaced, Sdk};
use protocol::{DaemonStatus, Request, Response};
use report::Report;
use repository::Repository;

/// В коде есть ошибки, `verify` нашёл расхождение или `doctor` нашёл проблему.
const EXIT_ERRORS: u8 = 1;
/// Сам sfah не смог выполнить команду: про код ничего не известно.
const EXIT_FAILED: u8 = 2;

const TEMPLATE: &str = "{about}\n\nИспользование: {usage}\n\n{all-args}{after-help}";

#[derive(Parser)]
#[command(
    name = "sfah",
    version,
    about = "Один демон компиляции на всю машину с кэшем, общим для всех git worktree",
    help_template = TEMPLATE,
    subcommand_help_heading = "Команды",
    subcommand_value_name = "КОМАНДА",
    disable_help_subcommand = true,
    disable_help_flag = true,
    disable_version_flag = true,
    after_help = "Примеры:\n  sfah check                  проверить после правки\n  sfah check src/App/A.cs     проверить проект этого файла\n  sfah doctor                 почему dotnet build не через sfah\n\nКоды выхода: 0 чисто, 1 ошибки в коде (или проблема у doctor, расхождение у verify),\n2 не выполнил сам sfah: про код ничего не известно."
)]
struct Cli {
    #[command(subcommand)]
    command: Commands,
    /// Показать справку
    #[arg(short, long, global = true, action = clap::ArgAction::Help, help_heading = "Параметры")]
    help: Option<bool>,
    /// Показать версию
    #[arg(short = 'V', long, action = clap::ArgAction::Version, help_heading = "Параметры")]
    version: Option<bool>,
}

#[derive(Subcommand)]
enum Commands {
    /// Проверить типы, не генерируя код
    #[command(
        help_template = TEMPLATE,
        override_usage = "sfah check [ПАРАМЕТРЫ] [ПУТЬ]...",
        after_help = "Без путей проверяется решение или проект текущей папки.\nФайл или вложенная папка сужают проверку до их проекта и показывают только их диагностики;\nзависящие от этого проекта не проверяются.\n\nПримеры:\n  sfah check\n  sfah check App/Program.cs\n  sfah check Core --json\n\nКоды выхода: 0 чисто, 1 ошибки в коде, 2 проверить не удалось."
    )]
    Check(CheckArgs),
    /// Собрать стоковым csc и через sfah и сравнить результаты
    #[command(help_template = TEMPLATE, override_usage = "sfah verify [ПАРАМЕТРЫ] [ПУТЬ]", after_help = "Пример: sfah verify -c Release\n\nКоды выхода: 0 совпало, 1 расхождение, 2 сравнить не удалось.")]
    Verify(VerifyArgs),
    /// Подключить sfah вместо csc в сборках dotnet этого репозитория git
    #[command(help_template = TEMPLATE, after_help = "Действует на все worktree репозитория, нынешние и будущие. Файлы репозитория не меняются.\nОтменить: sfah unlink")]
    Link,
    /// Вернуть этому репозиторию стоковый csc
    #[command(help_template = TEMPLATE)]
    Unlink,
    /// Найти причины, по которым сборка не пойдёт через sfah
    #[command(help_template = TEMPLATE, override_usage = "sfah doctor [ПАРАМЕТРЫ]", after_help = "Пример: sfah doctor --json\n\nКоды выхода: 0 всё в порядке, 1 есть проблемы, 2 проверить не удалось.")]
    Doctor(Format),
    /// Показать воркеры, память, попадания в кэш и подключён ли репозиторий
    #[command(help_template = TEMPLATE, override_usage = "sfah status [ПАРАМЕТРЫ]", after_help = "Пример: sfah status --json")]
    Status(Format),
    /// Остановить демон и воркеры
    #[command(help_template = TEMPLATE)]
    Stop,
    /// Удалить программу, её кэш и подключения всех репозиториев
    #[command(help_template = TEMPLATE)]
    Uninstall,
    /// Скомпилировать вместо csc (вызывается из MSBuild)
    #[command(hide = true)]
    Csc {
        #[arg(trailing_var_arg = true, allow_hyphen_values = true)]
        args: Vec<OsString>,
    },
    #[command(hide = true)]
    Daemon,
    /// Ядра, память и расход процессов строками имя=значение (для scripts/machine-check.cs)
    #[command(hide = true)]
    Machine { pids: Vec<u32> },
}

#[derive(Args)]
struct Build {
    /// Конфигурация сборки, по умолчанию Debug
    #[arg(
        short,
        long,
        default_value = "Debug",
        hide_default_value = true,
        value_name = "ИМЯ",
        help_heading = "Параметры"
    )]
    configuration: String,
    /// Посчитать всё заново, минуя кэш
    #[arg(long, help_heading = "Параметры")]
    no_cache: bool,
    /// Показать время каждого проекта
    #[arg(short, long, help_heading = "Параметры")]
    verbose: bool,
}

#[derive(Args)]
struct CheckArgs {
    /// Файлы, папки, проекты или решения
    #[arg(value_name = "ПУТЬ", help_heading = "Аргументы")]
    paths: Vec<PathBuf>,
    #[command(flatten)]
    build: Build,
    #[command(flatten)]
    format: Format,
    /// Сколько диагностик показать, 0 без предела [по умолчанию 30, с --json 0]
    #[arg(long, value_name = "N", help_heading = "Параметры")]
    limit: Option<usize>,
}

#[derive(Args)]
struct VerifyArgs {
    /// Решение, проект или папка
    #[arg(value_name = "ПУТЬ", help_heading = "Аргументы")]
    path: Option<PathBuf>,
    #[command(flatten)]
    build: Build,
}

#[derive(Args, Clone, Copy)]
struct Format {
    /// Ответ в JSON
    #[arg(long, help_heading = "Параметры")]
    json: bool,
}

fn main() -> ExitCode {
    let mut args = env::args_os();
    let called_as_shim = args
        .next()
        .is_some_and(|name| Path::new(&name).file_name() == Some(link::SHIM.as_ref()));
    // Демон, запущенный из подмены, носит её имя. Приняв себя за csc, он запускал бы следующий демон без конца.
    if called_as_shim && env::var_os(client::DAEMON_MARK).is_none() {
        return compile(&args.collect::<Vec<_>>());
    }

    let command = Cli::parse().command;
    let json = match &command {
        Commands::Check(check) => check.format.json,
        Commands::Doctor(format) | Commands::Status(format) => format.json,
        _ => false,
    };
    // Что делать, если сам отказ этого не сказал.
    let fallback = match &command {
        Commands::Check(_) | Commands::Verify(_) => "dotnet build; причину назовёт sfah doctor",
        Commands::Doctor(_) => "dotnet build",
        _ => "sfah doctor",
    };
    let result = match command {
        Commands::Check(args) => check(&args),
        Commands::Verify(args) => verify(&args),
        Commands::Link => connect(),
        Commands::Unlink => disconnect(),
        Commands::Doctor(format) => doctor(format),
        Commands::Status(format) => status(format),
        Commands::Stop => stop(),
        Commands::Uninstall => uninstall(),
        Commands::Csc { args } => return compile(&args),
        Commands::Daemon => daemon::run().map(|()| ExitCode::SUCCESS),
        Commands::Machine { pids } => {
            print!("{}", machine::describe(&pids));
            Ok(ExitCode::SUCCESS)
        }
    };
    result.unwrap_or_else(|error| {
        let next = advice::next(&error).unwrap_or(fallback);
        if json {
            println!(
                "{}",
                json!({ "exitCode": EXIT_FAILED, "error": error.to_string(), "next": next })
            );
        } else {
            eprintln!("sfah: {error}\nдальше: {next}");
        }
        ExitCode::from(EXIT_FAILED)
    })
}

/// Настоящий путь от пользователя: демон и MSBuild видят пути без символических ссылок.
fn selection(cwd: &Path, path: Option<&Path>) -> io::Result<csharp::Selection> {
    let path = path.map_or_else(|| cwd.to_path_buf(), |path| cwd.join(path));
    let real = path.canonicalize().map_err(|_| {
        advise(
            format!("нет такого файла или папки: {}", path.display()),
            "назовите существующий путь или выполните команду без пути в корне репозитория",
        )
    })?;
    // На Windows canonicalize добавляет префикс \\?\, который не понимает MSBuild.
    let real = if cfg!(windows) {
        std::path::absolute(&path)?
    } else {
        real
    };
    let mut selection = csharp::select(&real).map_err(|reason| {
        advise(
            reason,
            "та же команда с путём к .slnx, .sln или .csproj, например sfah check App/App.csproj",
        )
    })?;
    // Пока пользователь не назвал путь, папка, из которой он спрашивает, ничего не сужает.
    if path == cwd {
        selection.only = None;
    }
    Ok(selection)
}

/// Выполняет `check` или `verify` одного решения или проекта.
fn run(op: &str, target: &Path, build: &Build) -> io::Result<Response> {
    let directory = target.parent().unwrap_or(target);
    let sdk = Sdk::find(directory)?;
    let worker = sdk
        .worker()
        .ok_or_else(|| advise(unsupported(&sdk), "dotnet build"))?;
    let response = client::request(&Request {
        op: op.into(),
        worker: Some(worker),
        cwd: directory.to_string_lossy().into_owned(),
        root: csharp::root(target).to_string_lossy().into_owned(),
        no_cache: build.no_cache,
        verbose: build.verbose,
        temp_dir: env::temp_dir().to_string_lossy().into_owned(),
        target: target.to_string_lossy().into_owned(),
        configuration: build.configuration.clone(),
        ..Request::default()
    })?;
    if let Some(error) = response.error {
        return Err(io::Error::other(error));
    }
    if response.cache_mismatch {
        eprintln!(
            "sfah: результат из кэша не подтвердился и заменён посчитанным заново, кэш воркера сброшен"
        );
    }
    Ok(response)
}

fn check(args: &CheckArgs) -> io::Result<ExitCode> {
    let cwd = env::current_dir()?;
    // Несколько путей одного проекта проверяются один раз.
    let mut targets: Vec<(PathBuf, Option<Vec<PathBuf>>)> = Vec::new();
    let paths: Vec<Option<&Path>> = if args.paths.is_empty() {
        vec![None]
    } else {
        args.paths.iter().map(|path| Some(path.as_path())).collect()
    };
    for path in paths {
        let found = selection(&cwd, path)?;
        let index = targets
            .iter()
            .position(|(target, _)| *target == found.target)
            .unwrap_or_else(|| {
                targets.push((found.target.clone(), Some(Vec::new())));
                targets.len() - 1
            });
        match (found.only, &mut targets[index].1) {
            (Some(path), Some(only)) => only.push(path),
            (None, only) => *only = None,
            _ => {}
        }
    }

    let mut report = Report::default();
    let (mut projects, mut cached, mut milliseconds) = (0, 0, 0.0);
    let mut failed = false;
    let mut checked = Vec::new();
    let mut narrowed = Vec::new();
    for (target, only) in &targets {
        let response = run("check", target, &args.build)?;
        let only = only.as_deref().unwrap_or_default();
        report.add(&response.output, only, &cwd, &csharp::root(target));
        failed |= response.exit_code != 0;
        projects += response.projects;
        cached += response.cached_projects;
        milliseconds += response.milliseconds;
        let name =
            |path: &Path| report::relative(&path.to_string_lossy(), &cwd, &csharp::root(target));
        checked.push(name(target));
        narrowed.extend(only.iter().map(|path| name(path)));
    }
    report.sort();

    let (errors, warnings) = report.counts();
    // Отказ без ошибок в коде значит, что проверка не состоялась, а не что код чист или неверен.
    // Ноль проверенных проектов тоже не «чисто».
    let code = if report.has_code_errors() {
        EXIT_ERRORS
    } else if failed || errors > 0 || projects == 0 {
        EXIT_FAILED
    } else {
        0
    };
    let hint = report.not_restored().then(|| {
        let restore: Vec<_> = checked
            .iter()
            .map(|t| format!("dotnet restore {}", quoted(t)))
            .collect();
        format!(
            "пакеты NuGet не восстановлены, выполните: {} && sfah check --no-cache",
            restore.join(" && ")
        )
    });
    let hint = hint.or_else(|| {
        (code == EXIT_FAILED)
            .then(|| "дальше: sfah check --no-cache, а если не поможет, dotnet build".to_owned())
    });

    if args.format.json {
        let (diagnostics, omitted) = report.first(args.limit.unwrap_or(0));
        println!(
            "{}",
            json!({
                "exitCode": code,
                "checked": checked,
                "only": narrowed,
                "errors": errors,
                "warnings": warnings,
                "diagnostics": diagnostics,
                "omitted": omitted,
                "outside": { "errors": report.outside.0, "warnings": report.outside.1 },
                "notes": report.notes,
                "hint": hint,
                "projects": projects,
                "cachedProjects": cached,
                "milliseconds": milliseconds,
            })
        );
        return Ok(ExitCode::from(code));
    }

    print!("{}", report.text(args.limit.unwrap_or(report::LIMIT)));
    if let Some(hint) = hint {
        println!("{hint}");
    }
    let mut summary = String::from(match code {
        0 => "ошибок нет",
        EXIT_ERRORS => "есть ошибки",
        _ => "не проверено",
    });
    if errors + warnings > 0 {
        summary.push_str(&format!(": ошибок {errors}, предупреждений {warnings}"));
    }
    summary.push_str(&format!("; проверено {}", checked.join(", ")));
    if !narrowed.is_empty() {
        summary.push_str(&format!(" (показано только {})", narrowed.join(", ")));
    }
    if projects > 0 {
        summary.push_str(&format!(
            "; проектов {projects}, из кэша {cached}, {:.1} с",
            milliseconds / 1000.0
        ));
    }
    println!("{summary}");
    Ok(ExitCode::from(code))
}

fn quoted(path: &str) -> String {
    if path.contains(' ') {
        format!("\"{path}\"")
    } else {
        path.to_owned()
    }
}

fn verify(args: &VerifyArgs) -> io::Result<ExitCode> {
    let cwd = env::current_dir()?;
    let target = selection(&cwd, args.path.as_deref())?.target;
    let response = run("verify", &target, &args.build)?;
    let root = csharp::root(&target);
    print!("{}", report::relative(&response.output, &cwd, &root));
    let (code, outcome) = match response.exit_code {
        0 => (0, "расхождений со стоковым csc нет"),
        1 if response.projects > 0 => (EXIT_ERRORS, "есть расхождения со стоковым csc"),
        _ => (EXIT_FAILED, "не выполнено"),
    };
    println!(
        "{outcome}; проверено {}; проектов {}, {:.1} с",
        report::relative(&target.to_string_lossy(), &cwd, &root),
        response.projects,
        response.milliseconds / 1000.0
    );
    match code {
        EXIT_ERRORS => println!(
            "дальше: собрать стоковым компилятором, dotnet build -p:SfahDisabled=true, и сообщить о расхождении"
        ),
        EXIT_FAILED => println!("дальше: dotnet build"),
        _ => {}
    }
    Ok(ExitCode::from(code))
}

fn exit_code(code: i32) -> ExitCode {
    ExitCode::from(u8::try_from(code).unwrap_or(1))
}

fn unsupported(sdk: &Sdk) -> String {
    format!(
        "нет воркера для .NET SDK {}: сборки идут через стоковый csc, sfah check недоступен",
        sdk.version
    )
}

/// Подмена csc. Если демон не может выполнить запрос, запускается стоковый компилятор и сборка проходит.
fn compile(args: &[OsString]) -> ExitCode {
    // На Windows подмена — копия, и после обновления sfah она осталась прежней версии. Работу делает новая.
    if let Some(program) = paths::newer_program()
        && let Ok(status) = Command::new(program).arg("csc").args(args).status()
    {
        return exit_code(status.code().unwrap_or(1));
    }
    let Some(replaced) = Replaced::from_env() else {
        eprintln!(
            "sfah: не задана SFAH_SDK_DIR, подмена вызывается только из MSBuild после sfah link"
        );
        return ExitCode::from(EXIT_FAILED);
    };
    match compile_in_daemon(&replaced, args) {
        Some(response) => {
            print!("{}", response.output);
            exit_code(response.exit_code)
        }
        None => match replaced.stock(args).status() {
            Ok(status) => exit_code(status.code().unwrap_or(1)),
            Err(error) => {
                eprintln!("sfah: стоковый csc не запустился: {error}");
                ExitCode::FAILURE
            }
        },
    }
}

fn compile_in_daemon(replaced: &Replaced, args: &[OsString]) -> Option<Response> {
    let cwd = env::current_dir().ok()?;
    let request = Request {
        op: "compile".into(),
        worker: Some(replaced.sdk.worker()?),
        args: args
            .iter()
            .map(|arg| arg.to_str().map(str::to_owned))
            .collect::<Option<_>>()?,
        root: paths::worktree_root(&cwd).to_str()?.to_owned(),
        cwd: cwd.to_str()?.to_owned(),
        temp_dir: env::temp_dir().to_str()?.to_owned(),
        lib_dir: env::var("LIB").ok(),
        ..Request::default()
    };
    client::compile(&request)
        .ok()
        .filter(|response| response.error.is_none())
}

/// Репозиторий текущей папки. Подключить папку вне git нельзя: нечем ограничить действие подключения.
fn repository() -> io::Result<Repository> {
    let cwd = env::current_dir()?;
    Repository::find(&cwd).ok_or_else(|| {
        advise(
            format!(
                "{} не в репозитории git, а подключается только репозиторий",
                cwd.display()
            ),
            "sfah check работает и здесь, dotnet build берёт стоковый csc",
        )
    })
}

fn connect() -> io::Result<ExitCode> {
    let repository = repository()?;
    let sdk = Sdk::find(&env::current_dir()?)?;
    let change = link::link(&sdk, &repository)?;
    println!(
        "{}\nрепозиторий: {} (со всеми worktree)\nфайл импорта: {}\nотменить: sfah unlink",
        if change.changed {
            "dotnet build в этом репозитории теперь компилирует C# через sfah"
        } else {
            "репозиторий уже подключён, ничего не изменено"
        },
        change.repository.display(),
        change.targets.display(),
    );
    if sdk.worker().is_none() {
        println!("внимание: {}; подробности: sfah doctor", unsupported(&sdk));
    }
    Ok(ExitCode::SUCCESS)
}

fn disconnect() -> io::Result<ExitCode> {
    let cwd = env::current_dir()?;
    let change = link::unlink(|| Sdk::find(&cwd), &repository()?)?;
    println!(
        "{}: {}",
        if change.changed {
            "dotnet build в этом репозитории снова использует стоковый csc"
        } else {
            "репозиторий не был подключён"
        },
        change.repository.display()
    );
    if change.linked > 0 {
        println!("другие репозитории остались подключены: {}", change.linked);
    } else if change.changed {
        println!(
            "подключённых репозиториев больше нет, удалён {}",
            change.targets.display()
        );
    }
    Ok(ExitCode::SUCCESS)
}

fn uninstall() -> io::Result<ExitCode> {
    let request = Request {
        op: "stop".into(),
        ..Request::default()
    };
    // Молчащий демон не мешает: он завершится сам, когда не найдёт своей программы.
    let _ = client::request_running(&request);
    let (removed, left) = link::uninstall(|| Sdk::find(&env::current_dir()?))?;
    println!("sfah удалён, dotnet build везде использует стоковый csc");
    for path in removed {
        println!("удалено: {}", path.display());
    }
    if let Some(left) = left {
        println!("осталось: {left}");
    }
    Ok(ExitCode::SUCCESS)
}

fn doctor(format: Format) -> io::Result<ExitCode> {
    let findings = link::doctor(&env::current_dir()?)?;
    let problems = findings.iter().filter(|f| !f.ok).count();
    let code = if problems > 0 { EXIT_ERRORS } else { 0 };
    if format.json {
        println!("{}", json!({ "exitCode": code, "findings": findings }));
    } else {
        if problems > 0 {
            println!("dotnet build здесь не идёт через sfah или идёт не весь, причин: {problems}");
        } else {
            println!("dotnet build компилирует через sfah");
        }
        for finding in &findings {
            let mark = if finding.ok {
                "ок"
            } else {
                "проблема"
            };
            println!("{mark}: {}", finding.text);
            if let Some(fix) = &finding.fix {
                println!("  исправить: {fix}");
            }
        }
    }
    Ok(ExitCode::from(code))
}

fn status(format: Format) -> io::Result<ExitCode> {
    let request = Request {
        op: "status".into(),
        ..Request::default()
    };
    let response = client::request_running(&request)?;
    let running = response.is_some();
    let daemon = response.and_then(|response| response.daemon);
    let repository = env::current_dir()
        .ok()
        .and_then(|cwd| Repository::find(&cwd))
        .map(|repository| (link::linked(&repository), repository.git));
    if format.json {
        let repository = repository.map(|(linked, git)| json!({ "git": git, "linked": linked }));
        println!(
            "{}",
            json!({ "running": running, "daemon": daemon, "repository": repository })
        );
    } else {
        match daemon {
            Some(daemon) => print!("{}", describe(&daemon)),
            None if running => println!("демон работает, но не сообщил своё состояние"),
            None => println!("демон не запущен: он поднимется сам при sfah check или сборке"),
        }
        match repository {
            Some((true, git)) => println!("репозиторий {} подключён", git.display()),
            Some((false, git)) => println!(
                "репозиторий {} не подключён, dotnet build идёт через стоковый csc; подключить: sfah link",
                git.display()
            ),
            None => println!("папка не в репозитории git, dotnet build идёт через стоковый csc"),
        }
    }
    Ok(ExitCode::SUCCESS)
}

/// Состояние одним взглядом. Чего демон или воркер не сообщил, то не показывается.
fn describe(daemon: &DaemonStatus) -> String {
    let megabytes = |bytes: u64| bytes >> 20;
    let used: u64 = daemon
        .workers
        .iter()
        .map(|w| w.stats.working_set_bytes)
        .sum();
    let mut text = String::from("демон работает");
    if daemon.pid > 0 {
        text.push_str(&format!(", pid {}", daemon.pid));
    }
    if used > 0 && daemon.memory_budget > 0 {
        text.push_str(&format!(
            "; память {} из {} МБ ({}%)",
            megabytes(used),
            megabytes(daemon.memory_budget),
            used * 100 / daemon.memory_budget
        ));
    } else if daemon.memory_budget > 0 {
        text.push_str(&format!(
            "; бюджет памяти {} МБ",
            megabytes(daemon.memory_budget)
        ));
    }
    text.push('\n');
    match daemon.memory_pressure.as_str() {
        "warning" => text.push_str("система просит память: свободные воркеры отдают кэш\n"),
        "critical" => text.push_str(
            "памяти в системе почти нет: запросы идут по одному, свободные воркеры остановлены\n",
        ),
        _ if daemon.over_budget => text.push_str("память выше бюджета: новые запросы ждут\n"),
        _ => {}
    }
    if daemon.running + daemon.queued > 0 {
        text.push_str(&format!(
            "очередь: выполняется {}, ждёт {} (из них проверок {})\n",
            daemon.running, daemon.queued, daemon.queued_checks
        ));
    }
    if daemon.workers.is_empty() {
        text.push_str("воркеров нет: запустятся при первой проверке\n");
    }
    for worker in &daemon.workers {
        let stats = &worker.stats;
        let state = match worker.active {
            0 => "свободен".to_owned(),
            n => format!("запросов в работе: {n}"),
        };
        text.push_str(&format!("{}: pid {}, {state}", worker.id, worker.pid));
        if stats.working_set_bytes > 0 {
            text.push_str(&format!(", {} МБ", megabytes(stats.working_set_bytes)));
        }
        text.push('\n');
        let caches: Vec<_> = [
            ("результаты", stats.result_hits, stats.result_misses),
            ("деревья", stats.tree_hits, stats.tree_misses),
            ("метаданные", stats.metadata_hits, stats.metadata_misses),
        ]
        .into_iter()
        .filter(|(_, hits, misses)| hits + misses > 0)
        .map(|(name, hits, misses)| {
            format!(
                "{name} {}% из {}",
                hits * 100 / (hits + misses),
                hits + misses
            )
        })
        .collect();
        if !caches.is_empty() {
            text.push_str(&format!("  из кэша: {}\n", caches.join(", ")));
        }
        if stats.root_checks + stats.full_checks.values().sum::<u64>() > 0 {
            text.push_str(&format!(
                "  корней {}, проверяются по ним проектов: {}\n  проверок по корню {}",
                stats.roots, stats.root_users, stats.root_checks
            ));
            for (reason, count) in &stats.full_checks {
                text.push_str(&format!("; целиком {count}: {reason}"));
            }
            text.push('\n');
        }
        if stats.mismatches > 0 {
            text.push_str(&format!(
                "  расхождений с кэшем {}, дальше: sfah verify\n",
                stats.mismatches
            ));
        }
    }
    for tree in &daemon.worktrees {
        text.push_str(&format!("{}: запросов {}", tree.root, tree.requests));
        if tree.projects > 0 {
            text.push_str(&format!(
                ", проектов из кэша {} из {}",
                tree.cached_projects, tree.projects
            ));
        }
        if tree.running + tree.queued > 0 {
            text.push_str(&format!(
                ", выполняется {}, ждёт {}",
                tree.running, tree.queued
            ));
        }
        text.push('\n');
    }
    text
}

fn stop() -> io::Result<ExitCode> {
    let request = Request {
        op: "stop".into(),
        ..Request::default()
    };
    let stopped = client::request_running(&request)?.is_some();
    println!(
        "{}",
        if stopped {
            "демон остановлен"
        } else {
            "демон не запущен"
        }
    );
    Ok(ExitCode::SUCCESS)
}
