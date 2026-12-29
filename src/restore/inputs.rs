//! Всё, от чего зависит граф проектов: файлы MSBuild дерева, настройки NuGet, SDK, окружение. Одинаковые входы —
//! одинаковый граф, поэтому MSBuild вычисляет его один раз на все worktree.

use super::engine::parallel;
use super::text::{ends_with_ignore_case, eq_ignore_case, key};
use crate::csharp::Sdk;
use crate::paths;
use aws_lc_rs::digest::{Context, SHA256};
use std::collections::{BTreeMap, BTreeSet, HashSet};
use std::path::{Path, PathBuf};
use std::sync::{Condvar, Mutex};

/// Меняется вместе со смыслом ключа или сохранённого графа.
const FORMAT: &str = "3";
const THREADS: usize = 4;
/// Файл крупнее этого не бывает строкой, которую читает `ReadAllText` в условии проекта.
const READABLE: u64 = 64 * 1024;
/// А крупнее этого не бывает импортируемым файлом MSBuild.
const IMPORTED: u64 = 1024 * 1024;

/// Версия, записанная в проекте числом, а не выражением: только такую можно заменить в готовом графе.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Literal {
    pub id: String,
    pub version: String,
}

#[derive(Default)]
pub struct Inputs {
    pub root: PathBuf,
    /// Полный ключ: совпал — граф тот же.
    pub key: String,
    /// Ключ без литеральных версий: совпал — граф отличается только ими.
    pub shape: String,
    pub literals: Vec<Literal>,
    /// Пакеты, версия которых задана ещё и иначе: их замена в графе ненадёжна.
    pub tangled: BTreeSet<String>,
    /// MSBuild SDK из пакетов, «имя/версия»: без них вычисление не прошло бы, поэтому их наличие проверяется.
    pub sdks: BTreeSet<String>,
    /// Почему граф этого дерева нельзя запоминать.
    pub volatile: Option<String>,
    /// Все настройки NuGet, которые могут относиться к проектам.
    pub configs: Vec<PathBuf>,
    /// Источники или папку пакетов задаёт не только nuget.config.
    pub has_own_sources: bool,
}

/// Файл дерева: путь от корня и содержимое, если оно важно.
struct Found {
    path: String,
    is_folder: bool,
}

/// Файлы, которые читает MSBuild или NuGet при вычислении.
fn is_project_file(name: &str) -> bool {
    let extension = name.rsplit_once('.').map(|(_, it)| it.to_ascii_lowercase());
    let extension = extension.unwrap_or_default();
    if extension.ends_with("proj") {
        return true;
    }
    if matches!(extension.as_str(), "props" | "targets") {
        // Их пишет сам restore; вычисление их не читает (`ExcludeRestorePackageImports`).
        let name = name.to_ascii_lowercase();
        return !name.ends_with(".nuget.g.props") && !name.ends_with(".nuget.g.targets");
    }
    matches!(
        extension.as_str(),
        // `App.csproj.user` и профиль публикации SDK импортирует сам.
        "tasks" | "sln" | "slnx" | "slnf" | "projitems" | "rsp" | "user" | "pubxml"
    ) || ["global.json", "nuget.config", "packages.config"]
        .iter()
        .any(|it| eq_ignore_case(name, it))
}

fn is_code(name: &str) -> bool {
    let extension = name.rsplit_once('.').map(|(_, it)| it.to_ascii_lowercase());
    matches!(
        extension.as_deref(),
        Some(
            "cs" | "vb"
                | "fs"
                | "fsi"
                | "razor"
                | "cshtml"
                | "js"
                | "ts"
                | "tsx"
                | "css"
                | "scss"
                | "html"
                | "png"
                | "jpg"
                | "svg"
                | "dll"
                | "resx"
                | "xlf"
                | "xaml"
                | "sql"
                | "md"
                | "snap"
        )
    )
}

/// Чужой worktree внутри этого: у submodule файл `.git` тоже есть, но он ведёт в `modules`.
fn is_other_tree(folder: &Path) -> bool {
    let git = folder.join(".git");
    match std::fs::read_to_string(&git) {
        Ok(text) => !text.replace('\\', "/").contains("/modules/"),
        Err(_) => git.is_dir(),
    }
}

