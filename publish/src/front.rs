//! Генераторы и анализаторы не из SDK при новом штампе или коммите. Новое значение можно вписать в готовую программу, только если они дали бы с ним
//! то же самое, а узнать это можно лишь одним способом: запустить их с новым значением. Этим занята программа `publish/front`.
//!
//! Генераторы пишут код, поэтому их спрашивают до ответа. Анализатор в программу не пишет ничего, он может только возразить, а работает дольше всех
//! генераторов: его спрашивают сразу после ответа. Возразил — с этим значением готовое больше не отдаётся, и сборка покажет его слова.

use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::{fs, io};

use serde::{Deserialize, Serialize};

use crate::publish::background::{capture, each};
use crate::publish::command::normal;
use crate::publish::facts::Facts;
use crate::publish::hashes::{text_hash, write_whole};
use crate::publish::{INSIDE, outside, planted, replace_root, stamp};

/// Папка в хранилище: по папке на набор проектов одной сборки.
pub const FOLDER: &str = "fronts";
const NAME: &str = "front.json";
const FIRST: &str = "first.json";

/// Один запуск компилятора. Имена полей — часть договора с `publish/front/Protocol.cs`.
#[derive(Serialize, Deserialize, Clone, Debug)]
struct Unit {
    directory: String,
    arguments: String,
    outside: Vec<String>,
    /// Файлы, которые сделала сборка: путь и имя копии.
    files: BTreeMap<String, String>,
    symbols: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    generated: Option<Vec<Generated>>,
}

#[derive(Serialize, Deserialize, Clone, Debug)]
struct Generated {
    path: String,
    text: String,
}

#[derive(Serialize, Deserialize, Debug)]
struct Outcome {
    refusal: Option<String>,
    produced: BTreeMap<String, String>,
    said: Option<String>,
    generated: Option<Vec<Generated>>,
}

#[derive(Serialize)]
struct Task<'a> {
    compiler: &'a Path,
    root: &'a str,
    mode: &'a str,
    projects: Vec<Unit>,
}

/// Проекты, генераторы которых видят штамп или коммит.
#[derive(Serialize, Deserialize)]
pub struct Front {
    compiler: PathBuf,
    root: PathBuf,
    /// Значения, с которыми шла сборка, и можно ли их вписывать.
    values: Vec<(String, bool)>,
    units: Vec<Unit>,
}

/// Команда компилятора: программа и всё остальное.
struct Line<'a> {
    compiler: &'a Path,
    arguments: &'a str,
}

impl<'a> Line<'a> {
    fn of(line: &'a str) -> Option<Self> {
        // У csc.dll перед ней стоит ещё и dotnet.
        let at = line.find(" /")?;
        let program = line[..at].trim_end().trim_matches('"');
        Some(Self {
            compiler: Path::new(program.rsplit(' ').next()?.trim_matches('"')).parent()?,
            arguments: &line[at + 1..],
        })
    }
}

/// Что снято до ответа: все запуски компилятора с посторонними генераторами и копии того, что для них сделала сборка.
#[derive(Default)]
pub struct Inputs {
    compiler: PathBuf,
    units: Vec<Unit>,
    copies: HashMap<String, PathBuf>,
    /// Почему ответить на вопрос о генераторах нельзя.
    refusal: Option<String>,
}

/// Что нашлось во входах генераторов.
#[derive(Default)]
pub struct Traces {
    /// Проекты, до которых дошло хоть одно значение.
    units: Vec<usize>,
    pub found: BTreeSet<String>,
    /// Файл, где коммит лежит не в составе штампа.
    pub commit: Option<String>,
    /// Файл, где коммит лежит не в составе известных значений.
    pub other: Option<String>,
}

/// Слова команды компилятора: кавычки бывают только двойные.
fn split(line: &str) -> Vec<String> {
    let mut words = vec![String::new()];
    let mut is_quoted = false;
    for c in line.chars() {
        match c {
            '"' => is_quoted = !is_quoted,
            c if c.is_whitespace() && !is_quoted => words.push(String::new()),
            c => words.last_mut().unwrap().push(c),
        }
    }
    words.retain(|word| !word.is_empty());
    words
}

/// Пакеты, которые назначает сам SDK, с их версиями: они такая же его часть, хотя лежат отдельно.
fn is_of_sdk(path: &Path, dotnet: &Path, bundled: &str) -> bool {
    if path.starts_with(dotnet) {
        return true;
    }
    let Ok(rest) = path.strip_prefix(outside::packages()) else {
        return false;
    };
    let mut parts = rest
        .components()
        .map(|part| part.as_os_str().to_string_lossy().to_lowercase());
    let (Some(name), Some(version)) = (parts.next(), parts.next()) else {
        return false;
    };
    let (name, version) = (format!("include=\"{name}\""), format!("\"{version}\""));
    bundled
        .split('<')
        .any(|element| element.contains(&name) && element.contains(&version))
}

