//! Разрешение графа одного фреймворка: перенос `DependencyGraphResolver` из NuGet 7.
//!
//! Обход идёт в ширину, и порядок решений в нём — часть правила: от него зависит, какая версия победит.
//! Поэтому здесь те же очередь, вытеснения и перезапуски, что в оригинале.

use super::framework::Target;
use super::library::{Dependency, Flags, Identity, Kinds, LibraryType, Reference};
use super::runtimes::RuntimeGraph;
use super::spec::Section;
use super::text::{eq_ignore_case, key};
use super::version::{Range, Version};
use std::collections::{HashMap, HashSet, VecDeque};
use std::sync::Arc;

/// Найденная библиотека и её зависимости для нужного фреймворка.
#[derive(Debug, Clone)]
pub struct Found {
    pub identity: Identity,
    pub dependencies: Arc<[Dependency]>,
    /// Номер проекта в графе, если это проект.
    pub project: Option<usize>,
}

/// Откуда берутся библиотеки: проекты решения, папка пакетов, источники.
pub trait Catalog {
    fn find(&self, reference: &Reference) -> Result<Arc<Found>, String>;
}

/// Вход разрешения.
pub struct Request<'a> {
    pub name: &'a str,
    pub version: &'a Version,
    pub section: &'a Section,
    pub pins_transitive: bool,
    pub runtime: Option<&'a str>,
    pub graph: Option<&'a RuntimeGraph>,
}

#[derive(Debug)]
pub struct Node {
    pub library: Arc<Found>,
    pub outer: Option<usize>,
    /// Родители закреплённого пакета: сам он подвешен к корню.
    pub parents: Vec<usize>,
    pub is_central_transitive: bool,
}

/// Готовый граф: `RestoreTargetGraph`.
#[derive(Debug)]
pub struct Graph {
    pub alias: Arc<str>,
    pub target: Target,
    pub runtime: Option<Arc<str>>,
    pub runtimes: Option<Arc<RuntimeGraph>>,
    /// Узел 0 — сам проект.
    pub nodes: Vec<Node>,
    pub resolved: Vec<(Identity, Range, Identity)>,
    pub unresolved: Vec<Reference>,
    pub cycles: Vec<Arc<str>>,
    pub conflicts: Vec<Arc<str>>,
    pub downgrades: Vec<Downgrade>,
    /// Ссылки на проекты, которые есть в самом фреймворке (NU1511).
    pub prunable_projects: Vec<Arc<str>>,
}

/// Кто-то просит версию выше той, что победила.
#[derive(Debug)]
pub struct Downgrade {
    pub name: Arc<str>,
    pub wanted: Range,
    /// Узел, который просит.
    pub from: usize,
    pub chosen: Identity,
    pub chosen_range: Range,
    /// Узел, под которым стоит победившая версия.
    pub to: usize,
    pub is_central_transitive: bool,
}

impl Graph {
    pub fn libraries(&self) -> impl Iterator<Item = &Arc<Found>> {
        self.nodes.iter().map(|node| &node.library)
    }

    /// Имя графа в сообщениях и в разделе `targets`.
    pub fn name(&self) -> String {
        match &self.runtime {
            Some(runtime) => format!("{}/{runtime}", self.alias),
            None => self.alias.to_string(),
        }
    }

    pub fn package(&self, name: &str) -> Option<&Arc<Found>> {
        self.libraries().find(|library| {
            library.identity.kind == LibraryType::Package
                && eq_ignore_case(&library.identity.name, name)
        })
    }
}

const PROJECT: u32 = 0;
type Path = Arc<[u32]>;
type Suppressed = Arc<HashSet<u32>>;

/// Номера имён и диапазонов: сравнивать числа дешевле, чем строки.
struct Index {
    names: HashMap<String, u32>,
    /// По номеру имени: вид ссылки, диапазон и его номер.
    ranges: Vec<Vec<(u8, Range, u32)>>,
    next_range: u32,
}

fn class(kinds: Kinds) -> u8 {
    const PROJECTS: Kinds = Kinds(2 | 4);
    match kinds {
        Kinds::REFERENCE => 1,
        Kinds::EXTERNAL_PROJECT => 2,
        Kinds::PROJECT | PROJECTS => 3,
        _ => 0,
    }
}

impl Index {
    fn name(&mut self, name: &str) -> u32 {
        let next = self.ranges.len() as u32;
        let index = *self.names.entry(key(name)).or_insert(next);
        if index == next {
            self.ranges.push(Vec::new());
        }
        index
    }