/// Все файлы и папки дерева, кроме результатов сборки.
fn walk(root: &Path) -> Result<Vec<Found>, String> {
    let state = Mutex::new((vec![String::new()], 0_usize, Vec::new(), None));
    let is_changed = Condvar::new();
    let work = || {
        loop {
            let folder = {
                let mut now = state.lock().unwrap();
                loop {
                    if let Some(folder) = now.0.pop() {
                        now.1 += 1;
                        break folder;
                    }
                    if now.1 == 0 {
                        is_changed.notify_all();
                        return;
                    }
                    now = is_changed.wait(now).unwrap();
                }
            };
            let (mut folders, mut found) = (Vec::new(), Vec::new());
            let result = read(root, &folder, &mut folders, &mut found);
            let mut now = state.lock().unwrap();
            now.1 -= 1;
            now.0.append(&mut folders);
            now.2.append(&mut found);
            if let Err(error) = result {
                now.3 = Some(error);
            }
            is_changed.notify_all();
        }
    };
    std::thread::scope(|scope| {
        for _ in 1..THREADS {
            scope.spawn(work);
        }
        work();
    });
    let (_, _, mut found, error) = state.into_inner().unwrap();
    if let Some(error) = error {
        return Err(error);
    }
    found.sort_by(|a: &Found, b| a.path.cmp(&b.path));
    Ok(found)
}

fn read(
    root: &Path,
    folder: &str,
    folders: &mut Vec<String>,
    found: &mut Vec<Found>,
) -> Result<(), String> {
    let path = root.join(folder);
    let fail = |error: std::io::Error| format!("{}: {error}", path.display());
    for entry in std::fs::read_dir(&path).map_err(fail)? {
        let entry = entry.map_err(fail)?;
        let name = entry.file_name();
        // Имя не в UTF-8 не может быть именем проекта: MSBuild его не прочтёт.
        let Some(name) = name.to_str() else { continue };
        let kind = entry.file_type().map_err(fail)?;
        let full = if folder.is_empty() {
            name.to_string()
        } else {
            format!("{folder}/{name}")
        };
        if kind.is_dir() {
            let is_output = matches!(name, ".git" | "bin" | "obj" | "node_modules" | ".vs");
            if is_output || (name != ".git" && is_other_tree(&path.join(name))) {
                continue;
            }
            folders.push(full.clone());
        }
        found.push(Found {
            path: full,
            is_folder: kind.is_dir(),
        });
    }
    Ok(())
}

/// Имена, которые текст MSBuild берёт из окружения: `$(NAME)` и `GetEnvironmentVariable('NAME')`.
fn names(text: &str, found: &mut HashSet<String>) {
    let mut add = |rest: &str| {
        let end = rest.find(|it: char| !it.is_ascii_alphanumeric() && it != '_');
        let name = &rest[..end.unwrap_or(rest.len())];
        if !name.is_empty() {
            found.insert(name.to_ascii_lowercase());
        }
    };
    for (at, _) in text.match_indices("$(") {
        add(&text[at + 2..]);
    }
    for (at, open) in text.match_indices("GetEnvironmentVariable(") {
        add(text[at + open.len()..].trim_start_matches(['\'', '"', '`']));
    }
}

/// Последняя часть путей из `Exists('…')`: появление такого файла меняет вычисление.
fn probes(text: &str, found: &mut HashSet<String>) {
    for (at, open) in text.match_indices("Exists(") {
        let rest = text[at + open.len()..].trim_start();
        let Some(quote @ ('\'' | '"' | '`')) = rest.chars().next() else {
            continue;
        };
        let rest = &rest[1..];
        let Some(end) = rest.find(quote) else {
            continue;
        };
        let last = rest[..end].trim_end_matches(['/', '\\']);
        let last = last.rsplit(['/', '\\', ')']).next().unwrap_or(last);
        if !last.is_empty() {
            found.insert(last.to_ascii_lowercase());
        }
    }
}

/// Текст без комментариев XML.
fn uncommented(text: &str) -> String {
    let mut kept = String::with_capacity(text.len());
    let mut rest = text;
    while let Some((before, tail)) = rest.split_once("<!--") {
        kept.push_str(before);
        rest = tail.split_once("-->").map_or("", |(_, it)| it);
    }
    kept.push_str(rest);
    kept
}

