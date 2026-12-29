//! `packages.lock.json`. Пока файл годится для проекта, версии берутся из него и сам он не переписывается;
//! иначе граф решается заново и файл записывается новый.

use super::assets::{Assets, Entry};
use super::framework::Framework;
use super::json::{Dialect, Value, Writer};
use super::library::{Flags, Kinds, LibraryType};
use super::spec::{Project, Section, Spec, Style};
use super::text::{cmp_ordinal, eq_ignore_case, key};
use super::version::{Range, Version};
use std::collections::{BTreeSet, HashMap, HashSet, VecDeque};
use std::path::{Path, PathBuf};

/// Файл блокировки проекта, если он включён или уже лежит рядом.
pub fn path(project: &Project) -> Option<PathBuf> {
    let base = Path::new(&project.path).parent()?;
    let lock = project.lock.as_ref();
    let path = match lock.and_then(|lock| lock.path.as_deref()) {
        Some(path) => base.join(path),
        None => {
            let name = Path::new(&project.path)
                .file_stem()?
                .to_str()?
                .replace(' ', "_");
            let own = base.join(format!("packages.{name}.lock.json"));
            if own.exists() {
                own
            } else {
                base.join("packages.lock.json")
            }
        }
    };
    let is_enabled = lock.is_some_and(|lock| lock.is_enabled == Some(true));
    (is_enabled || path.exists()).then_some(path)
}

/// Где мог бы лежать файл блокировки, даже если сейчас его нет.
pub fn candidates(project: &Project) -> Vec<PathBuf> {
    let mut paths: Vec<PathBuf> = path(project).into_iter().collect();
    let file = Path::new(&project.path);
    if let (Some(base), Some(name)) = (file.parent(), file.file_stem().and_then(|it| it.to_str())) {
        let name = name.replace(' ', "_");
        paths.push(base.join("packages.lock.json"));
        paths.push(base.join(format!("packages.{name}.lock.json")));
    }
    paths.sort();
    paths.dedup();
    paths
}

/// Вид зависимости; порядок значений — порядок записей в файле.
#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
enum Kind {
    Direct,
    Transitive,
    Project,
    CentralTransitive,
}

fn write_entry(writer: &mut Writer, project: &Project, section: &Section, entry: &Entry) {
    let (kind, name) = classify(project, section, entry);
    let own = &entry.identity.name;
    writer.object(&name, |writer| {
        writer.property(
            "type",
            match kind {
                Kind::Direct => "Direct",
                Kind::Transitive => "Transitive",
                Kind::Project => "Project",
                Kind::CentralTransitive => "CentralTransitive",
            },
        );
        let requested = match kind {
            Kind::Direct => section
                .dependencies
                .iter()
                .find(|it| it.is_named(own))
                .and_then(|it| it.reference.range.as_ref()),
            Kind::CentralTransitive => section.central_version(own),
            Kind::Transitive | Kind::Project => None,
        };
        if let Some(range) = requested {
            writer.property("requested", &range.to_string());
        }
        if let Some(local) = &entry.local {
            writer.property("resolved", &local.version.to_string());
            writer.property("contentHash", &local.sha512);
        }
        let mut dependencies: Vec<_> = entry.selection.dependencies.iter().collect();
        if dependencies.is_empty() {
            return;
        }
        dependencies.sort_by(|(a, _), (b, _)| cmp_ordinal(a, b));
        writer.object("dependencies", |writer| {
            for (name, short) in dependencies {
                // У проектов диапазон записан полностью, у пакетов — коротко.
                let full = entry
                    .dependencies()
                    .iter()
                    .find(|it| kind == Kind::Project && it.is_named(name))
                    .and_then(|it| it.reference.range.as_ref());
                match full {
                    Some(range) => writer.property(name, &range.to_string()),
                    None => writer.property(name, short),
                }
            }
        });
    });
}

fn classify(project: &Project, section: &Section, entry: &Entry) -> (Kind, String) {
    let name = &entry.identity.name;
    if entry.identity.kind == LibraryType::Project {
        let file = entry.path.as_deref().unwrap_or(&project.path);
        let stem = Path::new(file).file_stem().and_then(|it| it.to_str());
        let is_same = stem.is_some_and(|stem| {
            if cfg!(target_os = "linux") {
                stem == &**name
            } else {
                eq_ignore_case(stem, name)
            }
        });
        let name = if is_same {
            name.to_lowercase()
        } else {
            name.to_string()
        };
        return (Kind::Project, name);
    }
    let kind = if section.dependencies.iter().any(|it| it.is_named(name)) {
        Kind::Direct
    } else if section.central_version(name).is_some() {
        Kind::CentralTransitive
    } else {
        Kind::Transitive
    };
    (kind, name.to_string())
}

