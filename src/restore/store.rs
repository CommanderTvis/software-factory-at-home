//! Папки распакованных пакетов: глобальная и запасные. Раскладка — как у NuGet: `<id>/<версия>/…` строчными.

use super::content::Contents;
use super::json::Value;
use super::nuspec::Nuspec;
use super::runtimes::RuntimeGraph;
use super::text::{cmp_ordinal, starts_with_ignore_case};
use super::version::Version;
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, OnceLock};

/// Распакованный пакет.
#[derive(Debug)]
pub struct Local {
    pub id: Arc<str>,
    pub version: Version,
    /// Папка пакета со слешем на конце.
    pub folder: String,
    /// `<id>/<версия>`.
    pub relative: String,
    /// Файл, по которому NuGet узнаёт, что пакет на месте.
    pub marker: String,
    pub sha512: String,
    pub files: Vec<String>,
    pub contents: Contents,
    pub nuspec: Nuspec,
    pub runtimes: Option<RuntimeGraph>,
}

type Slot = Arc<OnceLock<Result<Option<Arc<Local>>, String>>>;

pub struct Folder {
    /// Корень, как его пишет NuGet: из `NUGET_PACKAGES` он приходит и без слеша на конце.
    pub root: String,
    /// Запасная папка: в неё ничего не записывается.
    is_fallback: bool,
    packages: Mutex<HashMap<String, Slot>>,
}

pub fn relative(id: &str, version: &Version) -> String {
    format!("{}/{}", id.to_lowercase(), version.folder())
}

fn read_text(path: &Path) -> Result<Vec<u8>, String> {
    std::fs::read(path).map_err(|error| format!("{}: {error}", path.display()))
}

fn list(folder: &Path, prefix: &str, files: &mut Vec<String>) -> Result<(), String> {
    let fail = |error: std::io::Error| format!("{}: {error}", folder.display());
    for entry in std::fs::read_dir(folder).map_err(fail)? {
        let entry = entry.map_err(fail)?;
        let name = entry.file_name();
        let name = name
            .to_str()
            .ok_or_else(|| format!("{}: file name is not UTF-8", folder.display()))?;
        let kind = entry.file_type().map_err(fail)?;
        let path = format!("{prefix}{name}");
        let is_folder = kind.is_dir() || (kind.is_symlink() && entry.path().is_dir());
        if is_folder {
            list(&entry.path(), &format!("{path}/"), files)?;
        } else if is_listed(&path) {
            files.push(path);
        }
    }
    Ok(())
}

/// Попадает ли файл в список файлов пакета.
fn is_listed(path: &str) -> bool {
    let is_package = !path.contains('/') && super::text::ends_with_ignore_case(path, ".nupkg");
    !is_package
        && path != "_rels/.rels"
        && path != "[Content_Types].xml"
        && !path.ends_with(".psmdcp")
}

impl Folder {
    pub fn new(root: &str, is_fallback: bool) -> Self {
        Self {
            root: root.to_string(),
            is_fallback,
            packages: Mutex::new(HashMap::new()),
        }
    }

    fn base(&self) -> String {
        if self.root.ends_with(std::path::is_separator) {
            self.root.clone()
        } else {
            format!("{}{}", self.root, std::path::MAIN_SEPARATOR)
        }
    }

    pub fn path(&self, relative: &str) -> PathBuf {
        Path::new(&self.root).join(relative)
    }

    /// Пакет этой версии, если он распакован до конца.
    pub fn find(&self, id: &str, version: &Version) -> Result<Option<Arc<Local>>, String> {
        let relative = relative(id, version);
        let slot = {
            let mut packages = self.packages.lock().unwrap();
            packages.entry(relative.clone()).or_default().clone()
        };
        slot.get_or_init(|| self.read(id, version, &relative))
            .clone()
    }

    /// Файл, по которому NuGet узнаёт распакованный пакет, если он есть.
    pub fn marker(&self, id: &str, version: &Version) -> Option<String> {
        let folder = relative(id, version);
        let hash = format!(
            "{folder}/{}.{}.nupkg.sha512",
            id.to_lowercase(),
            version.folder()
        );
        [hash, format!("{folder}/.nupkg.metadata")]
            .iter()
            .map(|path| format!("{}{path}", self.base()))
            .find(|path| Path::new(path).exists())
    }

    /// Версии пакета, распакованные в этой папке до конца.
    pub fn versions(&self, id: &str) -> Vec<Version> {
        let entries = std::fs::read_dir(self.path(&id.to_lowercase()));
        let names = entries.into_iter().flatten().flatten();
        names
            .filter_map(|entry| Version::parse(entry.file_name().to_str()?))
            .filter(|version| self.marker(id, version).is_some())
            .collect()
    }

    /// Пакет только что распакован: прежний ответ «его нет» больше не верен.
    pub fn forget(&self, id: &str, version: &Version) {
        let relative = relative(id, version);
        self.packages.lock().unwrap().remove(&relative);
    }

