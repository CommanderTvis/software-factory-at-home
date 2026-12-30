//! sfah: один демон компиляции на всю машину с кэшем, общим для всех git worktree.

mod advice;
mod channel;
mod client;
mod cross;
mod csharp;
mod daemon;
mod dotnet;
mod engine;
#[cfg(unix)]
mod gradle;
mod job;
mod kotlin;
mod link;
mod machine;
mod maven;
mod paths;
mod protocol;
#[path = "../publish/src/mod.rs"]
mod publish;
mod queue;
mod relief;
mod report;
mod repository;
mod restore;
mod test;
mod tiering;

use std::collections::BTreeMap;
use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode};
use std::{env, io};

use clap::{Args, Parser, Subcommand};
use serde_json::json;

use advice::advise;
use csharp::{Replaced, Sdk};
use protocol::{DaemonStatus, Request, Response, SkippedProject};
use report::Report;
use repository::Repository;

/// В коде есть ошибки, `verify` нашёл расхождение или `doctor` нашёл проблему.
const EXIT_ERRORS: u8 = 1;
/// Сам sfah не смог выполнить команду или MSBuild не подготовил часть проектов.
const EXIT_FAILED: u8 = 2;

const TEMPLATE: &str = "{about}\n\nUsage: {usage}\n\n{all-args}{after-help}";

#[derive(Parser)]
#[command(
    name = "sfah",
    version,
    about = "One compile daemon for the whole machine, with a cache shared by all git worktrees",
    help_template = TEMPLATE,
    subcommand_help_heading = "Commands",
    subcommand_value_name = "COMMAND",
    disable_help_subcommand = true,
    disable_help_flag = true,
    disable_version_flag = true,
    after_help = "Examples:\n  sfah check                  check after an edit\n  sfah check src/App/A.cs     check the project of this file\n  sfah test tests/App.Tests   run tests after an edit\n  sfah doctor                 why dotnet build does not go through sfah\n\nExit codes: 0 clean, 1 errors in the code (doctor: a problem, verify: a mismatch),\n2 sfah itself failed or could not prepare all projects."
)]
struct Cli {
    #[command(subcommand)]
    command: Commands,
    /// Show help
    #[arg(short, long, global = true, action = clap::ArgAction::Help, help_heading = "Options")]
    help: Option<bool>,
    /// Show the version
    #[arg(short = 'V', long, action = clap::ArgAction::Version, help_heading = "Options")]
    version: Option<bool>,
}

