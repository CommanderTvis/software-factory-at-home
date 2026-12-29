//! Восстановление готового графа проектов: проверка «ничего не изменилось», разрешение, установка, файлы.

use super::assets::{self, Selections};
use super::buildfiles;
use super::catalog::{Catalog, Nuspecs, Pins, Remote, Seen};
use super::library::{Dependency, Kinds, LibraryType, Reference};
use super::lockfile::{self, Locked, State};
use super::messages::{self, Log, Message, Vulnerabilities};
use super::resolver::{self, Graph, Request};
use super::runtimes::RuntimeGraph;
use super::spec::{Project, Section, Spec, Style};
use super::store::{Folder, read_runtimes};
use super::text::key;
use super::version::{Range, Version};
use std::collections::{BTreeSet, HashMap, HashSet, VecDeque};
use std::io::{IoSlice, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{Arc, Condvar, Mutex};

/// Сколько запросов описаний идёт сразу.
const WALKERS: usize = 64;

/// Сеть и всё, что от неё нужно движку.
pub trait Network: Remote {
    /// Пакет точно понадобится: можно начинать качать, не дожидаясь остальных.
    fn begin(&self, _id: &Arc<str>, _version: &Version) {}
    /// Скачивает и распаковывает пакеты в глобальную папку; уже распакованные пропускает.
    fn install(&self, packages: &[(Arc<str>, Version)], into: &Folder) -> Result<(), String>;
    /// Уязвимости из всех источников, которые их публикуют.
    fn vulnerabilities(&self) -> Result<Option<Arc<Vulnerabilities>>, String>;
    /// Имена источников, как их показывает NuGet.
    fn sources(&self) -> &[String];
    fn has_mapping(&self) -> bool;
}

/// Готовые файлы одного проекта.
pub struct Output {
    pub files: Vec<(PathBuf, Pieces)>,
    pub messages: Vec<Message>,
    /// Файлы пакетов, без которых результат неверен.
    pub expected: Vec<String>,
    pub was_current: bool,
}

/// Файлы проекта, которые есть после восстановления.
pub fn outputs(project: &Project) -> Vec<PathBuf> {
    let files = Files::new(project);
    let mut paths = vec![files.assets, files.props, files.targets, files.cache];
    if !project.skips_spec_file {
        paths.push(files.spec);
    }
    // Файл блокировки — и результат, и вход, поэтому важно и то, что его нет.
    paths.extend(lockfile::candidates(project));
    paths
}

/// Чем запрошены платформы и адреса пакетов с `runtime.json`.
type RuntimeKey = (String, Vec<usize>);

pub struct Engine<'a> {
    spec: &'a Spec,
    /// Проекты, которые восстанавливает этот движок: у них общие источники и папки.
    roots: Vec<usize>,
    catalog: Catalog<'a>,
    network: &'a dyn Network,
    selections: Selections,
    /// Граф платформ для набора пакетов с `runtime.json`: почти у всех проектов решения он один.
    runtimes: Mutex<HashMap<RuntimeKey, Arc<RuntimeGraph>>>,
    existing: Mutex<HashMap<String, bool>>,
}

/// Текст файла по частям: описание проекта входит в файлы десятков других, и копия на каждый заняла бы гигабайт.
pub struct Pieces(pub Vec<Arc<str>>);

impl From<String> for Pieces {
    fn from(text: String) -> Self {
        Self(vec![Arc::from(text)])
    }
}

fn is_same(path: &Path, pieces: &[&[u8]]) -> bool {
    let size: usize = pieces.iter().map(|it| it.len()).sum();
    if !std::fs::metadata(path).is_ok_and(|it| it.len() == size as u64) {
        return false;
    }
    let Ok(old) = std::fs::read(path) else {
        return false;
    };
    let mut rest = old.as_slice();
    pieces.iter().all(|piece| {
        let tail = rest.strip_prefix(*piece);
        rest = tail.unwrap_or_default();
        tail.is_some()
    })
}

fn create(path: &Path, pieces: &[&[u8]]) -> std::io::Result<()> {
    put(std::fs::File::create(path)?, pieces)
}

