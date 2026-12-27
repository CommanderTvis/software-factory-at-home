//! `dotnet build` и `dotnet test` через подмену csc. Программа стоит в PATH под именем dotnet, и сборку запускает настоящий dotnet,
//! как и раньше, с тем же выводом и тем же кодом выхода. Меняется только компилятор: им становится подмена sfah. Свойства те же, что
//! ставит `sfah link` в MSBuild (src/sfah.targets), но здесь они приходят переменными окружения, а не импортом. Переменная окружения
//! уступает любому свойству проекта, поэтому компилятор, который проект принёс пакетом, остаётся своим.
//! Всё остальное, и `dotnet run`, и `dotnet restore`, не касается этого файла: их разбирает `publish::front`.

use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode};
use std::{env, fs};

use crate::link;

/// Выключатель: off оставляет сборку стоковой. Для одной сборки удобнее `-p:SfahDisabled=true`, как и в sfah.targets.
const SWITCH: &str = "SFAH_BUILD";
/// Файл, куда пишется строка на каждую сборку: через sfah или стоковая и почему. Для проверок и для диагностики: видно, что команда дошла до sfah.
const LOG: &str = "SFAH_BUILD_LOG";
/// Имя, под которым ставится dotnet: сюда же приходит `publish::NAME`.
const NAME: &str = if cfg!(windows) {
    "dotnet.exe"
} else {
    "dotnet"
};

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
    record(args, &format!("sfah\t{}", sdk.display()));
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
    let root = fs::canonicalize(real).ok()?.parent()?.to_path_buf();
    let folder = root.join("sdk").join(version);
    folder.join("MSBuild.dll").is_file().then_some(folder)
}

/// Настоящий dotnet: первый в PATH, который не эта программа. Так же ищет publish::front.
fn real_dotnet() -> Option<PathBuf> {
    let mine = env::current_exe().and_then(fs::canonicalize).ok();
    env::split_paths(&env::var_os("PATH")?)
        .map(|folder| folder.join(NAME))
        .filter(|path| path.is_file())
        .find_map(|path| {
            fs::canonicalize(path)
                .ok()
                .filter(|real| Some(real) != mine.as_ref())
        })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn words(list: &[&str]) -> Vec<OsString> {
        list.iter().map(OsString::from).collect()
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
