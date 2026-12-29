//! Сборка движком: общая часть `sfah build` и команды `dotnet`, которую подменяет `dotnet.rs`.

use std::collections::BTreeMap;
use std::env;
use std::ffi::OsString;
use std::fs;
use std::io::{self, Write};
use std::path::{Path, PathBuf};

use crate::csharp::{self, Sdk};
use crate::protocol::{Request, Response};
use crate::{client, link, paths};

/// Что собрать и как.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Order {
    /// Полный путь к решению или проекту.
    pub target: PathBuf,
    /// Папка, из которой вызвали сборку: проекты видят её.
    pub cwd: PathBuf,
    pub configuration: Option<String>,
    pub properties: BTreeMap<String, String>,
    pub no_restore: bool,
    pub fresh: bool,
    /// Подробность вывода `dotnet build`: `minimal` или `quiet`. Пусто: такой вывод не нужен.
    pub verbosity: &'static str,
    pub summary: bool,
}

/// Ответ движка или причина, по которой собирать должен стоковый MSBuild.
pub fn build(sdk: &Sdk, order: &Order) -> io::Result<Result<Response, String>> {
    let Some(worker) = sdk.worker() else {
        return Ok(Err(format!("no worker for .NET SDK {}", sdk.version)));
    };
    let text = |path: &Path| path.to_string_lossy().into_owned();
    let request = Request {
        op: "build".into(),
        worker: Some(worker),
        cwd: text(&order.cwd),
        root: text(&csharp::root(&order.target)),
        no_cache: order.fresh,
        target: text(&order.target),
        configuration: order.configuration.clone().unwrap_or_default(),
        properties: order.properties.clone(),
        // Проекты видят окружение как свойства, а программы из задач получают его целиком.
        environment: env::vars_os()
            .filter_map(|(name, value)| Some((name.into_string().ok()?, value.into_string().ok()?)))
            .collect(),
        compiler: text(&link::shim()?),
        no_restore: order.no_restore,
        verbosity: order.verbosity.into(),
        summary: order.summary,
        ..Request::default()
    };
    Ok(match client::request(&request) {
        Ok(response) => match response.refusal.clone().or(response.error.clone()) {
            Some(reason) => Err(reason),
            None => Ok(response),
        },
        Err(error) => Err(error.to_string()),
    })
}

/// Записывает, что сборку отдали стоковому MSBuild и почему: каждый такой случай — недоделка движка, и их видно.
pub fn hand_over(command: &str, place: &Path, reason: &str) {
    let write = || -> io::Result<()> {
        let folder = paths::home()?.join("engine");
        fs::create_dir_all(&folder)?;
        let mut file = fs::File::options()
            .create(true)
            .append(true)
            .open(folder.join("handed-over.tsv"))?;
        let now = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap_or_default();
        let reason = reason.replace(['\t', '\n', '\r'], " ");
        let line = format!(
            "{}\t{command}\t{}\t{reason}\n",
            now.as_secs(),
            place.display()
        );
        file.write_all(line.as_bytes())
    };
    // Сборка важнее записи о ней.
    let _ = write();
}

/// Команда `dotnet build`, `dotnet test` или `dotnet restore`, разобранная настолько, насколько движок её понимает.
#[derive(Debug, Default, PartialEq, Eq)]
pub struct Command {
    /// Решение, проект или папка, как написано в команде.
    pub place: Option<PathBuf>,
    pub configuration: Option<String>,
    pub properties: BTreeMap<String, String>,
    pub no_restore: bool,
    /// `dotnet test --no-build`: собирать нечего.
    pub no_build: bool,
    pub is_quiet: bool,
    /// `dotnet restore --force`.
    pub is_forced: bool,
}

/// Ключи `dotnet test`, которые касаются только прогона тестов. Их получит `dotnet test --no-build`.
const TEST_FLAGS: &[&str] = &[
    "--blame",
    "--blame-crash",
    "--blame-crash-collect-always",
    "--blame-hang",
    "--list-tests",
    "-t",
];
const TEST_VALUES: &[&str] = &[
    "--filter",
    "--logger",
    "-l",
    "--settings",
    "-s",
    "--diag",
    "-d",
    "--results-directory",
    "--collect",
    "--environment",
    "-e",
    "--test-adapter-path",
    "--blame-crash-dump-type",
    "--blame-hang-dump-type",
    "--blame-hang-timeout",
];