/// Пишет поверх старого содержимого, и только там, где оно другое. Не выйдет, если файла нет или у него есть второе имя.
#[cfg(unix)]
fn overwrite(path: &Path, pieces: &[&[u8]]) -> std::io::Result<()> {
    use std::os::unix::fs::{FileExt, MetadataExt};
    const PART: usize = 4 << 10;
    let old = std::fs::symlink_metadata(path)?;
    if !old.is_file() || old.nlink() != 1 {
        return Err(std::io::ErrorKind::Unsupported.into());
    }
    let file = std::fs::OpenOptions::new()
        .read(true)
        .write(true)
        .open(path)?;
    let mut buffer = vec![0; 64 << 10];
    let mut at = 0;
    for new in pieces.iter().flat_map(|it| it.chunks(64 << 10)) {
        let old = &mut buffer[..new.len()];
        if file.read_exact_at(old, at).is_err() {
            file.write_all_at(new, at)?;
        } else if old != new {
            // Обычно другая лишь одна версия на проект.
            for (index, (old, new)) in old.chunks(PART).zip(new.chunks(PART)).enumerate() {
                if old != new {
                    file.write_all_at(new, at + (index * PART) as u64)?;
                }
            }
        }
        at += new.len() as u64;
    }
    if old.len() > at {
        file.set_len(at)?;
    }
    Ok(())
}

#[cfg(not(unix))]
fn overwrite(_: &Path, _: &[&[u8]]) -> std::io::Result<()> {
    Err(std::io::ErrorKind::Unsupported.into())
}

fn put(mut file: std::fs::File, pieces: &[&[u8]]) -> std::io::Result<()> {
    let mut slices: Vec<IoSlice> = pieces.iter().map(|it| IoSlice::new(it)).collect();
    let mut rest = slices.as_mut_slice();
    IoSlice::advance_slices(&mut rest, 0);
    while !rest.is_empty() {
        match file.write_vectored(rest) {
            Ok(0) => return Err(std::io::ErrorKind::WriteZero.into()),
            Ok(count) => IoSlice::advance_slices(&mut rest, count),
            Err(error) if error.kind() == std::io::ErrorKind::Interrupted => {}
            Err(error) => return Err(error),
        }
    }
    Ok(())
}

/// Пути файлов проекта в папке `obj`.
struct Files {
    assets: PathBuf,
    props: PathBuf,
    targets: PathBuf,
    cache: PathBuf,
    spec: PathBuf,
}

impl Files {
    fn new(project: &Project) -> Self {
        let output = Path::new(&project.output);
        let name = super::content::file_name(&project.path);
        let name = name.rsplit(std::path::is_separator).next().unwrap_or(name);
        Self {
            assets: output.join("project.assets.json"),
            props: output.join(format!("{name}.nuget.g.props")),
            targets: output.join(format!("{name}.nuget.g.targets")),
            cache: output.join("project.nuget.cache"),
            spec: output.join(format!("{name}.nuget.dgspec.json")),
        }
    }
}

/// Выполняет работу для каждого номера в несколько потоков. Первая ошибка останавливает остальных.
pub fn parallel<T: Send>(
    count: usize,
    threads: usize,
    work: impl Fn(usize) -> Result<T, String> + Sync,
) -> Result<Vec<T>, String> {
    let next = AtomicUsize::new(0);
    let failed = AtomicBool::new(false);
    let results: Mutex<Vec<(usize, Result<T, String>)>> = Mutex::new(Vec::with_capacity(count));
    let run = || {
        while !failed.load(Ordering::Relaxed) {
            let at = next.fetch_add(1, Ordering::Relaxed);
            if at >= count {
                break;
            }
            let result = work(at);
            if result.is_err() {
                failed.store(true, Ordering::Relaxed);
            }
            results.lock().unwrap().push((at, result));
        }
    };
    std::thread::scope(|scope| {
        for _ in 1..threads.min(count) {
            scope.spawn(run);
        }
        run();
    });
    let mut results = results.into_inner().unwrap();
    results.sort_by_key(|(at, _)| *at);
    // Из нескольких ошибок отвечает первая по порядку проектов, чтобы сообщение не зависело от потоков.
    results.into_iter().map(|(_, result)| result).collect()
}

/// Причины, по которым за проект движок не берётся вовсе.
fn refuse(project: &Project) -> Result<(), String> {
    let refused = |what: &str| Err(format!("{}: {what}", project.name));
    if project.style != Style::PackageReference {
        return refused("not PackageReference");
    }
    if project.uses_legacy_resolver {
        return refused("RestoreUseLegacyDependencyResolver");
    }
    if project.has_supports {
        return refused("runtime.json supports");
    }
    if project.frameworks.is_empty() {
        return refused("no target frameworks");
    }
    let mut seen: Vec<&Section> = Vec::new();
    for section in &project.frameworks {
        if section.is_legacy_fallback {
            return refused("PackageTargetFallback");
        }
        if section.has_secondary {
            return refused("secondary framework (secondaryFramework)");
        }
        if seen
            .iter()
            .any(|it| it.target.framework == section.target.framework)
        {
            return refused("same framework under two names");
        }
        seen.push(section);
    }
    Ok(())
}