#[derive(Subcommand)]
enum Commands {
    /// Check types without generating code
    #[command(
        help_template = TEMPLATE,
        override_usage = "sfah check [OPTIONS] [PATH]...",
        after_help = "Without paths it checks the C# solution or project and the Gradle build with Kotlin of the current folder.\nA file or a nested folder narrows the check to its project and shows only its diagnostics;\nprojects that depend on that one are not checked.\nIn a Gradle build it compiles the main sources, not the tests. What the Kotlin worker does not support Gradle checks itself.\nAfter an edit that breaks other Kotlin files the list may hold only the first errors, and the answer says so.\n\nExamples:\n  sfah check\n  sfah check App/Program.cs\n  sfah check Core --json\n  sfah check --limit 0        every error, even if it takes longer\n\nExit codes: 0 clean, 1 errors in the code, 2 the check could not run or some projects could not be prepared (the rest are still checked)."
    )]
    Check(CheckArgs),
    /// Build what the tests need without MSBuild and run them
    #[command(
        help_template = TEMPLATE,
        override_usage = "sfah test [OPTIONS] [PATH] [-- ARGS]",
        after_help = "Compiles the projects that changed since the last build, puts the files where dotnet build would put them\nand starts the tests. The first run, a changed project file and everything else that needs MSBuild go\nthrough dotnet build, and the output says why.\n\nThe command answers before its deadline. If the work is not done by then, the exit code is 4 and\nthe same command picks the run up.\n\nExamples:\n  sfah test tests/App.Tests --filter FullyQualifiedName~Orders\n  sfah test tests/App.Tests/OrderTests.cs --filter Name=Adds\n\nExit codes: 0 passed, 1 errors in the code, 2 the tests could not run, 3 tests failed, 4 still running."
    )]
    Test(Box<test::TestArgs>),
    /// Compile with stock csc and through sfah and compare the results
    #[command(help_template = TEMPLATE, override_usage = "sfah verify [OPTIONS] [PATH]", after_help = "Example: sfah verify -c Release\n\nExit codes: 0 same, 1 mismatch, 2 the comparison could not run.")]
    Verify(VerifyArgs),
    /// Restore NuGet packages without dotnet restore
    #[command(help_template = TEMPLATE, override_usage = "sfah restore [OPTIONS] [PATH]", after_help = "Writes the same files as dotnet restore. What it cannot do yet it hands over to dotnet restore and says why.\n\nExamples:\n  sfah restore\n  sfah restore App.slnx -p Configuration=Release\n\nExit codes: 0 restored, 1 a package problem counts as an error, otherwise the code of dotnet restore.")]
    Restore(RestoreArgs),
    /// Build output folders like dotnet build, with the engine that keeps its state between builds
    #[command(help_template = TEMPLATE, override_usage = "sfah build [OPTIONS] [PATH]", after_help = "Without a path it builds the solution or project of the current folder. The projects, the targets and the result are\nthe same as with dotnet build. When the engine refuses, it says why and runs dotnet build.\n\nExamples:\n  sfah build\n  sfah build App/App.csproj -c Release -p Version=2.0.0\n\nExit codes: 0 built, 1 errors in the code or in a target, 2 the build could not run.")]
    Build(BuildArgs),
    /// Use sfah instead of csc in dotnet builds of this git repository
    #[command(help_template = TEMPLATE, after_help = "Applies to all worktrees of the repository, present and future. No file of the repository changes.\nUndo: sfah unlink")]
    Link,
    /// Return this repository to stock csc
    #[command(help_template = TEMPLATE)]
    Unlink,
    /// Find the reasons why a build does not go through sfah
    #[command(help_template = TEMPLATE, override_usage = "sfah doctor [OPTIONS]", after_help = "Example: sfah doctor --json\n\nExit codes: 0 no problems, 1 problems found, 2 could not look.")]
    Doctor(Format),
    /// Run a Gradle build in one daemon shared by all worktrees
    #[command(help_template = TEMPLATE, override_usage = "sfah gradle [GRADLE ARGUMENTS]...", disable_help_flag = true, after_help = "Takes the arguments of gradle and prints what gradle prints.\n\nExample: sfah gradle test --tests '*UserTest'")]
    Gradle {
        #[arg(
            trailing_var_arg = true,
            allow_hyphen_values = true,
            value_name = "ARGUMENTS",
            help_heading = "Arguments"
        )]
        args: Vec<OsString>,
    },
    /// Show workers, memory, cache hits and whether this repository is linked
    #[command(help_template = TEMPLATE, override_usage = "sfah status [OPTIONS]", after_help = "Example: sfah status --json")]
    Status(Format),
    /// Download the dependencies of Gradle builds once for all worktrees
    #[command(help_template = TEMPLATE, override_usage = "sfah maven on|off|status", after_help = "on: Gradle builds of this user download through the daemon. Gradle still chooses the versions and checks them.\noff: back to the downloads of Gradle.\nstatus: what was downloaded, and what was left to Gradle and why.\n\nNo file of a project changes: on writes one init script into the Gradle user home.\nExperimental: on one tested project some configurations got modules that Gradle excludes. sfah gradle uses it only with SFAH_MAVEN=on.")]
    Maven {
        #[arg(value_name = "ACTION", help_heading = "Arguments")]
        action: Maven,
    },
    /// Stop the daemon and the workers
    #[command(help_template = TEMPLATE)]
    Stop,
    /// Let dotnet restore and dotnet publish take finished results from the store
    #[command(help_template = TEMPLATE, override_usage = "sfah front [OPTIONS]", after_help = "It creates a folder with a program named dotnet and prints the line that puts it first in PATH.\nAll other dotnet commands go to the real dotnet unchanged.\n\nExample: eval \"$(sfah front)\"\nUndo: sfah front --remove. For one command: SFAH_PUBLISH=off")]
    Front {
        /// Remove the folder
        #[arg(long, help_heading = "Options")]
        remove: bool,
    },
    /// Take the result of a command from the store if its inputs are the same
    #[command(help_template = TEMPLATE, override_usage = "sfah keep --from <PATH>... --to <PATH> -- <COMMAND>...", after_help = "The command must depend only on the folders in --from and on its own arguments.\n\nExample: sfah keep --from out --to App.app -- ./bundle.sh out App.app")]
    Keep {
        /// Files or folders that the command reads
        #[arg(long, required = true, value_name = "PATH", help_heading = "Options")]
        from: Vec<PathBuf>,
        /// File or folder that it writes
        #[arg(long, value_name = "PATH", help_heading = "Options")]
        to: PathBuf,
        #[arg(
            last = true,
            required = true,
            value_name = "COMMAND",
            help_heading = "Arguments"
        )]
        command: Vec<String>,
    },
    /// Remove the program, its cache and the links of all repositories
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
    /// Скачать образ Gradle этой версии (вызывается из sfah gradle в фоне)
    #[command(hide = true)]
    GradleNative { version: String },
    /// Процесс, который собирает и запускает тесты (его запускает sfah test)
    #[command(hide = true)]
    TestJob { directory: PathBuf },
    /// Ядра, память и расход процессов строками имя=значение (для scripts/machine-check.cs)
    #[command(hide = true)]
    Machine { pids: Vec<u32> },
    /// Восстановить готовый граф проектов (`dgspec.json`): для сверки со штатным restore
    #[command(hide = true)]
    RestoreGraph {
        graph: PathBuf,
        /// Порядок элементов MSBuild, записанный вместе с графом
        #[arg(long)]
        order: Option<PathBuf>,
        /// Сложить файлы под эту папку, а не в obj проектов
        #[arg(long)]
        into: Option<PathBuf>,
        #[arg(long)]
        force: bool,
    },
    /// Подготовить подмены компоновщика и напечатать путь к sfah-cross.targets (для scripts/lib/Build.cs)
    #[command(hide = true)]
    CrossTargets,
}

#[derive(Args)]
struct RestoreArgs {
    /// Solution, project or folder; the solution of the current folder by default
    path: Option<PathBuf>,
    /// MSBuild property for the evaluation of the projects
    #[arg(
        short,
        long = "property",
        value_name = "NAME=VALUE",
        help_heading = "Options"
    )]
    property: Vec<String>,
    /// Restore again even if nothing changed
    #[arg(long, help_heading = "Options")]
    force: bool,
    /// Show the time of each step
    #[arg(short, long, help_heading = "Options")]
    verbose: bool,
    /// Не отдавать восстановление dotnet restore, а завершиться с кодом 2 (для замеров и сверки)
    #[arg(long, hide = true)]
    strict: bool,
}

#[derive(Clone, Copy, clap::ValueEnum)]
enum Maven {
    On,
    Off,
    Status,
    /// Адрес работающего демона (вызывается из Gradle)
    #[value(hide = true)]
    Endpoint,
}

#[derive(Args)]
struct Build {
    /// Build configuration, Debug by default
    #[arg(
        short,
        long,
        default_value = "Debug",
        hide_default_value = true,
        value_name = "NAME",
        help_heading = "Options"
    )]
    configuration: String,
    /// Compute everything again, without the cache
    #[arg(long, help_heading = "Options")]
    no_cache: bool,
    /// Show the time of each project
    #[arg(short, long, help_heading = "Options")]
    verbose: bool,
}

#[derive(Args)]
struct CheckArgs {
    /// Files, folders, projects or solutions
    #[arg(value_name = "PATH", help_heading = "Arguments")]
    paths: Vec<PathBuf>,
    #[command(flatten)]
    build: Build,
    #[command(flatten)]
    format: Format,
    /// How many diagnostics to show, 0 for all [default 30, with --json all found]
    #[arg(long, value_name = "N", help_heading = "Options")]
    limit: Option<usize>,
}

