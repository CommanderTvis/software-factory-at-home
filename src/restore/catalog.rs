//! Где найти библиотеку по ссылке: проекты графа, папки пакетов, источники (`ResolverUtility`).

use super::framework::{Framework, Target, nearest};
use super::library::{Dependency, Flags, Identity, Kinds, LibraryType, Reference};
use super::lockfile::Pinned;
use super::nuspec::Nuspec;
use super::resolver::{self, Found};
use super::spec::{Section, Spec, Style};
use super::store::{Folder, Local};
use super::text::key;
use super::version::{Range, Version};
use std::cell::RefCell;
use std::collections::HashMap;
use std::sync::{Arc, OnceLock, RwLock};

/// Источники пакетов. Без сети ответ всегда «не нашлось».
pub trait Remote: Sync {
    /// Лучшая версия пакета среди источников, которым разрешено его отдавать.
    fn choose(&self, id: &str, range: &Range) -> Result<Option<Version>, String>;
    fn nuspec(&self, id: &str, version: &Version) -> Result<Arc<Nuspec>, String>;
}

type Memory<K> = RwLock<HashMap<K, Arc<Found>>>;
type Slot<T> = Arc<OnceLock<Result<T, String>>>;

/// Память по имени пакета и диапазону. Диапазонов у имени единицы, поэтому хватает перебора.
struct ByRange<T>(RwLock<HashMap<String, Ranges<T>>>);

type Ranges<T> = Vec<(Range, Slot<T>)>;

impl<T: Clone> ByRange<T> {
    fn new() -> Self {
        Self(RwLock::new(HashMap::new()))
    }

    fn get(
        &self,
        name: &str,
        range: &Range,
        make: impl FnOnce() -> Result<T, String>,
    ) -> Result<T, String> {
        let is_same = |other: &Range| other == range && other.float == range.float;
        let find = |entries: Option<&Vec<(Range, Slot<T>)>>| {
            let found = entries?.iter().find(|(other, _)| is_same(other))?;
            Some(found.1.clone())
        };
        let known = find(self.0.read().unwrap().get(name));
        let slot = known.unwrap_or_else(|| {
            let mut all = self.0.write().unwrap();
            let entries = all.entry(name.to_string()).or_default();
            find(Some(entries)).unwrap_or_else(|| {
                let slot = Slot::<T>::default();
                entries.push((range.clone(), slot.clone()));
                slot
            })
        });
        slot.get_or_init(make).clone()
    }
}

/// Пакет, который выбран по ссылке.
#[derive(Clone, Debug)]
pub struct Choice {
    pub version: Version,
    pub nuspec: Nuspecs,
}

#[derive(Clone, Debug)]
pub enum Nuspecs {
    Local(Arc<Local>),
    Remote(Arc<Nuspec>),
}

impl Nuspecs {
    fn get(&self) -> &Nuspec {
        match self {
            Self::Local(local) => &local.nuspec,
            Self::Remote(nuspec) => nuspec,
        }
    }
}

/// Общая на всё решение память: один и тот же пакет спрашивают почти все проекты.
pub struct Catalog<'a> {
    spec: &'a Spec,
    pub folders: Vec<Arc<Folder>>,
    remote: &'a dyn Remote,
    choices: ByRange<Option<Choice>>,
    /// Библиотека для фреймворка: второй ключ — номер фреймворка.
    packages: Memory<(String, String, usize)>,
    projects: Memory<(usize, usize, Arc<str>)>,
    targets: Vec<Target>,
}

impl<'a> Catalog<'a> {
    pub fn new(spec: &'a Spec, folders: Vec<Arc<Folder>>, remote: &'a dyn Remote) -> Self {
        let mut targets: Vec<Target> = Vec::new();
        for project in &spec.projects {
            for section in &project.frameworks {
                if !targets.contains(&section.target) {
                    targets.push(section.target.clone());
                }
            }
        }
        Self {
            spec,
            folders,
            remote,
            choices: ByRange::new(),
            packages: RwLock::new(HashMap::new()),
            projects: RwLock::new(HashMap::new()),
            targets,
        }
    }

    /// Имена проектов, на которые ссылается корень. Два проекта с одним именем NuGet различает случайно.
    pub fn names(&self, closure: &[usize]) -> Result<HashMap<String, usize>, String> {
        let mut names = HashMap::new();
        for at in closure {
            let project = &self.spec.projects[*at];
            if names.insert(key(&project.name), *at).is_some() {
                return Err(format!("two projects named {}", project.name));
            }
        }
        Ok(names)
    }