    fn range(&mut self, reference: &Reference) -> u32 {
        let name = self.name(&reference.name) as usize;
        let class = class(reference.kinds);
        let known = &mut self.ranges[name];
        if let Some(range) = &reference.range
            && let Some((_, _, index)) = known
                .iter()
                .find(|(other, own, _)| *other == class && own == range)
        {
            return *index;
        }
        let index = self.next_range;
        self.next_range += 1;
        if let Some(range) = &reference.range {
            known.push((class, range.clone(), index));
        }
        index
    }
}

#[derive(Clone)]
struct Queued {
    dependency: Dependency,
    name: u32,
    range: u32,
    parent: Option<u32>,
    path: Path,
    suppressed: Suppressed,
    is_root_reference: bool,
    is_pinned: bool,
    extras: Vec<Dependency>,
}

struct Chosen {
    library: Arc<Found>,
    dependency: Dependency,
    range: u32,
    path: Path,
    /// Порядок появления важен: по нему выбирается путь в сообщении о понижении.
    parents: Option<Vec<u32>>,
    eclipsed: HashSet<u32>,
    suppressed: Vec<Suppressed>,
    is_pinned: bool,
    is_root_reference: bool,
    names: Vec<u32>,
    ranges: Vec<u32>,
}

impl Chosen {
    fn new(
        library: Arc<Found>,
        item: &Queued,
        index: &mut Index,
        parents: Option<Vec<u32>>,
        suppressed: Vec<Suppressed>,
    ) -> Self {
        let is_pin = item.is_pinned && !item.is_root_reference;
        let parents =
            parents.or_else(|| is_pin.then(|| item.parent.into_iter().collect::<Vec<_>>()));
        let references = || library.dependencies.iter();
        Self {
            names: references().map(|it| index.name(it.name())).collect(),
            ranges: references().map(|it| index.range(&it.reference)).collect(),
            dependency: item.dependency.clone(),
            range: item.range,
            path: item.path.clone(),
            parents,
            eclipsed: HashSet::new(),
            suppressed,
            is_pinned: item.is_pinned,
            is_root_reference: item.is_root_reference,
            library,
        }
    }

    fn range(&self) -> Range {
        range_of(&self.dependency)
    }

    fn has_no_suppressions(&self) -> bool {
        self.suppressed.len() == 1 && self.suppressed[0].is_empty()
    }
}

fn range_of(dependency: &Dependency) -> Range {
    let range = dependency.reference.range.as_ref();
    range.cloned().unwrap_or_else(Range::all)
}

/// Один путь продолжает другой.
fn has_common_ancestor(left: &[u32], right: &[u32]) -> bool {
    left.iter().zip(right).all(|(left, right)| left == right)
}

fn extend(path: &[u32], last: u32) -> Path {
    path.iter().copied().chain([last]).collect()
}

/// Равенство диапазонов вместе с плавающей частью (`VersionRangePreciseEquals`).
fn is_same_range(a: &Range, b: &Range) -> bool {
    a.min == b.min
        && a.max == b.max
        && a.includes_min() == b.includes_min()
        && a.includes_max() == b.includes_max()
        && a.float == b.float
}

fn should_evict_on_kind(current: &Queued, chosen: &Chosen) -> bool {
    let own = current.dependency.reference.kinds;
    let other = chosen.dependency.reference.kinds;
    if other != Kinds::PACKAGE_OR_PROJECT {
        return false;
    }
    if own == Kinds::EXTERNAL_PROJECT {
        return true;
    }
    if current.range != chosen.range || own == other {
        return false;
    }
    let is_inside = own.0 & Kinds::PACKAGE_OR_PROJECT.0 != 0 && own.0 & !7 == 0;
    is_inside && chosen.library.identity.kind == LibraryType::Project
}

struct Resolver<'a, C> {
    request: &'a Request<'a>,
    catalog: &'a C,
    index: Index,
    pinned: HashMap<u32, Range>,
    /// Библиотека без зависимостей, которые есть в самом фреймворке. Ключ — адрес исходной.
    pruned: HashMap<usize, Arc<Found>>,
    prunable_projects: Vec<Arc<str>>,
    chosen: HashMap<u32, Chosen>,
}

pub fn resolve(request: &Request, catalog: &impl Catalog) -> Result<Graph, String> {
    let mut index = Index {
        names: HashMap::new(),
        ranges: Vec::new(),
        next_range: 0,
    };
    let root = Dependency::new(
        request.name,
        Some(Range::at_least(request.version.clone())),
        Kinds(2 | 4),
    );
    // Нулевые номера — у самого проекта.
    index.range(&root.reference);
    let mut pinned = HashMap::new();
    if request.pins_transitive {
        for (name, range) in &request.section.central {
            pinned.insert(index.name(name), range.clone());
        }
    }
    let mut resolver = Resolver {
        request,
        catalog,
        index,
        pinned,
        pruned: HashMap::new(),
        prunable_projects: Vec::new(),
        chosen: HashMap::new(),
    };
    resolver.walk(root)?;
    Ok(resolver.build())
}