/// Снимает входы. `known` — имена файлов рабочей копии, которые сборка не делала: они и так часть ключа.
/// `lines` — команды компилятора с их проектами, теперешние и помнимые с прошлых сборок.
pub fn inputs(
    facts: &Facts,
    lines: &BTreeMap<PathBuf, Vec<String>>,
    root: &Path,
    dotnet: &Path,
    known: impl Fn(&Path) -> bool,
    folder: &Path,
) -> io::Result<Inputs> {
    let mut result = Inputs::default();
    let mut bundled = None;
    let mut copies: HashMap<String, PathBuf> = HashMap::new();
    for project in &facts.skipped {
        if !lines.contains_key(project) && !planted("front-skipped") {
            result.refusal = Some(format!(
                "the compiler did not run for {}, and it is not known with which generators it ran before",
                project.display()
            ));
        }
    }
    for (project, lines) in lines {
        let directory = project.parent().unwrap_or(root);
        for line in lines {
            let Some(line) = Line::of(line) else {
                continue;
            };
            let place = |path: &str| normal(&directory.join(path));
            let words = split(line.arguments);
            let sdk = line.compiler.ancestors().nth(2).unwrap_or(dotnet);
            let bundled = bundled.get_or_insert_with(|| {
                fs::read_to_string(sdk.join("Microsoft.NETCoreSdk.BundledVersions.props"))
                    .unwrap_or_default()
                    .to_lowercase()
            });
            let outside: Vec<String> = words
                .iter()
                .filter_map(|word| word.strip_prefix("/analyzer:"))
                .map(place)
                .filter(|path| !is_of_sdk(path, dotnet, bundled))
                .map(|path| path.to_string_lossy().into_owned())
                .collect();
            if outside.is_empty() {
                continue;
            }
            if !line.compiler.join("csc.runtimeconfig.json").is_file() {
                result.refusal = Some(format!(
                    "the generators of {} cannot be asked without the compiler",
                    project.display()
                ));
                continue;
            }
            result.compiler = line.compiler.to_path_buf();
            let mut unit = Unit {
                directory: directory.to_string_lossy().into_owned(),
                arguments: line.arguments.to_owned(),
                outside,
                files: BTreeMap::new(),
                symbols: None,
                generated: None,
            };
            let value = |name: &str| {
                words
                    .iter()
                    .rev()
                    .find_map(|word| word.strip_prefix(name))
                    .map(place)
            };
            // Отладочные сведения лежат рядом со сборкой или внутри неё.
            let symbols = if words.iter().any(|word| word == "/debug:embedded") {
                value("/out:")
            } else {
                value("/pdb:").or_else(|| value("/out:").map(|path| path.with_extension("pdb")))
            };
            unit.symbols = symbols
                .filter(|path| path.is_file())
                .map(|path| path.to_string_lossy().into_owned());
            let named = words.iter().filter_map(|word| {
                if !word.starts_with('/') {
                    return Some(word.as_str());
                }
                let (name, value) = word.split_once(':')?;
                match name {
                    "/reference" if planted("front-references") => None,
                    // У ссылки бывает псевдоним: имя=путь.
                    "/reference" => Some(value.rsplit('=').next()?),
                    "/analyzer" | "/analyzerconfig" | "/additionalfile" => Some(value),
                    // Исходник с полным путём похож на ключ: /home/...
                    _ => None,
                }
            });
            let absolute = words
                .iter()
                .filter(|word| word.starts_with('/') && Path::new(word).starts_with(root))
                .map(String::as_str);
            for path in named.chain(absolute).map(place).chain(
                unit.symbols
                    .iter()
                    .map(PathBuf::from)
                    .collect::<Vec<PathBuf>>(),
            ) {
                if !path.starts_with(root) || known(&path) {
                    continue;
                }
                let path = path.to_string_lossy().into_owned();
                let count = copies.len();
                let copy = copies
                    .entry(path.clone())
                    .or_insert_with(|| folder.join(count.to_string()));
                unit.files.insert(
                    path,
                    copy.file_name().unwrap().to_string_lossy().into_owned(),
                );
            }
            result.units.push(unit);
        }
    }
    let pairs: Vec<(&String, &PathBuf)> = copies.iter().collect();
    if !pairs.is_empty() {
        fs::create_dir_all(folder)?;
        each(&pairs, |(path, copy)| capture(Path::new(path), copy))?;
    }
    result.copies = copies;
    Ok(result)
}

