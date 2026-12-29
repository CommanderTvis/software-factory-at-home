//! Граф проектов решения. Его вычисляет MSBuild, один раз на одинаковые входы: результат лежит в общей папке
//! с меткой вместо корня worktree. Если изменилась только литеральная версия пакета, готовый граф правится на месте.

use super::http::Client;
use super::inputs::{Inputs, Literal};
use super::json::{Dialect, Value, Writer};
use super::text::eq_ignore_case;
use super::version::Range;
use crate::csharp::Sdk;
use std::collections::{BTreeMap, HashSet};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::Arc;
use std::time::SystemTime;

/// Стоит вместо корня worktree. В JSON и в путях такой символ не встречается.
const MARK: char = '\u{1}';
/// Столько графов хранится: одного решения хватает на десятки правок.
const KEPT: usize = 200;

/// Откуда взялся граф.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Source {
    Stored,
    Patched,
    Evaluated,
}

pub struct Evaluated {
    pub spec: String,
    pub order: String,
    /// Предупреждения MSBuild, например о проектах без restore.
    pub warnings: String,
    pub source: Source,
}

/// Части файла графа в порядке записи; в первой строке их длины.
struct Stored {
    /// Папки пакетов с MSBuild SDK, без которых вычисление не прошло бы.
    needs: String,
    warnings: String,
    order: String,
    spec: String,
}

impl Stored {
    fn read(path: &Path) -> Option<Self> {
        let text = std::fs::read_to_string(path).ok()?;
        let (header, mut rest) = text.split_once('\n')?;
        let mut parts = Vec::new();
        for length in header.split(' ') {
            let (part, tail) = rest.split_at_checked(length.parse().ok()?)?;
            parts.push(part.to_string());
            rest = tail;
        }
        let [needs, warnings, order, spec] = <[String; 4]>::try_from(parts).ok()?;
        rest.is_empty().then_some(Self {
            needs,
            warnings,
            order,
            spec,
        })
    }

    fn write(&self, path: &Path) -> Result<(), String> {
        let parts = [&self.needs, &self.warnings, &self.order, &self.spec];
        let lengths: Vec<String> = parts.iter().map(|it| it.len().to_string()).collect();
        let text = [lengths.join(" "), "\n".to_string()]
            .iter()
            .chain(parts)
            .map(String::as_str)
            .collect::<String>();
        super::engine::write(path, &text)
    }

    fn is_usable(&self) -> bool {
        self.needs.lines().all(|path| Path::new(path).is_dir())
    }

    /// Проект вне дерева: его файлов в ключе нет, и запоминать такой граф нельзя.
    fn outside(&self) -> Result<Option<String>, String> {
        let graph = Value::parse(&self.spec)?;
        let projects = graph.get("projects").map(Value::entries);
        let mut names = projects.into_iter().flatten().map(|(name, _)| &**name);
        Ok(names.find(|it| !it.starts_with(MARK)).map(str::to_string))
    }

    fn placed(self, root: &str, source: Source) -> Evaluated {
        Evaluated {
            spec: self.spec.replace(MARK, &escaped(root)),
            order: self.order.replace(MARK, root),
            warnings: self.warnings.replace(MARK, root),
            source,
        }
    }
}

/// Ячейка строки в словаре .NET без учёта регистра: постоянный хеш строки и 37 ячеек, как у нового `ConcurrentDictionary`.
fn cell(text: &str) -> u32 {
    let mut units: Vec<u32> = text.encode_utf16().map(u32::from).collect();
    let length = units.len();
    units.resize(length + 4, 0);
    let pair = |at: usize| (units[at] | (units[at + 1] << 16)) | 0x0020_0020;
    let mix = |hash: u32, value: u32| hash.rotate_left(5).wrapping_add(hash) ^ value;
    let start = (5381 << 16) + 5381;
    let (mut first, mut second, mut at) = (start, start, 0);
    while length.saturating_sub(at) > 2 {
        (first, second) = (mix(first, pair(at)), mix(second, pair(at + 2)));
        at += 4;
    }
    if at < length {
        second = mix(second, pair(at));
    }
    first.wrapping_add(second.wrapping_mul(1_566_083_941)) % 37
}