impl<'a> Engine<'a> {
    pub fn new(
        spec: &'a Spec,
        roots: Vec<usize>,
        folders: Vec<Arc<Folder>>,
        network: &'a dyn Network,
    ) -> Self {
        Self {
            spec,
            roots,
            catalog: Catalog::new(spec, folders, network),
            network,
            selections: Selections::default(),
            runtimes: Mutex::new(HashMap::new()),
            existing: Mutex::new(HashMap::new()),
        }
    }

    fn exists(&self, path: &str) -> bool {
        if let Some(known) = self.existing.lock().unwrap().get(path) {
            return *known;
        }
        let exists = Path::new(path).exists();
        self.existing
            .lock()
            .unwrap()
            .insert(path.to_string(), exists);
        exists
    }

    /// Проект восстановлен раньше, и с тех пор ничего не изменилось. Возвращает записанные тогда предупреждения.
    fn current(&self, files: &Files, project: &Project, hash: &str) -> Option<Output> {
        let text = std::fs::read_to_string(&files.cache).ok()?;
        let cache = super::json::Value::parse(&text).ok()?;
        let is_same = cache.text("dgSpecHash") == hash
            && cache.flag("success")
            && cache.text("projectFilePath") == project.path
            // Как и NuGet, проверяет только наличие файла блокировки: сам он пишет его после кеша.
            && lockfile::path(project).is_none_or(|path| path.exists());
        let is_whole = is_same
            && [&files.assets, &files.props, &files.targets]
                .iter()
                .all(|path| path.exists())
            && cache
                .texts("expectedPackageFiles")
                .all(|path| self.exists(path));
        if !is_whole {
            return None;
        }
        let logs = cache
            .get("logs")
            .map(super::json::Value::items)
            .unwrap_or_default();
        Some(Output {
            files: Vec::new(),
            messages: logs.iter().filter_map(Message::read).collect(),
            expected: cache
                .texts("expectedPackageFiles")
                .map(str::to_string)
                .collect(),
            was_current: true,
        })
    }

    /// Восстанавливает свои проекты; ответы стоят в том же порядке.
    pub fn run(&self, is_forced: bool, threads: usize) -> Result<Vec<Output>, String> {
        let roots = &self.roots;
        roots
            .iter()
            .try_for_each(|root| refuse(&self.spec.projects[*root]))?;
        let locks = parallel(roots.len(), threads, |at| {
            let project = &self.spec.projects[roots[at]];
            let state = match lockfile::path(project) {
                Some(path) => lockfile::read(&path, self.spec, roots[at])?,
                None => State::Missing,
            };
            let is_locked = project.lock.as_ref().is_some_and(|it| it.is_locked);
            match state {
                State::Stale(reason) if is_locked => Err(format!(
                    "{}: NU1004: packages.lock.json is out of date: {reason}",
                    project.name
                )),
                State::Valid(locked) => Ok(Some(locked)),
                State::Stale(_) | State::Missing => Ok(None),
            }
        })?;
        let is_complete = self.walk(&locks)?;
        // Пока одни проекты ждут сеть, другие считают; без сети лишние потоки только мешают.
        let threads = if is_complete { threads } else { WALKERS };
        parallel(roots.len(), threads, |at| {
            let project = &self.spec.projects[roots[at]];
            self.restore(roots[at], is_forced, locks[at].as_ref())
                .map_err(|error| format!("{}: {error}", project.name))
        })
    }

