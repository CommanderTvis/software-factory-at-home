//! Адаптер C#: находит SDK проекта, воркер для него и стоковый csc.

use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::{env, fs, io};

use serde::{Deserialize, Serialize};

use crate::advice::advise;
use crate::paths;
use crate::protocol::WorkerSpec;

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Sdk {
    pub version: String,
    pub dotnet: PathBuf,
}

impl Sdk {
    pub fn directory(&self) -> PathBuf {
        self.dotnet
            .parent()
            .unwrap_or(Path::new(""))
            .join("sdk")
            .join(&self.version)
    }

    pub fn roslyn(&self) -> PathBuf {
        self.directory().join("Roslyn/bincore")
    }

    /// Воркер, собранный ровно с тем Roslyn, что лежит в этом SDK.
    pub fn worker(&self) -> Option<WorkerSpec> {
        let id = format!("roslyn-{}", self.version);
        let program = paths::workers()?.join(&id).join("sfah-worker-roslyn.dll");
        if !program.is_file() {
            return None;
        }
        let text = |path: &Path| path.to_string_lossy().into_owned();
        // Рядом лежит тот же воркер в машинном коде. Чужие анализаторы он отдаёт воркеру со средой выполнения сам.
        let compiled =
            program.with_file_name(format!("sfah-worker-native{}", env::consts::EXE_SUFFIX));
        let native =
            env::var_os("SFAH_NATIVE").is_none_or(|value| value != "0") && starts(&compiled);
        let (starter, mut args) = if native {
            (compiled, vec![])
        } else {
            (self.dotnet.clone(), vec!["exec".into(), text(&program)])
        };
        // `sfah check` берёт `dotnet` из PATH, а подмена csc — из пути SDK: на Windows это бывают короткое и длинное имя
        // одной папки, и без этого демон поднимал по воркеру на каждое.
        let same =
            |path: &Path| fs::canonicalize(path).map_or_else(|_| text(path), |real| text(&real));
        Some(WorkerSpec {
            id: format!(
                "{id}-{}",
                paths::digest(&[
                    &same(&self.dotnet),
                    &text(if native { &starter } else { &program })
                ])
            ),
            program: text(&starter),
            args: {
                args.extend([
                    "--roslyn".into(),
                    text(&self.roslyn()),
                    "--sdk".into(),
                    self.version.clone(),
                    "--dotnet".into(),
                    text(&self.dotnet),
                ]);
                args
            },
        })
    }

    /// SDK, который `dotnet` выберет в этой папке с учётом `global.json`.
    pub fn find(cwd: &Path) -> io::Result<Self> {
        let dotnet = crate::dotnet::real_dotnet()
            .or_else(installed_dotnet)
            .ok_or_else(|| {
                advise(
                    "dotnet is neither in PATH nor where its installer and Homebrew put it",
                    "a .NET SDK is needed, dotnet build does not work without it either",
                )
            })?;
        Self::of(&dotnet, cwd)
    }

    /// То же для известной программы `dotnet`.
    pub fn of(dotnet: &Path, cwd: &Path) -> io::Result<Self> {
        let pinned = cwd
            .ancestors()
            .map(|path| path.join("global.json"))
            .find(|path| path.is_file());
        let content = pinned
            .and_then(|path| fs::read_to_string(path).ok())
            .unwrap_or_default();
        let cache = paths::home()?
            .join("cache/sdk")
            .join(paths::digest(&[&dotnet.to_string_lossy(), &content]));

        if let Some((sdk, stamp)) = fs::read(&cache)
            .ok()
            .and_then(|bytes| serde_json::from_slice::<(Self, u128)>(&bytes).ok())
            && sdk.stamp() == Some(stamp)
        {
            return Ok(sdk);
        }
        let sdk = Self::ask(dotnet, cwd)?;
        if let (Some(parent), Some(stamp)) = (cache.parent(), sdk.stamp()) {
            fs::create_dir_all(parent)?;
            fs::write(&cache, serde_json::to_vec(&(&sdk, stamp))?)?;
        }
        Ok(sdk)
    }

    /// Время изменения папки `sdk`: установка или удаление любого SDK может изменить выбор.
    fn stamp(&self) -> Option<u128> {
        let modified = fs::metadata(self.directory().parent()?)
            .ok()?
            .modified()
            .ok()?;
        self.directory().is_dir().then_some(
            modified
                .duration_since(std::time::UNIX_EPOCH)
                .ok()?
                .as_nanos(),
        )
    }