#[derive(Args)]
struct VerifyArgs {
    /// Solution, project or folder
    #[arg(value_name = "PATH", help_heading = "Arguments")]
    path: Option<PathBuf>,
    #[command(flatten)]
    build: Build,
}

#[derive(Args)]
struct BuildArgs {
    /// Solution, project or folder
    #[arg(value_name = "PATH", help_heading = "Arguments")]
    path: Option<PathBuf>,
    /// Build configuration; without it the projects choose, like in dotnet build
    #[arg(short, long, value_name = "NAME", help_heading = "Options")]
    configuration: Option<String>,
    /// Global property of the projects, can be repeated
    #[arg(
        short,
        long = "property",
        value_name = "NAME=VALUE",
        help_heading = "Options"
    )]
    properties: Vec<String>,
    /// Do not restore packages first
    #[arg(long, help_heading = "Options")]
    no_restore: bool,
    /// Forget previous builds of this worktree and run all targets
    #[arg(long, help_heading = "Options")]
    fresh: bool,
}

#[derive(Args, Clone, Copy)]
struct Format {
    /// Answer in JSON
    #[arg(long, help_heading = "Options")]
    json: bool,
}

fn main() -> ExitCode {
    let mut args = env::args_os();
    let name = args.next().unwrap_or_default();
    if Path::new(&name).file_stem() == Some(publish::NAME.as_ref()) {
        let args: Vec<OsString> = args.collect();
        // Сборку, тесты и восстановление делают движки, остальное и то, за что они не взялись, — publish::front.
        if let Some(code) = dotnet::build(&args) {
            return code;
        }
        if let Some(code) = dotnet::restore(&args) {
            return code;
        }
        return publish::front(args);
    }
    #[cfg(unix)]
    match Path::new(&name).file_name().and_then(|name| name.to_str()) {
        Some("gradle") => return gradle::front(&args.collect::<Vec<_>>()),
        Some("java") => return gradle::java_front(&args.collect::<Vec<_>>()),
        _ => {}
    }
    let called_as_shim = Path::new(&name).file_name() == Some(link::SHIM.as_ref());
    // Демон, запущенный из подмены, носит её имя. Приняв себя за csc, он запускал бы следующий демон без конца.
    if called_as_shim && env::var_os(client::DAEMON_MARK).is_none() {
        return compile(&args.collect::<Vec<_>>());
    }
    if cross::is_shim(Path::new(&name)) {
        return cross::dispatch(Path::new(&name), &args.collect::<Vec<_>>())
            .unwrap_or(ExitCode::FAILURE);
    }

    let command = Cli::parse().command;
    let json = match &command {
        Commands::Check(check) => check.format.json,
        Commands::Doctor(format) | Commands::Status(format) => format.json,
        _ => false,
    };
    // Что делать, если сам отказ этого не сказал.
    let fallback = match &command {
        Commands::Check(_) | Commands::Verify(_) => "dotnet build; sfah doctor names the reason",
        Commands::Test(_) => "dotnet test",
        Commands::Doctor(_) => "dotnet build",
        Commands::Gradle { .. } => "gradle with the same arguments",
        _ => "sfah doctor",
    };
    let result = match command {
        Commands::Check(args) => check(&args),
        Commands::Verify(args) => verify(&args),
        Commands::Test(args) => run_tests(&args),
        Commands::TestJob { directory } => job::run(&directory).map(|()| ExitCode::SUCCESS),
        Commands::Build(args) => build(&args),
        Commands::Link => connect(),
        Commands::Unlink => disconnect(),
        Commands::Doctor(format) => doctor(format),
        Commands::Status(format) => status(format),
        #[cfg(unix)]
        Commands::Gradle { args } => gradle::run(&args),
        #[cfg(not(unix))]
        Commands::Gradle { .. } => Err(advise(
            "sfah gradle works on macOS and Linux only",
            "gradle",
        )),
        #[cfg(unix)]
        Commands::GradleNative { version } => {
            gradle::fetch_native(&version).map(|()| ExitCode::SUCCESS)
        }
        #[cfg(not(unix))]
        Commands::GradleNative { .. } => Ok(ExitCode::FAILURE),
        Commands::Maven { action } => maven(action),
        Commands::Front { remove } => publish::switch(remove),
        Commands::Keep { from, to, command } => publish::keep(&from, &to, &command),
        Commands::Stop => stop(),
        Commands::Uninstall => uninstall(),
        Commands::Csc { args } => return compile(&args),
        Commands::Daemon => daemon::run().map(|()| ExitCode::SUCCESS),
        Commands::Restore(args) => restore_packages(&args),
        Commands::RestoreGraph {
            graph,
            order,
            into,
            force,
        } => restore::run(&graph, order.as_deref(), into.as_deref(), force)
            .map(|()| ExitCode::SUCCESS)
            .map_err(io::Error::other),
        Commands::CrossTargets => cross::prepare_targets().map(|path| {
            println!("{}", path.display());
            ExitCode::SUCCESS
        }),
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
            eprintln!("sfah: {error}\nnext: {next}");
        }
        ExitCode::from(EXIT_FAILED)
    })
}

fn restore_packages(args: &RestoreArgs) -> io::Result<ExitCode> {
    let start = std::time::Instant::now();
    let cwd = env::current_dir()?;
    let path = args.path.as_deref();
    let path = path.map_or_else(|| cwd.clone(), |path| cwd.join(path));
    let entry = match restore::entry(&path) {
        Ok(entry) => entry,
        Err(reason) => return hand_over(args, &path, &reason),
    };
    let request = restore::Request {
        entry: &entry,
        cwd: &cwd,
        properties: &args.property,
        is_forced: args.force,
    };
    let report = match restore::restore(&request) {
        Ok(report) => report,
        Err(reason) => return hand_over(args, &entry, &reason),
    };
    report.warnings.iter().for_each(|line| println!("{line}"));
    let seconds = start.elapsed().as_secs_f64();
    match report.restored.len() {
        0 => println!(
            "all {} projects are up to date, {seconds:.2} s",
            report.projects
        ),
        restored => println!(
            "restored {restored} of {} projects, {seconds:.2} s; downloaded {} packages, {:.1} MB",
            report.projects,
            report.packages,
            report.bytes as f64 / 1e6
        ),
    }
    if args.verbose {
        println!(
            "graph: {}; requests: {}; milliseconds: {}",
            report.graph,
            report.requests,
            report.times.text()
        );
    }
    Ok(if report.has_errors {
        ExitCode::from(EXIT_ERRORS)
    } else {
        ExitCode::SUCCESS
    })
}