/// Имена файлов из путей `Import` и из значений свойств: такой файл MSBuild может прочесть с любым расширением.
/// Имя с точкой в начале — конец имени, начало которого вычисляется.
fn mentioned(text: &str, found: &mut HashSet<String>) {
    let text = uncommented(text);
    let mut add = |value: &str| {
        let is_word = |it: char| it.is_alphanumeric() || matches!(it, '_' | '-' | '.');
        for word in value.split(|it| !is_word(it)) {
            let end = word.rsplit_once('.').map_or("", |(_, it)| it);
            // Версии не имена: в расширении есть буква.
            if end.contains(char::is_alphabetic) {
                found.insert(word.to_ascii_lowercase());
            }
        }
    };
    let mut from = 0;
    while let Some(at) = text[from..].find('<').map(|at| at + from) {
        let Some(end) = closing(&text[at..]).map(|end| at + end) else {
            break;
        };
        let tag = &text[at..end];
        if tag.starts_with("<Import")
            && let Some((_, path)) = attribute(tag, "Project")
        {
            add(path);
        }
        let next = text[end..].find('<').map_or(text.len(), |it| it + end);
        add(&text[end..next]);
        from = end;
    }
}

/// Файлы вне дерева, которые проект импортирует по прямо записанному пути.
fn climbing(text: &str, folder: &Path, root: &Path) -> Vec<PathBuf> {
    let text = uncommented(text);
    let mut found = Vec::new();
    for (at, open) in text.match_indices("<Import") {
        let rest = &text[at + open.len()..];
        let tag = &rest[..closing(rest).unwrap_or(0)];
        let Some((_, path)) = attribute(tag, "Project") else {
            continue;
        };
        const HERE: &str = "$(MSBuildThisFileDirectory)";
        let path = match path.get(..HERE.len()) {
            Some(start) if eq_ignore_case(start, HERE) => &path[HERE.len()..],
            _ => path,
        };
        if path.contains(['$', '*', '?', '%']) || attribute(tag, "Sdk").is_some() {
            continue;
        }
        let mut full = folder.to_path_buf();
        for part in path.split(['/', '\\']) {
            match part {
                "" | "." => {}
                ".." => {
                    full.pop();
                }
                part => full.push(part),
            }
        }
        if path.starts_with('/') {
            full = PathBuf::from(path);
        }
        if !full.starts_with(root) {
            found.push(full);
        }
    }
    found
}

/// Одна ссылка на пакет в тексте проекта.
struct Tag<'a> {
    ids: &'a str,
    /// Где в тексте лежит литеральная версия.
    version: Option<(usize, usize)>,
    /// Версия задана выражением, `VersionOverride` или вложенным элементом.
    is_odd: bool,
}

fn attribute<'a>(tag: &'a str, name: &str) -> Option<(usize, &'a str)> {
    let mut from = 0;
    while let Some(at) = tag[from..].find(name).map(|at| at + from) {
        from = at + name.len();
        let is_whole = tag[..at].ends_with(|it: char| it.is_ascii_whitespace());
        let rest = tag[from..].trim_start();
        let Some(rest) = rest.strip_prefix('=').filter(|_| is_whole) else {
            continue;
        };
        let rest = rest.trim_start();
        let quote = rest.chars().next().filter(|it| matches!(it, '"' | '\''))?;
        let start = tag.len() - rest.len() + 1;
        let length = tag[start..].find(quote)?;
        return Some((start, &tag[start..start + length]));
    }
    None
}

fn tags(text: &str) -> Vec<Tag<'_>> {
    let mut found = Vec::new();
    for name in [
        "<PackageReference",
        "<PackageVersion",
        "<GlobalPackageReference",
    ] {
        for (at, _) in text.match_indices(name) {
            let start = at + name.len();
            if !text[start..].starts_with(|it: char| it.is_ascii_whitespace()) {
                continue;
            }
            let Some(end) = closing(&text[start..]) else {
                continue;
            };
            let tag = &text[start..start + end];
            let ids = attribute(tag, "Include").or_else(|| attribute(tag, "Update"));
            let Some((_, ids)) = ids else { continue };
            let version = attribute(tag, "Version");
            let is_plain = |version: &str| {
                version
                    .bytes()
                    .all(|it| it.is_ascii_alphanumeric() || b".-+[](), *".contains(&it))
                    && version.bytes().any(|it| it.is_ascii_digit())
            };
            let is_single = !ids.contains([';', '$', '@', '*', '%']);
            let literal = version.filter(|(_, version)| is_single && is_plain(version));
            let body = &text[start + end..];
            let nested = !tag.ends_with('/')
                && body
                    .find("</Package")
                    .or_else(|| body.find("</GlobalPackage"))
                    .is_some_and(|end| body[..end].contains("<Version"));
            found.push(Tag {
                ids,
                version: literal.map(|(at, version)| (start + at, version.len())),
                is_odd: nested
                    || attribute(tag, "VersionOverride").is_some()
                    || (version.is_some() && literal.is_none()),
            });
        }
    }
    found.sort_by_key(|tag| tag.version);
    found
}