    fn ask(dotnet: &Path, cwd: &Path) -> io::Result<Self> {
        let run = |argument: &str| -> io::Result<String> {
            let output = Command::new(dotnet)
                .arg(argument)
                .current_dir(cwd)
                .output()?;
            if output.status.success() {
                Ok(String::from_utf8_lossy(&output.stdout).into_owned())
            } else {
                Err(advise(
                    resolution_failure(&String::from_utf8_lossy(&output.stderr)),
                    "this .NET SDK is needed, or another version in global.json; dotnet build does not work without it either",
                ))
            }
        };
        let version = run("--version")?.trim().to_owned();
        let installed = run("--list-sdks")?;
        // `dotnet` из PATH может оказаться обёрткой менеджера версий, а нужен настоящий: он стоит рядом с папкой sdk.
        let root = sdk_root(&installed, &version).ok_or_else(|| {
            io::Error::other(format!("dotnet --list-sdks does not list SDK {version}"))
        })?;
        Ok(Self {
            version,
            dotnet: root.join(if cfg!(windows) {
                "dotnet.exe"
            } else {
                "dotnet"
            }),
        })
    }
}

/// Что проверять по пути от пользователя.
#[derive(Debug, PartialEq)]
pub struct Selection {
    /// Решение или проект.
    pub target: PathBuf,
    /// Диагностики показываются только для этого файла или папки.
    pub only: Option<PathBuf>,
}

/// Выбирает решение или проект для абсолютного пути.
///
/// Решение или проект берётся как есть. Для папки это файл в ней или выше, а если там нет, то единственный
/// ниже. Для исходника это его проект. Выше корня worktree поиск не идёт.
pub fn select(path: &Path) -> Result<Selection, String> {
    let whole = |target| Selection { target, only: None };
    if path.is_file() {
        if matches!(extension(path), "sln" | "slnx" | "slnf" | "csproj") {
            return Ok(whole(path.to_path_buf()));
        }
        let directory = path.parent().unwrap_or(path);
        let target = match above(directory, &["csproj"])? {
            Some(found) => found,
            None => above(directory, &["slnx", "sln"])?
                .ok_or_else(|| format!("no C# project for {}", path.display()))?,
        };
        return Ok(Selection {
            target,
            only: Some(path.to_path_buf()),
        });
    }
    if !path.is_dir() {
        return Err(format!("no such file or folder: {}", path.display()));
    }
    if let Some(target) = above(path, &["slnx", "sln", "csproj"])? {
        // Своя папка решения или проекта проверяется целиком, вложенная сужает показ.
        let only = (target.parent() != Some(path)).then(|| path.to_path_buf());
        return Ok(Selection { target, only });
    }
    let mut level = vec![path.to_path_buf()];
    for _ in 0..4 {
        level = level.iter().flat_map(|d| subdirectories(d)).collect();
        for extensions in [&["slnx", "sln"][..], &["csproj"]] {
            let mut found: Vec<_> = level.iter().flat_map(|d| files(d, extensions)).collect();
            found.sort();
            match found.len() {
                0 => {}
                1 => return Ok(whole(found.remove(0))),
                _ => return Err(ambiguous(&found)),
            }
        }
    }
    Err(format!(
        "no C# solution or project found for {}",
        path.display()
    ))
}

fn above(start: &Path, extensions: &[&str]) -> Result<Option<PathBuf>, String> {
    let root = paths::worktree_root(start);
    for directory in start.ancestors() {
        for extension in extensions {
            let mut found = files(directory, &[extension]);
            match found.len() {
                0 => {}
                1 => return Ok(found.pop()),
                _ => return Err(ambiguous(&found)),
            }
        }
        if directory == root && root.join(".git").exists() {
            break;
        }
    }
    Ok(None)
}

const AMBIGUOUS: &str = "several files match";

/// Проектов C# здесь несколько, а не ни одного.
pub fn is_ambiguous(reason: &str) -> bool {
    reason.starts_with(AMBIGUOUS)
}

fn ambiguous(found: &[PathBuf]) -> String {
    let names: Vec<_> = found.iter().map(|p| p.display().to_string()).collect();
    format!(
        "{AMBIGUOUS}, name one: sfah check <file>\n  {}",
        names.join("\n  ")
    )
}

fn extension(path: &Path) -> &str {
    path.extension().and_then(|e| e.to_str()).unwrap_or("")
}

fn files(directory: &Path, extensions: &[&str]) -> Vec<PathBuf> {
    let Ok(entries) = fs::read_dir(directory) else {
        return Vec::new();
    };
    let mut found: Vec<_> = entries
        .flatten()
        .map(|entry| entry.path())
        .filter(|path| extensions.contains(&extension(path)) && path.is_file())
        .collect();
    found.sort();
    found
}