impl Inputs {
    /// Что из этого дошло до генераторов: `stamps` — штампы, `values` — все известные значения вместе с ними, `heads` — начала коммитов.
    pub fn trace(&self, stamps: &[&str], values: &[&str], heads: &[String]) -> io::Result<Traces> {
        let mut result = Traces::default();
        let paths: Vec<&String> = self.copies.keys().collect();
        let symbols: BTreeSet<&String> = self
            .units
            .iter()
            .filter_map(|unit| unit.symbols.as_ref())
            .collect();
        let touched: Vec<bool> = each(&paths, |path| {
            if symbols.contains(path) {
                return Ok((false, Vec::new(), false, false));
            }
            let data = fs::read(&self.copies[*path])?;
            let found: Vec<usize> = stamp::find(&data, values)
                .iter()
                .map(|place| place.value)
                .collect();
            let has = |values: &[&str]| {
                heads
                    .iter()
                    .any(|head| stamp::outside_of_stamps(&data, head, values))
            };
            let (commit, other) = (has(stamps), has(values));
            Ok((!found.is_empty() || commit, found, commit, other))
        })?
        .into_iter()
        .zip(&paths)
        .map(|((is_touched, found, commit, other), path)| {
            result
                .found
                .extend(found.iter().map(|value| values[*value].to_owned()));
            if commit {
                result.commit = Some((*path).clone());
            }
            if other {
                result.other = Some((*path).clone());
            }
            is_touched
        })
        .collect();
        let touched: BTreeSet<&String> = paths
            .into_iter()
            .zip(touched)
            .filter_map(|(path, is_touched)| is_touched.then_some(path))
            .collect();
        for (at, unit) in self.units.iter().enumerate() {
            if unit.files.keys().any(|path| touched.contains(path)) {
                result.units.push(at);
            }
        }
        Ok(result)
    }

    /// Кладёт затронутые проекты в хранилище. `None`: генераторам до штампа и коммита дела нет.
    pub fn keep(
        self,
        traces: &Traces,
        values: Vec<(String, bool)>,
        root: &Path,
        store: &Path,
    ) -> io::Result<Result<Option<String>, String>> {
        if let Some(refusal) = self.refusal {
            return Ok(Err(refusal));
        }
        if traces.units.is_empty() || planted("front") {
            return Ok(Ok(None));
        }
        let units: Vec<Unit> = traces
            .units
            .iter()
            .map(|at| self.units[*at].clone())
            .collect();
        if units.iter().any(|unit| {
            values
                .iter()
                .any(|(value, _)| unit.arguments.contains(value))
        }) {
            return Ok(Err(
                "the command of the compiler contains it, and a generator may read it".into(),
            ));
        }
        let front = Front {
            compiler: self.compiler,
            root: root.to_path_buf(),
            values,
            units,
        };
        let text = serde_json::to_string(&front)?;
        // Имена копий повторяются от сборки к сборке, а содержимое нет: оно тоже часть имени.
        let mut names: BTreeMap<&String, &PathBuf> = BTreeMap::new();
        for path in front.units.iter().flat_map(|unit| unit.files.keys()) {
            names.insert(path, &self.copies[path]);
        }
        let copies: Vec<&PathBuf> = names.values().copied().collect();
        let hashes = each(&copies, |copy| Ok(text_hash(&fs::read(copy)?)))?;
        let key = text_hash(format!("{text}{hashes:?}").as_bytes())[..24].to_owned();
        let folder = store.join(FOLDER).join(&key);
        if !folder.join(NAME).is_file() {
            fs::create_dir_all(folder.join("files"))?;
            for copy in copies {
                fs::rename(copy, folder.join("files").join(copy.file_name().unwrap()))?;
            }
            write_whole(&folder.join(NAME), text.as_bytes())?;
        }
        Ok(Ok(Some(key)))
    }
}

/// Готовые к вопросам проекты одной записи.
pub struct Asked {
    front: Front,
    folder: PathBuf,
    real: PathBuf,
}

impl Asked {
    pub fn open(store: &Path, key: &str, real: &Path) -> io::Result<Self> {
        let folder = store.join(FOLDER).join(key);
        Ok(Self {
            front: serde_json::from_slice(&fs::read(folder.join(NAME))?)?,
            folder,
            real: real.to_path_buf(),
        })
    }

    fn verdict(&self, news: &[String]) -> PathBuf {
        let name = &text_hash(news.join("\n").as_bytes())[..24];
        self.folder.join(format!("verdict-{name}"))
    }

