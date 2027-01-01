//! Исходное состояние рабочей копии: содержимое всех файлов, которые могла прочитать сборка. Берётся всё подряд, а не перечень из прошлой
//! сборки: новый файл, условный импорт и файл, который читает незнакомая программа, иначе остались бы незамеченными.
//!
//! Не входят: папки obj и bin рядом с проектом, папки с результатом публикации, .git и папки, которые git не хранит целиком и о которых
//! не сказано ни в одном файле проекта. Файл, который git хранит, входит всегда, где бы он ни лежал.

use std::collections::{BTreeMap, BTreeSet, HashSet};
use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::thread;

use crate::publish::hashes::{Hashes, hex, text_hash};
use crate::publish::planted;

pub struct Entry {
    /// Путь от корня с прямыми чертами.
    pub name: String,
    pub value: String,
}

pub struct Tree {
    pub entries: Vec<Entry>,
    /// Файлы, которых git не хранит, но которые могли попасть в сборку: исходники из таких папок и то, что сборка положила туда сама.
    pub ignored: BTreeMap<String, String>,
    /// Папки, где лежит файл проекта, полными путями.
    pub projects: Vec<PathBuf>,
    /// Текст всех файлов проектов строчными буквами.
    pub text: String,
}

/// Файлы, которые читает компилятор, а не MSBuild: восстановлению важны их имена, но не содержимое.
const CODE: &[&str] = &[
    "cs", "fs", "vb", "xaml", "axaml", "razor", "cshtml", "resx", "png", "jpg", "jpeg", "gif",
    "ico", "svg", "ttf", "otf", "md", "css", "js", "ts", "html", "c", "cc", "cpp", "h", "hpp", "m",
    "mm",
];

const PROJECTS: &[&str] = &["csproj", "fsproj", "vbproj"];
const RULES: &[&str] = &[
    "csproj",
    "fsproj",
    "vbproj",
    "props",
    "targets",
    "proj",
    "projitems",
    "shproj",
    "rsp",
];

pub fn extension(path: &Path) -> String {
    path.extension()
        .map(|text| text.to_string_lossy().to_ascii_lowercase())
        .unwrap_or_default()
}

struct Walk<'a> {
    root: &'a Path,
    skipped: &'a [PathBuf],
    ignored: HashSet<PathBuf>,
    files: BTreeSet<PathBuf>,
    /// Те из `files`, которых git не хранит.
    loose: HashSet<PathBuf>,
    projects: Vec<PathBuf>,
    left: Vec<PathBuf>,
}

impl Walk<'_> {
    /// `is_inside` — папка лежит в папке проекта.
    fn directory(&mut self, directory: &Path, is_inside: bool, is_ignored: bool) -> io::Result<()> {
        let mut nested = Vec::new();
        let mut has_project = false;
        for entry in fs::read_dir(directory)? {
            let entry = entry?;
            let path = entry.path();
            if entry.file_name() == ".git" {
                continue;
            }
            let kind = entry.file_type()?;
            if kind.is_dir() {
                nested.push(path);
            } else {
                has_project |= PROJECTS.contains(&extension(&path).as_str());
                if is_ignored || self.ignored.contains(&path) {
                    self.loose.insert(path.clone());
                }
                self.files.insert(path);
            }
        }
        if has_project {
            self.projects.push(directory.to_path_buf());
        }
        let is_inside = is_inside || has_project;
        for path in nested {
            let is_output = has_project
                && matches!(
                    path.file_name().and_then(|name| name.to_str()),
                    Some("obj" | "bin")
                );
            if is_output || self.skipped.contains(&path) {
                continue;
            }
            // Внутри проекта файлы собираются по маске `**`, и git ей не указ. Папки с точкой маска не берёт.
            let is_hidden = path
                .file_name()
                .is_some_and(|name| name.to_string_lossy().starts_with('.'));
            if self.ignored.contains(&path) && (!is_inside || is_hidden || planted("ignored")) {
                self.left.push(path);
                continue;
            }
            self.directory(&path, is_inside, is_ignored || self.ignored.contains(&path))?;
        }
        Ok(())
    }
}