/// Файл, который NuGet записал бы для этого результата.
pub fn write(project: &Project, assets: &Assets) -> String {
    let mut writer = Writer::pretty(Dialect::Newtonsoft);
    writer.open('{');
    writer.number("version", if project.is_central { 2 } else { 1 });
    writer.object("dependencies", |writer| {
        for target in &assets.targets {
            let graph = target.graph;
            let Some(section) = project.section(&graph.alias) else {
                continue;
            };
            let framework = &graph.target.framework;
            let main = assets
                .targets
                .iter()
                .find(|it| it.graph.alias == graph.alias);
            let name = match &graph.runtime {
                Some(runtime) => format!("{framework}/{runtime}"),
                None => framework.to_string(),
            };
            // Для платформы записано только то, чем она отличается.
            let mut entries: Vec<_> = target
                .libraries
                .iter()
                .filter(|entry| {
                    graph.runtime.is_none()
                        || !main
                            .is_some_and(|main| main.libraries.iter().any(|it| it.is_same(entry)))
                })
                .collect();
            entries.sort_by_key(|entry| classify(project, section, entry).0);
            writer.object(&name, |writer| {
                for entry in entries {
                    write_entry(writer, project, section, entry);
                }
            });
        }
    });
    writer.close('}');
    writer.out
}

/// Пакеты одного раздела файла блокировки по имени.
pub type Pinned = HashMap<String, Version>;

/// Файл, который ещё годится: версии берутся из него.
#[derive(Debug, Default)]
pub struct Locked {
    targets: Vec<(Framework, Option<String>, Pinned)>,
    hashes: HashMap<(String, Version), String>,
}

impl Locked {
    /// Раздел для платформы содержит только то, чем она отличается.
    pub fn packages(&self, framework: &Framework, runtime: Option<&str>) -> Option<&Pinned> {
        let found = self
            .targets
            .iter()
            .find(|(own, platform, _)| own == framework && platform.as_deref() == runtime);
        found.map(|(_, _, packages)| packages)
    }

    pub fn all(&self) -> impl Iterator<Item = (&str, &Version)> {
        self.hashes.keys().map(|(name, version)| (&**name, version))
    }

    /// Хеши всех пакетов ответа должны быть теми, что записаны (`ValidatePackagesSha512`).
    pub fn check(&self, assets: &Assets) -> Result<(), String> {
        for entry in assets.targets.iter().flat_map(|it| &it.libraries) {
            let Some(local) = &entry.local else {
                continue;
            };
            let name = &entry.identity.name;
            let known = self.hashes.get(&(key(name), local.version.clone()));
            if known.is_none_or(|known| **known != *local.sha512) {
                return Err(format!("NU1403: {name} differs from packages.lock.json"));
            }
        }
        Ok(())
    }
}

/// Что лежит рядом с проектом.
pub enum State {
    Missing,
    Valid(Locked),
    /// Проект изменился с тех пор: NuGet решит заново и запишет новый файл. Текст — первая причина.
    Stale(String),
}

struct Known {
    name: String,
    kind: Kind,
    requested: Option<Range>,
    needs: Vec<(String, Option<Range>)>,
}