/// Чего движок не умеет, делает штатный restore, и об этом сказано прямо.
fn hand_over(args: &RestoreArgs, entry: &Path, reason: &str) -> io::Result<ExitCode> {
    if args.strict {
        return Err(io::Error::other(reason.to_owned()));
    }
    let count = restore::hand_over(entry, reason).map_err(io::Error::other)?;
    eprintln!("sfah: handed over to dotnet restore ({count} so far): {reason}");
    let mut command = std::process::Command::new("dotnet");
    command.arg("restore").args(&args.path);
    command.args(args.property.iter().map(|it| format!("-p:{it}")));
    if args.force {
        command.arg("--force");
    }
    Ok(exit_code(command.status()?.code().unwrap_or(1)))
}

/// Настоящий путь от пользователя: демон и MSBuild видят пути без символических ссылок.
fn real_path(cwd: &Path, path: Option<&Path>) -> io::Result<PathBuf> {
    let path = path.map_or_else(|| cwd.to_path_buf(), |path| cwd.join(path));
    let real = path.canonicalize().map_err(|_| {
        advise(
            format!("no such file or folder: {}", path.display()),
            "name an existing path, or run the command without a path in the root of the repository",
        )
    })?;
    // На Windows canonicalize добавляет префикс \\?\, который не понимает MSBuild.
    if cfg!(windows) {
        std::path::absolute(&path)
    } else {
        Ok(real)
    }
}

fn unselected(reason: String) -> io::Error {
    advise(
        reason,
        "the same command with a path to a .slnx, .sln, .csproj or a folder with a Gradle build, for example sfah check App/App.csproj",
    )
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Language {
    CSharp,
    Kotlin,
}

/// Одна сборка, которую надо проверить.
#[derive(Debug, PartialEq)]
struct Target {
    language: Language,
    /// Решение, проект или корневая папка сборки Gradle.
    path: PathBuf,
    /// Диагностики показываются только для этого.
    only: Option<PathBuf>,
}

/// Что проверять по пути. В репозитории бывают оба языка: тогда проверяется всё, что лежит в папке или ниже,
/// а если там ничего нет, то ближайшее сверху.
fn targets(path: &Path) -> Result<Vec<Target>, String> {
    let kotlin = |found: kotlin::Selection| Target {
        language: Language::Kotlin,
        path: found.root,
        only: found.only,
    };
    if path.is_file() && kotlin::is_source(path) {
        let found = kotlin::select(path)?
            .ok_or_else(|| format!("no Gradle build with Kotlin for {}", path.display()))?;
        if kotlin::is_unchecked(&found.root, path) {
            return Err(format!(
                "{} is test code or build logic, and sfah check compiles only the main sources of a Gradle build; use ./gradlew testClasses",
                path.display()
            ));
        }
        return Ok(vec![kotlin(found)]);
    }
    let csharp = csharp::select(path);
    let gradle = kotlin::select(path)?;
    let csharp = match csharp {
        Ok(found) => found,
        // Проектов C# несколько: какой нужен, решает тот, кто спросил.
        Err(reason) if gradle.is_none() || csharp::is_ambiguous(&reason) => return Err(reason),
        Err(_) => return Ok(gradle.map(kotlin).into_iter().collect()),
    };
    let Some(gradle) = gradle else {
        return Ok(vec![Target {
            language: Language::CSharp,
            path: csharp.target,
            only: csharp.only,
        }]);
    };
    // Сколько папок от сборки вниз до названного места. У сборки в нём самом или ниже — ноль.
    let distance = |folder: Option<&Path>| {
        folder
            .and_then(|folder| path.strip_prefix(folder).ok())
            .map_or(0, |rest| rest.components().count())
    };
    let (near, far) = (
        distance(csharp.target.parent()),
        distance(Some(&gradle.root)),
    );
    let mut result = Vec::new();
    if near <= far {
        result.push(Target {
            language: Language::CSharp,
            path: csharp.target,
            only: csharp.only,
        });
    }
    if far <= near {
        result.push(kotlin(gradle));
    }
    Ok(result)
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
            "sfah: a cached result was not confirmed and was replaced by a fresh one; the cache of the worker was dropped"
        );
    }
    Ok(response)
}

/// Ответ на проверку сборки Gradle.
#[derive(Default)]
struct Gradle {
    response: Response,
    diagnostics: Vec<report::Diagnostic>,
    notes: Vec<String>,
}

