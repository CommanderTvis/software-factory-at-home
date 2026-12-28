//! Последнее удавшееся восстановление этого worktree: если входы те же и файлы на месте, делать нечего.

use std::collections::BTreeSet;
use std::path::{Path, PathBuf};
use std::time::UNIX_EPOCH;

pub struct State {
    path: PathBuf,
}

/// Размер и время файла. Отсутствующий файл тоже состояние.
fn stamp(path: &Path) -> String {
    let Ok(metadata) = std::fs::metadata(path) else {
        return "-".to_string();
    };
    let time = metadata.modified().ok();
    let time = time.and_then(|it| it.duration_since(UNIX_EPOCH).ok());
    format!("{}:{}", metadata.len(), time.unwrap_or_default().as_nanos())
}

impl State {
    pub fn at(home: &Path, entry: &Path, properties: &[String]) -> Self {
        let entry = entry.to_string_lossy();
        let mut parts = vec![&*entry];
        parts.extend(properties.iter().map(String::as_str));
        let name = crate::paths::digest(&parts);
        Self {
            path: home.join("states").join(name),
        }
    }

    /// Число проектов и предупреждения прошлого раза, если с тех пор ничего не изменилось.
    pub fn current(&self, key: &str) -> Option<(usize, Vec<String>)> {
        let text = std::fs::read_to_string(&self.path).ok()?;
        let mut lines = text.lines();
        if lines.next()? != key {
            return None;
        }
        let projects = lines.next()?.parse().ok()?;
        let mut warnings = Vec::new();
        let mut is_whole = false;
        for line in lines {
            let (kind, rest) = line.split_once(' ')?;
            match kind {
                "file" => {
                    let (was, path) = rest.split_once(' ')?;
                    if stamp(Path::new(path)) != was {
                        return None;
                    }
                }
                "package" if !Path::new(rest).exists() => return None,
                "package" => {}
                "warning" => warnings.push(rest.to_string()),
                "end" => is_whole = true,
                _ => return None,
            }
        }
        is_whole.then_some((projects, warnings))
    }

    pub fn write<'a>(
        &self,
        key: &str,
        projects: usize,
        files: impl Iterator<Item = PathBuf>,
        packages: impl Iterator<Item = &'a String>,
        warnings: &[String],
    ) -> Result<(), String> {
        let mut text = format!("{key}\n{projects}\n");
        for file in files {
            text.push_str(&format!("file {} {}\n", stamp(&file), file.display()));
        }
        for package in packages.collect::<BTreeSet<_>>() {
            text.push_str(&format!("package {package}\n"));
        }
        for warning in warnings {
            text.push_str(&format!("warning {warning}\n"));
        }
        text.push_str("end ok\n");
        super::engine::write(&self.path, &text)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_touched_file_or_a_missing_package_makes_the_state_stale() {
        let folder = tempfile::tempdir().unwrap();
        let file = folder.path().join("project.assets.json");
        let package = folder.path().join("a.nupkg.sha512");
        std::fs::write(&file, "1").unwrap();
        std::fs::write(&package, "").unwrap();
        let state = State::at(folder.path(), Path::new("/a.sln"), &[]);
        let marker = package.to_string_lossy().into_owned();
        let write = || {
            let files = [file.clone()].into_iter();
            let warnings = ["одно предупреждение".to_string()];
            state.write("ключ", 3, files, [&marker].into_iter(), &warnings)
        };
        write().unwrap();
        assert_eq!(state.current("ключ").unwrap().0, 3);
        assert!(state.current("другой").is_none());
        std::fs::write(&file, "22").unwrap();
        assert!(state.current("ключ").is_none());
        write().unwrap();
        std::fs::remove_file(&package).unwrap();
        assert!(state.current("ключ").is_none());
    }
}