    fn read(
        &self,
        id: &str,
        version: &Version,
        relative: &str,
    ) -> Result<Option<Arc<Local>>, String> {
        let folder = self.path(relative);
        let lower = id.to_lowercase();
        let metadata = folder.join(".nupkg.metadata");
        let hash = format!("{lower}.{}.nupkg.sha512", version.folder());
        let has_hash = folder.join(&hash).exists();
        if !metadata.exists() {
            if !self.is_fallback && has_hash {
                // NuGet сам дописывает metadata к пакетам, распакованным старыми версиями; здесь это редкость.
                return Err(format!(
                    "{relative}: package unpacked by older NuGet, missing .nupkg.metadata"
                ));
            }
            return Ok(None);
        }
        let text = String::from_utf8(read_text(&metadata)?).map_err(|error| error.to_string())?;
        let json = Value::parse(&text)?;
        let sha512 = json.text("contentHash").to_string();
        if sha512.is_empty() {
            return Err(format!("{relative}: .nupkg.metadata has no contentHash"));
        }
        let mut files = Vec::new();
        list(&folder, "", &mut files)?;
        files.sort_by(|a, b| cmp_ordinal(a, b));
        let nuspec = match std::fs::read(folder.join(format!("{lower}.nuspec"))) {
            Ok(bytes) => bytes,
            Err(_) => {
                let name = files.iter().find(|file| {
                    !file.contains('/') && super::text::ends_with_ignore_case(file, ".nuspec")
                });
                read_text(&folder.join(name.ok_or(format!("{relative}: missing nuspec"))?))?
            }
        };
        let nuspec = Nuspec::parse(&nuspec).map_err(|error| format!("{relative}: {error}"))?;
        let runtimes = if files.iter().any(|file| file == "runtime.json") {
            let bytes = read_text(&folder.join("runtime.json"))?;
            Some(read_runtimes(&bytes).map_err(|error| format!("{relative}: {error}"))?)
        } else {
            None
        };
        let marker = if has_hash { &hash } else { ".nupkg.metadata" };
        let folder = format!("{}{relative}/", self.base());
        Ok(Some(Arc::new(Local {
            id: nuspec.id.as_str().into(),
            version: version.clone(),
            marker: format!("{folder}{marker}"),
            contents: Contents::new(files.iter().map(String::as_str)),
            folder,
            relative: relative.to_string(),
            sha512,
            files,
            nuspec,
            runtimes,
        })))
    }
}

pub fn read_runtimes(bytes: &[u8]) -> Result<RuntimeGraph, String> {
    let text = std::str::from_utf8(bytes).map_err(|error| error.to_string())?;
    let text = text.trim_start_matches('\u{feff}');
    RuntimeGraph::read(&Value::parse(text)?)
}

impl Local {
    pub fn has_tools(&self) -> bool {
        self.files
            .iter()
            .any(|file| starts_with_ignore_case(file, "tools/"))
    }

    pub fn has_assemblies(&self) -> bool {
        self.files.iter().any(|file| {
            starts_with_ignore_case(file, "ref/") || starts_with_ignore_case(file, "lib/")
        })
    }
}

/// Путь `to` относительно файла `from`: перенос `PathUtility.GetRelativePath`.
pub fn relative_path(from: &str, to: &str) -> String {
    let split = |path: &str| -> Vec<String> {
        path.split(std::path::is_separator)
            .map(str::to_string)
            .collect()
    };
    let (from, to) = (split(from), split(to));
    let is_same = |a: &str, b: &str| {
        if cfg!(windows) {
            super::text::eq_ignore_case(a, b)
        } else {
            a == b
        }
    };
    if cfg!(windows) && !is_same(&from[0], &to[0]) {
        return to.join("\\");
    }
    let parents = from.len() - 1;
    let mut index = 0;
    while index < parents.min(to.len()) {
        if !is_same(&from[index], &to[index])
            || (parents == index && to.len() > index + 1)
            || (parents > index && to.len() == index + 1)
        {
            break;
        }
        index += 1;
    }
    if from.len() == to.len() && index < from.len() && is_same(&from[index], &to[index]) {
        return String::new();
    }
    let mut path = "../".repeat(parents - index);
    path.push_str(&to[index..].join("/"));
    path
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn relative_paths_go_up_and_down() {
        assert_eq!(
            relative_path("/r/a/a.csproj", "/r/b/b.csproj"),
            "../b/b.csproj"
        );
        assert_eq!(relative_path("/r/a/a.csproj", "/r/a/b.csproj"), "b.csproj");
        assert_eq!(
            relative_path("/r/a/a.csproj", "/r/a/c/b.csproj"),
            "c/b.csproj"
        );
    }

    #[test]
    fn only_finished_packages_have_versions() {
        let root = tempfile::tempdir().unwrap();
        for (version, file) in [("1.0.0", ".nupkg.metadata"), ("2.0.0", "a.nuspec")] {
            let folder = root.path().join("a").join(version);
            std::fs::create_dir_all(&folder).unwrap();
            std::fs::write(folder.join(file), "").unwrap();
        }
        let folder = Folder::new(root.path().to_str().unwrap(), false);
        assert_eq!(folder.versions("A"), [Version::parse("1.0.0").unwrap()]);
        assert!(folder.versions("B").is_empty());
    }

    #[test]
    fn service_files_are_not_listed() {
        assert!(!is_listed("a.1.0.0.nupkg") && !is_listed("_rels/.rels"));
        assert!(is_listed("a.1.0.0.nupkg.sha512") && is_listed("tools/a.nupkg"));
        assert!(is_listed(".nupkg.metadata") && !is_listed("package/x.psmdcp"));
    }
}
