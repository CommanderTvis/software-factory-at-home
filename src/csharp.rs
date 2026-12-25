//! Адаптер C#: находит SDK проекта, воркер для него и стоковый csc.

use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::{env, fs, io};

use serde::{Deserialize, Serialize};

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
        Some(WorkerSpec {
            id: format!(
                "{id}-{}",
                paths::digest(&[&text(&self.dotnet), &text(&program)])
            ),
            program: text(&self.dotnet),
            args: vec![
                "exec".into(),
                text(&program),
                "--roslyn".into(),
                text(&self.roslyn()),
                "--sdk".into(),
                self.version.clone(),
                "--dotnet".into(),
                text(&self.dotnet),
            ],
        })
    }

    /// SDK, который `dotnet` выберет в этой папке с учётом `global.json`.
    pub fn find(cwd: &Path) -> io::Result<Self> {
        let dotnet = which("dotnet")
            .ok_or_else(|| io::Error::new(io::ErrorKind::NotFound, "dotnet не найден в PATH"))?;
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
        let sdk = Self::ask(&dotnet, cwd)?;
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
                Err(io::Error::other(
                    String::from_utf8_lossy(&output.stderr).trim().to_owned(),
                ))
            }
        };
        let version = run("--version")?.trim().to_owned();
        let installed = run("--list-sdks")?;
        // `dotnet` из PATH может оказаться обёрткой менеджера версий, а нужен настоящий: он стоит рядом с папкой sdk.
        let root = sdk_root(&installed, &version).ok_or_else(|| {
            io::Error::other(format!("SDK {version} нет в выводе dotnet --list-sdks"))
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

/// Из строки `11.0.100 [/usr/share/dotnet/sdk]` получает `/usr/share/dotnet`.
fn sdk_root(installed: &str, version: &str) -> Option<PathBuf> {
    installed.lines().find_map(|line| {
        let (found, path) = line.split_once(' ')?;
        let path = path.trim().strip_prefix('[')?.strip_suffix(']')?;
        (found == version).then(|| Path::new(path).parent().map(Path::to_path_buf))?
    })
}

fn which(name: &str) -> Option<PathBuf> {
    let file = if cfg!(windows) {
        format!("{name}.exe")
    } else {
        name.to_owned()
    };
    env::split_paths(&env::var_os("PATH")?)
        .map(|directory| directory.join(&file))
        .find(|path| path.is_file())
}

/// Компилятор, вместо которого запущена подмена. Переменную задаёт файл, который создаёт `sfah link`.
pub struct Replaced {
    pub sdk: Sdk,
}

impl Replaced {
    pub fn from_env() -> Option<Self> {
        let directory = PathBuf::from(env::var_os("SFAH_SDK_DIR")?);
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
        command
    }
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
}