/// Пакеты, из которых MSBuild берёт SDK: `Sdk="Имя/1.0"` и `msbuild-sdks` в `global.json`.
fn sdks(text: &str, is_json: bool, found: &mut BTreeSet<String>) {
    if is_json {
        let json: Option<serde_json::Value> = serde_json::from_str(text).ok();
        let list = json
            .as_ref()
            .and_then(|it| it.get("msbuild-sdks")?.as_object());
        for (name, version) in list.into_iter().flatten() {
            if let Some(version) = version.as_str() {
                found.insert(format!("{name}/{version}").to_ascii_lowercase());
            }
        }
        return;
    }
    for (at, open) in text.match_indices("Sdk=\"") {
        let rest = &text[at + open.len()..];
        let value = &rest[..rest.find('"').unwrap_or(0)];
        let parts = value.split(';').map(str::trim);
        found.extend(
            parts
                .filter(|it| it.contains('/'))
                .map(str::to_ascii_lowercase),
        );
    }
    for (at, open) in text.match_indices("<Sdk ") {
        let rest = &text[at + open.len() - 1..];
        let tag = &rest[..closing(rest).unwrap_or(0)];
        if let (Some((_, name)), Some((_, version))) =
            (attribute(tag, "Name"), attribute(tag, "Version"))
        {
            found.insert(format!("{name}/{version}").to_ascii_lowercase());
        }
    }
}

/// Конец открывающего тега: `>` внутри кавычек не считается.
fn closing(text: &str) -> Option<usize> {
    let mut quote = None;
    for (at, byte) in text.bytes().enumerate() {
        match (quote, byte) {
            (None, b'>') => return Some(at),
            (None, b'"' | b'\'') => quote = Some(byte),
            (Some(open), _) if open == byte => quote = None,
            _ => {}
        }
    }
    None
}

/// Хеш с длинами частей: соседние части не сливаются.
struct Hash(Context);

impl Hash {
    fn new() -> Self {
        Self(Context::new(&SHA256))
    }

    fn add(&mut self, part: impl AsRef<[u8]>) {
        let part = part.as_ref();
        self.0.update(&(part.len() as u64).to_le_bytes());
        self.0.update(part);
    }

    fn finish(self) -> String {
        let hash = self.0.finish();
        hash.as_ref()[..16]
            .iter()
            .map(|byte| format!("{byte:02x}"))
            .collect()
    }
}

/// Файлы вне дерева, которые MSBuild и NuGet ищут сами: выше по папкам и в домашней.
fn outside(root: &Path) -> Vec<PathBuf> {
    let mut found = Vec::new();
    let is_wanted = |name: &str| {
        is_project_file(name)
            && (name.to_ascii_lowercase().starts_with("directory.")
                || ["global.json", "nuget.config"]
                    .iter()
                    .any(|it| eq_ignore_case(name, it)))
    };
    for folder in root.ancestors().skip(1) {
        let Ok(entries) = std::fs::read_dir(folder) else {
            continue;
        };
        let names = entries.flatten().map(|it| it.file_name());
        let names = names.filter(|name| name.to_str().is_some_and(is_wanted));
        found.extend(names.map(|name| folder.join(name)));
    }
    let mut folders = vec![
        PathBuf::from("/etc/opt/NuGet"),
        PathBuf::from("/Library/Application Support/NuGet"),
    ];
    if let Some(home) = std::env::home_dir() {
        folders.push(home.join(".nuget/NuGet"));
        folders.push(home.join(".nuget/config"));
        folders.push(home.join(".config/NuGet"));
        folders.push(home.join(".local/share/Microsoft/MSBuild"));
        folders.push(home.join("Library/Application Support/Microsoft/MSBuild"));
    }
    for (name, inner) in [
        ("APPDATA", "NuGet"),
        ("LOCALAPPDATA", "Microsoft/MSBuild"),
        ("ProgramFiles(x86)", "NuGet"),
        ("XDG_DATA_HOME", "Microsoft/MSBuild"),
        ("NUGET_COMMON_APPLICATION_DATA", ""),
    ] {
        if let Some(folder) = std::env::var_os(name) {
            folders.push(Path::new(&folder).join(inner));
        }
    }
    while let Some(folder) = folders.pop() {
        for entry in std::fs::read_dir(&folder).into_iter().flatten().flatten() {
            let path = entry.path();
            if path.is_dir() {
                folders.push(path);
            } else {
                found.push(path);
            }
        }
    }
    found.sort();
    found.dedup();
    found
}