    /// Обходит зависимости всего решения сразу, не разбираясь, какие версии победят: описания качаются
    /// параллельно, и проекты потом разрешаются без ожидания. Возвращает `true`, если сеть не нужна.
    fn walk(&self, locks: &[Option<Locked>]) -> Result<bool, String> {
        /// Ссылка, с которой начинается обход.
        struct Step {
            reference: Reference,
            /// Пакет из файла блокировки не ведёт дальше: все остальные записаны там же.
            leads_on: bool,
            /// Пакет точно понадобится, и качать его можно сразу.
            is_certain: bool,
        }
        let names: HashSet<String> = self.spec.projects.iter().map(|it| key(&it.name)).collect();
        let mut seeds: Vec<Step> = Vec::new();
        let mut asked: HashSet<(String, String)> = HashSet::new();
        let mut is_complete = true;
        let mut projects: BTreeSet<usize> = BTreeSet::new();
        for (root, locked) in self.roots.iter().zip(locks) {
            if let Some(locked) = locked {
                for (name, version) in locked.all() {
                    let range = Range::at_least(version.clone());
                    if asked.insert((name.to_string(), format!("{range} locked"))) {
                        is_complete &= self.catalog.package(name, version)?.is_some();
                        let need = Dependency::new(name, Some(range), Kinds::PACKAGE);
                        // Файл мог быть записан до того, как пакеты из самого фреймворка стали отбрасываться.
                        let mut sections = self.spec.projects[*root].frameworks.iter();
                        let is_certain = !sections.any(|it| it.prunes(&need));
                        seeds.push(Step {
                            reference: need.reference,
                            leads_on: false,
                            is_certain,
                        });
                    }
                }
            } else if !projects.contains(root) {
                projects.extend(self.spec.closure(*root));
            }
        }
        for at in &projects {
            let project = &self.spec.projects[*at];
            // Прямая ссылка восстанавливаемого проекта всегда побеждает, если её не вытеснит одноимённый проект.
            let mut own = self.roots.iter().zip(locks);
            let is_free = own.any(|(root, locked)| root == at && locked.is_none());
            for section in &project.frameworks {
                let own = section.dependencies.iter().filter(|it| !section.prunes(it));
                for reference in own.map(|it| &it.reference) {
                    let Some(range) = &reference.range else {
                        continue;
                    };
                    let name = format!("{range} {:?}", range.float);
                    if !reference.kinds.has(Kinds::PACKAGE)
                        || !asked.insert((key(&reference.name), name))
                    {
                        continue;
                    }
                    is_complete &= match &range.min {
                        Some(min) if !range.is_floating() => {
                            self.catalog.package(&reference.name, min)?.is_some()
                        }
                        _ => false,
                    };
                    seeds.push(Step {
                        reference: reference.clone(),
                        leads_on: true,
                        is_certain: is_free && !names.contains(&key(&reference.name)),
                    });
                }
            }
        }
        if is_complete {
            return Ok(true);
        }
        let needs_audit = |root: &usize| messages::has_audit(&self.spec.projects[*root]);
        let needs_audit = self.roots.iter().any(|it| needs_audit(it) == Ok(true));
        let state = Mutex::new((VecDeque::from(seeds), asked, 0_usize));
        let is_changed = Condvar::new();
        let work = || {
            loop {
                let Step {
                    reference,
                    leads_on,
                    is_certain,
                } = {
                    let mut state_now = state.lock().unwrap();
                    loop {
                        if let Some(next) = state_now.0.pop_front() {
                            state_now.2 += 1;
                            break next;
                        }
                        if state_now.2 == 0 {
                            is_changed.notify_all();
                            return;
                        }
                        state_now = is_changed.wait(state_now).unwrap();
                    }
                };
                let range = reference
                    .range
                    .as_ref()
                    .expect("filtered references have a range");
                let needs = match self.catalog.choose(&reference.name, range) {
                    Ok(Some(choice)) => {
                        if is_certain && matches!(choice.nuspec, Nuspecs::Remote(_)) {
                            self.network.begin(&reference.name, &choice.version);
                        }
                        // Рядом с распакованным пакетом лежит и всё, что ему понадобилось. Дальше него обход собрал бы описания
                        // сотен проигравших версий; если чего-то всё же нет, это скачает разрешение проекта.
                        if leads_on && matches!(choice.nuspec, Nuspecs::Remote(_)) {
                            self.catalog.needs(&choice)
                        } else {
                            Vec::new()
                        }
                    }
                    // Обход заглядывает и в версии, которые проиграют: ошибка повторится, если версия правда нужна.
                    Ok(None) | Err(_) => Vec::new(),
                };
                let mut state_now = state.lock().unwrap();
                state_now.2 -= 1;
                for need in needs {
                    let Some(range) = &need.range else {
                        continue;
                    };
                    let known = (key(&need.name), format!("{range} {:?}", range.float));
                    if need.kinds.has(Kinds::PACKAGE) && state_now.1.insert(known) {
                        state_now.0.push_back(Step {
                            reference: need,
                            leads_on: true,
                            is_certain: false,
                        });
                    }
                }
                is_changed.notify_all();
            }
        };
        std::thread::scope(|scope| {
            for _ in 0..WALKERS {
                scope.spawn(work);
            }
            // Список уязвимостей понадобится каждому проекту. Ошибка останется в памяти до того, кто его спросит.
            if needs_audit {
                scope.spawn(|| self.network.vulnerabilities().map(drop));
            }
        });
        Ok(false)
    }

