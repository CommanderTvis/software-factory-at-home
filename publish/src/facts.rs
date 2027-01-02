//! Что стало известно о сборке после неё: запись приёмника событий MSBuild, пакеты, программы и следы путей, коммита и штампа в результате.

use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::io;
use std::path::{Path, PathBuf};

use memchr::memmem;

use crate::publish::command::{normal, physical};
use crate::publish::outside::Needs;

#[derive(Default)]
pub struct Facts {
    pub projects: BTreeSet<PathBuf>,
    pub imports: BTreeSet<PathBuf>,
    pub tasks: BTreeSet<String>,
    /// Имя задачи и команда.
    pub commands: Vec<(String, String)>,
    /// Команды компилятора C# по проектам.
    pub compiles: BTreeMap<PathBuf, Vec<String>>,
    /// Проекты, которые компилятор пропустил: их результат остался с прошлой сборки.
    pub skipped: BTreeSet<PathBuf>,
    pub copies: BTreeSet<PathBuf>,
    pub warnings: Vec<String>,
    pub folders: BTreeSet<PathBuf>,
    pub is_finished: bool,
}

impl Facts {
    pub fn read(file: &Path) -> io::Result<Self> {
        let mut facts = Self::default();
        for line in fs::read_to_string(file)?.lines() {
            let Some((kind, value)) = line.split_once('\t') else {
                continue;
            };
            let value = plain(value);
            match kind {
                "project" => _ = facts.projects.insert(normal(Path::new(&value))),
                "import" => _ = facts.imports.insert(normal(Path::new(&value))),
                "task" => _ = facts.tasks.insert(value),
                "command" => {
                    if let Some((task, line)) = value.split_once('\t') {
                        facts.commands.push((task.to_owned(), line.to_owned()));
                    }
                }
                "compile" => {
                    if let Some((project, line)) = value.split_once('\t') {
                        let project = normal(Path::new(project));
                        facts
                            .compiles
                            .entry(project)
                            .or_default()
                            .push(line.to_owned());
                    }
                }
                "skipped" => _ = facts.skipped.insert(normal(Path::new(&value))),
                "copy" => _ = facts.copies.insert(physical(&normal(Path::new(&value)))),
                "warning" => facts.warnings.push(value),
                "publishdir" => _ = facts.folders.insert(physical(&normal(Path::new(&value)))),
                "finished" => facts.is_finished = true,
                _ => {}
            }
        }
        Ok(facts)
    }

    /// Слова всех команд и файлов параметров, на которые они ссылаются.
    fn words(&self) -> io::Result<Vec<String>> {
        let mut words = Vec::new();
        for (_, line) in &self.commands {
            for word in split(line) {
                if let Some(file) = word.strip_prefix('@').map(Path::new)
                    && file.is_file()
                {
                    for line in String::from_utf8_lossy(&fs::read(file)?).lines() {
                        words.push(line.trim().trim_matches('"').to_owned());
                    }
                }
                words.push(word);
            }
        }
        Ok(words)
    }

    /// Программы, которые запустили цели: первое слово каждой команды внутри строки оболочки.
    fn programs(&self) -> BTreeSet<String> {
        let mut result = BTreeSet::new();
        for (task, line) in &self.commands {
            // Компиляторы SDK и пакетов приходят одной командой с полным путём, оболочки в ней нет.
            let lines: Vec<&str> = if task == "Exec" {
                line.lines()
                    .flat_map(|line| line.split(['|', ';', '&']))
                    .collect()
            } else {
                vec![line]
            };
            for line in lines {
                let words = split(line);
                let first = words.iter().find(|word| !is_assignment(word)).cloned();
                if let Some(word) = first.filter(|word| !word.is_empty()) {
                    result.insert(word);
                }
            }
        }
        result
    }

