//! `dotnet build` и `dotnet test` без MSBuild. Программа стоит в PATH под именем dotnet, и собирает движок (`engine.rs`). Когда он
//! отказывается, сборку запускает настоящий dotnet, с тем же выводом и тем же кодом выхода, и меняется только компилятор: им становится подмена sfah. Свойства те же, что
//! ставит `sfah link` в MSBuild (src/sfah.targets), но здесь они приходят переменными окружения, а не импортом. Переменная окружения
//! уступает любому свойству проекта, поэтому компилятор, который проект принёс пакетом, остаётся своим.
//! `dotnet restore` выполняет движок из `restore`. Всё остальное, например `dotnet run`, разбирает `publish::front`, и ему же достаётся
//! восстановление, за которое движок не взялся.

use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode};
use std::{env, fs};

use crate::csharp::Sdk;
use crate::{engine, link, paths, restore};

/// Выключатель: off оставляет сборку стоковой, on включает движки на macOS. Для одной сборки удобнее `-p:SfahDisabled=true`, как и в sfah.targets.
const SWITCH: &str = "SFAH_BUILD";
/// Файл, куда пишется строка на каждую сборку: движком, через sfah или стоковая и почему. Для проверок и для диагностики: видно, что команда дошла до sfah.
const LOG: &str = "SFAH_BUILD_LOG";
/// Имя, под которым ставится dotnet: сюда же приходит `publish::NAME`.
const NAME: &str = if cfg!(windows) {
    "dotnet.exe"
} else {
    "dotnet"
};

const NO_ENGINES: &str = "the engines are verified on Linux only";

/// Движки сборки и восстановления сверены со стоковыми только на Linux. На macOS они есть, но включаются по просьбе: `SFAH_BUILD=on`.
/// На Windows остаются подмена csc и `publish::front`.
fn has_engines() -> bool {
    cfg!(target_os = "linux")
        || cfg!(target_os = "macos") && env::var(SWITCH).is_ok_and(|value| value == "on")
}

/// Команды, которые компилируют C# через csc.
fn is_build(args: &[OsString]) -> bool {
    matches!(
        args.first().and_then(|word| word.to_str()),
        Some("build" | "test")
    )
}

/// Отключена ли подмена для этой сборки: `-p:SfahDisabled=true` в любой записи.
fn is_disabled_here(args: &[OsString]) -> bool {
    args.iter().any(|word| {
        word.to_str().is_some_and(|word| {
            let word = word.to_ascii_lowercase();
            ["-p:", "/p:", "-property:", "/property:"]
                .iter()
                .any(|flag| {
                    word.strip_prefix(flag)
                        .is_some_and(|rest| rest == "sfahdisabled=true")
                })
        })
    })
}

/// Если это сборка и подмена для неё возможна, запускает настоящий dotnet с подменой вместо себя и не возвращается
/// (на Unix процесс заменяется). Иначе возвращает None, и решает publish::front.
pub fn build(args: &[OsString]) -> Option<ExitCode> {
    if !is_build(args) {
        return None;
    }
    if env::var(SWITCH).is_ok_and(|value| value == "off" || value == "0") {
        return stock(args, "SFAH_BUILD=off");
    }
    if is_disabled_here(args) {
        return stock(args, "SfahDisabled=true");
    }
    let Some(real) = real_dotnet() else {
        return stock(args, "no dotnet after sfah in PATH");
    };
    let reason = match by_engine(args, &real) {
        Ok(code) => return Some(code),
        Err(reason) => reason,
    };
    // Папка SDK, который выберет сборка: тот же, что `dotnet --version` в этой папке, ведь global.json читают обе команды.
    let Some(sdk) = sdk_folder(&real) else {
        return stock(args, "the SDK folder is not found");
    };
    // Без своей папки подмена не работает: пишется причина, сборка идёт стоковой.
    let shim = match link::shim() {
        Ok(shim) => shim,
        Err(error) => return stock(args, &format!("no csc substitute: {error}")),
    };
    let (Some(folder), Some(name)) = (shim.parent(), shim.file_name()) else {
        return stock(args, "the csc substitute has no folder");
    };
    engine::hand_over(
        &args[0].to_string_lossy(),
        &env::current_dir().unwrap_or_default(),
        &reason,
    );
    record(args, &format!("sfah\t{}\t{reason}", sdk.display()));
    let mut command = Command::new(&real);
    command
        .args(args)
        // Свойства из sfah.targets, по имени и значению. Без UseSharedCompilation MSBuild ждал бы VBCSCompiler, которого здесь нет.
        .env("CscToolPath", folder)
        .env("CscToolExe", name)
        .env("UseSharedCompilation", "false")
        // Подмена сама читает SDK, как и `SFAH_SDK_DIR=$(MSBuildToolsPath)` в sfah.targets.
        .env("SFAH_SDK_DIR", &sdk);
    Some(exec(&mut command, &real))
}