/// Порядок элементов статического режима. Фреймворки проекта NuGet держит в `ConcurrentDictionary` и берёт в порядке его ячеек,
/// а не в том, в котором они записаны в проекте; в одной ячейке первым стоит добавленный последним.
/// Где ядер намного больше четырёх, словарь растёт раньше, и порядок может быть другим.
fn static_order(text: &str) -> String {
    let is_framework = |line: &&str| line.starts_with("TargetFrameworkInformation\t");
    let mut seen = HashSet::new();
    let lines = text.lines().filter(is_framework);
    let mut frameworks: Vec<&str> = lines.filter(|it| seen.insert(*it)).collect();
    frameworks.reverse();
    frameworks.sort_by_key(|line| cell(line.split('\t').nth(2).unwrap_or_default()));
    let others = text.lines().filter(|line| !is_framework(line));
    let lines = frameworks.into_iter().chain(others);
    lines.map(|line| format!("{line}\n")).collect()
}

/// Путь в том виде, в котором он лежит внутри строк JSON.
fn escaped(path: &str) -> String {
    path.replace('\\', "\\\\").replace('"', "\\\"")
}

/// Ставит метку вместо корня. Папка рядом, чьё имя начинается так же, — не корень.
fn mark(text: &str, root: &str) -> String {
    let mut marked = String::with_capacity(text.len());
    let mut from = 0;
    for (at, _) in text.match_indices(root) {
        let next = text[at + root.len()..].chars().next();
        if next.is_none_or(|it| matches!(it, '/' | '\\' | '"' | '\t' | '\n' | '\r' | ';')) {
            marked.push_str(&text[from..at]);
            marked.push(MARK);
            from = at + root.len();
        }
    }
    marked.push_str(&text[from..]);
    marked
}

/// Меняет версию пакета во всех проектах графа. Ошибка — граф устроен сложнее, чем одна версия на пакет.
fn patch(graph: &mut Value, old: &Literal, new: &Literal) -> Result<(), String> {
    let range = |text: &str| Range::parse(text).ok_or_else(|| format!("version '{text}'"));
    let (from, to) = (
        range(&old.version)?.to_string(),
        range(&new.version)?.to_string(),
    );
    let swap = |value: &mut Value, from: &str, to: &str| {
        if value.as_str() != Some(from) {
            return Err(format!("{}: graph has a different version", old.id));
        }
        *value = Value::Text(to.to_string().into());
        Ok(())
    };
    let mut count = 0;
    let projects = graph.get_mut("projects").ok_or("no projects in graph")?;
    for (_, project) in projects.entries_mut() {
        let Some(frameworks) = project.get_mut("frameworks") else {
            continue;
        };
        for (_, framework) in frameworks.entries_mut() {
            for list in ["dependencies", "centralPackageVersions"] {
                let entries = framework.get_mut(list).map(Value::entries_mut);
                for (name, value) in entries.into_iter().flatten() {
                    if !eq_ignore_case(name, &old.id) {
                        continue;
                    }
                    count += 1;
                    if list == "centralPackageVersions" {
                        // Здесь версия записана как в файле, а у зависимости — диапазоном.
                        swap(value, &old.version, &new.version)?;
                        continue;
                    }
                    if value.get("versionOverride").is_some() {
                        return Err(format!("{}: VersionOverride", old.id));
                    }
                    let version = value
                        .get_mut("version")
                        .ok_or("dependency without a version")?;
                    swap(version, &from, &to)?;
                }
            }
        }
    }
    if count == 0 {
        return Err(format!("{} is not in the graph", old.id));
    }
    Ok(())
}

/// Та же версия в строках порядка: там она записана как в проекте.
fn patch_order(order: &str, old: &Literal, new: &Literal) -> String {
    let line = |line: &str| {
        let mut parts: Vec<&str> = line.split('\t').collect();
        if let [_, _, _, id, _, version, ..] = &mut parts[..]
            && eq_ignore_case(id, &old.id)
            && *version == old.version
        {
            *version = &new.version;
        }
        parts.join("\t") + "\n"
    };
    order.lines().map(line).collect()
}

/// Текст графа, в котором метка корня осталась самой собой: запись JSON заменяет её на escape-последовательность.
fn marked_text(graph: &Value) -> String {
    let mut writer = Writer::pretty(Dialect::Newtonsoft);
    writer.value(graph);
    writer.out.replace("\\u0001", "\u{1}")
}

