//! Прежний результат на время настоящей публикации уходит из папки в сторону. Иначе не отличить файл, который сборка сочла свежим и не тронула,
//! от лишнего, оставшегося с прошлой ветки: чистая сборка второго не создала бы.

use std::collections::BTreeMap;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};

use crate::publish::hashes::{hash_file, hex};
use crate::publish::list;

pub struct Aside {
    output: PathBuf,
    folder: PathBuf,
}

/// Соседняя папка: переименование возможно только в пределах одного тома.
pub fn folder_of(output: &Path) -> PathBuf {
    let name = output.file_name().unwrap_or_default().to_string_lossy();
    output.with_file_name(format!(".{name}.sfah-aside"))
}

impl Aside {
    /// Возвращает на место то, что оставила прерванная публикация.
    pub fn recover(output: &Path) -> io::Result<()> {
        let folder = folder_of(output);
        if folder.is_dir() {
            Self {
                output: output.to_path_buf(),
                folder,
            }
            .put_back(&BTreeMap::new())?;
        }
        Ok(())
    }

    /// `known` — файлы нашего прошлого результата. Если их нет, папку наполнял неизвестно кто, и в сторону уходит всё.
    pub fn take(output: &Path, known: Option<&BTreeMap<String, String>>) -> io::Result<Self> {
        let aside = Self {
            output: output.to_path_buf(),
            folder: folder_of(output),
        };
        let files = match known {
            Some(known) => known.keys().map(|name| output.join(name)).collect(),
            None => {
                let mut files = Vec::new();
                list(output, &mut files)?;
                files
            }
        };
        for path in files {
            if fs::symlink_metadata(&path).is_ok_and(|data| !data.is_dir()) {
                move_file(&path, output, &aside.folder)?;
            }
        }
        Ok(aside)
    }

    /// Чего новая публикация не создала, возвращается, кроме наших прежних файлов из `ours`: в новом результате их нет.
    pub fn put_back(self, ours: &BTreeMap<String, String>) -> io::Result<()> {
        let mut files = Vec::new();
        list(&self.folder, &mut files)?;
        for path in files {
            let name = path.strip_prefix(&self.folder).map_err(io::Error::other)?;
            let is_stale = || {
                // Имена в `ours` всегда через прямую черту, а на Windows путь приходит с обратной.
                ours.get(&name.to_string_lossy().replace('\\', "/"))
                    .is_some_and(|hash| hash_file(&path).is_ok_and(|found| hex(&found) == *hash))
            };
            if fs::symlink_metadata(self.output.join(name)).is_err() && !is_stale() {
                move_file(&path, &self.folder, &self.output)?;
            }
        }
        match fs::remove_dir_all(&self.folder) {
            Err(error) if error.kind() != io::ErrorKind::NotFound => Err(error),
            _ => Ok(()),
        }
    }
}

fn move_file(path: &Path, from: &Path, to: &Path) -> io::Result<()> {
    let target = to.join(path.strip_prefix(from).map_err(io::Error::other)?);
    fs::create_dir_all(target.parent().unwrap())?;
    fs::rename(path, &target)
        .map_err(|error| io::Error::new(error.kind(), format!("{}: {error}", path.display())))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn foreign_files_return_and_stale_ones_do_not() {
        let folder = tempfile::tempdir().unwrap();
        let output = folder.path().join("out");
        let write = |name: &str, text: &str| {
            let path = output.join(name);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, text).unwrap();
        };
        let hash = |text: &str| crate::publish::hashes::text_hash(text.as_bytes());
        for name in ["App", "data/stale", "data/changed", "mine"] {
            write(name, "old");
        }
        let known: BTreeMap<String, String> = ["App", "data/stale", "data/changed"]
            .map(|name| (name.to_owned(), hash("old")))
            .into();
        write("data/changed", "by the user");
        let aside = Aside::take(&output, Some(&known)).unwrap();
        assert!(!output.join("App").exists() && output.join("mine").exists());
        write("App", "new");
        aside.put_back(&known).unwrap();
        let read = |name: &str| fs::read_to_string(output.join(name)).ok();
        assert_eq!(read("App").as_deref(), Some("new"));
        assert_eq!(read("mine").as_deref(), Some("old"));
        assert_eq!(read("data/changed").as_deref(), Some("by the user"));
        assert_eq!(read("data/stale"), None);
        assert!(!folder_of(&output).exists());

        // Неудачная или прерванная публикация возвращает всё.
        let _ = Aside::take(&output, None).unwrap();
        assert!(!output.join("mine").exists());
        Aside::recover(&output).unwrap();
        assert_eq!(read("mine").as_deref(), Some("old"));
    }
}