    fn restore(
        &self,
        root: usize,
        is_forced: bool,
        locked: Option<&Locked>,
    ) -> Result<Output, String> {
        let project = &self.spec.projects[root];
        let closure = self.spec.closure(root);
        let files = Files::new(project);
        let hash = self.spec.hash(root, &closure);
        if !is_forced && let Some(output) = self.current(&files, project, &hash) {
            return Ok(output);
        }
        let mut log = Log::new(self.spec, root, &closure);
        messages::before(&mut log, self.network.sources(), self.network.has_mapping())?;
        messages::prunable(&mut log)?;
        let graphs = self.graphs(project, &closure, locked)?;
        messages::errors(&graphs, self.spec)?;
        log.use_graphs(&graphs);
        let lock = lockfile::path(project);
        // С файлом блокировки NuGet не жалуется, что нижней версии диапазона не нашлось.
        messages::unexpected(&mut log, &graphs, lock.is_some())?;
        let has_packages = |graph: &Graph| {
            graph
                .libraries()
                .any(|it| it.identity.kind == LibraryType::Package)
        };
        let mut downloads = project.frameworks.iter().map(|it| &it.downloads);
        if messages::has_audit(project)?
            && (graphs.iter().any(has_packages) || downloads.any(|it| !it.is_empty()))
            && let Some(known) = self.network.vulnerabilities()?
        {
            messages::audit(&mut log, &graphs, &known)?;
        }
        let flags: Vec<_> = graphs
            .iter()
            .map(|graph| {
                let section = project
                    .section(&graph.alias)
                    .expect("graph built from section");
                resolver::flags(graph, section)
            })
            .collect();
        let input = assets::Input {
            spec: self.spec,
            root,
            graphs: &graphs,
            flags: &flags,
            catalog: &self.catalog,
            selections: &self.selections,
        };
        let assets = assets::build(&input, &mut log)?;
        messages::downgrades(&mut log, &graphs)?;
        let folders: Vec<&str> = self
            .catalog
            .folders
            .iter()
            .map(|it| it.root.as_str())
            .collect();
        let (props, targets) = buildfiles::build(project, &assets, &folders);
        let mut expected = self.expected(&assets);
        for section in &project.frameworks {
            for (name, versions) in &section.downloads {
                for range in versions {
                    let version = range
                        .min
                        .as_ref()
                        .ok_or("PackageDownload without a version")?;
                    let local = self.catalog.package(name, version)?;
                    expected.push(
                        local
                            .ok_or_else(|| format!("{name} {version} is not downloaded"))?
                            .marker
                            .clone(),
                    );
                }
            }
        }
        let cache = assets::write_cache(&hash, &project.path, &expected, &log.messages);
        let mut output = vec![
            (files.assets, assets.write(&input, &log.messages).into()),
            (files.props, props.into()),
            (files.targets, targets.into()),
        ];
        if !project.skips_spec_file {
            output.push((files.spec, self.spec.write(root, &closure)));
        }
        match (lock, locked) {
            (Some(_), Some(locked)) => locked.check(&assets)?,
            (Some(path), None) => output.push((path, lockfile::write(project, &assets).into())),
            (None, _) => {}
        }
        // Последним: пока его нет, прошлое восстановление не считается удавшимся.
        output.push((files.cache, cache.into()));
        Ok(Output {
            files: output,
            messages: log.messages,
            expected,
            was_current: false,
        })
    }

    /// NuGet ищет в папках пакетов все библиотеки подряд, поэтому сюда попадает и пакет, одноимённый с проектом.
    fn expected(&self, assets: &assets::Assets) -> Vec<String> {
        let folders = &self.catalog.folders;
        let markers = assets.libraries.iter().filter_map(|library| match library {
            assets::Library::Package(local) => Some(local.marker.clone()),
            assets::Library::Project { identity, .. } => {
                let version = identity.version.as_ref()?;
                folders
                    .iter()
                    .find_map(|it| it.marker(&identity.name, version))
            }
        });
        markers.collect()
    }

