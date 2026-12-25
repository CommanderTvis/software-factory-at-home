//! Где sfah хранит своё состояние и где лежат воркеры.

use std::path::{Path, PathBuf};
use std::time::Duration;
use std::{env, fs, io};

use interprocess::local_socket::Name;
#[cfg(unix)]
use interprocess::local_socket::{GenericFilePath, ToFsName};
#[cfg(windows)]
use interprocess::local_socket::{GenericNamespaced, ToNsName};
use sha2::{Digest, Sha256};

/// `~/.sfah` или `SFAH_HOME`. Не временная папка: у разных агентов `TMPDIR` бывает разным, а демон один.
/// Папка доступна только пользователю, поэтому закрыто и всё, что лежит внутри: сокеты, кэш, журналы.
pub fn home() -> io::Result<PathBuf> {
    let path = match env::var_os("SFAH_HOME").filter(|path| !path.is_empty()) {
        // Демон работает в другой папке, и относительный путь означал бы для него другое место.
        Some(path) => std::path::absolute(path)?,
        None => env::home_dir()
            .map(|home| home.join(".sfah"))
            .ok_or_else(|| io::Error::new(io::ErrorKind::NotFound, "не найдена домашняя папка"))?,
    };
    private_dir(&path)?;
    Ok(path)
}

pub fn private_dir(path: &Path) -> io::Result<()> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::{DirBuilderExt, PermissionsExt};
        if let Ok(metadata) = fs::metadata(path)
            && metadata.is_dir()
            && metadata.permissions().mode() & 0o777 == 0o700
        {
            return Ok(());
        }
        fs::DirBuilder::new()
            .recursive(true)
            .mode(0o700)
            .create(path)?;
        // Папка могла существовать и раньше. Чужую папку закрыть не получится, и это ошибка.
        fs::set_permissions(path, fs::Permissions::from_mode(0o700))
    }
    #[cfg(not(unix))]
    fs::create_dir_all(path)
}

/// Предел из `SFAH_LIMITS` (`имя=число` через запятую) или значение по умолчанию. Нужен тестам: время в миллисекундах.
pub fn limit(name: &str, default: u64) -> u64 {
    env::var("SFAH_LIMITS")
        .ok()
        .and_then(|limits| {
            limits.split(',').find_map(|limit| {
                let (key, value) = limit.split_once('=')?;
                (key == name).then(|| value.parse().ok())?
            })
        })
        .unwrap_or(default)
}

pub fn time_limit(name: &str, default: Duration) -> Duration {
    let default = u64::try_from(default.as_millis()).unwrap_or(u64::MAX);
    Duration::from_millis(limit(name, default))
}

pub fn digest(parts: &[&str]) -> String {
    let mut hash = Sha256::new();
    for part in parts {
        hash.update((part.len() as u64).to_le_bytes());
        hash.update(part.as_bytes());
    }
    hash.finalize()
        .iter()
        .take(8)
        .map(|byte| format!("{byte:02x}"))
        .collect()
}

/// Сборка sfah на диске: новый CLI не должен попасть к демону старой версии.
pub struct Build {
    exe: PathBuf,
    stamp: String,
}

impl Build {
    pub fn current() -> io::Result<Self> {
        let exe = fs::canonicalize(env::current_exe()?)?;
        let stamp = Self::stamp(&exe)?;
        Ok(Self { exe, stamp })
    }

    fn stamp(exe: &Path) -> io::Result<String> {
        let metadata = fs::metadata(exe)?;
        let modified = metadata
            .modified()?
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        // На Windows подмена csc — копия программы: путь у неё другой, а размер и время те же.
        let path = if cfg!(windows) {
            "".into()
        } else {
            exe.to_string_lossy()
        };
        Ok(digest(&[
            &path,
            env!("CARGO_PKG_VERSION"),
            &metadata.len().to_string(),
            &modified.to_string(),
        ]))
    }

    /// Программу обновили или удалили, и новые клиенты придут уже к другому демону.
    pub fn is_replaced(&self) -> bool {
        Self::stamp(&self.exe).map_or(true, |stamp| stamp != self.stamp)
    }

    /// Имя, под которым живут сокет и блокировка демона этой сборки.
    pub fn daemon_name(&self, home: &Path) -> String {
        format!("d{}", digest(&[&home.to_string_lossy(), &self.stamp]))
    }
}

/// Адрес сокета на macOS и Linux или имя канала на Windows.
pub fn endpoint(home: &Path, name: &str) -> io::Result<String> {
    if cfg!(windows) {
        return Ok(format!("sfah-{name}"));
    }
    let run = home.join("run");
    private_dir(&run)?;
    Ok(run
        .join(format!("{name}.sock"))
        .to_string_lossy()
        .into_owned())
}

pub fn daemon_endpoint(home: &Path) -> io::Result<String> {
    endpoint(home, &Build::current()?.daemon_name(home))
}

pub fn socket_name(endpoint: &str) -> io::Result<Name<'_>> {
    #[cfg(unix)]
    return endpoint.to_fs_name::<GenericFilePath>();
    #[cfg(windows)]
    return endpoint.to_ns_name::<GenericNamespaced>();
}

/// Папка с воркерами: `SFAH_WORKERS`, рядом с программой или в `libexec` установленного пакета.
pub fn workers() -> Option<PathBuf> {
    if let Some(path) = env::var_os("SFAH_WORKERS") {
        return Some(path.into());
    }
    let exe = fs::canonicalize(env::current_exe().ok()?).ok()?;
    let directory = exe.parent()?;
    [
        directory.join("workers"),
        directory.join("../libexec/sfah/workers"),
    ]
    .into_iter()
    .find(|path| path.is_dir())
}

/// Корень worktree: ближайшая сверху папка с `.git` (в worktree это файл). Вне git корень — сама папка.
pub fn worktree_root(cwd: &Path) -> PathBuf {
    cwd.ancestors()
        .find(|path| path.join(".git").exists())
        .unwrap_or(cwd)
        .to_path_buf()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn worktree_root_accepts_git_file_and_directory() {
        let temp = tempfile::tempdir().unwrap();
        let nested = temp.path().join("tree/src/app");
        fs::create_dir_all(&nested).unwrap();
        fs::write(temp.path().join("tree/.git"), "gitdir: elsewhere").unwrap();
        assert_eq!(worktree_root(&nested), temp.path().join("tree"));
    }

    #[test]
    fn digest_separates_parts() {
        assert_ne!(digest(&["ab", "c"]), digest(&["a", "bc"]));
    }
}