/// Проверяет сборку Gradle воркером, а если он не берётся — самой Gradle: ответ нужен в любом случае.
fn check_gradle(root: &Path, args: &CheckArgs) -> io::Result<Gradle> {
    let refusal = match kotlin::worker() {
        Err(reason) => reason,
        Ok(worker) => {
            let answer = client::request(&Request {
                op: "check".into(),
                worker: Some(worker),
                cwd: root.to_string_lossy().into_owned(),
                root: paths::worktree_root(root).to_string_lossy().into_owned(),
                no_cache: args.build.no_cache,
                verbose: args.build.verbose,
                target: root.to_string_lossy().into_owned(),
                env: kotlin::environment(root),
                // Просьба показать всё означает и полный список.
                hasty: args.limit != Some(0) && !args.build.no_cache,
                ..Request::default()
            });
            match answer {
                Ok(response) => match &response.error {
                    None => {
                        let diagnostics = kotlin::diagnostics(&response.output);
                        let notes = response
                            .output
                            .lines()
                            .filter_map(|line| line.strip_prefix("# "))
                            .map(str::to_owned)
                            .collect();
                        return Ok(Gradle {
                            response,
                            diagnostics,
                            notes,
                        });
                    }
                    Some(error) => error.clone(),
                },
                Err(error) => error.to_string(),
            }
        }
    };
    let started = std::time::Instant::now();
    // Сбой компилятора приходит со всем его описанием, а здесь нужна одна строка.
    let reason: String = refusal
        .lines()
        .next()
        .unwrap_or_default()
        .chars()
        .take(300)
        .collect();
    // Не отвечает и Gradle: тогда важно, почему отказался воркер.
    let built = kotlin::build(root, args.build.no_cache).map_err(|error| {
        let next = advice::next(&error).unwrap_or("./gradlew classes");
        advice::advise(format!("{reason}; {error}"), next)
    })?;
    let mut notes = vec![format!(
        "slow, because Gradle did this check instead of the worker: {reason}{}",
        if args.build.no_cache {
            ""
        } else {
            "; Gradle repeats warnings only for files it compiles again"
        }
    )];
    notes.extend(built.failure);
    Ok(Gradle {
        response: Response {
            exit_code: i32::from(!built.green),
            projects: built.projects,
            milliseconds: started.elapsed().as_secs_f64() * 1000.0,
            ..Response::default()
        },
        diagnostics: built.diagnostics,
        notes,
    })
}

/// Сборка и те пути, до которых сужен показ. Без путей показывается всё.
struct Wanted {
    language: Language,
    path: PathBuf,
    only: Vec<PathBuf>,
}

/// Несколько путей одной сборки проверяются один раз.
fn wanted(cwd: &Path, paths: &[PathBuf]) -> io::Result<Vec<Wanted>> {
    let mut result: Vec<(Wanted, bool)> = Vec::new();
    let paths: Vec<Option<&Path>> = if paths.is_empty() {
        vec![None]
    } else {
        paths.iter().map(|path| Some(path.as_path())).collect()
    };
    for path in paths {
        let is_named = path.is_some_and(|path| cwd.join(path) != cwd);
        for target in targets(&real_path(cwd, path)?).map_err(unselected)? {
            let index = result
                .iter()
                .position(|(known, _)| known.path == target.path)
                .unwrap_or_else(|| {
                    result.push((
                        Wanted {
                            language: target.language,
                            path: target.path,
                            only: Vec::new(),
                        },
                        false,
                    ));
                    result.len() - 1
                });
            // Пока пользователь не назвал путь, папка, из которой он спрашивает, ничего не сужает.
            match target.only.filter(|_| is_named) {
                Some(only) => result[index].0.only.push(only),
                None => result[index].1 = true,
            }
        }
    }
    Ok(result
        .into_iter()
        .map(|(mut wanted, whole)| {
            if whole {
                wanted.only.clear();
            }
            wanted
        })
        .collect())
}