/// Что установлено рядом с SDK: от наличия targeting pack и манифестов зависит, что придётся скачать.
fn installed(sdk: &Sdk) -> Vec<String> {
    let root = sdk.dotnet.parent().unwrap_or(Path::new("")).to_path_buf();
    let mut found = vec![root.display().to_string(), sdk.version.clone()];
    let mut list = |folder: &str, depth: usize| {
        let mut stack = vec![(root.join(folder), folder.to_string(), depth)];
        while let Some((path, name, depth)) = stack.pop() {
            for entry in std::fs::read_dir(path).into_iter().flatten().flatten() {
                let name = format!("{name}/{}", entry.file_name().to_string_lossy());
                if depth > 1 && entry.path().is_dir() {
                    stack.push((entry.path(), name.clone(), depth - 1));
                }
                found.push(name);
            }
        }
    };
    list("packs", 2);
    list("sdk-manifests", 3);
    list("metadata", 5);
    found.sort();
    found
}

/// Имена `$(…)` во всех файлах SDK. Их тысячи, а сам SDK не меняется, поэтому список запоминается.
fn sdk_names(sdk: &Sdk, home: &Path) -> Result<HashSet<String>, String> {
    let directory = sdk.directory();
    let digest = paths::digest(&[FORMAT, &directory.to_string_lossy()]);
    let cache = home.join(format!("sdk-{digest}"));
    if let Ok(text) = std::fs::read_to_string(&cache) {
        return Ok(text.lines().map(str::to_string).collect());
    }
    let mut found = HashSet::new();
    let manifests = directory
        .ancestors()
        .nth(2)
        .map(|it| it.join("sdk-manifests"));
    let mut folders = vec![directory];
    folders.extend(manifests);
    while let Some(folder) = folders.pop() {
        for entry in std::fs::read_dir(&folder).into_iter().flatten().flatten() {
            let path = entry.path();
            if path.is_dir() {
                folders.push(path);
            } else if path
                .extension()
                .is_some_and(|it| it == "props" || it == "targets" || it == "tasks")
            {
                let bytes = std::fs::read(&path).map_err(|error| error.to_string())?;
                names(&String::from_utf8_lossy(&bytes), &mut found);
            }
        }
    }
    let mut sorted: Vec<&str> = found.iter().map(String::as_str).collect();
    sorted.sort_unstable();
    super::engine::write(&cache, sorted.join("\n"))?;
    Ok(found)
}

/// Переменные окружения, от которых может зависеть вычисление.
fn environment(names: &HashSet<String>) -> BTreeMap<String, String> {
    let is_known = |name: &str| {
        ["nuget", "msbuild", "dotnet_", "restore"]
            .iter()
            .any(|it| name.starts_with(it))
            || matches!(name, "home" | "userprofile" | "http_proxy" | "https_proxy")
    };
    // Учётные данные граф не меняют, и держать даже их хеш незачем.
    let is_secret = |name: &str| name.starts_with("nugetpackagesourcecredentials");
    std::env::vars_os()
        .filter_map(|(name, value)| {
            let name = name.to_str()?.to_ascii_lowercase();
            let is_used = (names.contains(&name) || is_known(&name)) && !is_secret(&name);
            is_used.then(|| (name, value.to_string_lossy().into_owned()))
        })
        .collect()
}