    /// Спрошены ли анализаторы об этих значениях. Ошибка — они против.
    pub fn is_asked(&self, news: &[String]) -> io::Result<bool> {
        if self.front.values.iter().map(|(old, _)| old).eq(news) {
            return Ok(true);
        }
        match fs::read_to_string(self.verdict(news)) {
            Ok(reason) if reason.is_empty() => Ok(true),
            Ok(reason) => Err(io::Error::other(reason)),
            Err(_) => Ok(false),
        }
    }

    /// Замок для вопроса к анализаторам. Занят — кто-то уже спрашивает, а о чём не успеет, о том спросит следующая команда.
    pub fn try_lock(&self) -> Option<fs::File> {
        let lock = fs::File::create(self.folder.join("lock")).ok()?;
        lock.try_lock().is_ok().then_some(lock)
    }

    /// Первый запуск со значениями самой сборки. Исходники берутся из рабочей копии `root`: `is_same` говорит, те же ли они ещё, что при сборке.
    pub fn first(&self, root: &Path, is_same: &mut dyn FnMut() -> bool) -> io::Result<()> {
        // Второй, кому он понадобился, ждёт и находит готовое.
        let lock = fs::File::create(self.folder.join("lock"))?;
        lock.lock()?;
        let file = self.folder.join(FIRST);
        if file.is_file() {
            return Ok(());
        }
        let outcomes = self.run("First", &[], root, None)?;
        if !is_same() {
            return Err(io::Error::other("the sources changed during the command"));
        }
        write_whole(&file, &serde_json::to_vec(&outcomes)?)
    }

    fn known(&self) -> io::Result<Vec<Outcome>> {
        Ok(serde_json::from_slice(&fs::read(self.folder.join(FIRST))?)?)
    }

    /// Дают ли генераторы с новыми значениями то же самое. Текст ошибки — причина, почему нет.
    pub fn generators(
        &self,
        news: &[String],
        root: &Path,
        is_same: &mut dyn FnMut() -> bool,
    ) -> io::Result<()> {
        self.is_asked(news)?;
        self.first(root, is_same)?;
        let first = self.known()?;
        if let Some(reason) = first.iter().find_map(|one| one.refusal.as_ref()) {
            return Err(io::Error::other(format!(
                "it is not known what the source generators do with it: {reason}"
            )));
        }
        let now = self.run("Generators", news, root, None)?;
        for ((unit, first), now) in self.front.units.iter().zip(&first).zip(&now) {
            let name = Path::new(&unit.directory)
                .file_name()
                .unwrap_or_default()
                .to_string_lossy();
            if let Some(reason) = &now.refusal {
                return Err(io::Error::other(format!(
                    "a source generator of {name} did not work with it: {reason}"
                )));
            }
            let other = first
                .produced
                .iter()
                .find(|(file, hash)| now.produced.get(*file) != Some(hash))
                .or_else(|| {
                    now.produced
                        .iter()
                        .find(|(file, _)| !first.produced.contains_key(*file))
                });
            if let Some((file, _)) = other {
                return Err(io::Error::other(format!(
                    "a source generator of {name} makes something else of it: {}",
                    file.rsplit('/').next().unwrap_or(file)
                )));
            }
        }
        Ok(())
    }

    /// Возражают ли анализаторы против новых значений. Ответ остаётся в хранилище и действует со следующей команды.
    pub fn analyzers(&self, news: &[String], root: &Path) -> io::Result<()> {
        let first = self.known()?;
        let result = self.run("Analyzers", news, root, Some(&first));
        let same = result.as_ref().is_ok_and(|now| {
            first
                .iter()
                .zip(now)
                .all(|(first, now)| now.refusal.is_none() && now.said == first.said)
        });
        let reason: &[u8] = if same || planted("front-analyzers") {
            b""
        } else {
            b"an analyzer of the project says something else about it"
        };
        write_whole(&self.verdict(news), reason)?;
        result.map(|_| ())
    }