    pub fn needs(
        &self,
        root: &Path,
        dotnet: &Path,
        projects: &[PathBuf],
        text: &str,
    ) -> io::Result<Needs> {
        let packages = crate::publish::outside::packages();
        let sdk = dotnet.parent().unwrap_or(Path::new("/"));
        let mut needs = Needs::default();
        for project in projects {
            let assets = project.join("obj/project.assets.json");
            if assets.is_file() {
                needs.packages.extend(packages_of(&assets)?);
            }
        }
        let mut paths: BTreeSet<PathBuf> = self.imports.clone();
        for word in self.words()? {
            // Путь бывает целым словом, значением ключа и частью списка.
            for part in word.split([',', ';', '=']) {
                let part = part.trim_matches('"');
                // `/reference:/путь`, `-r:/путь`, `-L/путь` или сам путь.
                let start = part
                    .find(":/")
                    .map(|at| at + 1)
                    .or_else(|| (part.starts_with("-L/") || part.starts_with("-I/")).then_some(2))
                    .unwrap_or(0);
                if part[start..].starts_with('/') {
                    paths.insert(normal(Path::new(&part[start..])));
                }
            }
        }
        let sdk_versions = sdk.join("sdk");
        let mut record_sdk = |path: &Path| {
            if let Ok(rest) = path.strip_prefix(&sdk_versions)
                && let Some(version) = rest.components().next()
            {
                let name = version.as_os_str().to_string_lossy().into_owned();
                if !name.is_empty() && sdk_versions.join(&name).is_dir() {
                    needs.sdks.insert(name);
                }
            }
        };
        for (_, place) in self.tasks.iter().filter_map(|task| task.split_once('\t')) {
            record_sdk(Path::new(place));
        }
        for path in paths {
            record_sdk(&path);
            if path.starts_with(root)
                || path.starts_with(sdk)
                || path.starts_with("/usr")
                || path.starts_with("/lib")
                || path.starts_with("/dev")
            {
                continue;
            }
            if let Ok(rest) = path.strip_prefix(&packages) {
                let folder: PathBuf = rest.components().take(2).collect();
                if folder.components().count() == 2 && packages.join(&folder).is_dir() {
                    needs.packages.insert(packages.join(folder));
                }
            } else if path.is_file() {
                needs.files.insert(path);
            }
        }
        for program in self.programs() {
            let path = Path::new(&program);
            if path.starts_with(sdk) || path.starts_with(&packages) {
                continue;
            }
            let name = path
                .file_name()
                .unwrap_or_default()
                .to_string_lossy()
                .into_owned();
            if !KNOWN.contains(&name.as_str()) && name != "git" {
                needs.is_opaque = true;
            }
            needs.programs.insert(program);
        }
        // Задача из самого репозитория или из незнакомого пакета, например считающего версию по истории git, может прочитать что угодно.
        needs.is_opaque |= text.contains("<usingtask");
        needs.is_opaque |= self
            .tasks
            .iter()
            .filter_map(|task| task.split_once('\t'))
            .any(|(_, place)| {
                let place = Path::new(place);
                !place.starts_with(sdk)
                    && !place.strip_prefix(&packages).is_ok_and(|name| {
                        TASKS.iter().any(|known| name.starts_with(known))
                            || LINKS.iter().any(|known| is_package(name, known))
                    })
            });
        Ok(needs)
    }

    /// Пользуется ли сборка именем ветки: SDK кладёт его в эти свойства сам, без команды git.
    pub fn reads_branch(&self, root: &Path, dotnet: &Path, text: &str) -> io::Result<bool> {
        const NAMES: usize = 2;
        let is_named = |text: &str, count: usize| {
            // И чтение .git мимо команды: имя ветки лежит в .git/HEAD.
            ["sourcebranchname", "repositorybranch", ".git/", ".git\\"]
                .iter()
                .take(count)
                .any(|name| text.contains(name))
        };
        if is_named(text, usize::MAX) {
            return Ok(true);
        }
        let sdk = dotnet.parent().unwrap_or(Path::new("/"));
        for path in &self.imports {
            if !path.starts_with(root)
                && !path.starts_with(sdk)
                && path.is_file()
                && is_named(
                    &String::from_utf8_lossy(&fs::read(path)?).to_lowercase(),
                    NAMES,
                )
            {
                return Ok(true);
            }
        }
        Ok(false)
    }

    /// Загружены ли задачи, которые пишут в отладочные сведения ссылку на исходники: им нужны коммит и адрес сервера.
    pub fn links_sources(&self) -> bool {
        let packages = crate::publish::outside::packages();
        self.tasks
            .iter()
            .filter_map(|task| task.split_once('\t'))
            .filter_map(|(_, place)| Path::new(place).strip_prefix(&packages).ok())
            .any(|name| LINKS.iter().any(|known| is_package(name, known)))
    }

    /// Команды git, которым важны только коммит и метки. Любая другая видит и ветку.
    pub fn git(&self) -> Option<bool> {
        let lines = self.git_lines();
        (!lines.is_empty()).then(|| {
            lines.iter().all(|line| {
                ["git describe", "git rev-parse", "git log -1", "git status"]
                    .iter()
                    .any(|known| line.contains(known))
                    && !line.contains("abbrev-ref")
            })
        })
    }