impl<C: Catalog> Resolver<'_, C> {
    /// Найденная библиотека с учётом платформы и пакетов, которые уже есть во фреймворке.
    fn library(&mut self, item: &Queued) -> Result<Arc<Found>, String> {
        let section = self.request.section;
        let found = self.catalog.find(&item.dependency.reference)?;
        if item.extras.is_empty() && section.prune.is_empty() {
            return Ok(found);
        }
        let address = Arc::as_ptr(&found) as usize;
        if item.extras.is_empty()
            && let Some(known) = self.pruned.get(&address)
        {
            return Ok(known.clone());
        }
        let is_root = item.name == PROJECT;
        let mut kept = Vec::with_capacity(found.dependencies.len() + item.extras.len());
        let is_replaced =
            |dependency: &Dependency| item.extras.iter().any(|it| it.is_named(dependency.name()));
        for (dependency, is_extra) in found
            .dependencies
            .iter()
            .map(|dependency| (dependency, false))
            .chain(item.extras.iter().map(|extra| (extra, true)))
        {
            if section.prunes(dependency) {
                let is_package = dependency.reference.kinds.has(Kinds::PACKAGE);
                if is_package && !is_root {
                    continue;
                }
                if !is_package && is_root {
                    self.prunable_projects
                        .push(dependency.reference.name.clone());
                }
            }
            if is_extra || !is_replaced(dependency) {
                kept.push(dependency.clone());
            }
        }
        let library = if kept.len() == found.dependencies.len() && item.extras.is_empty() {
            found.clone()
        } else {
            Arc::new(Found {
                identity: found.identity.clone(),
                dependencies: kept.into(),
                project: found.project,
            })
        };
        if item.extras.is_empty() {
            // Исходная библиотека жива в каталоге, поэтому её адрес не достанется другой.
            self.pruned.insert(address, library.clone());
        }
        Ok(library)
    }

    fn walk(&mut self, root: Dependency) -> Result<(), String> {
        let root = Queued {
            dependency: root,
            name: PROJECT,
            range: PROJECT,
            parent: None,
            path: Arc::from([]),
            suppressed: Suppressed::default(),
            is_root_reference: false,
            is_pinned: false,
            extras: Vec::new(),
        };
        let mut evictions: HashMap<u32, (Path, u32, Kinds)> = HashMap::new();
        let mut direct: HashSet<u32> = HashSet::new();
        // Перезапусков бывает десятки; больше — признак того, что мы разошлись с оригиналом.
        for _ in 0..10_000 {
            if self.pass(&root, &mut evictions, &mut direct)? {
                return Ok(());
            }
        }
        Err(format!(
            "{}: dependency graph does not converge",
            self.request.name
        ))
    }

    /// Один обход. `false` — вытеснение задело уже выбранное, и обход надо начать заново.
    fn pass(
        &mut self,
        root: &Queued,
        evictions: &mut HashMap<u32, (Path, u32, Kinds)>,
        direct: &mut HashSet<u32>,
    ) -> Result<bool, String> {
        self.chosen.clear();
        let mut queue = VecDeque::from([root.clone()]);
        while let Some(item) = queue.pop_front() {
            let library = self.library(&item)?;
            let kinds = item.dependency.reference.kinds;
            if let Some((_, _, evicted)) = evictions.get(&item.range) {
                let was_wide =
                    *evicted == Kinds::PACKAGE_OR_PROJECT || *evicted == Kinds::EXTERNAL_PROJECT;
                if !(was_wide && kinds == Kinds::PACKAGE) {
                    continue;
                }
            }
            match self.decide(&item, &library, evictions) {
                Decision::Skip => continue,
                Decision::StartOver => return Ok(false),
                Decision::Take => {}
                Decision::Evict(evicted) => {
                    queue.retain(|item| !item.path.contains(&evicted));
                }
            }
            if item.name == PROJECT {
                let chosen = &self.chosen[&PROJECT];
                *direct = chosen
                    .library
                    .dependencies
                    .iter()
                    .zip(&chosen.names)
                    .filter(|(dependency, _)| dependency.reference.kinds.has(Kinds::PACKAGE))
                    .map(|(_, name)| *name)
                    .collect();
            }
            self.enqueue(&item, direct, &mut queue);
        }
        Ok(true)
    }

    fn take(
        &mut self,
        item: &Queued,
        library: &Arc<Found>,
        parents: Option<Vec<u32>>,
        suppressed: Vec<Suppressed>,
    ) -> Chosen {
        Chosen::new(library.clone(), item, &mut self.index, parents, suppressed)
    }

    fn decide(
        &mut self,
        item: &Queued,
        library: &Arc<Found>,
        evictions: &mut HashMap<u32, (Path, u32, Kinds)>,
    ) -> Decision {
        let kinds = item.dependency.reference.kinds;
        let own = range_of(&item.dependency);
        let Some(chosen) = self.chosen.get_mut(&item.name) else {
            let chosen = self.take(item, library, None, vec![item.suppressed.clone()]);
            self.chosen.insert(item.name, chosen);
            return Decision::Take;
        };
        if chosen.is_root_reference {
            return Decision::Skip;
        }
        let other_kinds = chosen.dependency.reference.kinds;
        if other_kinds == Kinds::EXTERNAL_PROJECT
            && kinds.has(Kinds::PACKAGE)
            && library.identity.kind == LibraryType::Project
        {
            return Decision::Skip;
        }
        let range = chosen.range();
        if should_evict_on_kind(item, chosen) || !range.is_at_least(&own) {
            if other_kinds.has(Kinds::PACKAGE) && kinds.has(Kinds::PACKAGE) {
                let before_last = match item.path.len() {
                    0..=2 => None,
                    length => Some(item.path[length - 2]),
                };
                let has_parent = chosen
                    .parents
                    .as_ref()
                    .zip(before_last)
                    .is_some_and(|(parents, parent)| parents.contains(&parent));
                if has_parent
                    || has_common_ancestor(&chosen.path, &item.path)
                    || item.path.iter().any(|at| chosen.eclipsed.contains(at))
                {
                    return Decision::Skip;
                }
            }
            return self.evict(item, library, evictions);
        }
        if !is_same_range(&range, &own) {
            // Здесь просят версию ниже выбранной.
            if !has_common_ancestor(&chosen.path, &item.path)
                && let Some(last) = item.path.last()
            {
                chosen.eclipsed.insert(*last);
            }
            return Decision::Skip;
        }
        if !chosen.is_root_reference
            && let (Some(parents), Some(parent)) = (&mut chosen.parents, item.parent)
            && !parents.contains(&parent)
        {
            parents.push(parent);
        }
        if chosen.has_no_suppressions() && has_common_ancestor(&chosen.path, &item.path) {
            return Decision::Skip;
        }
        let suppressed = if item.suppressed.is_empty() {
            vec![item.suppressed.clone()]
        } else {
            let is_covered = chosen
                .suppressed
                .iter()
                .any(|known| item.suppressed.is_superset(known));
            if is_covered {
                return Decision::Skip;
            }
            let mut all = vec![item.suppressed.clone()];
            all.extend(chosen.suppressed.iter().cloned());
            all
        };
        let (is_pinned, is_root_reference) = (chosen.is_pinned, chosen.is_root_reference);
        let parents = chosen.parents.take();
        let replaced = Chosen {
            is_pinned,
            is_root_reference,
            ..self.take(item, library, parents, suppressed)
        };
        self.chosen.insert(item.name, replaced);
        Decision::Take
    }

    /// Выбранная версия уступает: всё, что пришло через неё, больше не считается.
    fn evict(
        &mut self,
        item: &Queued,
        library: &Arc<Found>,
        evictions: &mut HashMap<u32, (Path, u32, Kinds)>,
    ) -> Decision {
        let evicted = self.chosen.remove(&item.name).expect("version is chosen");
        let before = evictions.len();
        evictions.retain(|_, (path, name, kinds)| {
            let is_own = *name == item.name
                && (*kinds == Kinds::EXTERNAL_PROJECT || *kinds == Kinds::PACKAGE_OR_PROJECT);
            !path.contains(&evicted.range) || is_own
        });
        let must_start_over = evictions.len() != before
            || self
                .chosen
                .values()
                .any(|chosen| chosen.path.contains(&evicted.range));
        evictions.insert(
            evicted.range,
            (
                extend(&item.path, item.range),
                item.name,
                evicted.dependency.reference.kinds,
            ),
        );
        if must_start_over {
            return Decision::StartOver;
        }
        let chosen = self.take(item, library, None, vec![item.suppressed.clone()]);
        self.chosen.insert(item.name, chosen);
        Decision::Evict(evicted.range)
    }

    fn enqueue(&mut self, item: &Queued, direct: &HashSet<u32>, queue: &mut VecDeque<Queued>) {
        let chosen = &self.chosen[&item.name];
        let library = chosen.library.clone();
        let (names, ranges) = (chosen.names.clone(), chosen.ranges.clone());
        let is_root = item.name == PROJECT;
        let mut own: HashSet<u32> = HashSet::new();
        if !is_root {
            for (dependency, name) in library.dependencies.iter().zip(&names) {
                if dependency.reference.range.is_some() && dependency.suppress_parent == Flags::ALL
                {
                    own.insert(*name);
                }
            }
        }
        let suppressed = if own.is_empty() {
            item.suppressed.clone()
        } else {
            own.extend(item.suppressed.iter());
            Arc::new(own)
        };
        let path = extend(&item.path, item.range);
        for (at, dependency) in library.dependencies.iter().enumerate() {
            let (name, mut range) = (names[at], ranges[at]);
            if name == PROJECT {
                continue;
            }
            let is_package = dependency.reference.kinds.has(Kinds::PACKAGE);
            let is_root_reference = is_root && is_package;
            if dependency.reference.range.is_none()
                || (!item.is_pinned && suppressed.contains(&name))
                || (!is_root_reference && direct.contains(&name))
            {
                continue;
            }
            if let Some(child) = self.chosen.get_mut(&name)
                && child.range == range
                && child.has_no_suppressions()
            {
                if !child.is_root_reference
                    && let Some(parents) = &mut child.parents
                    && !parents.contains(&item.range)
                {
                    parents.push(item.range);
                }
                continue;
            }
            let mut dependency = dependency.clone();
            let mut extras = Vec::new();
            if let (Some(graph), Some(runtime)) = (self.request.graph, self.request.runtime)
                && add_runtime(&mut dependency, graph, runtime, &mut extras)
            {
                // Номер диапазона в очереди остаётся прежним, меняется только запомненный: так в оригинале.
                let changed = self.index.range(&dependency.reference);
                let chosen = self.chosen.get_mut(&item.name).expect("version is chosen");
                chosen.ranges[at] = changed;
            }
            let pin = if is_package {
                self.pinned.get(&name)
            } else {
                None
            };
            let is_pinned = pin.is_some();
            if let Some(pin) = pin.filter(|_| !is_root_reference) {
                dependency.reference.range = Some(pin.clone());
                range = self.index.range(&dependency.reference);
            }
            queue.push_back(Queued {
                dependency,
                name,
                range,
                parent: Some(item.range),
                path: if is_pinned || is_root_reference {
                    Arc::from([PROJECT])
                } else {
                    path.clone()
                },
                suppressed: suppressed.clone(),
                is_root_reference,
                is_pinned,
                extras,
            });
        }
    }

    /// Собирает граф из выбранных версий и отмечает циклы, понижения и конфликты.
    fn build(self) -> Graph {
        let request = self.request;
        let chosen = &self.chosen;
        let mut graph = Graph {
            alias: request.section.alias.clone(),
            target: request.section.target.clone(),
            runtime: request.runtime.map(Arc::from),
            runtimes: None,
            nodes: Vec::new(),
            resolved: Vec::new(),
            unresolved: Vec::new(),
            cycles: Vec::new(),
            conflicts: Vec::new(),
            downgrades: Vec::new(),
            prunable_projects: self.prunable_projects,
        };
        let root = &chosen[&PROJECT];
        graph.nodes.push(Node {
            library: root.library.clone(),
            outer: None,
            parents: Vec::new(),
            is_central_transitive: false,
        });
        let mut by_range = HashMap::from([(root.range, 0)]);
        let mut visited: HashSet<u32> = HashSet::new();
        let mut conflicts: HashMap<u32, Arc<str>> = HashMap::new();
        // Диапазоны, которые кто-то просит после того, как версия оказалась спорной.
        let mut selected: HashSet<u32> = HashSet::new();
        /// Понижение: кто просил, чей узел выше, чего просили и какое имя победило.
        struct Lowered<'a> {
            from: u32,
            to: u32,
            dependency: &'a Dependency,
            name: u32,
            is_central: bool,
        }
        let mut downgrades: Vec<(u32, Lowered)> = Vec::new();
        let mut queue = VecDeque::from([(PROJECT, 0)]);
        let pins = request.pins_transitive;
        while let Some((name, at)) = queue.pop_front() {
            let current = &chosen[&name];
            let own_name = &current.library.identity.name;
            for (position, dependency) in current.library.dependencies.iter().enumerate() {
                let Some(wanted) = &dependency.reference.range else {
                    continue;
                };
                if dependency.is_named(own_name) || dependency.is_named(request.name) {
                    graph.cycles.push(dependency.reference.name.clone());
                    continue;
                }
                let child_name = current.names[position];
                let Some(child) = chosen.get(&child_name) else {
                    continue;
                };
                let child_range = child.range();
                let is_downgraded =
                    |downgrades: &[(u32, Lowered)]| downgrades.iter().any(|it| it.0 == child.range);
                if !visited.insert(child_name) {
                    let range = current.ranges[position];
                    if current.path.contains(&range) {
                        graph.cycles.push(dependency.reference.name.clone());
                        continue;
                    }
                    if child_range.is_at_least(wanted) {
                        if conflicts.contains_key(&child.range) {
                            selected.insert(range);
                        }
                        continue;
                    }
                    let is_suppressed = dependency.suppress_parent == Flags::ALL
                        || current.suppressed[0].contains(&child_name);
                    let version = child.library.identity.version.as_ref();
                    let is_satisfied = version.is_some_and(|version| wanted.satisfies(version));
                    if is_suppressed || is_satisfied || is_downgraded(&downgrades) {
                        continue;
                    }
                    if current.path.iter().any(|at| child.eclipsed.contains(at)) {
                        continue;
                    }
                    let parent = child.parents.as_ref().and_then(|parents| {
                        parents
                            .iter()
                            .find(|at| current.path.contains(at) && !current.is_root_reference)
                    });
                    let to = match parent {
                        Some(parent) => *parent,
                        None if pins && child.is_root_reference => continue,
                        None => child.path.last().copied().unwrap_or(PROJECT),
                    };
                    let lowered = Lowered {
                        from: current.range,
                        to,
                        dependency,
                        name: child_name,
                        is_central: pins && child.is_pinned,
                    };
                    downgrades.push((child.range, lowered));
                    continue;
                }
                let is_pin = child.is_pinned && !child.is_root_reference;
                let outer = if is_pin { 0 } else { at };
                let is_exposed = dependency.suppress_parent != Flags::ALL;
                if !child.is_root_reference
                    && pins
                    && is_exposed
                    && !is_downgraded(&downgrades)
                    && *wanted != Range::all()
                    && !child_range.is_at_least(wanted)
                {
                    let lowered = Lowered {
                        from: current.range,
                        to: PROJECT,
                        dependency,
                        name: child_name,
                        is_central: true,
                    };
                    downgrades.push((child.range, lowered));
                }
                let identity = &child.library.identity;
                let is_outside = identity
                    .version
                    .as_ref()
                    .is_some_and(|version| !wanted.satisfies(version));
                if identity.kind == LibraryType::Package
                    && !conflicts.contains_key(&child.range)
                    && is_exposed
                    && is_outside
                    && !is_downgraded(&downgrades)
                {
                    // Имя остаётся посещённым, а узла у него нет: его добавит только другая ссылка с этой версией.
                    conflicts.insert(child.range, identity.name.clone());
                    continue;
                }
                by_range.insert(child.range, graph.nodes.len());
                queue.push_back((child_name, graph.nodes.len()));
                graph.nodes.push(Node {
                    library: child.library.clone(),
                    outer: Some(outer),
                    parents: Vec::new(),
                    is_central_transitive: is_pin,
                });
                if identity.kind == LibraryType::Unresolved {
                    graph.unresolved.push(child.dependency.reference.clone());
                } else {
                    let parent = graph.nodes[outer].library.identity.clone();
                    graph.resolved.push((parent, child_range, identity.clone()));
                }
            }
        }
        // Если спорную версию больше никто не просит, NuGet молча оставляет граф без этого пакета.
        graph.conflicts = conflicts
            .into_iter()
            .filter(|(range, _)| selected.contains(range))
            .map(|(_, name)| name)
            .collect();
        graph.downgrades = downgrades
            .into_iter()
            .filter_map(|(_, lowered)| {
                let chosen = chosen.get(&lowered.name)?;
                Some(Downgrade {
                    name: lowered.dependency.reference.name.clone(),
                    wanted: range_of(lowered.dependency),
                    from: *by_range.get(&lowered.from)?,
                    chosen: chosen.library.identity.clone(),
                    chosen_range: chosen.range(),
                    to: *by_range.get(&lowered.to)?,
                    is_central_transitive: lowered.is_central,
                })
            })
            .collect();
        if pins {
            for item in chosen
                .values()
                .filter(|it| it.is_pinned && !it.is_root_reference)
            {
                let Some(node) = by_range.get(&item.range).copied() else {
                    continue;
                };
                let parents = item.parents.iter().flatten();
                let mut parents: Vec<usize> = parents
                    .filter_map(|parent| by_range.get(parent).copied())
                    .collect();
                parents.sort_unstable();
                graph.nodes[node].parents = parents;
            }
        }
        graph
    }
}

