//! Где sfah хранит своё состояние и где лежат воркеры.

use std::path::{Path, PathBuf};
use std::{env, fs, io};

use interprocess::local_socket::Name;
#[cfg(unix)]
use interprocess::local_socket::{GenericFilePath, ToFsName};
#[cfg(windows)]
use interprocess::local_socket::{GenericNamespaced, ToNsName};
use sha2::{Digest, Sha256};

/// `~/.sfah` или `SFAH_HOME`. Не временная папка: у разных агентов `TMPDIR` бывает разным, а демон один.
pub fn home() -> io::Result<PathBuf> {
    if let Some(path) = env::var_os("SFAH_HOME") {
        return Ok(path.into());
    }
    env::home_dir()
        .map(|home| home.join(".sfah"))
        .ok_or_else(|| io::Error::new(io::ErrorKind::NotFound, "не найдена домашняя папка"))
}

pub fn private_dir(path: &Path) -> io::Result<()> {
    fs::create_dir_all(path)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fs::set_permissions(path, fs::Permissions::from_mode(0o700))?;
    }
    Ok(())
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

/// Отличает сборки sfah друг от друга: новый CLI не должен попасть к демону старой версии.
fn build_id(home: &Path) -> io::Result<String> {
    let exe = fs::canonicalize(env::current_exe()?)?;
    let modified = fs::metadata(&exe)?.modified()?;
    let stamp = modified
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_nanos();
    Ok(digest(&[
        &home.to_string_lossy(),
        &exe.to_string_lossy(),
        &stamp.to_string(),
    ]))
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
    endpoint(home, &build_id(home)?)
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