    /// Графы без платформы, затем графы платформ: им нужны уже распакованные пакеты.
    fn graphs(
        &self,
        project: &Project,
        closure: &[usize],
        locked: Option<&Locked>,
    ) -> Result<Vec<Graph>, String> {
        let names = self.catalog.names(closure)?;
        let seen: Vec<Seen> = project.frameworks.iter().map(|_| Seen::default()).collect();
        let resolve = |at: usize, runtime: Option<&str>, graph: Option<Arc<RuntimeGraph>>| {
            let section: &Section = &project.frameworks[at];
            let request = Request {
                name: &project.name,
                version: &project.version,
                section,
                pins_transitive: project.is_central && project.pins_transitive,
                runtime,
                graph: graph.as_deref(),
            };
            let framework = &section.target.framework;
            let packages = locked.and_then(|it| it.packages(framework, runtime));
            let pins = packages.map(|packages| Pins {
                packages,
                seen: &seen[at],
            });
            let view = self.catalog.view(&names, section, pins.as_ref());
            let mut found = resolver::resolve(&request, &view)?;
            found.runtimes = graph;
            Ok::<_, String>(found)
        };
        let sections = &project.frameworks;
        let mut graphs = Vec::new();
        for at in 0..sections.len() {
            graphs.push(resolve(at, None, None)?);
        }
        let mut downloads = Vec::new();
        for (name, versions) in sections.iter().flat_map(|it| &it.downloads) {
            for range in versions {
                let version = range
                    .min
                    .clone()
                    .ok_or("PackageDownload without a version")?;
                downloads.push((Arc::from(name.as_str()), version));
            }
        }
        self.install(&graphs, downloads)?;
        let runtimes: BTreeSet<&Arc<str>> = project.runtimes.iter().collect();
        for (at, section) in sections.iter().enumerate() {
            for runtime in &runtimes {
                let runtimes = self.runtimes(section, &graphs[at])?;
                graphs.push(resolve(at, Some(runtime), Some(runtimes))?);
            }
        }
        if !runtimes.is_empty() {
            self.install(&graphs[sections.len()..], Vec::new())?;
        }
        Ok(graphs)
    }

    fn install(
        &self,
        graphs: &[Graph],
        mut wanted: Vec<(Arc<str>, Version)>,
    ) -> Result<(), String> {
        for library in graphs.iter().flat_map(Graph::libraries) {
            let identity = &library.identity;
            if identity.kind == LibraryType::Package
                && let Some(version) = &identity.version
            {
                wanted.push((identity.name.clone(), version.clone()));
            }
        }
        let mut missing: Vec<(Arc<str>, Version)> = Vec::new();
        for (name, version) in wanted {
            let is_known = missing
                .iter()
                .any(|(other, own)| *other == name && *own == version);
            if !is_known && self.catalog.package(&name, &version)?.is_none() {
                missing.push((name, version));
            }
        }
        if missing.is_empty() {
            return Ok(());
        }
        self.network.install(&missing, &self.catalog.folders[0])
    }

    fn runtimes(&self, section: &Section, graph: &Graph) -> Result<Arc<RuntimeGraph>, String> {
        let mut packages = Vec::new();
        for library in graph.libraries() {
            let identity = &library.identity;
            if let Some(version) = &identity.version
                && identity.kind == LibraryType::Package
                && let Some(local) = self.catalog.package(&identity.name, version)?
                && local.runtimes.is_some()
            {
                packages.push(local);
            }
        }
        let path = section.runtime_graph.clone().unwrap_or_default();
        let addresses = packages.iter().map(|it| Arc::as_ptr(it) as usize).collect();
        let known = (path, addresses);
        if let Some(graph) = self.runtimes.lock().unwrap().get(&known) {
            return Ok(graph.clone());
        }
        let mut merged = match std::fs::read(&known.0) {
            Ok(bytes) => read_runtimes(&bytes).map_err(|error| format!("{}: {error}", known.0))?,
            Err(_) => RuntimeGraph::default(),
        };
        for local in &packages {
            merged = merged.merge(
                local
                    .runtimes
                    .as_ref()
                    .expect("filtered to matching entries"),
            );
        }
        let merged = Arc::new(merged);
        let mut runtimes = self.runtimes.lock().unwrap();
        Ok(runtimes.entry(known).or_insert(merged).clone())
    }
}

/// Заменяет файл целиком: читатель видит либо старый, либо новый. Неизменившийся не трогает.
pub fn write(path: &Path, text: impl AsRef<[u8]>) -> Result<(), String> {
    write_pieces(path, &[text.as_ref()])
}

