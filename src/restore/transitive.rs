//! `NoWarn` проектов, через которые пакет попал в граф (`TransitiveNoWarnUtils`): предупреждение о пакете молчит,
//! только если его заглушили на каждом пути от корня до пакета.

use super::library::{Dependency, Kinds, LibraryType};
use super::resolver::Graph;
use super::spec::{Project, Section, Spec};
use super::text::key;
use std::collections::{BTreeSet, HashMap, HashSet, VecDeque};

type Codes<'a> = BTreeSet<&'a str>;

/// Что заглушено на пути: для всех пакетов и для отдельных.
#[derive(Clone, Default)]
struct Muted<'a> {
    wide: Codes<'a>,
    packages: HashMap<String, Codes<'a>>,
}

impl<'a> Muted<'a> {
    fn of(project: &'a Project, section: &'a Section) -> Self {
        let mut packages: HashMap<String, Codes> = HashMap::new();
        for dependency in &section.dependencies {
            if !dependency.no_warn.is_empty() {
                let codes = packages.entry(key(dependency.name())).or_default();
                codes.extend(dependency.no_warn.iter().map(String::as_str));
            }
        }
        Self {
            wide: project
                .warnings
                .no_warn
                .iter()
                .map(String::as_str)
                .collect(),
            packages,
        }
    }

    fn merge(&self, other: &Self) -> Self {
        let mut merged = self.clone();
        merged.wide.extend(&other.wide);
        for (name, codes) in &other.packages {
            merged
                .packages
                .entry(name.clone())
                .or_default()
                .extend(codes);
        }
        merged
    }

    fn intersect(&self, other: &Self) -> Self {
        let common = self.packages.iter().filter_map(|(name, codes)| {
            let codes: Codes = codes
                .intersection(other.packages.get(name)?)
                .copied()
                .collect();
            (!codes.is_empty()).then(|| (name.clone(), codes))
        });
        Self {
            wide: self.wide.intersection(&other.wide).copied().collect(),
            packages: common.collect(),
        }
    }

    /// Заглушает не меньше, чем `other`: новый путь ничего не добавит.
    fn covers(&self, other: &Self) -> bool {
        other.wide.is_subset(&self.wide)
            && other.packages.iter().all(|(name, codes)| {
                codes.is_empty()
                    || self
                        .packages
                        .get(name)
                        .is_some_and(|own| codes.is_subset(own))
            })
    }

    fn about(&self, name: &str) -> Codes<'a> {
        let mut codes = self.wide.clone();
        codes.extend(self.packages.get(name).into_iter().flatten());
        codes
    }
}

/// Коды, заглушённые для пакетов графа на всех путях. Ключ — имя пакета.
pub fn muted<'a>(spec: &'a Spec, root: usize, graph: &'a Graph) -> HashMap<String, Codes<'a>> {
    let mut own: HashMap<String, (&[Dependency], Muted)> = HashMap::new();
    let mut packages: HashSet<String> = HashSet::new();
    for library in graph.libraries() {
        let identity = &library.identity;
        let mut muted = Muted::default();
        if identity.kind == LibraryType::Project {
            let project = library.project.map(|at| &spec.projects[at]);
            if let Some(project) = project
                && let Some(section) = project.nearest_section(&graph.target, &graph.alias)
            {
                muted = Muted::of(project, section);
            }
        } else {
            packages.insert(key(&identity.name));
        }
        own.insert(key(&identity.name), (&library.dependencies, muted));
    }
    let project = &spec.projects[root];
    let start = project
        .section(&graph.alias)
        .map(|section| Muted::of(project, section))
        .unwrap_or_default();
    let mut queue: VecDeque<(String, bool, Muted)> = VecDeque::new();
    let push = |queue: &mut VecDeque<_>, dependencies: &[Dependency], path: &Muted<'a>| {
        for dependency in dependencies {
            let kinds = dependency.reference.kinds;
            let is_project = kinds == Kinds::PROJECT || kinds == Kinds::EXTERNAL_PROJECT;
            queue.push_back((key(dependency.name()), is_project, path.clone()));
        }
    };
    if let Some((dependencies, _)) = own.get(&key(&project.name)) {
        push(&mut queue, dependencies, &start);
    }
    let mut seen: HashMap<String, Muted> = HashMap::from([(key(&project.name), start)]);
    let mut found: HashMap<String, Codes> = HashMap::new();
    while let Some((name, is_project, path)) = queue.pop_front() {
        match seen.get(&name) {
            Some(visited) if path.covers(visited) => continue,
            Some(visited) => {
                let common = path.intersect(visited);
                seen.insert(name.clone(), common);
            }
            None => {
                seen.insert(name.clone(), path.clone());
            }
        }
        let Some((dependencies, muted)) = own.get(&name) else {
            continue;
        };
        if is_project {
            push(&mut queue, dependencies, &muted.merge(&path));
        } else if packages.contains(&name) {
            let codes = path.about(&name);
            let common = match found.get(&name) {
                Some(known) => known.intersection(&codes).copied().collect(),
                None => codes,
            };
            if common.is_empty() {
                packages.remove(&name);
                if packages.is_empty() {
                    break;
                }
            }
            found.insert(name, common);
            push(&mut queue, dependencies, &path);
        }
    }
    found
}