/// Читает файл и решает, годится ли он ещё (`PackagesLockFileUtilities.IsLockFileValid`).
pub fn read(path: &Path, spec: &Spec, root: usize) -> Result<State, String> {
    let project = &spec.projects[root];
    let text = match std::fs::read_to_string(path) {
        Ok(text) => text,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(State::Missing),
        Err(error) => return Err(format!("{}: {error}", path.display())),
    };
    if project
        .lock
        .as_ref()
        .is_some_and(|it| it.is_enabled == Some(false))
    {
        return Err(
            "NU1005: packages.lock.json present with RestorePackagesWithLockFile disabled".into(),
        );
    }
    let broken = |what: &str| format!("{}: cannot parse {what}", path.display());
    let json = Value::parse(text.trim_start_matches('\u{feff}'))
        .map_err(|error| broken(&error.to_string()))?;
    if !matches!(json.get("version"), Some(Value::Number(it)) if **it == *"1" || **it == *"2") {
        return Err(broken("version"));
    }
    let mut locked = Locked::default();
    let mut targets: Vec<(Framework, Vec<Known>)> = Vec::new();
    let sections = json.get("dependencies").map(Value::entries);
    for (name, entries) in sections.unwrap_or_default() {
        let (framework, runtime) = match name.split_once('/') {
            Some((framework, runtime)) => (framework, Some(runtime.to_string())),
            None => (&**name, None),
        };
        let framework = Framework::parse(framework).ok_or_else(|| broken(name))?;
        let mut pinned = Pinned::new();
        let mut list = Vec::new();
        for (name, entry) in entries.entries() {
            let kind = match entry.text("type").to_ascii_lowercase().as_str() {
                "" | "direct" => Kind::Direct,
                "transitive" => Kind::Transitive,
                "project" => Kind::Project,
                "centraltransitive" => Kind::CentralTransitive,
                other => return Err(broken(other)),
            };
            let range = |text: &str| match text {
                "" => Ok(None),
                text => Range::parse(text).map(Some).ok_or_else(|| broken(text)),
            };
            if kind != Kind::Project {
                let version = entry.text("resolved");
                let version = Version::parse(version).ok_or_else(|| broken(version))?;
                let hash = entry.text("contentHash").to_string();
                let id = (key(name), version.clone());
                locked.hashes.entry(id).or_insert(hash);
                pinned.entry(key(name)).or_insert(version);
            }
            let mut needs = Vec::new();
            let own = entry.get("dependencies").map(Value::entries);
            for (name, value) in own.unwrap_or_default() {
                let text = value.as_str().unwrap_or_default();
                needs.push((name.to_string(), range(text)?));
            }
            list.push(Known {
                name: name.to_string(),
                kind,
                requested: range(entry.text("requested"))?,
                needs,
            });
        }
        if runtime.is_none() {
            targets.push((framework.clone(), list));
        }
        locked.targets.push((framework, runtime, pinned));
    }
    Ok(match stale(spec, project, &locked, &targets)? {
        Some(reason) => State::Stale(reason),
        None => State::Valid(locked),
    })
}

fn stale(
    spec: &Spec,
    project: &Project,
    locked: &Locked,
    targets: &[(Framework, Vec<Known>)],
) -> Result<Option<String>, String> {
    if targets.len() != project.frameworks.len() {
        return Ok(Some("different frameworks".to_string()));
    }
    let sorted = |names: Vec<&str>| {
        let mut names: Vec<String> = names.into_iter().map(str::to_lowercase).collect();
        names.sort();
        names
    };
    let own = sorted(project.runtimes.iter().map(|it| &**it).collect());
    let runtimes = locked.targets.iter().filter_map(|it| it.1.as_deref());
    let runtimes: BTreeSet<&str> = runtimes.collect();
    if own != sorted(runtimes.into_iter().collect()) {
        return Ok(Some("different runtimes".to_string()));
    }
    for section in &project.frameworks {
        let framework = &section.target.framework;
        let Some((_, entries)) = targets.iter().find(|(name, _)| name == framework) else {
            return Ok(Some(format!("missing {framework}")));
        };
        let of = |kind: Kind| entries.iter().filter(move |it| it.kind == kind);
        let packages = section
            .dependencies
            .iter()
            .filter(|it| it.reference.kinds == Kinds::PACKAGE);
        if packages.clone().count() != of(Kind::Direct).count() {
            return Ok(Some(format!("{framework}: different package references")));
        }
        for package in packages {
            let name = package.name();
            let known = of(Kind::Direct).find(|it| eq_ignore_case(&it.name, name));
            if known.is_none_or(|known| known.requested != package.reference.range) {
                return Ok(Some(format!("{framework}: reference to {name}")));
            }
        }
        let moved = of(Kind::Transitive).find(|it| section.central_version(&it.name).is_some());
        let changed = of(Kind::CentralTransitive).find(|it| {
            let range = section.central_version(&it.name);
            range.is_none() || it.requested.as_ref() != range
        });
        if let Some(entry) = moved.or(changed) {
            return Ok(Some(format!("{framework}: PackageVersion {}", entry.name)));
        }
        if let Some(reason) = stale_projects(spec, section, entries)? {
            return Ok(Some(format!("{framework}: {reason}")));
        }
    }
    Ok(None)
}