/// `dotnet restore` нашим движком: те же файлы, тот же вывод и код выхода. None: это другая команда или движок за неё не берётся.
pub fn restore(args: &[OsString]) -> Option<ExitCode> {
    if args.first().is_none_or(|word| word != "restore") {
        return None;
    }
    if env::var(SWITCH).is_ok_and(|value| value == "off" || value == "0") {
        record(args, "stock\tSFAH_BUILD=off");
        return None;
    }
    let cwd = env::current_dir().ok()?;
    match restore_here(args, &cwd) {
        Ok(code) => Some(code),
        Err(reason) => {
            engine::hand_over("restore", &cwd, &reason);
            record(args, &format!("stock\t{reason}"));
            None
        }
    }
}

fn restore_here(args: &[OsString], cwd: &Path) -> Result<ExitCode, String> {
    if !has_engines() {
        return Err(NO_ENGINES.into());
    }
    let start = std::time::Instant::now();
    let command = engine::parse(args)?;
    let place = command.place.as_deref().map(|place| cwd.join(place));
    let entry = restore::entry(place.as_deref().unwrap_or(cwd))?;
    let properties: Vec<String> = command
        .properties
        .iter()
        .map(|(name, value)| format!("{name}={value}"))
        .collect();
    let report = restore::restore(&restore::Request {
        entry: &entry,
        cwd,
        properties: &properties,
        is_forced: command.is_forced,
    })?;
    if report.projects == 0 {
        return Err("no projects to restore".into());
    }
    let seconds = start.elapsed().as_secs_f64();
    print!("{}", restore_text(&report, command.is_quiet, seconds));
    record(
        args,
        &format!("engine\t{:.0}\t{}", seconds * 1000.0, report.graph),
    );
    Ok(ExitCode::from(u8::from(report.has_errors)))
}

/// То же, что печатает `dotnet restore`. Время у всех проектов общее: они восстанавливаются вместе.
fn restore_text(report: &restore::Report, is_quiet: bool, seconds: f64) -> String {
    let mut text = String::new();
    let mut line = |line: &str| {
        text.push_str(line);
        text.push('\n');
    };
    if !is_quiet {
        line("  Determining projects to restore...");
    }
    report.warnings.iter().for_each(|it| line(it));
    if is_quiet {
        return text;
    }
    let time = if seconds < 1.0 {
        format!("{:.0} ms", seconds * 1000.0)
    } else {
        format!("{} sec", (seconds * 100.0).round() / 100.0)
    };
    for project in &report.restored {
        let verb = if project.has_errors {
            "Failed to restore"
        } else {
            "Restored"
        };
        line(&format!("  {verb} {} (in {time}).", project.path));
    }
    match report.projects - report.restored.len() {
        0 => {}
        same if same == report.projects => line("  All projects are up-to-date for restore."),
        same => line(&format!(
            "  {same} of {} projects are up-to-date for restore.",
            report.projects
        )),
    }
    text
}

/// Сборку делает движок, а вывод и код выхода те же, что у `dotnet`. Для `dotnet test` он собирает, а тесты запускает настоящий
/// `dotnet test --no-build`. Ошибка — почему движок за эту команду не берётся: тогда собирает MSBuild с нашим компилятором.
fn by_engine(args: &[OsString], real: &Path) -> Result<ExitCode, String> {
    if !has_engines() {
        return Err(NO_ENGINES.into());
    }
    let text = |error: std::io::Error| error.to_string();
    let cwd = env::current_dir().map_err(text)?;
    // Эту сборку запустила цель другой сборки. Свой worktree та уже заняла, а за всем, что читает эта, следит.
    if env::var_os("SFAH_TRACE_DIR").is_some() {
        return Err("a build inside a build".into());
    }
    if env::var_os("MSBUILDTERMINALLOGGER").is_some() {
        return Err("MSBUILDTERMINALLOGGER is set".into());
    }
    let command = engine::parse(args)?;
    if command.no_build {
        return Err("--no-build: nothing to build".into());
    }
    let target = engine::target(&cwd, command.place.as_deref())?;
    // Без git не отличить исходник от результата прошлой сборки.
    if !crate::csharp::root(&target).join(".git").exists() {
        return Err("not in a git repository".into());
    }
    let sdk = Sdk::of(real, &cwd).map_err(text)?;
    let is_test = args[0] == "test";
    let order = engine::Order {
        target,
        cwd: cwd.clone(),
        configuration: command.configuration,
        properties: command.properties,
        no_restore: command.no_restore,
        fresh: false,
        verbosity: if command.is_quiet { "quiet" } else { "minimal" },
        summary: !is_test,
    };
    let response = engine::build(&sdk, &order).map_err(text)??;
    record(
        args,
        &format!("engine\t{:.0}\t{}", response.milliseconds, response.work),
    );
    print!("{}", response.console);
    let _ = std::io::Write::flush(&mut std::io::stdout());
    if response.exit_code != 0 || !is_test {
        return Ok(ExitCode::from(
            u8::try_from(response.exit_code).unwrap_or(1),
        ));
    }
    let at = args
        .iter()
        .position(|word| word == "--")
        .unwrap_or(args.len());
    let mut tests = Command::new(real);
    tests.args(&args[..at]).arg("--no-build").args(&args[at..]);
    Ok(exec(&mut tests, real))
}