    pub fn view<'b>(
        &'b self,
        names: &'b HashMap<String, usize>,
        section: &'b Section,
        locked: Option<&'b Pins<'b>>,
    ) -> View<'b, 'a> {
        let target = self
            .targets
            .iter()
            .position(|target| *target == section.target)
            .expect("framework is in the graph");
        View {
            catalog: self,
            names,
            section,
            target,
            locked,
        }
    }

    pub fn package(&self, id: &str, version: &Version) -> Result<Option<Arc<Local>>, String> {
        for folder in &self.folders {
            if let Some(local) = folder.find(id, version)? {
                return Ok(Some(local));
            }
        }
        Ok(None)
    }

    pub fn choose(&self, name: &str, range: &Range) -> Result<Option<Choice>, String> {
        self.choices.get(&key(name), range, || {
            if !range.is_floating()
                && range.includes_min()
                && let Some(min) = &range.min
                && let Some(local) = self.package(name, min)?
            {
                return Ok(Some(Choice {
                    version: min.clone(),
                    nuspec: Nuspecs::Local(local),
                }));
            }
            let mut version = self.remote.choose(name, range)?;
            if self.spec.takes_local_versions && !range.is_floating() {
                let known = self.folders.iter().flat_map(|it| it.versions(name));
                let known: Vec<Version> = known.collect();
                let local = range.best(&known);
                // Из двух неточных версий NuGet берёт ближнюю к нижней границе, а при равных — уже распакованную.
                if let Some(local) = local
                    && version
                        .as_ref()
                        .is_none_or(|remote| !range.is_better(Some(local), remote))
                {
                    version = Some(local.clone());
                }
            }
            let Some(version) = version else {
                return Ok(None);
            };
            let nuspec = match self.package(name, &version)? {
                Some(local) => Nuspecs::Local(local),
                None => Nuspecs::Remote(self.remote.nuspec(name, &version)?),
            };
            Ok(Some(Choice { version, nuspec }))
        })
    }

    fn project(&self, at: usize, target: usize, alias: &Arc<str>) -> Arc<Found> {
        let known = (at, target, alias.clone());
        if let Some(found) = self.projects.read().unwrap().get(&known) {
            return found.clone();
        }
        let found = Arc::new(self.read_project(at, &self.targets[target], alias));
        let mut projects = self.projects.write().unwrap();
        projects.entry(known).or_insert(found).clone()
    }

    fn read_project(&self, at: usize, target: &Target, alias: &str) -> Found {
        let project = &self.spec.projects[at];
        let mut dependencies: Vec<Dependency> = Vec::new();
        let external = |unique_name: &str, path: &str| {
            let Some(other) = self.spec.find(unique_name) else {
                return Dependency::new(path, Some(Range::all()), Kinds::EXTERNAL_PROJECT);
            };
            let other = &self.spec.projects[other];
            let range = Range::at_least(other.version.clone());
            Dependency::new(&other.name, Some(range), Kinds::EXTERNAL_PROJECT)
        };
        if project.style == Style::PackageReference {
            if let Some(section) = project.nearest_section(target, alias) {
                for dependency in &section.dependencies {
                    if dependency.reference.kinds == Kinds::REFERENCE {
                        continue;
                    }
                    let mut dependency = dependency.clone();
                    dependency.reference.kinds.0 &= !Kinds::PROJECT.0;
                    if section.prunes(&dependency) {
                        dependency.suppress_parent = Flags::ALL;
                        dependency.include = Flags::NONE;
                    }
                    dependencies.push(dependency);
                }
                for reference in &section.projects {
                    let added = Dependency {
                        include: reference.include.without(reference.exclude),
                        suppress_parent: reference.private,
                        ..external(&reference.unique_name, &reference.path)
                    };
                    dependencies.retain(|other| !other.is_named(added.name()));
                    dependencies.push(added);
                }
            }
        } else {
            for section in &project.frameworks {
                for reference in &section.projects {
                    let mut added = external(&reference.unique_name, &reference.path);
                    added.reference.range = Range::parse("1.0.0");
                    dependencies.push(added);
                }
            }
        }
        let mut unique: Vec<Dependency> = Vec::with_capacity(dependencies.len());
        for dependency in dependencies {
            if !unique.iter().any(|other| other.is_named(dependency.name())) {
                unique.push(dependency);
            }
        }
        Found {
            identity: Identity {
                kind: LibraryType::Project,
                name: project.name.clone(),
                version: Some(project.version.clone()),
            },
            dependencies: unique.into(),
            project: Some(at),
        }
    }

    fn library(&self, choice: &Choice, target: usize) -> Arc<Found> {
        let nuspec = choice.nuspec.get();
        let known = (nuspec.id.clone(), choice.version.folder(), target);
        if let Some(found) = self.packages.read().unwrap().get(&known) {
            return found.clone();
        }
        let found = Arc::new(Found {
            identity: Identity {
                kind: LibraryType::Package,
                name: nuspec.id.as_str().into(),
                version: Some(spelled(nuspec, &choice.version)),
            },
            dependencies: dependencies(nuspec, &self.targets[target]).into(),
            project: None,
        });
        let mut packages = self.packages.write().unwrap();
        packages.entry(known).or_insert(found).clone()
    }

    /// Что понадобится пакету с точки зрения всех фреймворков решения. Нужно забегающему вперёд обходу.
    pub fn needs(&self, choice: &Choice) -> Vec<Reference> {
        let mut needs: Vec<Reference> = Vec::new();
        for target in 0..self.targets.len() {
            for dependency in self.library(choice, target).dependencies.iter() {
                let is_known = needs.iter().any(|other| {
                    other.name == dependency.reference.name
                        && other.range == dependency.reference.range
                });
                if !is_known && dependency.suppress_parent != Flags::ALL {
                    needs.push(dependency.reference.clone());
                }
            }
        }
        needs
    }
}