fn subdirectories(directory: &Path) -> Vec<PathBuf> {
    let Ok(entries) = fs::read_dir(directory) else {
        return Vec::new();
    };
    entries
        .flatten()
        .filter(|entry| entry.file_type().is_ok_and(|kind| kind.is_dir()))
        .filter(|entry| {
            let name = entry.file_name();
            let name = name.to_string_lossy();
            !name.starts_with('.')
                && !matches!(name.as_ref(), "bin" | "obj" | "node_modules" | "artifacts")
        })
        .map(|entry| entry.path())
        .collect()
}

/// Корень, внутри которого живут пути проекта: worktree, а вне git папка ближайшего сверху решения.
pub fn root(target: &Path) -> PathBuf {
    let directory = target.parent().unwrap_or(target);
    let worktree = paths::worktree_root(directory);
    if worktree.join(".git").exists() {
        return worktree;
    }
    directory
        .ancestors()
        .find(|d| !files(d, &["slnx", "sln"]).is_empty())
        .unwrap_or(directory)
        .to_path_buf()
}

/// Проекты C# решения или сам проект.
pub fn projects(target: &Path) -> Vec<PathBuf> {
    if extension(target) == "csproj" {
        return vec![target.to_path_buf()];
    }
    let directory = target.parent().unwrap_or(target);
    // В `.sln`, `.slnx` и `.slnf` пути проектов стоят в кавычках.
    fs::read_to_string(target)
        .unwrap_or_default()
        .split('"')
        .filter(|part| part.ends_with(".csproj"))
        .map(|part| {
            let part = part.replace("\\\\", "/").replace('\\', "/");
            directory.join(part)
        })
        .filter(|path| path.is_file())
        .collect()
}

/// Из многострочного отказа `dotnet` выбрать SDK получает одну строку.
fn resolution_failure(errors: &str) -> String {
    let field = |name: &str| errors.lines().find_map(|line| line.strip_prefix(name));
    match (
        field("Requested SDK version: "),
        field("global.json file: "),
    ) {
        (Some(version), Some(file)) => {
            format!(".NET SDK {version}, which {file} requires, is not installed")
        }
        _ => errors.trim().to_owned(),
    }
}

/// Из строки `11.0.100 [/usr/share/dotnet/sdk]` получает `/usr/share/dotnet`.
fn sdk_root(installed: &str, version: &str) -> Option<PathBuf> {
    installed.lines().find_map(|line| {
        let (found, path) = line.split_once(' ')?;
        let path = path.trim().strip_prefix('[')?.strip_suffix(']')?;
        (found == version).then(|| Path::new(path).parent().map(Path::to_path_buf))?
    })
}

/// `dotnet` без PATH. Программа, открытая на macOS из Dock, получает короткий PATH без него, а вместе с ней и её агенты.
fn installed_dotnet() -> Option<PathBuf> {
    if cfg!(windows) {
        return None;
    }
    // Туда установщик записывает папку, если она не обычная.
    let recorded = |name: &str| {
        let text = fs::read_to_string(Path::new("/etc/dotnet").join(name)).ok()?;
        Some(PathBuf::from(text.lines().next()?.trim()))
    };
    let native = if cfg!(target_arch = "aarch64") {
        "install_location_arm64"
    } else {
        "install_location_x64"
    };
    [
        env::var_os("DOTNET_ROOT").map(PathBuf::from),
        recorded(native),
        recorded("install_location"),
        Some("/usr/local/share/dotnet".into()),
        Some("/opt/homebrew/bin".into()),
        Some("/usr/local/bin".into()),
        env::home_dir().map(|home| home.join(".dotnet")),
        Some("/usr/share/dotnet".into()),
        Some("/usr/lib/dotnet".into()),
    ]
    .into_iter()
    .flatten()
    .map(|directory| directory.join("dotnet"))
    .find(|path| path.is_file())
}

pub fn which(name: &str) -> Option<PathBuf> {
    let file = if cfg!(windows) {
        format!("{name}.exe")
    } else {
        name.to_owned()
    };
    env::split_paths(&env::var_os("PATH")?)
        .map(|directory| directory.join(&file))
        .find(|path| path.is_file())
}

/// Компилятор, вместо которого запущена подмена. Переменную задаёт файл, который создаёт `sfah link`. Сборкам-спутникам
/// с переводами SDK её не передаёт, и там остаётся переменная, которую команда dotnet задаёт всей сборке.
pub struct Replaced {
    pub sdk: Sdk,
}

impl Replaced {
    pub fn from_env() -> Option<Self> {
        let directory =
            env::var_os("SFAH_SDK_DIR").or_else(|| env::var_os("MSBuildExtensionsPath"))?;
        // Второе значение кончается разделителем, а у первого это не гарантировано: компоненты пути его отбросят.
        let directory: PathBuf = PathBuf::from(directory).components().collect();
        let version = directory.file_name()?.to_string_lossy().into_owned();
        let dotnet = directory.parent()?.parent()?.join(if cfg!(windows) {
            "dotnet.exe"
        } else {
            "dotnet"
        });
        Some(Self {
            sdk: Sdk { version, dotnet },
        })
    }