    fn run(
        &self,
        mode: &str,
        news: &[String],
        root: &Path,
        first: Option<&[Outcome]>,
    ) -> io::Result<Vec<Outcome>> {
        let (from, to) = (self.front.root.to_string_lossy(), root.to_string_lossy());
        let moved = |text: &str| replace_root(text, &from, &to);
        let scratch = self
            .folder
            .join(format!("tmp-{}-{mode}", std::process::id()));
        fs::create_dir_all(&scratch)?;
        // Соседствующие значения ищутся вместе, даже если сменилось одно: короткое внутри длинного — не его место.
        let mut changes: Vec<(&str, &str)> = Vec::new();
        for ((old, is_unique), new) in self.front.values.iter().zip(news) {
            if *is_unique {
                changes.push((old, new));
            }
        }
        let olds: Vec<&str> = changes.iter().map(|(old, _)| *old).collect();
        let names: BTreeSet<&String> = self
            .front
            .units
            .iter()
            .flat_map(|unit| unit.files.values())
            .collect();
        let names: Vec<&String> = names.into_iter().collect();
        let places = each(&names, |name| {
            let file = self.folder.join("files").join(name);
            if changes.iter().all(|(old, new)| old == new) {
                return Ok(file);
            }
            let mut data = fs::read(&file)?;
            let places = stamp::find(&data, &olds);
            if places.is_empty() {
                return Ok(file);
            }
            for place in places {
                place.write(&mut data, changes[place.value].1);
            }
            let changed = scratch.join(name);
            fs::write(&changed, data)?;
            Ok(changed)
        })?;
        let places: HashMap<&String, String> = names
            .into_iter()
            .zip(
                places
                    .iter()
                    .map(|place| place.to_string_lossy().into_owned()),
            )
            .collect();
        let projects = self
            .front
            .units
            .iter()
            .enumerate()
            .map(|(at, unit)| Unit {
                directory: moved(&unit.directory),
                arguments: moved(&unit.arguments),
                outside: unit.outside.iter().map(|path| moved(path)).collect(),
                files: unit
                    .files
                    .iter()
                    .map(|(path, name)| (moved(path), places[name].clone()))
                    .collect(),
                symbols: unit.symbols.as_deref().map(moved),
                generated: first.and_then(|first| first[at].generated.clone()),
            })
            .collect();
        let task = Task {
            compiler: &self.front.compiler,
            root: &to,
            mode,
            projects,
        };
        let (question, answer) = (scratch.join("task.json"), scratch.join("answer.json"));
        fs::write(&question, serde_json::to_vec(&task)?)?;
        let output = Command::new(&self.real)
            .arg("exec")
            .arg("--runtimeconfig")
            .arg(self.front.compiler.join("csc.runtimeconfig.json"))
            .arg(program().ok_or_else(|| io::Error::other("its program is missing"))?)
            .args([&question, &answer])
            .env(INSIDE, "1")
            // Программа живёт пару секунд: сбор сведений для оптимизации не окупается.
            .env("DOTNET_TieredPGO", "0")
            .stdin(Stdio::null())
            .output()?;
        let result = if output.status.success() {
            fs::read(&answer).and_then(|data| Ok(serde_json::from_slice(&data)?))
        } else {
            let text = String::from_utf8_lossy(&output.stderr);
            Err(io::Error::other(format!(
                "the source generators cannot be asked: {}",
                text.lines().next().unwrap_or_default()
            )))
        };
        fs::remove_dir_all(&scratch)?;
        result
    }
}

/// Программа с компилятором лежит рядом с приёмником событий.
fn program() -> Option<PathBuf> {
    let path = crate::publish::logger()?.with_file_name("Sfah.Publish.Front.dll");
    path.is_file().then_some(path)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_program_of_a_compiler_line_is_cut_off() {
        let line = Line::of("/sdk/Roslyn/bincore/csc /noconfig /out:a.dll b.cs").unwrap();
        assert_eq!(line.compiler, Path::new("/sdk/Roslyn/bincore"));
        assert_eq!(line.arguments, "/noconfig /out:a.dll b.cs");
        let line = Line::of("\"/dotnet\" exec \"/sdk/csc.dll\" /noconfig").unwrap();
        assert_eq!(line.compiler, Path::new("/sdk"));
    }

    #[test]
    fn a_pack_named_by_the_sdk_belongs_to_it() {
        let bundled = "<knownillinkpack include=\"some.pack\" targetframework=\"net11.0\"\n version=\"11.0.0\" />";
        let packages = outside::packages();
        let is = |path: &str| is_of_sdk(&packages.join(path), Path::new("/dotnet"), bundled);
        assert!(is("some.pack/11.0.0/analyzers/a.dll"));
        assert!(!is("some.pack/12.0.0/analyzers/a.dll"));
        assert!(!is("other.pack/11.0.0/analyzers/a.dll"));
        assert!(is_of_sdk(
            Path::new("/dotnet/packs/a.dll"),
            Path::new("/dotnet"),
            bundled
        ));
    }

    #[test]
    fn compiler_words_keep_quoted_spaces() {
        assert_eq!(split("/a:\"b c\",d  e's.cs"), ["/a:b c,d", "e's.cs"]);
    }
}
