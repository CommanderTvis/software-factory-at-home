//! Где sfah хранит своё состояние и где лежат воркеры.

use std::path::{Path, PathBuf};
use std::time::Duration;
use std::{env, fs, io};

use sha2::{Digest, Sha256};

use crate::advice::advise;

/// Метка: папку состояния завёл sfah, и `sfah uninstall` вправе удалить всё, что в ней лежит под его именами.
pub const OWNED: &str = "sfah-home";

/// `~/.sfah` или `SFAH_HOME`. Не временная папка: у разных агентов `TMPDIR` бывает разным, а демон один.
/// Папка доступна только пользователю, поэтому закрыто и всё, что лежит внутри: сокеты, кэш, журналы.
/// Папка с чужими файлами не годится: sfah сменил бы ей права, чистил бы в ней `tmp`, а при удалении стёр бы чужие `bin` и `cache`.
pub fn home() -> io::Result<PathBuf> {
    let (path, is_ours) = match env::var_os("SFAH_HOME").filter(|path| !path.is_empty()) {
        // Демон работает в другой папке, и относительный путь означал бы для него другое место.
        Some(path) => (std::path::absolute(path)?, false),
        None => env::home_dir()
            .map(|home| (home.join(".sfah"), true))
            .ok_or_else(|| {
                io::Error::new(io::ErrorKind::NotFound, "the home folder is not found")
            })?,
    };
    // Сначала содержимое, потом метка: соседний процесс кладёт её первой, и непустая папка без неё точно чужая.
    let is_empty = match fs::read_dir(&path) {
        Ok(mut entries) => entries.next().is_none(),
        Err(error) => error.kind() == io::ErrorKind::NotFound,
    };
    let mark = path.join(OWNED);
    if !mark.is_file() {
        if !is_empty && !is_ours {
            return Err(advise(
                format!(
                    "SFAH_HOME={} already holds other files, sfah needs a folder of its own",
                    path.display()
                ),
                "set SFAH_HOME to a new or empty folder, or unset it to use ~/.sfah",
            ));
        }
        private_dir(&path)?;
        fs::write(mark, "")?;
    }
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

/// Расширение файла рядом с копией программы, где записано, откуда она скопирована. Пишет `sfah link` на Windows.
pub const ORIGIN: &str = "origin";

/// Настоящий путь программы. Подмена csc на Windows — копия, а воркеры лежат рядом с оригиналом, и демон запускается им.
pub fn program() -> io::Result<PathBuf> {
    let exe = env::current_exe()?;
    let origin = cfg!(windows)
        .then(|| fs::read_to_string(exe.with_extension(ORIGIN)).ok())
        .flatten()
        .map(PathBuf::from)
        .filter(|path| path.is_file());
    Ok(plain(fs::canonicalize(origin.unwrap_or(exe))?))
}

/// Оригинал, если с тех пор, как с него сняли эту копию, его обновили.
pub fn newer_program() -> Option<PathBuf> {
    if !cfg!(windows) {
        return None;
    }
    let program = program().ok()?;
    let copied = Build::stamp(&env::current_exe().ok()?).ok()?;
    (Build::stamp(&program).ok()? != copied).then_some(program)
}

/// `canonicalize` на Windows отдаёт путь с `\\?\`, а его понимают не все программы, которым он передаётся.
pub fn plain(path: PathBuf) -> PathBuf {
    let Some(text) = path.to_str() else {
        return path;
    };
    if let Some(share) = text.strip_prefix(r"\\?\UNC\") {
        format!(r"\\{share}").into()
    } else if let Some(local) = text.strip_prefix(r"\\?\") {
        local.into()
    } else {
        path
    }
}

/// Сборка sfah на диске: новый CLI не должен попасть к демону старой версии.
pub struct Build {
    exe: PathBuf,
    stamp: String,
}

impl Build {
    pub fn current() -> io::Result<Self> {
        let exe = program()?;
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

    /// Имя, под которым живут сокет и блокировка демона этой сборки. Папка берётся настоящая: на macOS `/tmp` и `/var` —
    /// символические ссылки, регистр в пути может быть любым, а демон у одной папки один.
    pub fn daemon_name(&self, home: &Path) -> String {
        let home = fs::canonicalize(home).unwrap_or_else(|_| home.to_path_buf());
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
    let direct = run.join(format!("{name}.sock"));
    if fits_socket(&direct) {
        return Ok(direct.to_string_lossy().into_owned());
    }
    let short = short_run(home)?;
    Ok(short
        .join(format!("{name}.sock"))
        .to_string_lossy()
        .into_owned())
}

/// Начало адреса, к которому процесс сам допишет свой номер и `.sock`. Место для самого длинного номера учтено заранее:
/// иначе сокет не открывался, и движок Gradle молча не включался.
#[cfg_attr(windows, allow(dead_code))]
pub fn endpoint_of_process(home: &Path, name: &str) -> io::Result<String> {
    let number = u32::MAX.to_string();
    let endpoint = endpoint(home, &format!("{name}{number}"))?;
    let endpoint = endpoint.strip_suffix(".sock").unwrap_or(&endpoint);
    Ok(endpoint
        .strip_suffix(&number)
        .unwrap_or(endpoint)
        .to_owned())
}

/// Длина `sun_path` вместе с нулём в конце: 104 байта на macOS и BSD, 108 на Linux.
const SOCKET_PATH: usize = if cfg!(any(target_os = "linux", target_os = "android")) {
    108
} else {
    104
};

fn fits_socket(path: &Path) -> bool {
    path.as_os_str().len() < SOCKET_PATH
}

/// Папка сокетов, если путь `SFAH_HOME` для них слишком длинный. `TMPDIR` не подходит: у агентов он бывает разным,
/// а на macOS ещё и длинный.
#[cfg(unix)]
pub fn short_run(home: &Path) -> io::Result<PathBuf> {
    use std::os::unix::fs::{DirBuilderExt, MetadataExt};
    let home = fs::canonicalize(home)?;
    let path = Path::new("/tmp").join(format!("sfah-{}", digest(&[&home.to_string_lossy()])));
    match fs::DirBuilder::new().mode(0o700).create(&path) {
        Err(error) if error.kind() != io::ErrorKind::AlreadyExists => return Err(error),
        _ => {}
    }
    // Имя в общей папке предсказуемо, и её мог заранее создать кто угодно, в том числе как ссылку.
    let metadata = fs::symlink_metadata(&path)?;
    // SAFETY: обычный системный вызов.
    let user = unsafe { libc::geteuid() };
    if !metadata.is_dir() || metadata.uid() != user || metadata.mode() & 0o077 != 0 {
        return Err(io::Error::new(
            io::ErrorKind::PermissionDenied,
            format!(
                "{} belongs to another user or is open to others, and the path of SFAH_HOME is too long for a socket",
                path.display()
            ),
        ));
    }
    Ok(path)
}

#[cfg(not(unix))]
pub fn short_run(home: &Path) -> io::Result<PathBuf> {
    Ok(home.join("run"))
}

pub fn daemon_endpoint(home: &Path) -> io::Result<String> {
    endpoint(home, &Build::current()?.daemon_name(home))
}

/// Папка с воркерами: `SFAH_WORKERS`, рядом с программой или в `libexec` установленного пакета.
pub fn workers() -> Option<PathBuf> {
    if let Some(path) = env::var_os("SFAH_WORKERS") {
        return Some(path.into());
    }
    let exe = program().ok()?;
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

    /// Папка любой длины: адрес с номером процесса помещается в сокет и открывается.
    #[cfg(unix)]
    #[test]
    fn a_process_adds_its_number_to_the_endpoint() {
        let temp = tempfile::tempdir().unwrap();
        for length in 1..SOCKET_PATH {
            let home = temp.path().join("h".repeat(length));
            fs::create_dir(&home).unwrap();
            let start = endpoint_of_process(&home, "g0123456789abcdef-").unwrap();
            assert!(start.ends_with("/g0123456789abcdef-"), "{start}");
            let address = PathBuf::from(format!("{start}{}.sock", u32::MAX));
            assert!(fits_socket(&address), "{length}: {}", address.display());
            drop(std::os::unix::net::UnixListener::bind(&address).unwrap());
            fs::remove_file(&address).unwrap();
            let _ = fs::remove_dir(Path::new("/tmp").join(format!(
                "sfah-{}",
                digest(&[&fs::canonicalize(&home).unwrap().to_string_lossy()])
            )));
        }
    }

    #[cfg(unix)]
    #[test]
    fn long_home_gets_a_short_private_socket_directory() {
        use std::os::unix::fs::PermissionsExt;
        let temp = tempfile::tempdir().unwrap();
        let near = endpoint(temp.path(), "d0123456789abcdef").unwrap();
        assert!(near.starts_with(temp.path().to_str().unwrap()), "{near}");

        let home = temp.path().join("длинная папка".repeat(5));
        fs::create_dir(&home).unwrap();
        let far = endpoint(&home, "d0123456789abcdef").unwrap();
        assert!(far.starts_with("/tmp/sfah-") && far.len() < 104, "{far}");
        std::os::unix::net::UnixListener::bind(&far).unwrap();

        // Через ссылку на ту же папку адрес тот же.
        let link = temp.path().join("ссылка на папку".repeat(5));
        std::os::unix::fs::symlink(&home, &link).unwrap();
        assert_eq!(endpoint(&link, "d0123456789abcdef").unwrap(), far);

        // Открытая другим папка не годится.
        let run = Path::new(&far).parent().unwrap();
        fs::set_permissions(run, fs::Permissions::from_mode(0o755)).unwrap();
        assert!(endpoint(&home, "d0123456789abcdef").is_err());
        fs::remove_dir_all(run).unwrap();
    }

    #[test]
    fn plain_drops_the_verbatim_prefix() {
        let of = |path: &str| plain(path.into());
        assert_eq!(of(r"\\?\C:\sfah\sfah.exe"), Path::new(r"C:\sfah\sfah.exe"));
        assert_eq!(of(r"\\?\UNC\host\share"), Path::new(r"\\host\share"));
        assert_eq!(of("/usr/bin/sfah"), Path::new("/usr/bin/sfah"));
    }

    #[test]
    fn digest_separates_parts() {
        assert_ne!(digest(&["ab", "c"]), digest(&["a", "bc"]));
    }
}