impl Inputs {
    /// `home` — папка кеша, `properties` — свойства командной строки, `cwd` — откуда вызвали: относительно этой папки
    /// MSBuild раскрывает часть путей, и от неё зависит, где он заменит `\\` на `/`.
    pub fn collect(
        entry: &Path,
        cwd: &Path,
        properties: &[String],
        sdk: &Sdk,
        home: &Path,
    ) -> Result<Self, String> {
        let root = paths::worktree_root(entry.parent().unwrap_or(entry));
        let mark = root.to_string_lossy().into_owned();
        let found = walk(&root)?;
        let (projects, others): (Vec<&Found>, Vec<&Found>) = found
            .iter()
            .partition(|it| !it.is_folder && is_project_file(name(&it.path)));
        let load = |files: &[&Found]| {
            parallel(files.len(), THREADS, |at| {
                let path = root.join(&files[at].path);
                std::fs::read(&path).map_err(|error| format!("{}: {error}", path.display()))
            })
        };
        let texts = load(&projects)?;
        let mut used = sdk_names(sdk, home)?;
        let mut probed = HashSet::new();
        let mut named = HashSet::new();
        let mut imported = BTreeSet::new();
        let mut volatile = None;
        let mut reads_files = false;
        let mut sees_git = false;
        let mut uses_versions = false;
        let mut configs = Vec::new();
        let mut has_own_sources = false;
        let (mut full, mut shape) = (Hash::new(), Hash::new());
        let mut packages = BTreeSet::new();
        let (mut literals, mut tangled) = (Vec::new(), BTreeSet::new());
        let mut both = |part: &str| {
            full.add(part);
            shape.add(part);
        };
        both(FORMAT);
        both(&entry.strip_prefix(&root).unwrap_or(entry).to_string_lossy());
        both(&cwd.to_string_lossy().replace(&mark, "\u{1}"));
        properties.iter().for_each(|it| both(it));
        installed(sdk).iter().for_each(|it| both(it));
        for (file, bytes) in projects.iter().zip(&texts) {
            full.add(&file.path);
            full.add(bytes);
            let text = String::from_utf8_lossy(bytes);
            names(&text, &mut used);
            probes(&text, &mut probed);
            mentioned(&text, &mut named);
            let path = root.join(&file.path);
            imported.extend(climbing(&text, path.parent().unwrap_or(&root), &root));
            has_own_sources |= super::ahead::is_own(&text);
            if eq_ignore_case(name(&file.path), "nuget.config") {
                configs.push(root.join(&file.path));
            }
            sdks(
                &text,
                eq_ignore_case(name(&file.path), "global.json"),
                &mut packages,
            );
            for line in text.lines().filter(|line| line.contains("ReadAll")) {
                reads_files = true;
                if line.contains(".git") {
                    volatile = Some(format!("{}: читает .git", file.path));
                }
            }
            // `.git/HEAD` есть только в основной копии: в worktree `.git` — файл.
            sees_git |= text
                .lines()
                .any(|line| line.contains("Exists") && line.contains(".git"));
            let items = [
                "@(PackageReference",
                "@(PackageVersion",
                "%(PackageReference.",
                "%(PackageVersion.",
            ];
            if items.iter().any(|it| text.contains(it)) {
                uses_versions = true;
            }
            let mut masked = String::with_capacity(text.len());
            let mut from = 0;
            for tag in tags(&text) {
                if let Some((at, length)) = tag.version {
                    masked.push_str(&text[from..at]);
                    masked.push('\u{1}');
                    from = at + length;
                    literals.push(Literal {
                        id: tag.ids.trim().to_string(),
                        version: text[at..from].trim().to_string(),
                    });
                }
                if tag.is_odd {
                    tangled.extend(tag.ids.split(';').map(|id| key(id.trim())));
                }
            }
            masked.push_str(&text[from..]);
            shape.add(&file.path);
            shape.add(masked);
        }
        if uses_versions {
            // Версии пакетов читает сам проект: от них может зависеть что угодно.
            tangled.extend(literals.iter().map(|it| key(&it.id)));
        }
        let mut both = |part: &[u8]| {
            full.add(part);
            shape.add(part);
        };
        let is_probed = |name: &str| {
            let name = name.to_ascii_lowercase();
            probed.contains(&name)
                || probed
                    .iter()
                    .any(|it| it.starts_with('.') && name.ends_with(it.as_str()))
        };
        if sees_git {
            both(if root.join(".git").is_dir() {
                b"folder"
            } else {
                b"file"
            });
        }
        for file in &others {
            if is_probed(name(&file.path)) {
                both(file.path.as_bytes());
            }
        }
        if reads_files {
            let small = others.iter().copied().filter(|file| {
                let path = root.join(&file.path);
                // `.git` в worktree — файл с его собственным путём.
                !file.is_folder
                    && name(&file.path) != ".git"
                    && !is_code(name(&file.path))
                    && std::fs::metadata(path).is_ok_and(|it| it.is_file() && it.len() <= READABLE)
            });
            let small: Vec<&Found> = small.collect();
            for (file, bytes) in small.iter().zip(load(&small)?) {
                both(file.path.as_bytes());
                both(&bytes);
            }
        }
        // Проект может импортировать файл с любым именем, а не только `*.props` и `*.targets`.
        let is_named = |name: &str| {
            let name = name.to_ascii_lowercase();
            let ends = name.match_indices('.').map(|(at, _)| &name[at..]);
            name != ".git"
                && (named.contains(&name) || ends.into_iter().any(|it| named.contains(it)))
        };
        let others = others.iter().copied();
        let known: Vec<&Found> = others
            .filter(|it| !it.is_folder && is_named(name(&it.path)))
            .collect();
        for file in &known {
            both(file.path.as_bytes());
        }
        let is_text = |it: &&Found| {
            let size = std::fs::metadata(root.join(&it.path)).map(|it| it.len());
            !is_code(name(&it.path)) && size.is_ok_and(|it| it <= IMPORTED)
        };
        let known: Vec<&Found> = known.into_iter().filter(is_text).collect();
        for (file, bytes) in known.iter().zip(load(&known)?) {
            both(file.path.as_bytes());
            both(&bytes);
        }
        for path in imported {
            let bytes = std::fs::read(&path).unwrap_or_default();
            if String::from_utf8_lossy(&bytes).contains("<Import") {
                let path = path.display();
                volatile = Some(format!(
                    "{path}: outside the repository, imports other files"
                ));
            }
            both(path.to_string_lossy().as_bytes());
            both(&bytes);
        }
        for path in outside(&root) {
            both(path.to_string_lossy().as_bytes());
            let bytes = std::fs::read(&path).unwrap_or_default();
            both(&bytes);
            has_own_sources |= super::ahead::is_own(&String::from_utf8_lossy(&bytes));
            if ends_with_ignore_case(&path.to_string_lossy(), ".config") {
                configs.push(path);
            }
        }
        for (name, value) in environment(&used) {
            both(name.as_bytes());
            both(value.replace(&mark, "\u{1}").as_bytes());
        }
        Ok(Self {
            root,
            key: full.finish(),
            shape: shape.finish(),
            literals,
            tangled,
            sdks: packages,
            volatile,
            configs,
            has_own_sources,
        })
    }
}