/// Разбирает команду. Ошибка — ключ, которого движок не выполняет: такую сборку делает MSBuild.
pub fn parse(args: &[OsString]) -> Result<Command, String> {
    let mut words = Vec::new();
    for word in args {
        words.push(word.to_str().ok_or("an argument is not UTF-8")?);
    }
    let (is_test, is_restore, mut rest) = match words.split_first() {
        Some((&"build", rest)) => (false, false, rest),
        Some((&"test", rest)) => (true, false, rest),
        Some((&"restore", rest)) => (false, true, rest),
        _ => return Err("not a build".into()),
    };
    let mut command = Command::default();
    let place = |command: &mut Command, word: &str| match command.place.replace(word.into()) {
        None => Ok(()),
        Some(_) => Err(format!("a second project: {word}")),
    };
    while let Some((&word, tail)) = rest.split_first() {
        rest = tail;
        // Дальше аргументы самих тестов.
        if word == "--" && is_test {
            break;
        }
        // На Unix путь начинается с той же черты, что и ключ MSBuild.
        if !word.starts_with('-') && !(word.starts_with('/') && !Path::new(word).exists()) {
            if word.starts_with('@') {
                return Err(format!("a response file: {word}"));
            }
            place(&mut command, word)?;
            continue;
        }
        let (name, inline) = match word.find(['=', ':']) {
            Some(at) => (&word[..at], Some(&word[at + 1..])),
            None => (word, None),
        };
        let mut value = || match (inline, rest.split_first()) {
            (Some(value), _) => Ok(value),
            (None, Some((&value, tail))) => {
                rest = tail;
                Ok(value)
            }
            _ => Err(format!("no value for {word}")),
        };
        let unsupported = || format!("an option the engine does not support: {word}");
        if is_test && TEST_FLAGS.contains(&name) {
            continue;
        }
        if is_test && TEST_VALUES.contains(&name) {
            value()?;
            continue;
        }
        let key = name.trim_start_matches(['-', '/']).to_ascii_lowercase();
        match key.as_str() {
            // У restore ключ -f значит другое, а конфигурации нет.
            "f" | "force" if is_restore => command.is_forced = true,
            "c" | "configuration" | "framework" | "no-restore" if is_restore => {
                return Err(unsupported());
            }
            "c" | "configuration" => command.configuration = Some(plain(value()?)?.to_owned()),
            // Тот же ключ вида `-p:A=1;B=2`, `--property A=1` и `/p:A=1`.
            "p" | "property" => {
                let text = match word.find(':') {
                    Some(at) => &word[at + 1..],
                    None => value()?,
                };
                for pair in plain(text)?.split(';').filter(|pair| !pair.is_empty()) {
                    let (name, value) = pair.split_once('=').ok_or_else(unsupported)?;
                    command
                        .properties
                        .insert(name.trim().to_owned(), value.to_owned());
                }
            }
            "f" | "framework" => {
                let framework = plain(value()?)?.to_owned();
                command
                    .properties
                    .insert("TargetFramework".into(), framework);
            }
            "no-restore" => command.no_restore = true,
            "no-build" if is_test => command.no_build = true,
            "project" | "solution" if is_test => {
                let path = value()?;
                place(&mut command, path)?;
            }
            "v" | "verbosity" => match value()?.to_ascii_lowercase().as_str() {
                "m" | "minimal" => command.is_quiet = false,
                "q" | "quiet" => command.is_quiet = true,
                _ => return Err(unsupported()),
            },
            "nologo" | "disable-build-servers" | "nr" | "nodereuse" | "m" | "maxcpucount" => {}
            "tl" | "terminallogger"
                if inline.is_some_and(|value| matches!(value, "off" | "false" | "auto")) => {}
            _ => return Err(unsupported()),
        }
    }
    Ok(command)
}

/// MSBuild снимает с таких значений кавычки и разворачивает `%XX`. Движок этого не делает.
fn plain(value: &str) -> Result<&str, String> {
    if value.contains(['%', '"', '\'']) {
        return Err(format!("a value with special characters: {value}"));
    }
    Ok(value)
}

