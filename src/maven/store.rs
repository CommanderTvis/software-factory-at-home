//! Хранилище ответов репозиториев: файлы по содержимому и записи по адресу.
//!
//! Файл и запись сначала пишутся рядом под временным именем и переименовываются целиком, поэтому убитый процесс
//! не оставляет наполовину записанного. В именах и записях нет адресов: в них бывают ключи доступа.

use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::BTreeMap;
use std::io;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

/// Сколько лежит то, чем никто не пользуется.
const KEPT: Duration = Duration::from_secs(30 * 24 * 3600);
/// Чаще этого время последнего использования не обновляется.
const TOUCH: Duration = Duration::from_secs(24 * 3600);

/// Успешный ответ репозитория.
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct Entry {
    /// SHA-256 содержимого, оно же имя файла.
    pub file: String,
    pub sha1: String,
    pub size: u64,
    /// Заголовки, которые читает Gradle, имена строчными.
    pub headers: BTreeMap<String, String>,
    /// Последняя часть адреса после перенаправлений: Gradle берёт из неё имя файла.
    pub name: String,
    /// Когда репозиторий последний раз подтвердил этот ответ, мс от 1970 года.
    pub confirmed: u64,
}

pub struct Store {
    root: PathBuf,
    numbers: AtomicU64,
}

pub fn now() -> u64 {
    let passed = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default();
    u64::try_from(passed.as_millis()).unwrap_or(u64::MAX)
}

pub fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{byte:02x}")).collect()
}

impl Store {
    pub fn open(root: PathBuf) -> io::Result<Self> {
        for name in ["files", "urls", "tmp"] {
            crate::paths::private_dir(&root.join(name))?;
        }
        Ok(Self {
            root,
            numbers: AtomicU64::new(0),
        })
    }

    /// Имя записи. Ответ на запрос с паролем виден только тому, кто пришёл с тем же паролем.
    pub fn key(url: &str, secret: &str) -> String {
        let mut hash = Sha256::new();
        hash.update((url.len() as u64).to_le_bytes());
        hash.update(url);
        if !super::fault::is("password") {
            hash.update(secret);
        }
        hex(&hash.finalize())
    }

    fn place(&self, kind: &str, name: &str) -> PathBuf {
        self.root.join(kind).join(&name[..2]).join(&name[2..])
    }

    pub fn file(&self, entry: &Entry) -> PathBuf {
        self.place("files", &entry.file)
    }

    /// Новый временный файл. Имя своё у каждого процесса и каждой загрузки.
    pub fn temporary(&self) -> PathBuf {
        let number = self.numbers.fetch_add(1, Ordering::Relaxed);
        self.root
            .join("tmp")
            .join(format!("{}-{number}", std::process::id()))
    }

    fn put(&self, temporary: &Path, target: &Path) -> io::Result<()> {
        if let Some(folder) = target.parent() {
            std::fs::create_dir_all(folder)?;
        }
        std::fs::rename(temporary, target)
    }

    /// Ставит на место скачанный файл и запись о нём. Файл первым: запись без файла была бы ложью.
    pub fn save(&self, key: &str, entry: &Entry, temporary: &Path) -> io::Result<()> {
        self.put(temporary, &self.file(entry))?;
        self.describe(key, entry)
    }

    pub fn describe(&self, key: &str, entry: &Entry) -> io::Result<()> {
        let temporary = self.temporary();
        std::fs::write(&temporary, serde_json::to_vec(entry)?)?;
        self.put(&temporary, &self.place("urls", key))
    }

    /// Запись, если её файл на месте и той же длины.
    pub fn find(&self, key: &str) -> Option<Entry> {
        let path = self.place("urls", key);
        let entry: Entry = serde_json::from_slice(&std::fs::read(&path).ok()?).ok()?;
        if entry.file.len() != 64 || !entry.file.bytes().all(|it| it.is_ascii_hexdigit()) {
            return None;
        }
        let file = self.file(&entry);
        if std::fs::metadata(&file).ok()?.len() != entry.size {
            return None;
        }
        touch(&path);
        touch(&file);
        Some(entry)
    }

    /// Удаляет давно не нужное и временные файлы прошлых процессов.
    pub fn sweep(&self) {
        for (kind, age) in [("tmp", TOUCH), ("urls", KEPT), ("files", KEPT)] {
            sweep(&self.root.join(kind), age);
        }
    }
}

fn age(path: &Path) -> Option<Duration> {
    std::fs::metadata(path)
        .and_then(|it| it.modified())
        .ok()?
        .elapsed()
        .ok()
}

fn touch(path: &Path) {
    if age(path).is_some_and(|age| age > TOUCH) {
        let file = std::fs::File::options().append(true).open(path);
        let _ = file.and_then(|it| it.set_modified(SystemTime::now()));
    }
}

fn sweep(folder: &Path, limit: Duration) {
    for entry in std::fs::read_dir(folder).into_iter().flatten().flatten() {
        let path = entry.path();
        if path.is_dir() {
            sweep(&path, limit);
        } else if age(&path).is_some_and(|age| age > limit) {
            let _ = std::fs::remove_file(&path);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn saved(store: &Store, key: &str) -> Entry {
        let entry = Entry {
            file: hex(&Sha256::digest(b"text")),
            size: 4,
            ..Entry::default()
        };
        let temporary = store.temporary();
        std::fs::write(&temporary, b"text").unwrap();
        store.save(key, &entry, &temporary).unwrap();
        entry
    }

    #[test]
    fn answer_is_found_only_when_its_file_is_whole() {
        let temp = tempfile::tempdir().unwrap();
        let store = Store::open(temp.path().join("maven")).unwrap();
        let key = Store::key("https://host/a.jar", "");
        assert!(store.find(&key).is_none());
        let entry = saved(&store, &key);
        assert_eq!(store.find(&key), Some(entry.clone()));
        std::fs::write(store.file(&entry), b"te").unwrap();
        assert!(store.find(&key).is_none());
    }

    #[test]
    fn answers_for_different_passwords_are_apart() {
        let open = Store::key("https://host/a.jar", "");
        assert_ne!(open, Store::key("https://host/a.jar", "Basic x"));
    }
}