impl Tree {
    /// `skipped` — папки с результатами публикаций этой рабочей копии.
    pub fn scan(root: &Path, skipped: &[PathBuf], hashes: &mut Hashes) -> io::Result<Self> {
        let (tracked, ignored) = thread::scope(|scope| {
            let tracked =
                scope.spawn(|| git_list(root, &["ls-files", "-z", "--recurse-submodules"]));
            let ignored = git_ignored(root);
            (tracked.join().unwrap(), ignored)
        });
        let tracked = tracked?;
        let mut walk = Walk {
            root,
            skipped,
            ignored: ignored?,
            files: BTreeSet::new(),
            loose: HashSet::new(),
            projects: Vec::new(),
            left: Vec::new(),
        };
        walk.directory(root, false, false)?;
        let mut text = rules(&walk.files)?;
        // Названная в проекте папка могла попасть в сборку, даже если git её не хранит. В ней могут найтись новые правила, отсюда повтор.
        while let Some(at) = walk.left.iter().position(|path| {
            path.file_name()
                .is_some_and(|name| text.contains(&name.to_string_lossy().to_lowercase()))
        }) {
            let path = walk.left.swap_remove(at);
            let before = walk.files.clone();
            walk.directory(&path, false, true)?;
            text.push_str(&rules(&walk.files.difference(&before).cloned().collect())?);
        }
        for path in tracked {
            // Удалённый, но ещё не закоммиченный файл git перечисляет, а на диске его нет.
            if fs::symlink_metadata(&path).is_ok_and(|data| !data.is_dir()) {
                walk.loose.remove(&path);
                walk.files.insert(path);
            }
        }
        if planted("native") {
            walk.files.retain(|path| extension(path) != "c");
        }
        let files: Vec<PathBuf> = walk.files.into_iter().collect();
        let mut links = HashSet::new();
        let mut real = Vec::with_capacity(files.len());
        for path in &files {
            let is_link = fs::symlink_metadata(path)?.is_symlink();
            if is_link {
                links.insert(path.clone());
            }
            // Ссылка на папку или в никуда: достаточно того, куда она ведёт. Содержимое чужой папки проверить нечем, поэтому это отказ.
            if is_link && !fs::metadata(path).is_ok_and(|data| data.is_file()) {
                if let Ok(target) = fs::canonicalize(path)
                    && !target.starts_with(walk.root)
                {
                    return Err(io::Error::other(format!(
                        "{} leads to a folder outside of the repository",
                        path.display()
                    )));
                }
                real.push(None);
            } else {
                real.push(Some(path.clone()));
            }
        }
        let known: Vec<PathBuf> = real.iter().flatten().cloned().collect();
        let mut found = hashes.of(&known)?.into_iter();
        let mut entries = Vec::with_capacity(files.len());
        let mut ignored = BTreeMap::new();
        for (path, real) in files.iter().zip(&real) {
            let mut value = String::new();
            if links.contains(path) {
                value = format!("-> {} ", fs::read_link(path)?.display());
            }
            if real.is_some() {
                let Some(found) = found.next().flatten() else {
                    return Err(io::Error::other(format!(
                        "{} disappeared just now",
                        path.display()
                    )));
                };
                value.push_str(&hex(&found.hash));
                if found.stat.is_executable() {
                    value.push('x');
                }
            }
            let name = name_from(root, path);
            if walk.loose.contains(path) {
                ignored.insert(name, value);
            } else {
                entries.push(Entry { name, value });
            }
        }
        walk.projects.sort();
        Ok(Self {
            entries,
            ignored,
            projects: walk.projects,
            text,
        })
    }

    pub fn listing(&self) -> String {
        self.entries
            .iter()
            .map(|entry| format!("{}\t{}\n", entry.name, entry.value))
            .collect()
    }

    /// То же для восстановления пакетов: содержимое кода ему безразлично, если проекты не читают этот файл сами.
    pub fn listing_for_restore(&self) -> String {
        self.entries
            .iter()
            .map(|entry| {
                let path = Path::new(&entry.name);
                let is_code = planted("restore")
                    || CODE.contains(&extension(path).as_str())
                        && !path.file_name().is_some_and(|name| {
                            self.text.contains(&name.to_string_lossy().to_lowercase())
                        });
                format!(
                    "{}\t{}\n",
                    entry.name,
                    if is_code { "code" } else { &entry.value }
                )
            })
            .collect()
    }
}

/// Читает ли такой файл компилятор или MSBuild: он скорее вход сборки, чем её плод.
pub fn is_source(name: &str) -> bool {
    let kind = extension(Path::new(name));
    CODE.contains(&kind.as_str()) || RULES.contains(&kind.as_str())
}

/// Файл проекта или правил MSBuild.
pub fn is_rule(name: &str) -> bool {
    RULES.contains(&extension(Path::new(name)).as_str())
}

/// Может ли файл, которого git не хранит, повлиять на восстановление пакетов.
pub fn is_for_restore(name: &str) -> bool {
    let kind = extension(Path::new(name));
    RULES.contains(&kind.as_str()) || ["json", "config"].contains(&kind.as_str())
}

/// Чем отличаются два перечня, первые несколько имён.
pub fn difference(before: &str, after: &str) -> Vec<String> {
    let old: std::collections::HashMap<&str, &str> = before
        .lines()
        .filter_map(|line| line.split_once('\t'))
        .collect();
    let new: std::collections::HashMap<&str, &str> = after
        .lines()
        .filter_map(|line| line.split_once('\t'))
        .collect();
    let mut result: Vec<String> = new
        .iter()
        .filter(|(name, value)| old.get(*name) != Some(value))
        .map(|(name, _)| {
            if old.contains_key(name) {
                format!("{name} changed")
            } else {
                format!("{name} is new")
            }
        })
        .chain(
            old.keys()
                .filter(|name| !new.contains_key(*name))
                .map(|name| format!("{name} is gone")),
        )
        .collect();
    result.sort();
    result
}