/// Изменились ли проекты, на которые ссылается этот, и их ссылки (`HasP2PDependencyChanged`).
fn stale_projects(
    spec: &Spec,
    section: &Section,
    entries: &[Known],
) -> Result<Option<String>, String> {
    let find = |unique_name: &str| {
        let at = spec.find(unique_name);
        at.map(|at| &spec.projects[at])
            .ok_or_else(|| format!("{unique_name} is not in the graph"))
    };
    let mut visited: HashSet<&str> = HashSet::new();
    let mut queue: VecDeque<&Project> = VecDeque::new();
    for reference in &section.projects {
        if visited.insert(&reference.unique_name) {
            queue.push_back(find(&reference.unique_name)?);
        }
        // Каждая ссылка обходится до конца раньше следующей.
        while let Some(other) = queue.pop_front() {
            let name = &other.name;
            let known = entries
                .iter()
                .find(|it| it.kind == Kind::Project && eq_ignore_case(&it.name, name));
            let Some(known) = known else {
                return Ok(Some(format!("new project {name}")));
            };
            let nearest = match other.style {
                Style::PackagesConfig | Style::Unknown => other.frameworks.first(),
                _ => other.nearest_section(&section.target, &section.alias),
            };
            let Some(nearest) = nearest else {
                return Ok(Some(format!("{name} does not match")));
            };
            let packages = nearest.dependencies.iter().filter(|it| {
                it.reference.kinds == Kinds::PACKAGE
                    && it.suppress_parent != Flags::ALL
                    && !nearest.prunes(it)
            });
            let projects = nearest
                .projects
                .iter()
                .filter(|it| it.private != Flags::ALL);
            let count = packages.clone().count() + projects.clone().count();
            if count != known.needs.len() && section.prune.is_empty() {
                return Ok(Some(format!("project references of {name}")));
            }
            let need = |name: &str| known.needs.iter().find(|it| eq_ignore_case(&it.0, name));
            for package in packages {
                let is_known = match need(package.name()) {
                    // Файл записан до того, как такие пакеты стали отбрасываться.
                    None => section.prunes(package),
                    Some((_, range)) => *range == package.reference.range,
                };
                if !is_known {
                    return Ok(Some(format!("reference from {name} to {}", package.name())));
                }
            }
            for project in projects {
                let needed = &find(&project.unique_name)?.name;
                if need(needed).is_none() {
                    return Ok(Some(format!("reference from {name} to {needed}")));
                }
            }
            for reference in &nearest.projects {
                if visited.insert(&reference.unique_name) && reference.private != Flags::ALL {
                    queue.push_back(find(&reference.unique_name)?);
                }
            }
        }
    }
    Ok(None)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_file_is_kept_while_the_project_asks_for_the_same() {
        let folder = tempfile::tempdir().unwrap();
        let path = folder.path().join("packages.lock.json");
        let text = r#"{"version":1,"dependencies":{"net8.0":{
            "A":{"type":"Direct","requested":"[1.*, )","resolved":"1.2.0","contentHash":"x"},
            "B":{"type":"Transitive","resolved":"2.0.0","contentHash":"y"}}}}"#;
        let read = |range: &str, more: &str| {
            let graph = format!(
                r#"{{"format":1,"restore":{{"/p/P.csproj":{{}}}},"projects":{{"/p/P.csproj":{{"version":"1.0.0",
                "restore":{{"projectUniqueName":"/p/P.csproj","projectName":"P","projectPath":"/p/P.csproj","packagesPath":"/packages",
                "outputPath":"/p/obj","projectStyle":"PackageReference","originalTargetFrameworks":["net8.0"],
                "frameworks":{{"net8.0":{{"targetAlias":"net8.0","projectReferences":{{}}}}}}}},
                "frameworks":{{"net8.0":{{"framework":"net8.0","targetAlias":"net8.0","dependencies":{{"A":{{"target":"Package","version":"{range}"}}{more}}}}}}}}}}}}}"#
            );
            let spec = Spec::parse(&graph, "", false).unwrap();
            super::read(&path, &spec, 0).unwrap()
        };
        assert!(matches!(read("[1.*, )", ""), State::Missing));
        std::fs::write(&path, text).unwrap();
        let locked = match read("[1.*, )", "") {
            State::Valid(locked) => locked,
            State::Stale(reason) => panic!("{reason}"),
            State::Missing => panic!("файл есть"),
        };
        let framework = Framework::parse("net8.0").unwrap();
        let packages = locked.packages(&framework, None).unwrap();
        assert_eq!(packages["a"], Version::parse("1.2.0").unwrap());
        assert!(matches!(read("[1.2.0, )", ""), State::Stale(_)));
        let more = r#","C":{"target":"Package","version":"[1.0.0, )"}"#;
        assert!(matches!(read("[1.*, )", more), State::Stale(_)));
    }
}