fn name(path: &str) -> &str {
    path.rsplit('/').next().unwrap_or(path)
}

/// Файл решения: по нему видно, что восстанавливать, если путь не назвали.
pub fn is_entry(name: &str) -> bool {
    [".sln", ".slnx", ".slnf"]
        .iter()
        .any(|it| ends_with_ignore_case(name, it))
        || name
            .rsplit_once('.')
            .is_some_and(|(_, it)| ends_with_ignore_case(it, "proj"))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn literal_versions_are_found_and_the_rest_is_tangled() {
        let text = r#"<PackageReference Include="A" Version="1.2.3" />
            <PackageVersion Version='[2.0,3.0)' Include="B" Condition="'$(X)' > '1'"/>
            <PackageReference Include="C" Version="$(CVersion)" />
            <PackageReference Include="D"><Version>1</Version></PackageReference>
            <PackageReference Include="E" VersionOverride="1.0" />
            <PackageReferenceOther Include="F" Version="1" />"#;
        let found = tags(text);
        let literal = |tag: &Tag| {
            tag.version
                .map(|(at, length)| text[at..at + length].to_string())
        };
        let plain: Vec<_> = found
            .iter()
            .filter_map(|tag| Some((tag.ids, literal(tag)?)))
            .collect();
        assert_eq!(
            plain,
            [("A", "1.2.3".to_string()), ("B", "[2.0,3.0)".to_string())]
        );
        let mut odd: Vec<_> = found
            .iter()
            .filter(|tag| tag.is_odd)
            .map(|tag| tag.ids)
            .collect();
        odd.sort_unstable();
        assert_eq!(odd, ["C", "D", "E"]);
    }

    #[test]
    fn any_file_a_project_can_import_is_named() {
        let text = r#"<!-- <Import Project="old.xml"/> --><Import Project="eng\\common.msbuild" />
            <Version>1.2.3</Version><Shared Condition="'$(A)' == 'no.txt'">$(Root)/versions.xml</Shared>
            <None Include="Readme.txt" /><Import Project="$(Name).include" />"#;
        let mut found = HashSet::new();
        mentioned(text, &mut found);
        let expected = ["common.msbuild", "versions.xml", ".include"].map(str::to_string);
        assert_eq!(found, HashSet::from(expected));
    }

    /// Дерево с одним проектом. Ключ обязан меняться от всего, что меняет вычисление.
    struct Tree {
        folder: tempfile::TempDir,
    }

    impl Tree {
        fn new() -> Self {
            let folder = tempfile::tempdir().unwrap();
            let tree = Self { folder };
            tree.write("up/tree/.git", "gitdir: elsewhere");
            tree.write("up/tree/A/A.csproj", "<Project><Import Project=\"..\\eng\\a.xml\" /><Import Project=\"../../shared.props\" /><X Condition=\"Exists('local.flag')\">$(SFAH_TEST_TREE)</X></Project>");
            tree.write("up/tree/eng/a.xml", "<Project />");
            tree
        }

        fn write(&self, path: &str, text: &str) {
            let path = self.folder.path().join(path);
            std::fs::create_dir_all(path.parent().unwrap()).unwrap();
            std::fs::write(path, text).unwrap();
        }

        fn inputs(&self, cwd: &str) -> Inputs {
            let root = self.folder.path();
            let sdk = Sdk {
                version: "11.0.100".to_string(),
                dotnet: root.join("dotnet/dotnet"),
            };
            let at = root.join("up/tree");
            let entry = at.join("A/A.csproj");
            Inputs::collect(&entry, &at.join(cwd), &[], &sdk, &root.join("home")).unwrap()
        }
    }

    #[test]
    fn everything_that_changes_the_evaluation_changes_the_key() {
        let tree = Tree::new();
        let first = tree.inputs("").key;
        assert_eq!(tree.inputs("").key, first);
        assert_ne!(tree.inputs("A").key, first, "папка вызова");
        let mut seen = HashSet::from([first]);
        for (path, text) in [("up/tree/A/Program.cs", ""), ("up/tree/A/notes.txt", "")] {
            tree.write(path, text);
            assert!(seen.contains(&tree.inputs("").key), "{path}");
        }
        for (path, text) in [
            ("up/tree/eng/a.xml", "<Project><!-- другой --></Project>"),
            ("up/shared.props", "<Project />"),
            ("up/Directory.Build.props", "<Project />"),
            ("up/tree/Directory.Build.props", "<Project />"),
            ("up/tree/A/A.csproj.user", "<Project />"),
            ("up/tree/A/local.flag", ""),
            ("up/tree/B/B.csproj", "<Project />"),
        ] {
            tree.write(path, text);
            assert!(seen.insert(tree.inputs("").key), "{path}");
        }
        // SAFETY: имя читает только этот тест.
        unsafe { std::env::set_var("SFAH_TEST_TREE", "1") };
        let changed = tree.inputs("").key;
        unsafe { std::env::remove_var("SFAH_TEST_TREE") };
        assert!(seen.insert(changed), "переменная окружения");
        assert!(tree.inputs("").volatile.is_none());
        tree.write(
            "up/shared.props",
            "<Project><Import Project=\"x\"/></Project>",
        );
        assert!(tree.inputs("").volatile.is_some());
    }

    #[test]
    fn probed_and_environment_names_are_collected() {
        let text = "Condition=\"Exists('$(Root)/eng/local.txt') And '$(CI)' == ''\" $([System.Environment]::GetEnvironmentVariable('BUILD_ID'))";
        let (mut used, mut probed) = (HashSet::new(), HashSet::new());
        names(text, &mut used);
        probes(text, &mut probed);
        assert!(
            ["root", "ci", "build_id"]
                .iter()
                .all(|it| used.contains(*it))
        );
        assert_eq!(probed, HashSet::from(["local.txt".to_string()]));
    }

    #[test]
    fn generated_files_are_not_inputs() {
        assert!(is_project_file("App.csproj"));
        assert!(is_project_file("Directory.Packages.props"));
        assert!(is_project_file("NuGet.Config"));
        assert!(!is_project_file("App.csproj.nuget.g.props"));
        assert!(!is_project_file("appsettings.json"));
    }
}
