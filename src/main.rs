//! sfah: один демон компиляции на всю машину с кэшем, общим для всех git worktree.

mod client;
mod csharp;
mod daemon;
mod link;
mod paths;
mod protocol;
mod queue;

use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::process::ExitCode;
use std::{env, io};

use clap::{Args, Parser, Subcommand};

use csharp::{Replaced, Sdk};
use protocol::{Request, Response};

/// Запрос не выполнен: нет воркера для этого SDK, демон не запустился и тому подобное.
const EXIT_UNAVAILABLE: u8 = 3;

#[derive(Parser)]
#[command(
    name = "sfah",
    version,
    about = "Один демон компиляции на всю машину с кэшем, общим для всех git worktree"
)]
struct Cli {
    #[command(subcommand)]
    command: Commands,
}

#[derive(Subcommand)]
enum Commands {
    /// Проверить типы, не генерируя код
    Check(Target),
    /// Собрать стоковым csc и через sfah и сравнить результаты
    Verify(Target),
    /// Подключить sfah вместо csc в сборках dotnet этого пользователя
    Link,
    /// Вернуть стоковый csc
    Unlink,
    /// Показать, готов ли sfah работать с проектом в текущей папке
    Doctor,
    /// Показать воркеры, память и попадания в кэш
    Status,
    /// Остановить демон и воркеры
    Stop,
    /// Скомпилировать вместо csc (вызывается из MSBuild)
    #[command(hide = true)]
    Csc {
        #[arg(trailing_var_arg = true, allow_hyphen_values = true)]
        args: Vec<OsString>,
    },
    #[command(hide = true)]
    Daemon,
}

#[derive(Args)]
struct Target {
    /// Решение, проект или папка. По умолчанию ближайшее решение или проект от текущей папки вверх
    path: Option<PathBuf>,
    /// Конфигурация сборки
    #[arg(short, long, default_value = "Debug")]
    configuration: String,
    /// Посчитать всё заново, минуя кэш
    #[arg(long)]
    no_cache: bool,
    /// Показать время каждого проекта
    #[arg(short, long)]
    verbose: bool,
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

    let result = match Cli::parse().command {
        Commands::Check(target) => solution("check", &target),
        Commands::Verify(target) => solution("verify", &target),
        Commands::Link => connect(),
        Commands::Unlink => disconnect(),
        Commands::Doctor => doctor(),
        Commands::Status => status(),
        Commands::Stop => stop(),
        Commands::Csc { args } => return compile(&args),
        Commands::Daemon => daemon::run().map(|()| ExitCode::SUCCESS),
    };
    result.unwrap_or_else(|error| {
        eprintln!("sfah: {error}");
        ExitCode::from(EXIT_UNAVAILABLE)
    })
}