fn check(args: &CheckArgs) -> io::Result<ExitCode> {
    let cwd = env::current_dir()?;
    let targets = wanted(&cwd, &args.paths)?;

    let mut report = Report::default();
    let (mut projects, mut cached, mut milliseconds) = (0, 0, 0.0);
    let (mut failed, mut empty, mut incomplete, mut prepare_failed) = (false, false, false, false);
    let mut checked = Vec::new();
    let mut restorable = Vec::new();
    let mut narrowed = Vec::new();
    let mut skipped: Vec<SkippedProject> = Vec::new();
    let mut prepare_errors: Vec<String> = Vec::new();
    let has = |language| targets.iter().any(|target| target.language == language);
    for target in &targets {
        let (response, root, name) = match target.language {
            Language::CSharp => {
                let root = csharp::root(&target.path);
                let response = run("check", &target.path, &args.build)?;
                report.add(&response.output, &target.only, &cwd, &root);
                let name = report::relative(&target.path.to_string_lossy(), &cwd, &root);
                restorable.push(name.clone());
                (response, root, name)
            }
            Language::Kotlin => {
                let root = paths::worktree_root(&target.path);
                let answer = check_gradle(&target.path, args)?;
                for diagnostic in answer.diagnostics {
                    report.push(diagnostic, &target.only, &cwd, &root);
                }
                report.notes.extend(
                    answer
                        .notes
                        .iter()
                        .map(|note| report::relative(note, &cwd, &root)),
                );
                let entry = kotlin::entry(&target.path);
                let name = report::relative(&entry.to_string_lossy(), &cwd, &root);
                (
                    answer.response,
                    root,
                    format!("{name} (main sources, not tests)"),
                )
            }
        };
        failed |= response.exit_code != 0;
        empty |= response.projects == 0;
        incomplete |= response.incomplete;
        prepare_failed |= response.prepare_failed;
        for item in response.skipped {
            let entry = SkippedProject {
                project: report::relative(&item.project, &cwd, &root),
                reason: report::relative(&item.reason, &cwd, &root),
            };
            if !skipped.contains(&entry) {
                skipped.push(entry);
            }
        }
        for line in response
            .prepare_errors
            .lines()
            .filter(|line| !line.trim().is_empty())
        {
            let line = report::relative(line.trim_end(), &cwd, &root);
            if !prepare_errors.contains(&line) {
                prepare_errors.push(line);
            }
        }
        projects += response.projects;
        cached += response.cached_projects;
        milliseconds += response.milliseconds;
        checked.push(name);
        narrowed.extend(
            target
                .only
                .iter()
                .map(|path| report::relative(&path.to_string_lossy(), &cwd, &root)),
        );
    }
    report.sort();

    let (errors, warnings) = report.counts();
    // Если MSBuild не смог подготовить часть или все проекты, код всегда 2: проверка неполная, даже если
    // среди подготовленных проектов нет ошибок (или есть ошибки компиляции).
    // Отказ без ошибок в коде тоже означает код 2, как и ноль проверенных проектов.
    let code = if prepare_failed {
        EXIT_FAILED
    } else if report.has_code_errors() {
        EXIT_ERRORS
    } else if failed || errors > 0 || empty {
        EXIT_FAILED
    } else {
        0
    };
    let is_not_restored_line =
        |line: &str| report::Diagnostic::parse(line).is_some_and(|d| d.not_restored());
    let prepare_has_not_restored = skipped
        .iter()
        .any(|item| item.reason.lines().any(is_not_restored_line))
        || prepare_errors.iter().any(|line| is_not_restored_line(line));
    let prepare_has_other_error = skipped.iter().any(|item| {
        !item.reason.starts_with("depends on ") && !item.reason.lines().any(is_not_restored_line)
    }) || prepare_errors
        .iter()
        .any(|line| !is_not_restored_line(line));
    let only_not_restored =
        report.not_restored() || (prepare_has_not_restored && !prepare_has_other_error);

    let hint = only_not_restored.then(|| {
        let restore: Vec<_> = restorable
            .iter()
            .map(|t| format!("dotnet restore {}", quoted(t)))
            .collect();
        format!(
            "NuGet packages are not restored, next: {} && sfah check",
            restore.join(" && ")
        )
    });
    let hint = hint.or_else(|| {
        prepare_failed.then(|| {
            // При ошибке подготовки в MSBuild советовать --no-cache нельзя: нужно собрать то, чего ждёт MSBuild.
            let direct_failed: Vec<&str> = skipped
                .iter()
                .filter(|item| !item.reason.starts_with("depends on "))
                .map(|item| item.project.as_str())
                .collect();
            let build_target = if direct_failed.len() == 1 && !direct_failed[0].contains('(') {
                format!("dotnet build {}", quoted(direct_failed[0]))
            } else if restorable.len() == 1 {
                format!("dotnet build {}", quoted(&restorable[0]))
            } else {
                "dotnet build".to_owned()
            };
            let requirement = if direct_failed.len() == 1 {
                "the MSBuild error requires"
            } else {
                "the MSBuild errors require"
            };
            if has(Language::Kotlin) {
                format!(
                    "next: build what {requirement} first (or run {build_target} and ./gradlew classes), then run sfah check"
                )
            } else {
                format!(
                    "next: build what {requirement} first (or run {build_target}), then run sfah check"
                )
            }
        })
    });
    let hint = hint.or_else(|| {
        (code == EXIT_FAILED).then(|| {
            let build = match (has(Language::CSharp), has(Language::Kotlin)) {
                (true, true) => "dotnet build and ./gradlew classes",
                // Gradle уже запускалась и ответила этим, повтор без кэша ничего не даст.
                (false, true) => {
                    return "next: fix what Gradle reports above; ./gradlew classes shows it in full"
                        .to_owned();
                }
                _ => "dotnet build",
            };
            format!("next: sfah check --no-cache, and if that does not help, {build}")
        })
    });
    let hint = hint.or_else(|| {
        incomplete.then(|| {
            "these are the first errors, other files may have more; the full list: sfah check --limit 0"
                .to_owned()
        })
    });

    let linked = targets
        .iter()
        .find(|target| target.language == Language::CSharp)
        .and_then(|target| Repository::find(target.path.parent().unwrap_or(&target.path)))
        .map(|repository| link::linked(&repository));
    let front = has(Language::CSharp) && link::front_serves_builds();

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
                "skipped": skipped,
                "prepareErrors": prepare_errors,
                "incomplete": incomplete,
                "hint": hint,
                "projects": projects,
                "cachedProjects": cached,
                "milliseconds": milliseconds,
                "linked": linked,
            })
        );
        return Ok(ExitCode::from(code));
    }

    print!("{}", report.text(args.limit.unwrap_or(report::LIMIT)));
    for line in &prepare_errors {
        println!("{line}");
    }
    if !skipped.is_empty() {
        let noun = if skipped.len() == 1 {
            "project"
        } else {
            "projects"
        };
        println!(
            "skipped ({} {noun}, not prepared by MSBuild):",
            skipped.len()
        );
        for item in &skipped {
            let mut lines = item.reason.lines();
            if let Some(first) = lines.next() {
                println!("  {}: {first}", item.project);
                for rest in lines {
                    println!("    {rest}");
                }
            } else {
                println!("  {}", item.project);
            }
        }
    }
    if let Some(hint) = hint {
        println!("{hint}");
    }
    let mut summary = if prepare_failed && projects > 0 {
        let skipped_text = if skipped.is_empty() {
            "some skipped".to_owned()
        } else {
            format!("{} skipped", skipped.len())
        };
        format!(
            "partial check: {projects} checked ({errors} errors, {warnings} warnings), {skipped_text}"
        )
    } else if prepare_failed {
        if skipped.is_empty() {
            "not checked".to_owned()
        } else {
            format!("not checked: {} skipped", skipped.len())
        }
    } else {
        let mut text = String::from(match code {
            0 => "no errors",
            EXIT_ERRORS => "errors",
            _ => "not checked",
        });
        if errors + warnings > 0 {
            text.push_str(&format!(": {errors} errors, {warnings} warnings"));
        }
        text
    };
    summary.push_str(&format!("; checked {}", checked.join(", ")));
    if !narrowed.is_empty() {
        summary.push_str(&format!(" (shown only {})", narrowed.join(", ")));
    }
    if projects > 0 {
        summary.push_str(&format!(
            "; projects {projects}, from cache {cached}, {:.1} s",
            milliseconds / 1000.0
        ));
    }
    println!("{summary}");
    if linked == Some(false) && !front {
        println!("repository is not linked: dotnet build uses stock csc; run: sfah link");
    }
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
    let path = real_path(&cwd, args.path.as_deref())?;
    let target = csharp::select(&path).map_err(unselected)?.target;
    let response = run("verify", &target, &args.build)?;
    let root = csharp::root(&target);
    print!("{}", report::relative(&response.output, &cwd, &root));
    if !response.prepare_errors.is_empty() {
        print!(
            "{}",
            report::relative(&response.prepare_errors, &cwd, &root)
        );
    }
    for item in &response.skipped {
        println!(
            "{}: {}",
            report::relative(&item.project, &cwd, &root),
            report::relative(&item.reason, &cwd, &root)
        );
    }
    let (code, outcome) = match response.exit_code {
        0 => (0, "no mismatches with stock csc"),
        1 if !response.prepare_failed && response.projects > 0 => {
            (EXIT_ERRORS, "mismatches with stock csc")
        }
        _ => (EXIT_FAILED, "not done"),
    };
    println!(
        "{outcome}; checked {}; projects {}, relocated from another build {}, {:.1} s",
        report::relative(&target.to_string_lossy(), &cwd, &root),
        response.projects,
        response.cached_projects,
        response.milliseconds / 1000.0
    );
    match code {
        EXIT_ERRORS => println!(
            "next: build with the stock compiler, dotnet build -p:SfahDisabled=true, and report the mismatch"
        ),
        EXIT_FAILED => println!("next: dotnet build"),
        _ => {}
    }
    Ok(ExitCode::from(code))
}