/// `project.assets.json`: NuGet сравнивает старый и новый по смыслу и оставляет старый, если версии только записаны иначе,
/// `6.1.2` и `[6.1.2, )`. Все остальные записи в файле уже приведены к одному виду, поэтому хватает сравнения по строкам.
pub fn write_assets(path: &Path, pieces: &[&[u8]]) -> Result<(), String> {
    let is_known = std::fs::read(path).is_ok_and(|old| {
        let new = pieces.concat();
        means_the_same(&old, &new) && !is_misread(&new)
    });
    if is_known {
        Ok(())
    } else {
        write_pieces(path, pieces)
    }
}

/// NuGet читает этот файл не таким, каким записал, поэтому равным новому не считает никогда и переписывает.
fn is_misread(text: &[u8]) -> bool {
    let Ok(text) = std::str::from_utf8(text) else {
        return true;
    };
    // `BuildTransitive` при чтении включает и `Build`.
    let is_other_flags = |line: &str| {
        let list = line.trim_end_matches([',', '\r']).trim_end_matches('"');
        let list = list.rsplit('"').next().unwrap_or_default();
        list.split(", ").any(|flag| flag == "BuildTransitive")
            && !list.split(", ").any(|flag| flag == "Build")
    };
    text.match_indices("BuildTransitive\"").any(|(at, found)| {
        let start = text[..at].rfind('\n').map_or(0, |it| it + 1);
        is_other_flags(&text[start..at + found.len()])
    })
}

fn lines(text: &[u8]) -> impl Iterator<Item = &[u8]> {
    let lines = text.split(|byte| *byte == b'\n');
    lines.map(|line| line.strip_suffix(b"\r").unwrap_or(line))
}

/// Делит файл на сообщения по порядку их текста и всё остальное: порядка сообщений в файле NuGet не сравнивает.
fn messages_apart(text: &[u8]) -> (Vec<&[u8]>, Vec<Vec<&[u8]>>) {
    let (mut others, mut messages) = (Vec::new(), Vec::<Vec<&[u8]>>::new());
    let mut is_inside = false;
    for line in lines(text) {
        match line {
            b"  \"logs\": [" => is_inside = true,
            // Запятая после раздела есть, только если он не последний.
            b"  ]" | b"  ]," if is_inside => is_inside = false,
            b"    {" if is_inside => messages.push(Vec::new()),
            b"    }" | b"    }," if is_inside => {}
            _ => match messages.last_mut() {
                Some(last) if is_inside => last.push(line),
                _ => others.push(line),
            },
        }
    }
    messages.sort_by_key(|lines| {
        let is_text = |line: &&&[u8]| line.starts_with(b"      \"message\": ");
        lines.iter().find(is_text).copied()
    });
    (others, messages)
}

fn means_the_same(old: &[u8], new: &[u8]) -> bool {
    if old == new {
        return true;
    }
    let range = |line: &[u8]| {
        let line = std::str::from_utf8(line).ok()?;
        let (name, value) = line.trim_end_matches([',', '\r']).split_once("\": \"")?;
        let range = Range::parse(value.strip_suffix('"')?)?;
        Some((name.to_string(), line.ends_with(','), range))
    };
    let is_same = |old: &[u8], new: &[u8]| {
        old == new || range(old).is_some_and(|old| range(new).is_some_and(|new| old == new))
    };
    // Почти всегда ответ даёт первая же другая строка, если она стоит до сообщений.
    let is_before =
        |(old, new): &(&[u8], &[u8])| *old != b"  \"logs\": [" && *new != b"  \"logs\": [";
    let mut pairs = lines(old).zip(lines(new)).take_while(is_before);
    if !pairs.all(|(old, new)| is_same(old, new)) {
        return false;
    }
    let ((old, old_messages), (new, new_messages)) = (messages_apart(old), messages_apart(new));
    old_messages == new_messages
        && old.len() == new.len()
        && old.iter().zip(&new).all(|(old, new)| is_same(old, new))
}