/// Сборка остаётся стоковой. Причину пишем только в SFAH_BUILD_LOG, а не в вывод: он должен совпадать со стоковым.
fn stock(args: &[OsString], reason: &str) -> Option<ExitCode> {
    if args.first().and_then(|word| word.to_str()).is_some() {
        record(args, &format!("stock\t{reason}"));
    }
    None
}

/// Строка на сборку в файле SFAH_BUILD_LOG: команда, папка, что сделано и почему. Для проверок и для того, кто хочет знать.
fn record(args: &[OsString], outcome: &str) {
    let Some(log) = env::var_os(LOG) else {
        return;
    };
    let line = format!(
        "{}\t{}\t{outcome}\n",
        args.first()
            .map(|word| word.to_string_lossy())
            .unwrap_or_default(),
        env::current_dir().unwrap_or_default().display(),
    );
    let _ = fs::OpenOptions::new()
        .create(true)
        .append(true)
        .open(log)
        .and_then(|mut file| std::io::Write::write_all(&mut file, line.as_bytes()));
}

/// Дальше работает настоящий dotnet на месте этого процесса: вывод и код выхода его собственные.
fn exec(command: &mut Command, real: &Path) -> ExitCode {
    #[cfg(unix)]
    {
        use std::os::unix::process::CommandExt;
        let error = command.exec();
        eprintln!("Software Factory at Home: {}: {error}", real.display());
        ExitCode::from(126)
    }
    #[cfg(not(unix))]
    match command.status() {
        Ok(status) => ExitCode::from(
            status
                .code()
                .and_then(|code| u8::try_from(code).ok())
                .unwrap_or(1),
        ),
        Err(error) => {
            eprintln!("Software Factory at Home: {}: {error}", real.display());
            ExitCode::from(126)
        }
    }
}

/// Папка SDK `<корень>/sdk/<версия>`, то есть MSBuildToolsPath. Нет версии или папки — подмены не будет.
fn sdk_folder(real: &Path) -> Option<PathBuf> {
    let output = Command::new(real).arg("--version").output().ok()?;
    if !output.status.success() {
        return None;
    }
    // Перед версией dotnet при первом запуске печатает приветствие, поэтому берётся последняя строка.
    let text = String::from_utf8_lossy(&output.stdout);
    let version = text.lines().last()?.trim().to_owned();
    // Одна строка без пробелов, иначе это не версия, а что-то другое.
    if version.is_empty() || version.contains(char::is_whitespace) {
        return None;
    }
    let root = paths::plain(fs::canonicalize(real).ok()?)
        .parent()?
        .to_path_buf();
    let folder = root.join("sdk").join(version);
    folder.join("MSBuild.dll").is_file().then_some(folder)
}

/// Настоящий dotnet: первый в PATH, который не эта программа. Так же ищет publish::front.
pub fn real_dotnet() -> Option<PathBuf> {
    let mine = env::current_exe().and_then(fs::canonicalize).ok();
    env::split_paths(&env::var_os("PATH")?)
        .map(|folder| folder.join(NAME))
        .filter(|path| path.is_file())
        .find_map(|path| {
            let real = fs::canonicalize(&path).ok()?;
            if Some(&real) == mine.as_ref() {
                return None;
            }
            // Ссылка менеджера версий ведёт на него самого, и под своим именем он dotnet не запустит.
            let is_dotnet = real.file_name() == Some(NAME.as_ref());
            // Эту папку dotnet называет и своей, и путь с `\\?\` дошёл бы до MSBuild, который его не понимает.
            Some(if is_dotnet { paths::plain(real) } else { path })
        })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn words(list: &[&str]) -> Vec<OsString> {
        list.iter().map(OsString::from).collect()
    }

    /// На Windows `canonicalize` добавляет к пути `\\?\`, а MSBuild такой путь не понимает.
    #[test]
    fn the_real_dotnet_has_a_path_that_msbuild_understands() {
        if let Some(found) = real_dotnet() {
            assert!(
                !found.to_string_lossy().starts_with(r"\\?\"),
                "{}",
                found.display()
            );
        }
    }

    #[test]
    fn only_build_and_test_are_substituted() {
        assert!(is_build(&words(&["build", "App.sln"])));
        assert!(is_build(&words(&["test"])));
        assert!(!is_build(&words(&["run", "--file", "x.cs"])));
        assert!(!is_build(&words(&["restore"])));
        assert!(!is_build(&words(&[])));
    }

    #[test]
    fn the_per_build_switch_is_read_in_any_spelling() {
        assert!(is_disabled_here(&words(&["build", "-p:SfahDisabled=true"])));
        assert!(is_disabled_here(&words(&["test", "/p:sfahdisabled=TRUE"])));
        assert!(is_disabled_here(&words(&[
            "build",
            "-property:SfahDisabled=true"
        ])));
        assert!(!is_disabled_here(&words(&[
            "build",
            "-p:SfahDisabled=false"
        ])));
        assert!(!is_disabled_here(&words(&[
            "build",
            "-p:Configuration=Release"
        ])));
    }
}
