//! Описания (nuspec) версий, которые участвовали в решении, но проиграли.
//!
//! Штатный restore скачивает такие пакеты целиком и в следующий раз читает их из папки пакетов. Движок их не качает,
//! поэтому помнит сами описания, иначе каждый новый worktree снова спрашивал бы источники.

use super::text::key;
use super::version::Version;
use crate::paths;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

pub struct Descriptions {
    folder: PathBuf,
    /// Папка пакетов, вместе с которой описания живут.
    packages: PathBuf,
    fetched: Mutex<Vec<(String, Version, Vec<u8>)>>,
}

impl Descriptions {
    /// Описания общие только у одинаковых источников и одной папки пакетов.
    pub fn new(home: &Path, packages: &Path, sources: &[String]) -> Self {
        let root = packages.to_string_lossy();
        let mut parts = vec![&*root];
        parts.extend(sources.iter().map(String::as_str));
        Self {
            folder: home.join("nuspecs").join(paths::digest(&parts)),
            packages: packages.to_path_buf(),
            fetched: Mutex::default(),
        }
    }

    fn path(&self, id: &str, version: &Version) -> PathBuf {
        self.folder
            .join(key(id))
            .join(format!("{}.nuspec", version.folder()))
    }

    /// Папку пакета удаляют, чтобы поставить ту же версию заново: описание старше этой папки не годится.
    pub fn get(&self, id: &str, version: &Version) -> Option<Vec<u8>> {
        let path = self.path(id, version);
        let written = std::fs::metadata(&path).and_then(|it| it.modified()).ok()?;
        let package = std::fs::metadata(self.packages.join(id.to_lowercase()));
        let created = package.and_then(|it| it.created()).ok()?;
        (created <= written)
            .then(|| std::fs::read(&path).ok())
            .flatten()
    }

    pub fn add(&self, id: &str, version: &Version, bytes: &[u8]) {
        let entry = (id.to_string(), version.clone(), bytes.to_vec());
        self.fetched.lock().unwrap().push(entry);
    }

    /// Записывает описания после установки: иначе папки пакетов оказались бы новее них.
    pub fn save(&self) {
        for (id, version, bytes) in self.fetched.lock().unwrap().drain(..) {
            let folder = self.packages.join(id.to_lowercase());
            if !folder.exists() || folder.join(version.folder()).exists() {
                continue;
            }
            let path = self.path(&id, &version);
            // Не записалось — в следующий раз будет ещё один запрос.
            let _ = std::fs::create_dir_all(path.parent().unwrap_or(&self.folder));
            let _ = super::engine::write(&path, &bytes);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn description_lives_as_long_as_the_package_folder() {
        let box_ = tempfile::tempdir().unwrap();
        let packages = box_.path().join("packages");
        let version = |text| Version::parse(text).unwrap();
        let open = || Descriptions::new(box_.path(), &packages, &["https://a".to_string()]);
        std::fs::create_dir_all(packages.join("some.package/2.0.0")).unwrap();
        let first = open();
        first.add("Some.Package", &version("1.0.0"), b"one");
        first.add("Some.Package", &version("2.0.0"), b"installed");
        first.save();
        assert_eq!(
            open().get("some.package", &version("1.0.0")).unwrap(),
            b"one"
        );
        assert!(open().get("some.package", &version("2.0.0")).is_none());
        std::fs::remove_dir_all(packages.join("some.package")).unwrap();
        assert!(open().get("some.package", &version("1.0.0")).is_none());
        std::thread::sleep(std::time::Duration::from_millis(20));
        std::fs::create_dir_all(packages.join("some.package/2.0.0")).unwrap();
        assert!(open().get("some.package", &version("1.0.0")).is_none());
    }
}