fn run_tests(args: &test::TestArgs) -> io::Result<ExitCode> {
    let path = real_path(&env::current_dir()?, args.path.as_deref())?;
    // Тесты Gradle эта команда не запускает, поэтому совет здесь свой.
    let selected = csharp::select(&path).map_err(|reason| {
        advise(
            reason,
            "the same command with a path to a .slnx, .sln or .csproj, for example sfah test tests/App.Tests; tests of a Gradle build run with ./gradlew test",
        )
    })?;
    test::run(args, &selected)
}

fn build(args: &BuildArgs) -> io::Result<ExitCode> {
    let cwd = env::current_dir()?;
    let target = csharp::select(&real_path(&cwd, args.path.as_deref())?)
        .map_err(unselected)?
        .target;
    let directory = target.parent().unwrap_or(&target);
    let sdk = Sdk::find(directory)?;
    let mut properties = BTreeMap::new();
    for property in &args.properties {
        let (name, value) = property.split_once('=').ok_or_else(|| {
            advise(
                format!("not a property: {property}"),
                "sfah build -p Name=Value",
            )
        })?;
        properties.insert(name.to_owned(), value.to_owned());
    }
    let order = engine::Order {
        target: target.clone(),
        cwd: directory.to_path_buf(),
        configuration: args.configuration.clone(),
        properties,
        no_restore: args.no_restore,
        fresh: args.fresh,
        ..engine::Order::default()
    };
    let refusal = match engine::build(&sdk, &order)? {
        Ok(response) => {
            let root = csharp::root(&target);
            print!("{}", report::relative(&response.output, &cwd, &root));
            println!(
                "{}: {}; projects {}, {:.2} s; {}",
                if response.exit_code == 0 {
                    "built"
                } else {
                    "not built"
                },
                report::relative(&target.to_string_lossy(), &cwd, &root),
                response.projects,
                response.milliseconds / 1000.0,
                report::relative(&response.work, &cwd, &root)
            );
            return Ok(exit_code(response.exit_code));
        }
        Err(refusal) => refusal,
    };
    // Стоковая сборка доделывает работу с любого места, но пользователь должен знать, что её делал не движок.
    engine::hand_over("sfah build", &target, &refusal);
    eprintln!("sfah: the engine did not build this, dotnet build does: {refusal}");
    let mut stock = Command::new(&sdk.dotnet);
    stock.arg("build").arg(&target).current_dir(directory);
    if let Some(configuration) = &order.configuration {
        stock.args(["-c", configuration]);
    }
    if order.no_restore {
        stock.arg("--no-restore");
    }
    for (name, value) in &order.properties {
        stock.arg(format!("-p:{name}={value}"));
    }
    Ok(exit_code(stock.status()?.code().unwrap_or(1)))
}

fn exit_code(code: i32) -> ExitCode {
    ExitCode::from(u8::try_from(code).unwrap_or(1))
}

fn unsupported(sdk: &Sdk) -> String {
    format!(
        "no worker for .NET SDK {}: builds use stock csc, sfah check is not available",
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
            "sfah: SFAH_SDK_DIR is not set; only MSBuild calls this program, after sfah link"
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
                eprintln!("sfah: stock csc did not start: {error}");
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
        // Сборку записывает sfah test: воркер запомнит, что получил и что записал.
        target: env::var("SFAH_RECORD").unwrap_or_default(),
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
                "{} is not in a git repository, and only a repository can be linked",
                cwd.display()
            ),
            "sfah check works here too, dotnet build uses stock csc",
        )
    })
}

fn connect() -> io::Result<ExitCode> {
    let repository = repository()?;
    let sdk = Sdk::find(&env::current_dir()?)?;
    let change = link::link(&sdk, &repository)?;
    println!(
        "{}\nrepository: {} (with all its worktrees)\nimport file: {}\nundo: sfah unlink",
        if change.changed {
            "dotnet build in this repository now compiles C# through sfah"
        } else {
            "the repository is already linked, nothing changed"
        },
        change.repository.display(),
        change.targets.display(),
    );
    if sdk.worker().is_none() {
        println!("warning: {}; details: sfah doctor", unsupported(&sdk));
    }
    Ok(ExitCode::SUCCESS)
}