    /// Команда стокового csc с теми же аргументами.
    pub fn stock(&self, args: &[OsString]) -> Command {
        let mut command = Command::new(&self.sdk.dotnet);
        command
            .arg("exec")
            .arg(self.sdk.roslyn().join("csc.dll"))
            .args(args);
        // Входы компиляции движок знает из команды, следить за ней незачем: иначе её исходники выглядели бы прочитанными неизвестно кем.
        if env::var_os("SFAH_TRACE_DIR").is_some() {
            command
                .env_remove("LD_PRELOAD")
                .env_remove("SFAH_TRACE_DIR");
        }
        command
    }
}

/// Воркер в машинном коде поставлен, но на этой системе не запускается, и вместо него работает другой. Имя воркера — из [`WorkerSpec`].
pub fn native_refuses(id: &str) -> bool {
    let Some((folder, _)) = id
        .rsplit_once('-')
        .filter(|(folder, _)| folder.starts_with("roslyn-"))
    else {
        return false;
    };
    let program = paths::workers().map(|workers| {
        let name = format!("sfah-worker-native{}", env::consts::EXE_SUFFIX);
        workers.join(folder).join(name)
    });
    program.is_some_and(|program| program.is_file() && !starts(&program))
}

/// Есть ли этот воркер в машинном коде и запускается ли он на этой системе: он собран с glibc не старше некоторой, а на Alpine glibc нет вовсе.
/// Ответ запоминается, пока файл прежний.
fn starts(program: &Path) -> bool {
    let Some(stamp) = fs::metadata(program)
        .ok()
        .and_then(|data| Some((data.len(), data.modified().ok()?)))
    else {
        return false;
    };
    let known = paths::home().ok().map(|home| {
        home.join("cache/native").join(paths::digest(&[
            &program.to_string_lossy(),
            &format!("{stamp:?}"),
        ]))
    });
    if let Some(answer) = known.as_ref().and_then(|path| fs::read(path).ok()) {
        return answer == b"starts";
    }
    let answer = Command::new(program)
        .arg("--probe")
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .status();
    // Нехватка памяти или процессов пройдёт, поэтому такой отказ не запоминается.
    let starts = match &answer {
        Ok(status) if status.code().is_none() => return false,
        Ok(status) => status.success(),
        Err(error) if error.kind() == io::ErrorKind::NotFound => false,
        Err(_) => return false,
    };
    if let Some(path) = known
        && let Some(folder) = path.parent()
        && fs::create_dir_all(folder).is_ok()
    {
        // Без записи проверка просто повторится.
        let _ = fs::write(path, if starts { "starts" } else { "fails" });
    }
    starts
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sdk_root_reads_paths_with_spaces() {
        let list = "10.0.404 [/opt/dot net/sdk]\n11.0.100 [/usr/share/dotnet/sdk]\n";
        assert_eq!(sdk_root(list, "10.0.404"), Some("/opt/dot net".into()));
        assert_eq!(sdk_root(list, "11.0.100"), Some("/usr/share/dotnet".into()));
        assert_eq!(sdk_root(list, "11.0.1"), None);
    }

    #[test]
    fn selection_follows_solution_project_and_file() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("tree");
        for path in ["app/sub/A.cs", "app/App.csproj", "all.slnx", "other/x.txt"] {
            let path = root.join(path);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, "<Project Path=\"app/App.csproj\" />").unwrap();
        }
        fs::create_dir(root.join(".git")).unwrap();
        let pick = |path: &str| {
            let selection = select(&root.join(path)).unwrap();
            (selection.target, selection.only)
        };
        let (solution, project) = (root.join("all.slnx"), root.join("app/App.csproj"));
        assert_eq!(pick(""), (solution.clone(), None));
        assert_eq!(pick("app"), (project.clone(), None));
        assert_eq!(
            pick("app/sub"),
            (project.clone(), Some(root.join("app/sub")))
        );
        assert_eq!(
            pick("app/sub/A.cs"),
            (project.clone(), Some(root.join("app/sub/A.cs")))
        );
        assert_eq!(pick("other"), (solution.clone(), Some(root.join("other"))));
        assert_eq!(projects(&solution), vec![project]);
        assert!(select(&root.join("missing")).is_err());

        fs::remove_file(&solution).unwrap();
        assert_eq!(pick("").0, root.join("app/App.csproj"));
        fs::write(root.join("app/Second.csproj"), "").unwrap();
        assert!(
            select(&root.join("app"))
                .unwrap_err()
                .contains("Second.csproj")
        );
    }
}