pub fn write_pieces(path: &Path, pieces: &[&[u8]]) -> Result<(), String> {
    let fail = |error: std::io::Error| format!("{}: {error}", path.display());
    // Описание графа никто не читает, а в большом решении их гигабайт, и дольше всего удалять старые. Обрыв на полуслове не страшен:
    // `project.nuget.cache` пишется последним, без него restore начнётся заново и сверит содержимое.
    if path.to_string_lossy().ends_with(".nuget.dgspec.json") && overwrite(path, pieces).is_ok() {
        return Ok(());
    }
    if is_same(path, pieces) {
        return Ok(());
    }
    let folder = path.parent().ok_or("file has no parent directory")?;
    let name = path.file_name().unwrap_or_default().to_string_lossy();
    let temporary = folder.join(format!(".{name}.{}.tmp", std::process::id()));
    let mut result = create(&temporary, pieces);
    if result.is_err() {
        std::fs::create_dir_all(folder).map_err(fail)?;
        result = create(&temporary, pieces);
    }
    result
        .and_then(|()| std::fs::rename(&temporary, path))
        .inspect_err(|_| {
            let _ = std::fs::remove_file(&temporary);
        })
        .map_err(fail)
}

#[cfg(test)]
mod tests {
    use super::means_the_same;

    #[test]
    fn a_graph_description_is_written_over_the_old_one() {
        let folder = std::env::temp_dir().join(format!("sfah-overwrite-{}", std::process::id()));
        std::fs::create_dir_all(&folder).unwrap();
        let path = folder.join("a.csproj.nuget.dgspec.json");
        let big = vec![b'x'; 200_000];
        for (first, second) in [("aa", "bb"), ("a", "bcd"), ("", ""), ("abc", "")] {
            for pieces in [
                [first.as_bytes(), &big, second.as_bytes()],
                [second.as_bytes(), first.as_bytes(), b""],
            ] {
                super::write_pieces(&path, &pieces).unwrap();
                assert_eq!(std::fs::read(&path).unwrap(), pieces.concat());
            }
        }
        // У файла с двумя именами меняется только своё имя.
        let other = folder.join("other");
        std::fs::write(&path, "old").unwrap();
        std::fs::hard_link(&path, &other).unwrap();
        super::write_pieces(&path, &[b"new"]).unwrap();
        assert_eq!(std::fs::read(&other).unwrap(), b"old");
        assert_eq!(std::fs::read(&path).unwrap(), b"new");
        std::fs::remove_dir_all(&folder).unwrap();
    }

    #[test]
    fn only_the_spelling_of_versions_may_differ() {
        let same = |old: &str, new: &str| means_the_same(old.as_bytes(), new.as_bytes());
        assert!(same("{\n\"A\": \"6.1.2\"\n}", "{\n\"A\": \"[6.1.2, )\"\n}"));
        assert!(!same("{\n\"A\": \"6.1.2\"\n}", "{\n\"A\": \"6.1.3\"\n}"));
        assert!(!same("{\n\"A\": \"6.1.2\"\n}", "{\n\"B\": \"6.1.2\"\n}"));
        assert!(!same("{\n\"A\": \"6.1.2\"\n}", "{\n\"A\": \"6.1.*\"\n}"));
        assert!(!same("{\n\"path\": \"a\"\n}", "{\n\"path\": \"b\"\n}"));
        assert!(!same("{\n}", "{\n}\n}"));
        let misread = |flags: &str| {
            super::is_misread(format!("{{\n  \"include\": \"{flags}\",\n}}").as_bytes())
        };
        assert!(misread("Runtime, BuildTransitive"));
        assert!(misread("BuildTransitive"));
        assert!(!misread("Runtime, Build, BuildTransitive"));
        assert!(!misread("Runtime, Compile"));
        let message = |text: &str, graph: &str| {
            format!("    {{\n      \"message\": \"{text}\",\n      \"graph\": \"{graph}\"\n    }}")
        };
        let logs = |all: &[String]| format!("{{\n  \"logs\": [\n{}\n  ]\n}}", all.join(",\n"));
        let (a, b) = (message("a", "net8.0"), message("b", "net472"));
        assert!(same(
            &logs(&[a.clone(), b.clone()]),
            &logs(&[b.clone(), a.clone()])
        ));
        assert!(!same(
            &logs(&[a.clone(), b.clone()]),
            &logs(&[a.clone(), message("b", "net8.0")])
        ));
        let pinned = |all: &[String], version: &str| {
            let text = logs(all).replace("\n  ]\n}", "\n  ],\n");
            format!("{text}  \"pinned\": {{\n    \"version\": \"{version}\"\n  }}\n}}")
        };
        let (one, two) = ([a.clone(), b.clone()], [b.clone(), a.clone()]);
        assert!(same(&pinned(&one, "1.0.0"), &pinned(&two, "1.0.0")));
        assert!(!same(&pinned(&one, "1.0.0"), &pinned(&two, "2.0.0")));
        assert!(!same(&logs(&[a.clone(), a.clone()]), &logs(&[a])));
    }
}