fn disconnect() -> io::Result<ExitCode> {
    let cwd = env::current_dir()?;
    let change = link::unlink(|| Sdk::find(&cwd), &repository()?)?;
    println!(
        "{}: {}",
        if change.changed {
            "dotnet build in this repository uses stock csc again"
        } else {
            "the repository was not linked"
        },
        change.repository.display()
    );
    if change.linked > 0 {
        println!("other repositories still linked: {}", change.linked);
    } else if change.changed {
        println!(
            "no linked repositories are left, removed {}",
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
    // Без программы init-скрипт бездействует, но и оставаться ему незачем.
    let _ = maven::link::off();
    let (removed, left) = link::uninstall(|| Sdk::find(&env::current_dir()?))?;
    println!("sfah is removed, dotnet build uses stock csc everywhere");
    for path in removed {
        println!("removed: {}", path.display());
    }
    if let Some(left) = left {
        println!("left: {left}");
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
            println!(
                "dotnet build here does not go through sfah, or not all of it; reasons: {problems}"
            );
        } else {
            println!("dotnet build compiles through sfah");
        }
        for finding in &findings {
            let mark = if finding.ok { "ok" } else { "problem" };
            println!("{mark}: {}", finding.text);
            if let Some(fix) = &finding.fix {
                println!("  fix: {fix}");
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
            None if running => println!("the daemon is running but did not report its state"),
            None => println!("the daemon is not running: sfah check or a build starts it"),
        }
        match repository {
            Some((true, git)) => println!("repository {} is linked", git.display()),
            Some((false, git)) => println!(
                "repository {} is not linked, dotnet build uses stock csc; to link it: sfah link",
                git.display()
            ),
            None => println!("the folder is not in a git repository, dotnet build uses stock csc"),
        }
        print!("{}", test::describe());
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
    let mut text = String::from("the daemon is running");
    if daemon.pid > 0 {
        text.push_str(&format!(", pid {}", daemon.pid));
    }
    if used > 0 && daemon.memory_budget > 0 {
        text.push_str(&format!(
            "; memory {} of {} MB ({}%)",
            megabytes(used),
            megabytes(daemon.memory_budget),
            used * 100 / daemon.memory_budget
        ));
    } else if daemon.memory_budget > 0 {
        text.push_str(&format!(
            "; memory budget {} MB",
            megabytes(daemon.memory_budget)
        ));
    }
    text.push('\n');
    match daemon.memory_pressure.as_str() {
        "warning" => text.push_str("the system is short of memory: idle workers give up their cache\n"),
        "critical" => text.push_str(
            "the system is almost out of memory: requests run one at a time, idle workers are stopped\n",
        ),
        _ if daemon.over_budget => text.push_str("memory is over the budget: new requests wait\n"),
        _ => {}
    }
    if daemon.running + daemon.queued > 0 {
        text.push_str(&format!(
            "queue: {} running, {} waiting ({} of them checks)\n",
            daemon.running, daemon.queued, daemon.queued_checks
        ));
    }
    if daemon.workers.is_empty() {
        text.push_str("no workers: the first check starts them\n");
    }
    for worker in &daemon.workers {
        let stats = &worker.stats;
        let state = match worker.active {
            0 => "idle".to_owned(),
            n => format!("requests running: {n}"),
        };
        text.push_str(&format!("{}: pid {}, {state}", worker.id, worker.pid));
        if stats.working_set_bytes > 0 {
            text.push_str(&format!(", {} MB", megabytes(stats.working_set_bytes)));
        }
        text.push('\n');
        let caches: Vec<_> = [
            ("results", stats.result_hits, stats.result_misses),
            ("trees", stats.tree_hits, stats.tree_misses),
            ("metadata", stats.metadata_hits, stats.metadata_misses),
        ]
        .into_iter()
        .filter(|(_, hits, misses)| hits + misses > 0)
        .map(|(name, hits, misses)| {
            format!(
                "{name} {}% of {}",
                hits * 100 / (hits + misses),
                hits + misses
            )
        })
        .collect();
        if !caches.is_empty() {
            text.push_str(&format!("  from cache: {}\n", caches.join(", ")));
        }
        if stats.root_checks + stats.full_checks.values().sum::<u64>() > 0 {
            text.push_str(&format!(
                "  roots {}, projects checked by them: {}\n  checks by a root {}",
                stats.roots, stats.root_users, stats.root_checks
            ));
            for (reason, count) in &stats.full_checks {
                text.push_str(&format!("; in full {count}: {reason}"));
            }
            text.push('\n');
        }
        if stats.is_native {
            text.push_str("  native code");
            let total = stats.helped.values().sum::<u64>();
            if total > 0 {
                text.push_str(&format!(", {total} compilations needed the .NET runtime:"));
                for (index, (reason, count)) in stats.helped.iter().enumerate() {
                    let comma = if index > 0 { "," } else { "" };
                    text.push_str(&format!("{comma} {count} {reason}"));
                }
            }
            text.push('\n');
        } else if csharp::native_refuses(&worker.id) {
            text.push_str("  .NET runtime: the native worker does not start on this system\n");
        }
        if stats.is_engine_native {
            text.push_str("  build engine: native code");
            for (index, (reason, count)) in stats.engine_helped.iter().enumerate() {
                let start = if index > 0 {
                    ","
                } else {
                    ", needed the .NET runtime for"
                };
                text.push_str(&format!("{start} {reason} ({count})"));
            }
            text.push('\n');
        }
        if stats.mismatches > 0 {
            text.push_str(&format!(
                "  mismatches with the cache {}, next: sfah verify\n",
                stats.mismatches
            ));
        }
    }
    for tree in &daemon.worktrees {
        text.push_str(&format!("{}: requests {}", tree.root, tree.requests));
        if tree.projects > 0 {
            text.push_str(&format!(
                ", projects from cache {} of {}",
                tree.cached_projects, tree.projects
            ));
        }
        if tree.running + tree.queued > 0 {
            text.push_str(&format!(
                ", {} running, {} waiting",
                tree.running, tree.queued
            ));
        }
        text.push('\n');
    }
    text
}

fn maven(action: Maven) -> io::Result<ExitCode> {
    match action {
        Maven::On => println!("on: {}", maven::link::on()?.display()),
        Maven::Off if maven::link::off()? => {
            println!("off: Gradle downloads the dependencies itself")
        }
        Maven::Off => println!("it was off"),
        Maven::Endpoint => println!("{}", client::running()?),
        Maven::Status => {
            let state = if maven::link::is_on() { "on" } else { "off" };
            println!("{state}\n{}", client::maven_status()?);
        }
    }
    Ok(ExitCode::SUCCESS)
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
            "the daemon is stopped"
        } else {
            "the daemon is not running"
        }
    );
    Ok(ExitCode::SUCCESS)
}