/// Чем отличаются версии, если отличаются только они и каждая задана в одном месте.
fn changes<'a>(
    inputs: &'a Inputs,
    old: &'a [Literal],
) -> Result<Vec<(&'a Literal, &'a Literal)>, String> {
    let mut found = Vec::new();
    for (old, new) in old.iter().zip(&inputs.literals) {
        if old == new {
            continue;
        }
        let id = super::text::key(&new.id);
        let count = |all: &[Literal]| all.iter().filter(|it| eq_ignore_case(&it.id, &id)).count();
        if old.id != new.id || inputs.tangled.contains(&id) || count(&inputs.literals) != 1 {
            return Err(format!(
                "{}: version is defined in more than one place",
                new.id
            ));
        }
        found.push((old, new));
    }
    Ok(found)
}

pub struct Evaluator<'a> {
    pub entry: &'a Path,
    pub cwd: &'a Path,
    pub properties: &'a [String],
    pub sdk: &'a Sdk,
    /// Папка кеша restore.
    pub home: &'a Path,
    pub client: &'a Arc<Client>,
}

impl Evaluator<'_> {
    pub fn get(&self, inputs: &Inputs, is_fresh: bool) -> Result<Evaluated, String> {
        let root = inputs.root.to_string_lossy().into_owned();
        if let Some(reason) = &inputs.volatile {
            eprintln!("sfah: the project graph is not cached: {reason}");
            return Ok(self.run(inputs, &root)?.placed(&root, Source::Evaluated));
        }
        let path = self.home.join("graphs").join(&inputs.key);
        let shape = self.home.join("shapes").join(&inputs.shape);
        if !is_fresh && let Some(known) = self.known(inputs, &path, &shape, &root)? {
            return Ok(known);
        }
        // Одинаковые worktree, начавшие вместе, вычисляют граф один раз: остальные ждут и берут готовый.
        let _lock = super::install::Lock::take(&path)?;
        if !is_fresh && let Some(known) = self.known(inputs, &path, &shape, &root)? {
            return Ok(known);
        }
        let stored = self.run(inputs, &root)?;
        if let Some(project) = stored.outside()? {
            eprintln!("sfah: the project graph is not cached: {project} is outside the repository");
            return Ok(stored.placed(&root, Source::Evaluated));
        }
        stored.write(&path)?;
        self.remember(inputs, &shape)?;
        self.trim();
        Ok(stored.placed(&root, Source::Evaluated))
    }

    /// Граф, для которого MSBuild не нужен: сохранённый или исправленный.
    fn known(
        &self,
        inputs: &Inputs,
        path: &Path,
        shape: &Path,
        root: &str,
    ) -> Result<Option<Evaluated>, String> {
        if let Some(stored) = Stored::read(path).filter(Stored::is_usable) {
            // Время файла — время последнего использования: по нему вытесняются старые.
            let _ = std::fs::File::open(path).and_then(|it| it.set_modified(SystemTime::now()));
            return Ok(Some(stored.placed(root, Source::Stored)));
        }
        if let Ok(patched) = self.patched(inputs, shape) {
            patched.write(path)?;
            self.remember(inputs, shape)?;
            return Ok(Some(patched.placed(root, Source::Patched)));
        }
        Ok(None)
    }

    /// Записывает, какой граф последним получился из этих файлов без учёта версий.
    fn remember(&self, inputs: &Inputs, shape: &Path) -> Result<(), String> {
        let mut text = format!("{}\n", inputs.key);
        for literal in &inputs.literals {
            text.push_str(&format!("{}\t{}\n", literal.id, literal.version));
        }
        super::engine::write(shape, &text)
    }

    fn patched(&self, inputs: &Inputs, shape: &Path) -> Result<Stored, String> {
        let text = std::fs::read_to_string(shape).map_err(|error| error.to_string())?;
        let mut lines = text.lines();
        let key = lines.next().ok_or("empty file")?;
        let old: Vec<Literal> = lines
            .filter_map(|line| line.split_once('\t'))
            .map(|(id, version)| Literal {
                id: id.to_string(),
                version: version.to_string(),
            })
            .collect();
        let changes = changes(inputs, &old)?;
        let mut stored = Stored::read(&self.home.join("graphs").join(key))
            .filter(Stored::is_usable)
            .ok_or("base entry is gone")?;
        let mut graph = Value::parse(&stored.spec)?;
        for (old, new) in changes {
            patch(&mut graph, old, new)?;
            stored.order = patch_order(&stored.order, old, new);
        }
        let spec = marked_text(&graph);
        drop(graph);
        stored.spec = spec;
        Ok(stored)
    }

    /// Вычисляет граф целями NuGet самого SDK.
    fn run(&self, inputs: &Inputs, root: &str) -> Result<Stored, String> {
        let folder = self.home.join(format!("run-{}", std::process::id()));
        std::fs::create_dir_all(&folder)
            .map_err(|error| format!("{}: {error}", folder.display()))?;
        if let Some((source, wanted)) = super::ahead::wanted(self.entry, self.properties, inputs) {
            super::feed::guess(self.client, &source, wanted);
        }
        let result = self.run_in(&folder, inputs, root);
        self.client.stop_guessing();
        let _ = std::fs::remove_dir_all(&folder);
        result
    }

    fn run_in(&self, folder: &Path, inputs: &Inputs, root: &str) -> Result<Stored, String> {
        let targets = folder.join("graph.targets");
        let (spec, order) = (folder.join("graph.json"), folder.join("order.txt"));
        std::fs::write(&targets, include_str!("graph.targets"))
            .map_err(|error| error.to_string())?;
        // Наличие файла включает запись порядка. Пишет её только статический режим: в обычном порядок даёт сам граф.
        let own = folder.join("order.txt.static");
        std::fs::write(&own, "").map_err(|error| error.to_string())?;
        let set = |name: &str, path: &PathBuf| format!("-p:{name}={}", path.display());
        let mut command = Command::new(&self.sdk.dotnet);
        command
            .arg("msbuild")
            .arg(self.entry)
            .args(["-nologo", "-v:quiet", "-tl:off", "-t:SfahRestoreGraph"])
            .args(self.properties.iter().map(|it| format!("-p:{it}")))
            .arg(set("RestoreGraphOutputPath", &spec))
            .arg(set("SfahRestoreOrderPath", &order))
            .arg("-p:MSBuildIsRestoring=true")
            .arg(format!("-p:MSBuildRestoreSessionId={}", inputs.key))
            // Не свойством командной строки: оно пересилило бы проекты, которые целей NuGet не подключают.
            .env("NuGetRestoreTargets", &targets)
            // Процесс живёт секунды: сбор профиля для повторной компиляции в нём не окупается и занимает треть времени.
            .env("DOTNET_TieredPGO", "0")
            .current_dir(self.cwd)
            .stdin(Stdio::null())
            .stderr(Stdio::inherit());
        let output = command
            .output()
            .map_err(|error| format!("dotnet msbuild: {error}"))?;
        let text = String::from_utf8_lossy(&output.stdout).into_owned();
        let read = |path: &Path| std::fs::read_to_string(path).ok();
        let (Some(spec), Some(order), true) = (read(&spec), read(&order), output.status.success())
        else {
            let line = text.lines().find(|line| line.contains("error"));
            return Err(format!(
                "MSBuild could not evaluate the projects: {}",
                line.unwrap_or("no message").trim()
            ));
        };
        let order = if order.trim().is_empty() {
            static_order(&std::fs::read_to_string(&own).unwrap_or_default())
        } else {
            order
        };
        Ok(Stored {
            needs: self.needs(inputs, &spec),
            warnings: mark(&text, root),
            order: mark(&order, root),
            spec: mark(&spec, &escaped(root)),
        })
    }

    /// Папки MSBuild SDK, которые это вычисление нашло или скачало.
    fn needs(&self, inputs: &Inputs, spec: &str) -> String {
        let packages = spec
            .split_once("\"packagesPath\": \"")
            .and_then(|(_, rest)| rest.split_once('"'))
            .map(|(path, _)| path.replace("\\\\", "\\"));
        let Some(packages) = packages else {
            return String::new();
        };
        let folders = inputs.sdks.iter().map(|it| Path::new(&packages).join(it));
        folders
            .filter(|path| path.is_dir())
            .map(|path| format!("{}\n", path.display()))
            .collect()
    }

    /// Убирает графы, которыми давно не пользовались.
    fn trim(&self) {
        for name in ["graphs", "shapes", "states"] {
            let mut files: BTreeMap<(SystemTime, PathBuf), ()> = BTreeMap::new();
            let entries = std::fs::read_dir(self.home.join(name));
            for entry in entries.into_iter().flatten().flatten() {
                if let Ok(modified) = entry.metadata().and_then(|it| it.modified()) {
                    files.insert((modified, entry.path()), ());
                }
            }
            let extra = files.len().saturating_sub(KEPT);
            for (_, path) in files.into_keys().take(extra) {
                let _ = std::fs::remove_file(path);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_new_version_reaches_the_order_as_written() {
        let literal = |version: &str| Literal {
            id: "A".to_string(),
            version: version.to_string(),
        };
        let order = |version: &str| format!("Dependency\tp\tnet8.0\ta\tNU1\t{version}\t\nx\n");
        let changed = patch_order(&order("6.0"), &literal("6.0"), &literal("7.1"));
        assert_eq!(changed, order("7.1"));
        let kept = patch_order(&order("6.0.0"), &literal("6.0"), &literal("7.1"));
        assert_eq!(kept, order("6.0.0"));
    }

    #[test]
    fn neighbour_folder_is_not_the_root() {
        let marked = mark("\"/a/b/x\" \"/a/b\" /a/b2/x", "/a/b");
        assert_eq!(marked, "\"\u{1}/x\" \"\u{1}\" /a/b2/x");
    }

    #[test]
    fn one_version_is_replaced_everywhere_and_a_foreign_one_stops_it() {
        let text = |a: &str, b: &str| {
            format!(
                "{{\"projects\":{{\"P\":{{\"frameworks\":{{\"net10.0\":{{\"dependencies\":{{\"A\":{{\"version\":\"{a}\"}}}},\"centralPackageVersions\":{{\"a\":\"{b}\"}}}}}}}}}}}}"
            )
        };
        let literal = |version: &str| Literal {
            id: "A".to_string(),
            version: version.to_string(),
        };
        let source = text("[1.0.0, )", "1.0");
        let mut graph = Value::parse(&source).unwrap();
        patch(&mut graph, &literal("1.0"), &literal("2.0.1")).unwrap();
        let mut writer = Writer::compact();
        writer.value(&graph);
        assert_eq!(writer.out, text("[2.0.1, )", "2.0.1"));
        assert!(patch(&mut graph, &literal("1.0"), &literal("3.0")).is_err());
    }

    #[test]
    fn static_mode_orders_frameworks_like_a_dictionary() {
        // Так их расставил сам `dotnet restore` из SDK 11.0.100 и 10.0.404.
        let expected = [
            "net10.0",
            "netstandard2.1",
            "net472",
            "netstandard2.0",
            "net9.0",
            "net8.0",
            "net48",
            "net6.0",
        ];
        let line = |name: &str| format!("TargetFrameworkInformation\t/a.csproj\t{name}\t\t\n");
        let mut names = expected;
        names.sort_unstable();
        let text: String = names.iter().map(|it| line(it)).collect();
        let wanted: String = expected.iter().map(|it| line(it)).collect();
        assert_eq!(static_order(&text), wanted);
    }

    #[test]
    fn root_mark_survives_writing() {
        let graph = Value::parse("{\"p\":\"\u{1}/x\"}").unwrap();
        assert!(marked_text(&graph).contains("\"\u{1}/x\""));
    }

    #[test]
    fn stored_graph_reads_back() {
        let folder = tempfile::tempdir().unwrap();
        let path = folder.path().join("graph");
        let stored = Stored {
            needs: String::new(),
            warnings: "предупреждение\n".to_string(),
            order: "a\tb\n".to_string(),
            spec: "{\"p\":\"\u{1}/x\"}".to_string(),
        };
        stored.write(&path).unwrap();
        let read = Stored::read(&path).unwrap().placed("/w", Source::Stored);
        assert_eq!(read.spec, "{\"p\":\"/w/x\"}");
        assert_eq!(read.warnings, "предупреждение\n");
        std::fs::write(&path, "1 2 3 4\nкоротко").unwrap();
        assert!(Stored::read(&path).is_none());
    }
}