    /// Строки команд, где вызван git.
    pub fn git_lines(&self) -> Vec<&str> {
        self.commands
            .iter()
            .filter(|(task, _)| task == "Exec")
            .flat_map(|(_, line)| line.lines())
            .filter(|line| {
                line.contains("git")
                    && split(line).iter().any(|word| {
                        Path::new(word)
                            .file_name()
                            .is_some_and(|name| name == "git")
                    })
            })
            .collect()
    }

    /// Файлы ключей из команд компилятора, как там написано.
    pub fn key_files(&self) -> BTreeSet<String> {
        self.commands
            .iter()
            .flat_map(|(_, line)| split(line))
            .filter_map(|word| {
                word.strip_prefix("/keyfile:")
                    .map(|name| name.replace('\\', "/"))
            })
            .collect()
    }
}

/// Файл из пакета со ссылкой на исходники.
pub fn is_link_package(path: &Path) -> bool {
    path.strip_prefix(crate::publish::outside::packages())
        .is_ok_and(|name| LINKS.iter().any(|known| is_package(name, known)))
}

/// Пакеты, задачи которых известны: они читают свои параметры и файлы, а не историю и часы.
const TASKS: &[&str] = &[
    "avalonia",
    "microsoft.dotnet.ilcompiler",
    "avalonia.buildservices",
];

/// Пакеты самого .NET со ссылкой на исходники. Папка пакета начинается с этих слов.
const LINKS: &[&str] = &["microsoft.build.tasks.git", "microsoft.sourcelink."];

fn is_package(name: &Path, known: &str) -> bool {
    name.components()
        .next()
        .is_some_and(|name| name.as_os_str().to_string_lossy().starts_with(known))
}

/// Эти программы читают то, что названо в команде, и файлы системы. О коммите, дате и сети они не спрашивают.
const KNOWN: &[&str] = &[
    "clang",
    "clang++",
    "gcc",
    "g++",
    "cc",
    "c++",
    "ld",
    "ld.lld",
    "lld",
    "mold",
    "ar",
    "ranlib",
    "strip",
    "objcopy",
    "llvm-objcopy",
    "llvm-strip",
    "dsymutil",
    "lipo",
    "install_name_tool",
    "otool",
    "codesign",
    "mkdir",
    "cp",
    "mv",
    "rm",
    "ln",
    "chmod",
    "touch",
    "echo",
    "printf",
    "test",
    "[",
    "[[",
    "true",
    "cd",
    "exit",
    "command",
    "if",
    "then",
    "else",
    "fi",
    "set",
    "export",
    "type",
    "which",
    "sed",
    "grep",
    "cat",
    "exec",
    "xcrun",
    "zig",
    "sfah-link-linux-x64",
    "sfah-link-linux-arm64",
    "sfah-objcopy-linux",
    "sfah-ar-linux",
    "sfah-link-win-x64",
    "sfah-link-win-arm64",
    "sfah-lib-win",
    "sfah-cl-win-x64",
    "sfah-cl-win-arm64",
    // Задача GenerateResource пишет такую команду в журнал, но работает внутри MSBuild.
    "resgen.exe",
];

fn is_assignment(word: &str) -> bool {
    word.split_once('=').is_some_and(|(name, _)| {
        !name.is_empty() && name.chars().all(|c| c.is_ascii_alphanumeric() || c == '_')
    })
}

fn plain(value: &str) -> String {
    let mut result = String::with_capacity(value.len());
    let mut chars = value.chars();
    while let Some(c) = chars.next() {
        if c != '\\' {
            result.push(c);
            continue;
        }
        match chars.next() {
            Some('n') => result.push('\n'),
            Some(other) => result.push(other),
            None => {}
        }
    }
    result
}

fn split(line: &str) -> Vec<String> {
    let mut words = vec![String::new()];
    let mut quote = None;
    for c in line.chars() {
        match (c, quote) {
            ('"' | '\'', None) => quote = Some(c),
            (c, Some(open)) if c == open => quote = None,
            (c, None) if c.is_whitespace() => {
                if !words.last().unwrap().is_empty() {
                    words.push(String::new());
                }
            }
            (c, _) => words.last_mut().unwrap().push(c),
        }
    }
    words.retain(|word| !word.is_empty());
    words
}