/// Версия найденного пакета. Как в NuGet (`ResolverUtility.CreateGraphItemAsync`), имя и версия берутся из nuspec,
/// поэтому NU1605 пишет версию так, как она написана там, например 2.0.20710.0.
fn spelled(nuspec: &Nuspec, version: &Version) -> Version {
    match &nuspec.version {
        Some(own) if own == version => own.clone(),
        _ => version.clone(),
    }
}

/// Зависимости пакета для фреймворка: ближайшая группа, а если её нет — группа для запасных фреймворков.
fn dependencies(nuspec: &Nuspec, target: &Target) -> Vec<Dependency> {
    let groups: Vec<&Framework> = nuspec.dependencies.iter().map(|(name, _)| name).collect();
    let best = nearest(&target.framework, &groups).or_else(|| target.nearest(&groups));
    let group = best.and_then(|best| nuspec.dependencies.iter().find(|(name, _)| name == best));
    group
        .map(|(_, dependencies)| dependencies.clone())
        .unwrap_or_default()
}

/// Версии из `packages.lock.json` для одного графа.
pub struct Pins<'b> {
    pub packages: &'b Pinned,
    /// Что уже найдено для этого фреймворка: графы платформ сначала смотрят сюда, как общий кэш NuGet,
    /// потому что в их разделах файла записаны только отличия.
    pub seen: &'b Seen,
}

/// Ответы по имени и диапазону.
pub type Seen = RefCell<HashMap<String, Vec<(Range, Arc<Found>)>>>;

/// Каталог глазами одного проекта и фреймворка.
pub struct View<'b, 'a> {
    catalog: &'b Catalog<'a>,
    names: &'b HashMap<String, usize>,
    section: &'b Section,
    target: usize,
    locked: Option<&'b Pins<'b>>,
}

impl resolver::Catalog for View<'_, '_> {
    fn find(&self, reference: &Reference) -> Result<Arc<Found>, String> {
        let unresolved = || {
            Arc::new(Found {
                identity: Identity {
                    kind: LibraryType::Unresolved,
                    name: reference.name.clone(),
                    version: reference.range.as_ref().and_then(|range| range.min.clone()),
                },
                dependencies: Arc::from([]),
                project: None,
            })
        };
        if (reference.kinds.has(Kinds::PROJECT) || reference.kinds.has(Kinds::EXTERNAL_PROJECT))
            && let Some(at) = self.names.get(&key(&reference.name))
        {
            return Ok(self.catalog.project(*at, self.target, &self.section.alias));
        }
        let Some(range) = &reference.range else {
            return Ok(unresolved());
        };
        if !reference.kinds.has(Kinds::PACKAGE) {
            return Ok(unresolved());
        }
        if let Some(locked) = self.locked {
            let name = key(&reference.name);
            let known = |seen: &HashMap<String, Vec<(Range, Arc<Found>)>>| {
                let found = seen.get(&name)?.iter().find(|(own, _)| own == range)?;
                Some(found.1.clone())
            };
            if let Some(found) = known(&locked.seen.borrow()) {
                return Ok(found);
            }
            let choice = match locked.packages.get(&name) {
                Some(version) => {
                    let choice = self
                        .catalog
                        .choose(&name, &Range::at_least(version.clone()))?;
                    choice.filter(|it| it.version == *version)
                }
                None => None,
            };
            let found = choice.map_or_else(unresolved, |it| self.catalog.library(&it, self.target));
            let mut seen = locked.seen.borrow_mut();
            let entries = seen.entry(name).or_default();
            entries.push((range.clone(), found.clone()));
            return Ok(found);
        }
        match self.catalog.choose(&reference.name, range)? {
            Some(choice) => Ok(self.catalog.library(&choice, self.target)),
            None => Ok(unresolved()),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_found_version_is_spelled_as_in_its_nuspec() {
        let listed = Version::parse("2.0.20710").unwrap();
        let nuspec = Nuspec {
            id: "System.Net.Http".into(),
            version: Version::parse("2.0.20710.0"),
            ..Default::default()
        };
        let version = spelled(&nuspec, &listed);
        assert_eq!(version.written(), "2.0.20710.0");
        assert_eq!(version.to_string(), "2.0.20710");
        // Другая версия в nuspec не подменяет найденную.
        let other = Nuspec {
            version: Version::parse("2.0.1"),
            ..nuspec
        };
        assert_eq!(spelled(&other, &listed).written(), "2.0.20710");
    }
}