fn rules(files: &BTreeSet<PathBuf>) -> io::Result<String> {
    let mut text = String::new();
    for path in files
        .iter()
        .filter(|path| RULES.contains(&extension(path).as_str()))
    {
        if fs::metadata(path).is_ok_and(|data| data.is_file()) {
            text.push_str(&String::from_utf8_lossy(&fs::read(path)?).to_lowercase());
            text.push('\n');
        }
    }
    Ok(text)
}

pub fn name_from(root: &Path, path: &Path) -> String {
    let name = path
        .strip_prefix(root)
        .unwrap_or(path)
        .to_string_lossy()
        .into_owned();
    if cfg!(windows) {
        name.replace('\\', "/")
    } else {
        name
    }
}

pub fn git(root: &Path, arguments: &[&str]) -> io::Result<Vec<u8>> {
    let output = Command::new("git")
        .arg("-C")
        .arg(root)
        .args(arguments)
        .stderr(Stdio::null())
        .stdin(Stdio::null())
        .output()?;
    if !output.status.success() {
        return Err(io::Error::other(format!(
            "git {} failed in {}",
            arguments.join(" "),
            root.display()
        )));
    }
    Ok(output.stdout)
}

fn git_list(root: &Path, arguments: &[&str]) -> io::Result<Vec<PathBuf>> {
    Ok(git(root, arguments)?
        .split(|byte| *byte == 0)
        .filter(|name| !name.is_empty())
        .map(|name| root.join(String::from_utf8_lossy(name).trim_end_matches('/')))
        .collect())
}

/// Корень рабочей копии и все подмодули в нём.
pub fn trees(root: &Path) -> io::Result<Vec<PathBuf>> {
    let mut trees = vec![root.to_path_buf()];
    if root.join(".gitmodules").is_file() {
        let list = String::from_utf8_lossy(&git(
            root,
            &[
                "submodule",
                "foreach",
                "-q",
                "--recursive",
                "echo \"$toplevel/$sm_path\"",
            ],
        )?)
        .into_owned();
        trees.extend(list.lines().map(PathBuf::from));
    }
    Ok(trees)
}

/// Чего git не хранит: папки целиком и отдельные файлы. У подмодуля свои правила, поэтому он спрашивается отдельно.
fn git_ignored(root: &Path) -> io::Result<HashSet<PathBuf>> {
    let trees = trees(root)?;
    let mut result = HashSet::new();
    for tree in trees {
        result.extend(git_list(
            &tree,
            &[
                "ls-files",
                "-z",
                "-o",
                "-i",
                "--exclude-standard",
                "--directory",
            ],
        )?);
    }
    Ok(result)
}

/// Что git может сказать программе о версии.
pub struct Commit {
    pub head: String,
    /// Коммит, метки и адреса серверов: от них зависят `git describe` и ссылки на исходники.
    pub tags: String,
    /// Ещё и ветка. В каждой рабочей копии она своя, поэтому такая запись годится редко.
    pub all: String,
    /// Только адреса серверов.
    pub servers: String,
}

impl Commit {
    pub fn read_head(root: &Path) -> io::Result<String> {
        Ok(String::from_utf8_lossy(&git(root, &["rev-parse", "HEAD"])?)
            .trim()
            .to_owned())
    }

    pub fn read(root: &Path) -> io::Result<Self> {
        let say = |arguments: &[&str]| {
            git(root, arguments).map(|text| String::from_utf8_lossy(&text).trim().to_owned())
        };
        let has_modules = root.join(".gitmodules").is_file();
        let (head, tags, branch, servers, modules) = thread::scope(|scope| {
            let head = scope.spawn(|| say(&["rev-parse", "HEAD"]));
            let tags = scope.spawn(|| say(&["for-each-ref", "refs/tags"]));
            let branch = scope.spawn(|| say(&["symbolic-ref", "-q", "HEAD"]).unwrap_or_default());
            let servers = scope.spawn(|| {
                say(&["config", "--get-regexp", r"^remote\..*\.url$"]).unwrap_or_default()
            });
            // У подмодуля свой коммит, и SDK пишет в его сборки именно его.
            let modules = if has_modules {
                say(&[
                    "submodule",
                    "foreach",
                    "-q",
                    "--recursive",
                    "git rev-parse HEAD; git for-each-ref refs/tags",
                ])
            } else {
                Ok(String::new())
            };
            (
                head.join().unwrap(),
                tags.join().unwrap(),
                branch.join().unwrap(),
                servers.join().unwrap(),
                modules,
            )
        });
        let (head, tags, modules) = (head?, tags?, modules?);
        let tags = text_hash(format!("{head}\n{tags}\n{servers}\n{modules}").as_bytes());
        let all = text_hash(format!("{tags}\n{branch}").as_bytes());
        let servers = text_hash(servers.as_bytes());
        Ok(Self {
            head,
            tags,
            all,
            servers,
        })
    }
}