/// Папки пакетов, которые восстановление назначило проекту, вместе со скачанными без ссылки: среда, ILCompiler, crossgen.
fn packages_of(assets: &Path) -> io::Result<Vec<PathBuf>> {
    let assets: serde_json::Value = serde_json::from_slice(&fs::read(assets)?)?;
    let folders: Vec<PathBuf> = assets["packageFolders"]
        .as_object()
        .into_iter()
        .flatten()
        .map(|(path, _)| path.into())
        .collect();
    let mut names: Vec<String> = assets["libraries"]
        .as_object()
        .into_iter()
        .flatten()
        .filter(|(_, one)| one["type"] == "package")
        .filter_map(|(_, one)| Some(one["path"].as_str()?.to_owned()))
        .collect();
    for (_, framework) in assets["project"]["frameworks"]
        .as_object()
        .into_iter()
        .flatten()
    {
        for one in framework["downloadDependencies"]
            .as_array()
            .into_iter()
            .flatten()
        {
            let version = one["version"]
                .as_str()
                .unwrap_or_default()
                .trim_start_matches('[')
                .split([',', ']'])
                .next()
                .unwrap_or_default();
            names.push(
                format!("{}/{}", one["name"].as_str().unwrap_or_default(), version).to_lowercase(),
            );
        }
    }
    let mut result = Vec::new();
    for name in names {
        // Пакет ищется в папках по порядку. Нигде нет: сборка без него обошлась, но появление его уже другое состояние, и путь всё равно запоминается.
        let place = folders
            .iter()
            .map(|folder| folder.join(&name))
            .find(|path| path.is_dir())
            .or_else(|| Some(folders.first()?.join(&name)));
        result.extend(place);
    }
    Ok(result)
}

/// Позиции строки в файле в обеих записях, UTF-8 и UTF-16.
pub fn places(data: &[u8], text: &str) -> Vec<usize> {
    let wide: Vec<u8> = text.encode_utf16().flat_map(u16::to_le_bytes).collect();
    let mut result: Vec<usize> = memmem::find_iter(data, text.as_bytes()).collect();
    result.extend(memmem::find_iter(data, &wide));
    result
}

/// Файл с отладочными сведениями: пути исходников в нём нужны только отладчику.
pub fn is_symbols(name: &str) -> bool {
    name.ends_with(".pdb") || name.ends_with(".dbg") || name.contains(".dSYM/")
}

/// Место в управляемой сборке, где компилятор называет её файл .pdb. Путь там читает только отладчик.
pub fn debug_paths(data: &[u8]) -> Vec<std::ops::Range<usize>> {
    fn number(data: &[u8], at: usize, size: usize) -> Option<usize> {
        Some(
            data.get(at..at + size)?
                .iter()
                .rev()
                .fold(0, |value, byte| value << 8 | usize::from(*byte)),
        )
    }
    fn find(data: &[u8]) -> Option<Vec<std::ops::Range<usize>>> {
        let header = number(data, 0x3c, 4)?;
        if data.get(header..header + 4)? != b"PE\0\0" {
            return None;
        }
        let (sections, optional) = (number(data, header + 6, 2)?, header + 24);
        let size = number(data, header + 20, 2)?;
        let directories = optional
            + if number(data, optional, 2)? == 0x20b {
                112
            } else {
                96
            };
        let (address, length) = (
            number(data, directories + 6 * 8, 4)?,
            number(data, directories + 6 * 8 + 4, 4)?,
        );
        let offset = (0..sections).find_map(|index| {
            let section = optional + size + index * 40;
            let (start, raw_size, raw) = (
                number(data, section + 12, 4)?,
                number(data, section + 16, 4)?,
                number(data, section + 20, 4)?,
            );
            (start..start + raw_size)
                .contains(&address)
                .then(|| address - start + raw)
        })?;
        Some(
            (0..length / 28)
                .filter_map(|index| {
                    let entry = offset + index * 28;
                    let (kind, size, place) = (
                        number(data, entry + 12, 4)?,
                        number(data, entry + 16, 4)?,
                        number(data, entry + 24, 4)?,
                    );
                    (kind == 2).then_some(place..place + size)
                })
                .collect(),
        )
    }
    if data.starts_with(b"MZ") {
        find(data).unwrap_or_default()
    } else {
        Vec::new()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn commands_are_split_like_a_shell_does() {
        let mut facts = Facts::default();
        facts.commands.push((
            "Exec".into(),
            "A=1 clang -o \"a b\" x.c && git describe --tags | tr a b".into(),
        ));
        assert_eq!(
            facts.programs().into_iter().collect::<Vec<_>>(),
            ["clang", "git", "tr"]
        );
        assert_eq!(facts.git(), Some(true));
    }

    #[test]
    fn text_is_found_in_both_encodings() {
        let mut data = b"..abc..".to_vec();
        data.extend("abc".encode_utf16().flat_map(u16::to_le_bytes));
        assert_eq!(places(&data, "abc"), [2, 7]);
    }
}