fn solution(op: &str, target: &Target) -> io::Result<ExitCode> {
    let cwd = env::current_dir()?;
    let path = target
        .path
        .as_ref()
        .map_or_else(|| cwd.clone(), |path| cwd.join(path));
    let directory = if path.is_file() {
        path.parent().unwrap_or(&cwd)
    } else {
        &path
    };
    let sdk = Sdk::find(directory)?;
    let worker = sdk
        .worker()
        .ok_or_else(|| io::Error::other(unsupported(&sdk)))?;
    let response = client::request(&Request {
        op: op.into(),
        worker: Some(worker),
        cwd: directory.to_string_lossy().into_owned(),
        root: paths::worktree_root(directory)
            .to_string_lossy()
            .into_owned(),
        no_cache: target.no_cache,
        verbose: target.verbose,
        temp_dir: env::temp_dir().to_string_lossy().into_owned(),
        target: path.to_string_lossy().into_owned(),
        configuration: target.configuration.clone(),
        ..Request::default()
    })?;
    if let Some(error) = response.error {
        return Err(io::Error::other(error));
    }

    print!("{}", response.output);
    let outcome = match (op, response.exit_code) {
        ("check", 0) => "ошибок нет",
        ("check", 1) => "есть ошибки",
        ("verify", 0) => "расхождений со стоковым csc нет",
        ("verify", 1) => "есть расхождения со стоковым csc",
        _ => "не выполнено",
    };
    if response.projects > 0 {
        eprintln!(
            "{outcome}: проектов {}, из кэша {}, {:.1} с",
            response.projects,
            response.cached_projects,
            response.milliseconds / 1000.0
        );
    }
    if response.cache_mismatch {
        eprintln!(
            "sfah: результат из кэша не подтвердился и заменён посчитанным заново, кэш воркера сброшен"
        );
    }
    Ok(exit_code(response.exit_code))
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
    let Some(replaced) = Replaced::from_env() else {
        eprintln!(
            "sfah: не задана SFAH_SDK_DIR, подмена вызывается только из MSBuild после sfah link"
        );
        return ExitCode::from(EXIT_UNAVAILABLE);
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

fn connect() -> io::Result<ExitCode> {
    let sdk = Sdk::find(&env::current_dir()?)?;
    let targets = link::link(&sdk)?;
    println!(
        "dotnet build теперь компилирует C# через sfah: {}",
        targets.display()
    );
    Ok(ExitCode::SUCCESS)
}

fn disconnect() -> io::Result<ExitCode> {
    let sdk = Sdk::find(&env::current_dir()?)?;
    println!(
        "{}",
        if link::unlink(&sdk)? {
            "dotnet build снова использует стоковый csc"
        } else {
            "sfah не был подключён"
        }
    );
    Ok(ExitCode::SUCCESS)
}

fn doctor() -> io::Result<ExitCode> {
    let sdk = Sdk::find(&env::current_dir()?)?;
    let supported = sdk.worker().is_some();
    let linked = link::is_linked(&sdk)?;
    println!(
        ".NET SDK {}: {}",
        sdk.version,
        if supported {
            "поддерживается"
        } else {
            "нет воркера, работает стоковый csc"
        }
    );
    println!(
        "dotnet build: {}",
        if linked {
            "компилирует через sfah"
        } else {
            "стоковый csc, подключить: sfah link"
        }
    );
    Ok(if supported && linked {
        ExitCode::SUCCESS
    } else {
        ExitCode::FAILURE
    })
}

fn status() -> io::Result<ExitCode> {
    let request = Request {
        op: "status".into(),
        ..Request::default()
    };
    let Some(daemon) = client::request_running(&request)?.and_then(|response| response.daemon)
    else {
        println!("демон не запущен");
        return Ok(ExitCode::SUCCESS);
    };
    println!(
        "демон: pid {}, работает {} мин, память воркеров {} из {} МБ{}",
        daemon.pid,
        daemon.uptime_seconds / 60,
        daemon.memory_used >> 20,
        daemon.memory_budget >> 20,
        if daemon.over_budget {
            ", выше бюджета: новые запросы ждут"
        } else {
            ""
        }
    );
    println!(
        "очередь: выполняется {}, ждёт {} (из них проверок {}), мест для сборок {}",
        daemon.running, daemon.queued, daemon.queued_checks, daemon.slots
    );
    for worker in daemon.workers {
        let stats = worker.stats;
        println!(
            "{}: pid {}, запросов {}, память {} МБ (управляемая {} МБ)",
            worker.id,
            worker.pid,
            worker.active,
            stats.working_set_bytes >> 20,
            stats.managed_bytes >> 20
        );
        println!(
            "  попаданий в кэш: результаты {}, деревья {}, метаданные {}; расхождений {}",
            ratio(stats.result_hits, stats.result_misses),
            ratio(stats.tree_hits, stats.tree_misses),
            ratio(stats.metadata_hits, stats.metadata_misses),
            stats.mismatches
        );
    }
    for tree in daemon.worktrees {
        println!(
            "{}: запросов {}, проектов из кэша {} из {}, выполняется {}, ждёт {}",
            tree.root,
            tree.requests,
            tree.cached_projects,
            tree.projects,
            tree.running,
            tree.queued
        );
    }
    Ok(ExitCode::SUCCESS)
}

fn ratio(hits: u64, misses: u64) -> String {
    format!("{hits} из {}", hits + misses)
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