/// Файл, который MSBuild выбрал бы в этой папке. Где его выбор неочевиден, решает он сам.
pub fn target(cwd: &Path, place: Option<&Path>) -> Result<PathBuf, String> {
    let path = place.map_or_else(|| cwd.to_path_buf(), |place| cwd.join(place));
    let extension = |path: &Path| {
        path.extension()
            .map(|it| it.to_string_lossy().to_ascii_lowercase())
            .unwrap_or_default()
    };
    // Путь остаётся таким, каким его написали: MSBuild не раскрывает символические ссылки, и он виден в результате.
    let path = std::path::absolute(&path).map_err(|error| error.to_string())?;
    if path.is_dir() {
        let mut solutions = Vec::new();
        let mut projects = Vec::new();
        for entry in fs::read_dir(&path).map_err(|error| error.to_string())? {
            let file = entry.map_err(|error| error.to_string())?.path();
            match extension(&file).as_str() {
                "sln" | "slnx" => solutions.push(file),
                kind if kind.ends_with("proj") => projects.push(file),
                _ => {}
            }
        }
        return match (solutions.as_slice(), projects.as_slice()) {
            ([one], []) => Ok(one.clone()),
            ([], [one]) if extension(one) == "csproj" => Ok(one.clone()),
            _ => Err(format!("MSBuild chooses the project in {}", path.display())),
        };
    }
    if !path.is_file() {
        return Err(format!("no such file: {}", path.display()));
    }
    match extension(&path).as_str() {
        "sln" | "slnx" | "slnf" | "csproj" => Ok(path),
        _ => Err(format!(
            "not a C# project or a solution: {}",
            path.display()
        )),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn read(line: &str) -> Result<Command, String> {
        parse(&line.split(' ').map(OsString::from).collect::<Vec<_>>())
    }

    #[test]
    fn a_build_with_common_options_is_understood() {
        let command =
            read("build App.slnx -c Release --no-restore -v q -p:A=1;B=2 --property C=3 -m:2")
                .unwrap();
        assert_eq!(command.place, Some("App.slnx".into()));
        assert_eq!(command.configuration.as_deref(), Some("Release"));
        assert!(command.no_restore && command.is_quiet && !command.no_build);
        let pairs: Vec<_> = command
            .properties
            .iter()
            .map(|(name, value)| format!("{name}={value}"))
            .collect();
        assert_eq!(pairs, ["A=1", "B=2", "C=3"]);
        assert_eq!(
            read("build --configuration=Debug")
                .unwrap()
                .configuration
                .as_deref(),
            Some("Debug")
        );
        assert_eq!(
            read("build -f net11.0").unwrap().properties["TargetFramework"],
            "net11.0"
        );
    }

    #[test]
    fn options_of_the_test_run_are_left_to_dotnet_test() {
        let command = read(
            "test Tests --filter A=B --logger trx --no-build --collect:Coverage -- --no-restore -x",
        )
        .unwrap();
        assert_eq!(command.place, Some("Tests".into()));
        assert!(command.no_build && !command.no_restore);
    }

    /// Всё, что меняет результат и движку незнакомо, уходит MSBuild.
    #[test]
    fn an_unknown_option_is_refused() {
        for line in [
            "build -o out",
            "build --no-incremental",
            "build -t:Rebuild",
            "build -bl",
            "build -v n",
            "build -tl:on",
            "build -r linux-x64",
            "build -warnaserror",
            "build -p:A=1%3B2",
            "build -p:Alone",
            "build @args.rsp",
            "build A.csproj B.csproj",
            "build -c",
            "build --filter X",
            "test --unknown",
            "restore --unknown",
            "publish",
        ] {
            assert!(read(line).is_err(), "{line}");
        }
    }

    #[test]
    fn the_target_of_a_folder_is_chosen_only_when_it_is_the_only_one() {
        let temp = tempfile::tempdir().unwrap();
        let folder = temp.path();
        assert!(target(folder, None).is_err());
        fs::write(folder.join("A.csproj"), "").unwrap();
        assert_eq!(target(folder, None), Ok(folder.join("A.csproj")));
        fs::write(folder.join("A.slnx"), "").unwrap();
        assert!(target(folder, None).is_err());
        assert_eq!(
            target(folder, Some(Path::new("A.slnx"))),
            Ok(folder.join("A.slnx"))
        );
        fs::write(folder.join("B.fsproj"), "").unwrap();
        assert!(target(folder, Some(Path::new("B.fsproj"))).is_err());
        assert!(target(folder, Some(Path::new("none"))).is_err());
    }
}