enum Decision {
    Skip,
    Take,
    Evict(u32),
    StartOver,
}

/// Что добавляет платформа: замену версии того же пакета или ещё пакеты к нему.
fn add_runtime(
    dependency: &mut Dependency,
    graph: &RuntimeGraph,
    runtime: &str,
    extras: &mut Vec<Dependency>,
) -> bool {
    let mut is_changed = false;
    let name = dependency.reference.name.clone();
    for extra in graph.extras(runtime, &name) {
        let added = Dependency::new(
            &extra.name,
            Some(extra.range.clone()),
            Kinds::PACKAGE_OR_PROJECT,
        );
        if !eq_ignore_case(&extra.name, &name) {
            if !extras.iter().any(|other| other.is_named(&extra.name)) {
                extras.push(added);
            }
            continue;
        }
        let own = dependency.reference.range.as_ref();
        if own.is_some_and(|own| own.min < extra.range.min) {
            dependency.reference = added.reference;
            is_changed = true;
        }
    }
    is_changed
}

/// Какие части каждой библиотеки доходят до проекта (`IncludeFlagUtils.FlattenDependencyTypes`).
pub fn flags(graph: &Graph, section: &Section) -> HashMap<String, Flags> {
    let mut unified: HashMap<String, &Arc<Found>> = HashMap::new();
    let order = |library: &&Arc<Found>| match library.identity.kind {
        LibraryType::Project => 0,
        LibraryType::Package => 1,
        LibraryType::Unresolved => 2,
    };
    let mut libraries: Vec<&Arc<Found>> = graph.libraries().collect();
    libraries.sort_by_key(order);
    for library in libraries {
        if library.identity.kind != LibraryType::Unresolved {
            unified
                .entry(key(&library.identity.name))
                .or_insert(library);
        }
    }
    let root = &graph.nodes[0].library;
    let mut queue: VecDeque<(&Arc<Found>, Flags)> = VecDeque::new();
    for node in &graph.nodes[1..] {
        if node.outer != Some(0) || node.is_central_transitive {
            continue;
        }
        let name = &node.library.identity.name;
        if unified.contains_key(&key(name))
            && let Some(dependency) = root.dependencies.iter().find(|it| it.is_named(name))
        {
            queue.push_back((&node.library, dependency.include));
        }
    }
    let mut flags: HashMap<String, Flags> = HashMap::new();
    while let Some((library, own)) = queue.pop_front() {
        let known = flags.entry(key(&library.identity.name));
        match known {
            std::collections::hash_map::Entry::Occupied(mut known) => {
                if known.get().and(own) == own {
                    continue;
                }
                let both = known.get().with(own);
                known.insert(both);
            }
            std::collections::hash_map::Entry::Vacant(empty) => {
                empty.insert(own);
            }
        }
        for dependency in library.dependencies.iter() {
            if dependency.suppress_parent == Flags::ALL {
                continue;
            }
            if let Some(child) = unified.get(&key(dependency.name())) {
                let through = own
                    .and(dependency.include)
                    .without(dependency.suppress_parent);
                queue.push_back((child, through));
            }
        }
    }
    for dependency in &section.dependencies {
        let own = if section.prunes(dependency) {
            Flags::NONE
        } else {
            dependency.include
        };
        flags.insert(key(dependency.name()), own);
    }
    flags
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::restore::framework::Framework;

    /// Источник из строк вида `A/1.0.0 -> B [1.0.0, ), C 2.0.0`.
    struct Fake(Vec<Arc<Found>>);

    impl Fake {
        fn new(lines: &[&str]) -> Self {
            Self(lines.iter().map(|line| Arc::new(found(line))).collect())
        }
    }

    fn dependencies(text: &str, kinds: Kinds) -> Vec<Dependency> {
        text.split(';')
            .map(str::trim)
            .filter(|text| !text.is_empty())
            .map(|text| {
                let (name, range) = text.split_once(' ').unwrap();
                let (range, is_private) = match range.strip_suffix('!') {
                    Some(range) => (range, true),
                    None => (range, false),
                };
                let suppress = if is_private { Flags::ALL } else { Flags::NONE };
                Dependency {
                    suppress_parent: suppress,
                    ..Dependency::new(name, Range::parse(range), kinds)
                }
            })
            .collect()
    }

    fn found(line: &str) -> Found {
        let (id, needs) = line.split_once("->").unwrap_or((line, ""));
        let (name, version) = id.trim().split_once('/').unwrap();
        let is_project = version.starts_with('p');
        Found {
            identity: Identity {
                kind: if is_project {
                    LibraryType::Project
                } else {
                    LibraryType::Package
                },
                name: name.into(),
                version: Version::parse(version.trim_start_matches('p')),
            },
            dependencies: dependencies(needs, Kinds::PACKAGE_OR_PROJECT).into(),
            project: is_project.then_some(0),
        }
    }

    impl Catalog for Fake {
        fn find(&self, reference: &Reference) -> Result<Arc<Found>, String> {
            let range = reference.range.as_ref().unwrap();
            let own = || {
                self.0
                    .iter()
                    .filter(|it| eq_ignore_case(&it.identity.name, &reference.name))
            };
            let versions: Vec<_> = own().filter_map(|it| it.identity.version.clone()).collect();
            let best = range.best(&versions).cloned();
            Ok(own()
                .find(|it| best.is_some() && it.identity.version == best)
                .cloned()
                .unwrap_or_else(|| {
                    Arc::new(Found {
                        identity: Identity {
                            kind: LibraryType::Unresolved,
                            name: reference.name.clone(),
                            version: range.min.clone(),
                        },
                        dependencies: Arc::from([]),
                        project: None,
                    })
                }))
        }
    }

    fn section(needs: &str) -> Section {
        Section {
            alias: "net8.0".into(),
            target: Target::plain(Framework::parse("net8.0").unwrap()),
            is_legacy_fallback: false,
            has_secondary: false,
            warns: false,
            dependencies: dependencies(needs, Kinds::PACKAGE),
            central: Vec::new(),
            downloads: Vec::new(),
            framework_references: Vec::new(),
            runtime_graph: None,
            prune: HashMap::new(),
            projects: Vec::new(),
        }
    }

    fn run(needs: &str, packages: &[&str]) -> Graph {
        let mut catalog = Fake::new(packages);
        let section = section(needs);
        catalog.0.push(Arc::new(Found {
            identity: Identity {
                kind: LibraryType::Project,
                name: "Root".into(),
                version: Version::parse("1.0.0"),
            },
            dependencies: section.dependencies.clone().into(),
            project: Some(0),
        }));
        let request = Request {
            name: "Root",
            version: &Version::parse("1.0.0").unwrap(),
            section: &section,
            pins_transitive: false,
            runtime: None,
            graph: None,
        };
        resolve(&request, &catalog).unwrap()
    }

    fn versions(graph: &Graph) -> String {
        let mut names: Vec<String> = graph.nodes[1..]
            .iter()
            .map(|node| {
                let identity = &node.library.identity;
                format!("{} {}", identity.name, identity.version.as_ref().unwrap())
            })
            .collect();
        names.sort();
        names.join(", ")
    }

    #[test]
    fn nearest_wins_over_higher() {
        let packages = ["A/1.0.0 -> C 2.0.0", "C/1.0.0", "C/2.0.0"];
        let graph = run("A 1.0.0;C 1.0.0", &packages);
        assert_eq!(versions(&graph), "A 1.0.0, C 1.0.0");
        assert_eq!(graph.downgrades.len(), 1);
    }

    #[test]
    fn higher_wins_among_cousins() {
        let packages = [
            "A/1.0.0 -> C 1.0.0",
            "B/1.0.0 -> C 2.0.0",
            "C/1.0.0 -> D 1.0.0",
            "C/2.0.0",
            "D/1.0.0",
        ];
        let graph = run("A 1.0.0;B 1.0.0", &packages);
        assert_eq!(versions(&graph), "A 1.0.0, B 1.0.0, C 2.0.0");
        assert!(graph.downgrades.is_empty() && graph.conflicts.is_empty());
    }

    #[test]
    fn exact_ranges_conflict_and_cycles_are_seen() {
        let packages = [
            "A/1.0.0 -> C [1.0.0]",
            "B/1.0.0 -> C [2.0.0]",
            "C/1.0.0",
            "C/2.0.0 -> B 1.0.0",
        ];
        assert_eq!(run("A 1.0.0;B 1.0.0", &packages).conflicts.len(), 1);
        assert!(!run("B 1.0.0", &packages).cycles.is_empty());
        assert_eq!(run("X 1.0.0", &packages).unresolved.len(), 1);
    }
}
