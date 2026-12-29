//! `project.assets.json`: перенос `LockFileBuilder` и `LockFileFormat`.

use super::catalog::Catalog;
use super::content::{self, Item, Package, Purpose, Selection};
use super::framework::Target;
use super::json::{Dialect, Writer};
use super::library::{Dependency, Flags, Identity, Kinds};
use super::messages::{Log, Message};
use super::resolver::{Found, Graph};
use super::runtimes::RuntimeGraph;
use super::spec::{Project, Section, Spec, Style};
use super::store::{Local, relative_path};
use super::text::{cmp_ordinal, eq_ignore_case, key};
use super::version::Range;
use std::collections::HashMap;
use std::sync::{Arc, Mutex};

/// Одна библиотека в разделе `targets`.
#[derive(Debug)]
pub struct Entry {
    pub identity: Identity,
    pub local: Option<Arc<Local>>,
    /// Файл проекта, если это проект.
    pub path: Option<String>,
    pub selection: Selection,
    /// Готовый JSON: соседние проекты берут те же библиотеки с теми же файлами.
    text: String,
    /// Держит адреса живыми, пока по ним ищут в памяти.
    _sources: (Option<Arc<RuntimeGraph>>, Arc<[Dependency]>),
}

impl Entry {
    /// Зависимости библиотеки с полными диапазонами.
    pub fn dependencies(&self) -> &[Dependency] {
        &self._sources.1
    }

    pub fn is_same(&self, other: &Self) -> bool {
        self.text == other.text
    }
}

pub struct TargetEntry<'g> {
    pub graph: &'g Graph,
    pub libraries: Vec<Arc<Entry>>,
}

pub enum Library {
    Package(Arc<Local>),
    Project { identity: Identity, path: String },
}

impl Library {
    pub fn name(&self) -> &str {
        match self {
            Self::Package(local) => &local.id,
            Self::Project { identity, .. } => &identity.name,
        }
    }
}

type Known = (
    usize,
    Arc<str>,
    Option<Arc<str>>,
    usize,
    u8,
    Option<Arc<str>>,
    bool,
    usize,
);

/// Память о выбранных файлах, общая для всех проектов решения.
#[derive(Default)]
pub struct Selections {
    entries: Mutex<HashMap<Known, Arc<Entry>>>,
    libraries: Mutex<HashMap<usize, Text>>,
}

/// Готовый JSON пакета; сам пакет держится, чтобы его адрес не достался другому.
type Text = (Arc<Local>, Arc<str>);

pub struct Assets<'g> {
    pub targets: Vec<TargetEntry<'g>>,
    pub libraries: Vec<Library>,
    central: Vec<(String, Vec<Central>)>,
}

struct Central {
    name: Arc<str>,
    range: Range,
    include: Flags,
    suppress_parent: Flags,
}

pub struct Input<'a, 'g> {
    pub spec: &'a Spec,
    pub root: usize,
    pub graphs: &'g [Graph],
    /// Части библиотек, которые доходят до проекта, по графам.
    pub flags: &'a [HashMap<String, Flags>],
    pub catalog: &'a Catalog<'a>,
    pub selections: &'a Selections,
}

fn package(input: &Input, library: &Found) -> Result<Arc<Local>, String> {
    let identity = &library.identity;
    let version = identity.version.as_ref().ok_or("package has no version")?;
    input
        .catalog
        .package(&identity.name, version)?
        .ok_or_else(|| format!("{} {version} is not unpacked", identity.name))
}

pub fn build<'g>(input: &Input<'_, 'g>, log: &mut Log) -> Result<Assets<'g>, String> {
    let project = &input.spec.projects[input.root];
    let is_own = |identity: &Identity| eq_ignore_case(&identity.name, &project.name);
    let mut found: Vec<&Arc<Found>> = input.graphs.iter().flat_map(Graph::libraries).collect();
    found.retain(|library| !is_own(&library.identity));
    found.sort_by(|a, b| a.identity.cmp(&b.identity));
    found.dedup_by(|a, b| a.identity == b.identity);
    let mut libraries = Vec::with_capacity(found.len());
    for library in &found {
        let Some(at) = library.project else {
            libraries.push(Library::Package(package(input, library)?));
            continue;
        };
        // Пакет и проект с одним именем и версией: остаётся проект.
        let is_same = |other: &Identity| {
            other.name == library.identity.name && other.version == library.identity.version
        };
        if found
            .iter()
            .any(|other| other.project.is_none() && is_same(&other.identity))
        {
            return Err(format!(
                "{}: both a package and a project",
                library.identity.name
            ));
        }
        libraries.push(Library::Project {
            identity: library.identity.clone(),
            path: relative_path(&project.path, &input.spec.projects[at].path),
        });
    }
    let mut order: Vec<usize> = (0..input.graphs.len()).collect();
    order.sort_by_cached_key(|at| {
        let graph = &input.graphs[*at];
        (
            Utf16(graph.target.framework.to_string()),
            graph.runtime.as_deref().map(|it| Utf16(it.to_string())),
        )
    });
    let mut targets = Vec::with_capacity(order.len());
    let mut warned: Vec<Identity> = Vec::new();
    for at in order {
        targets.push(target(input, at, log, &mut warned)?);
    }
    let mut central = Vec::new();
    if project.is_central && project.pins_transitive {
        for (graph, flags) in input.graphs.iter().zip(input.flags) {
            if graph.runtime.is_none() {
                let section = project
                    .section(&graph.alias)
                    .expect("graph built from section");
                let entries = central_transitive(graph, section, flags)?;
                if !entries.is_empty() {
                    central.push((graph.target.framework.to_string(), entries));
                }
            }
        }
    }
    Ok(Assets {
        targets,
        libraries,
        central,
    })
}

/// Строка, которая сравнивается как в .NET: по единицам UTF-16.
#[derive(PartialEq, Eq)]
struct Utf16(String);

impl PartialOrd for Utf16 {
    fn partial_cmp(&self, other: &Self) -> Option<std::cmp::Ordering> {
        Some(self.cmp(other))
    }
}

impl Ord for Utf16 {
    fn cmp(&self, other: &Self) -> std::cmp::Ordering {
        cmp_ordinal(&self.0, &other.0)
    }
}

fn target<'g>(
    input: &Input<'_, 'g>,
    at: usize,
    log: &mut Log,
    warned: &mut Vec<Identity>,
) -> Result<TargetEntry<'g>, String> {
    let project = &input.spec.projects[input.root];
    let graph = &input.graphs[at];
    let flags = &input.flags[at];
    let section = project
        .section(&graph.alias)
        .expect("graph built from section");
    let framework = &graph.target.framework;
    let checks_android = project.has_level(11, 0, 100)
        && framework.is_core_app()
        && framework.version[0] >= 11
        && eq_ignore_case(&framework.platform, "android");
    let mut found: Vec<&Arc<Found>> = graph.libraries().collect();
    found.sort_by(|a, b| a.identity.cmp(&b.identity));
    let mut libraries = Vec::with_capacity(found.len());
    let framework_name = framework_key(&graph.target);
    // Имена закрытых сборок для NU1203.
    let mut compiled: Vec<(String, Arc<str>)> = Vec::new();
    let mut runnable: Vec<String> = Vec::new();
    for library in found {
        let identity = &library.identity;
        if eq_ignore_case(&identity.name, &project.name) {
            continue;
        }
        let known = flags.get(&key(&identity.name)).copied();
        let includes = known.unwrap_or(Flags::ALL.without(Flags::CONTENT_FILES));
        if let Some(other) = library.project {
            let other = &input.spec.projects[other];
            libraries.push(project_entry(library, other, graph, includes));
            continue;
        }
        let local = package(input, library)?;
        let own = section
            .dependencies
            .iter()
            .find(|it| it.is_named(&identity.name));
        let purpose = Purpose {
            framework,
            fallback: &graph.target.fallback,
            runtime: graph.runtime.as_deref(),
            graph: graph.runtimes.as_deref(),
            includes,
            aliases: own.and_then(|own| own.aliases.as_deref()),
            with_analyzers: project.enables_analyzers,
        };
        let entry = package_entry(
            input.selections,
            &local,
            library,
            graph,
            &purpose,
            &framework_name,
        )?;
        let selection = &entry.selection;
        if section.warns && selection.used_fallback && !warned.contains(identity) {
            let fallback: Vec<String> = graph
                .target
                .fallback
                .iter()
                .map(ToString::to_string)
                .collect();
            let version = identity.version.as_ref().expect("package has a version");
            let text = format!(
                "Package '{} {version}' was restored using '{}' instead of the project target framework '{framework}'. This package may not be fully compatible with your project.",
                identity.name,
                fallback.join(", ")
            );
            log.add(Message::about(
                "NU1701",
                text,
                &identity.name,
                vec![graph.name()],
            ))?;
            warned.push(identity.clone());
        }
        let is_android = |framework: &Option<super::framework::Framework>, items: &[Item]| {
            let is_old = framework
                .as_ref()
                .is_some_and(|it| eq_ignore_case(&it.name, "MonoAndroid"));
            is_old && items.iter().any(|item| !item.is_empty_folder())
        };
        if checks_android
            && (is_android(&selection.compile_framework, &selection.compile)
                || is_android(&selection.runtime_framework, &selection.runtime))
        {
            let version = identity.version.as_ref().expect("package has a version");
            let text = format!(
                "Package '{}' {version} uses the deprecated MonoAndroid framework instead of 'net6.0-android' or later. Consider upgrading to a newer version of this package or contacting the package author.",
                identity.name
            );
            log.add(Message::about(
                "NU1703",
                text,
                &identity.name,
                vec![graph.name()],
            ))?;
        }
        let checked = known.unwrap_or(Flags::ALL);
        if checked.and(Flags::COMPILE.with(Flags::RUNTIME)) != Flags::NONE {
            if !selection.is_compatible() && local.has_assemblies() {
                return Err(format!(
                    "NU1202, {}: {} is incompatible",
                    graph.name(),
                    local.relative
                ));
            }
            for (code, kind) in [("NU1213", "DotnetPlatform"), ("NU1212", "DotnetTool")] {
                if local.nuspec.has_type(kind) {
                    let name = graph.name();
                    return Err(format!("{code}, {name}: {} — {kind}", identity.name));
                }
            }
            if project.validates_runtime && graph.runtime.is_some() && checked.has(Flags::RUNTIME) {
                implementations(selection, &identity.name, &mut compiled, &mut runnable);
            }
        }
        libraries.push(entry);
    }
    if let Some((name, library)) = compiled.first() {
        return Err(format!(
            "NU1203, {}: {library} does not provide an implementation for {name}",
            graph.name()
        ));
    }
    Ok(TargetEntry { graph, libraries })
}

fn implementations(
    selection: &Selection,
    library: &Arc<str>,
    compiled: &mut Vec<(String, Arc<str>)>,
    runnable: &mut Vec<String>,
) {
    let names = |items: &[Item]| -> Vec<String> {
        let names = items.iter().filter_map(|item| {
            let name = key(item.file_name());
            name.strip_suffix(&key(".dll")).map(str::to_string)
        });
        names.collect()
    };
    for name in names(&selection.compile) {
        if !compiled.iter().any(|(other, _)| *other == name) && !runnable.contains(&name) {
            compiled.push((name, library.clone()));
        }
    }
    for name in names(&selection.runtime) {
        let native = name.strip_suffix(&key(".ni")).map(str::to_string);
        for name in native.into_iter().chain([name]) {
            compiled.retain(|(other, _)| *other != name);
            runnable.push(name);
        }
    }
}

/// Фреймворк графа вместе с запасными: ключ выбора файлов.
fn framework_key(target: &Target) -> Arc<str> {
    let mut text = target.framework.full_name();
    for fallback in &target.fallback {
        text.push(';');
        text.push_str(&fallback.full_name());
        text.push_str(&fallback.platform_name());
    }
    text.push('|');
    text.push_str(&target.framework.platform_name());
    Arc::from(text)
}

fn package_entry(
    selections: &Selections,
    local: &Arc<Local>,
    library: &Found,
    graph: &Graph,
    purpose: &Purpose,
    framework: &Arc<str>,
) -> Result<Arc<Entry>, String> {
    let address = graph
        .runtimes
        .as_ref()
        .map_or(0, |it| Arc::as_ptr(it) as usize);
    let known: Known = (
        Arc::as_ptr(local) as usize,
        framework.clone(),
        graph.runtime.clone(),
        address,
        purpose.includes.0,
        purpose.aliases.map(Arc::from),
        purpose.with_analyzers,
        Arc::as_ptr(&library.dependencies) as *const u8 as usize,
    );
    if let Some(entry) = selections.entries.lock().unwrap().get(&known) {
        return Ok(entry.clone());
    }
    let package = Package {
        id: &local.id,
        files: &local.files,
        contents: &local.contents,
        nuspec: &local.nuspec,
    };
    let selection = content::select(&package, purpose, &library.dependencies)?;
    let entry = Arc::new(Entry {
        text: write_entry(&library.identity, "package", &selection),
        identity: library.identity.clone(),
        local: Some(local.clone()),
        path: None,
        selection,
        _sources: (graph.runtimes.clone(), library.dependencies.clone()),
    });
    let mut entries = selections.entries.lock().unwrap();
    entries.insert(known, entry.clone());
    Ok(entry)
}

fn project_entry(library: &Found, project: &Project, graph: &Graph, includes: Flags) -> Arc<Entry> {
    let mut selection = Selection::default();
    let is_dependency = |it: &&Dependency| {
        it.reference.kinds.0 & Kinds::PACKAGE_OR_PROJECT.0 != 0 && it.suppress_parent != Flags::ALL
    };
    for dependency in library.dependencies.iter().filter(is_dependency) {
        let range = dependency
            .reference
            .range
            .clone()
            .unwrap_or_else(Range::all);
        let is_loose =
            range == Range::all() && dependency.reference.kinds == Kinds::EXTERNAL_PROJECT;
        let text = if is_loose {
            "1.0.0".to_string()
        } else {
            range.legacy_short()
        };
        selection
            .dependencies
            .push((dependency.reference.name.clone(), text));
    }
    let folder = &project.path[..project
        .path
        .rfind(std::path::is_separator)
        .map_or(0, |at| at + 1)];
    let files: Vec<(String, String)> = project
        .files
        .iter()
        .map(|(path, target)| (path.clone(), relative_path(folder, target)))
        .collect();
    (selection.compile, selection.runtime) = content::select_project(
        &project.name,
        &files,
        &graph.target.framework,
        graph.runtime.as_deref(),
        graph.runtimes.as_deref(),
    );
    if project.style == Style::PackageReference
        && let Some(section) = project.nearest_section(&graph.target, &graph.alias)
    {
        selection.framework = Some(section.target.framework.full_name());
        for dependency in &section.dependencies {
            let names = &mut selection.framework_assemblies;
            if dependency.reference.kinds == Kinds::REFERENCE
                && !names.iter().any(|other| dependency.is_named(other))
            {
                names.push(dependency.name().to_string());
            }
        }
        for (name, is_private) in &section.framework_references {
            if !is_private {
                selection.framework_references.push(name.clone());
            }
        }
    }
    content::exclude(&mut selection, includes);
    Arc::new(Entry {
        text: write_entry(&library.identity, "project", &selection),
        identity: library.identity.clone(),
        local: None,
        path: Some(project.path.clone()),
        selection,
        _sources: (None, library.dependencies.clone()),
    })
}

/// Закреплённые транзитивные пакеты (`centralTransitiveDependencyGroups`).
fn central_transitive(
    graph: &Graph,
    section: &Section,
    flags: &HashMap<String, Flags>,
) -> Result<Vec<Central>, String> {
    let root = &graph.nodes[0].library;
    let mut entries = Vec::new();
    for (at, node) in graph.nodes.iter().enumerate() {
        let name = &node.library.identity.name;
        let Some((name, range)) = section
            .central
            .iter()
            .find(|(other, _)| node.is_central_transitive && eq_ignore_case(other, name))
        else {
            continue;
        };
        let mut suppress_parent = Flags::ALL;
        let mut visited = vec![false; graph.nodes.len()];
        let mut queue = vec![at];
        while let Some(at) = queue.pop() {
            if std::mem::replace(&mut visited[at], true) {
                continue;
            }
            let node = &graph.nodes[at];
            if node.is_central_transitive {
                queue.extend(&node.parents);
            } else if node.outer == Some(0) {
                let own = &node.library.identity.name;
                let dependency = root.dependencies.iter().find(|it| it.is_named(own));
                let dependency =
                    dependency.ok_or_else(|| format!("{own}: missing project reference"))?;
                suppress_parent = suppress_parent.and(dependency.suppress_parent);
            } else if let Some(outer) = node.outer {
                queue.push(outer);
            }
        }
        if suppress_parent == Flags::ALL {
            continue;
        }
        entries.push(Central {
            name: name.clone(),
            range: range.clone(),
            include: *flags
                .get(&key(name))
                .ok_or_else(|| format!("NU1000: {name}"))?,
            suppress_parent,
        });
    }
    entries.sort_by(|a, b| cmp_ordinal(&a.name, &b.name));
    Ok(entries)
}

// ---- Запись ----

/// Писатель, который уже стоит внутри раздела на глубине `depth`: его текст вставляется в файл как есть.
fn fragment(depth: usize) -> Writer {
    Writer::inside(Dialect::Newtonsoft, depth)
}

fn items(writer: &mut Writer, name: &str, items: &[Item]) {
    if items.is_empty() {
        return;
    }
    let mut ordered: Vec<&Item> = items.iter().collect();
    ordered.sort_by(|a, b| cmp_ordinal(&a.path, &b.path));
    writer.object(name, |writer| {
        for item in ordered {
            let mut properties: Vec<_> = item.properties.iter().collect();
            properties.sort_by(|(a, _), (b, _)| cmp_ordinal(a, b));
            writer.object(&item.path, |writer| {
                for (name, value) in properties {
                    if eq_ignore_case(value, "True") {
                        writer.flag(name, true);
                    } else if eq_ignore_case(value, "False") {
                        writer.flag(name, false);
                    } else {
                        writer.property(name, value);
                    }
                }
            });
        }
    });
}

fn names(writer: &mut Writer, name: &str, names: &[String]) {
    if !names.is_empty() {
        let mut ordered: Vec<&String> = names.iter().collect();
        ordered.sort_by(|a, b| cmp_ordinal(a, b));
        writer.list(name, ordered);
    }
}

fn title(identity: &Identity) -> String {
    let version = identity.version.as_ref().map(ToString::to_string);
    format!("{}/{}", identity.name, version.unwrap_or_default())
}

fn write_entry(identity: &Identity, kind: &str, selection: &Selection) -> String {
    let mut writer = fragment(3);
    writer.object(&title(identity), |writer| {
        writer.property("type", kind);
        if let Some(framework) = &selection.framework {
            writer.property("framework", framework);
        }
        if !selection.dependencies.is_empty() {
            let mut ordered: Vec<_> = selection.dependencies.iter().collect();
            ordered.sort_by(|(a, _), (b, _)| cmp_ordinal(a, b));
            writer.object("dependencies", |writer| {
                for (name, range) in ordered {
                    writer.property(name, range);
                }
            });
        }
        names(
            writer,
            "frameworkAssemblies",
            &selection.framework_assemblies,
        );
        items(writer, "compile", &selection.compile);
        items(writer, "analyzers", &selection.analyzers);
        items(writer, "runtime", &selection.runtime);
        names(
            writer,
            "frameworkReferences",
            &selection.framework_references,
        );
        items(writer, "resource", &selection.resource);
        items(writer, "native", &selection.native);
        items(writer, "contentFiles", &selection.content_files);
        items(writer, "build", &selection.build);
        items(
            writer,
            "buildMultiTargeting",
            &selection.build_multi_targeting,
        );
        items(writer, "runtimeTargets", &selection.runtime_targets);
        items(writer, "embed", &selection.embed);
    });
    writer.out
}

fn write_library(library: &Library, selections: &Selections) -> Arc<str> {
    let local = match library {
        Library::Package(local) => local,
        Library::Project { identity, path } => {
            let mut writer = fragment(2);
            writer.object(&title(identity), |writer| {
                writer.property("type", "project");
                writer.property("path", path);
                writer.property("msbuildProject", path);
            });
            return writer.out.into();
        }
    };
    let address = Arc::as_ptr(local) as usize;
    if let Some((_, text)) = selections.libraries.lock().unwrap().get(&address) {
        return text.clone();
    }
    let mut writer = fragment(2);
    writer.object(&format!("{}/{}", local.id, local.version), |writer| {
        writer.property("sha512", &local.sha512);
        writer.property("type", "package");
        writer.property("path", &local.relative);
        if local.has_tools() {
            writer.flag("hasTools", true);
        }
        writer.list("files", &local.files);
    });
    let text: Arc<str> = writer.out.into();
    let mut libraries = selections.libraries.lock().unwrap();
    libraries.insert(address, (local.clone(), text.clone()));
    text
}

/// Прямые зависимости проекта по фреймворкам (`projectFileDependencyGroups`).
fn dependency_groups(project: &Project, graphs: &[Graph]) -> Vec<(String, Vec<String>)> {
    let mut sections: Vec<&Section> = project.frameworks.iter().collect();
    sections.sort_by(|a, b| cmp_ordinal(&a.alias, &b.alias));
    let mut groups = Vec::new();
    for section in sections {
        let mut dependencies: Vec<&Dependency> = Vec::new();
        let graph = graphs
            .iter()
            .find(|graph| graph.runtime.is_none() && graph.alias == section.alias);
        let projects = graph.into_iter().flat_map(|graph| {
            let own = graph.nodes[0].library.dependencies.iter();
            own.filter(|it| it.reference.kinds == Kinds::EXTERNAL_PROJECT)
        });
        for dependency in section.dependencies.iter().chain(projects) {
            if !dependencies
                .iter()
                .any(|other| other.is_named(dependency.name()))
            {
                dependencies.push(dependency);
            }
        }
        let texts = dependencies.iter().map(|it| {
            let range = it.reference.range.as_ref();
            format!(
                "{}{}",
                it.name(),
                range.map(Range::group_text).unwrap_or_default()
            )
        });
        let mut texts: Vec<String> = texts.collect();
        texts.sort_by(|a, b| cmp_ordinal(a, b));
        let name = if project.is_aliased() {
            section.alias.to_string()
        } else {
            section.target.framework.to_string()
        };
        groups.push((name, texts));
    }
    groups
}

impl Assets<'_> {
    pub fn write(&self, input: &Input, log: &[Message]) -> String {
        let project = &input.spec.projects[input.root];
        let mut writer = Writer::pretty(Dialect::Newtonsoft);
        writer.open('{');
        writer.number("version", if project.is_aliased() { 4 } else { 3 });
        writer.object("targets", |writer| {
            for target in &self.targets {
                let name = if project.is_aliased() {
                    target.graph.name()
                } else {
                    let framework = &target.graph.target.framework;
                    match &target.graph.runtime {
                        Some(runtime) => format!("{framework}/{runtime}"),
                        None => framework.to_string(),
                    }
                };
                writer.object(&name, |writer| {
                    for library in &target.libraries {
                        writer.fragment(&library.text);
                    }
                });
            }
        });
        writer.object("libraries", |writer| {
            for library in &self.libraries {
                writer.fragment(&write_library(library, input.selections));
            }
        });
        writer.object("projectFileDependencyGroups", |writer| {
            for (name, dependencies) in dependency_groups(project, input.graphs) {
                writer.list(&name, dependencies);
            }
        });
        writer.object("packageFolders", |writer| {
            for folder in &input.catalog.folders {
                writer.object(&folder.root, |_| {});
            }
        });
        writer.name("project");
        project.write(&mut writer);
        if !log.is_empty() {
            writer.name("logs");
            writer.open('[');
            log.iter()
                .for_each(|message| message.write_assets(&mut writer));
            writer.close(']');
        }
        if !self.central.is_empty() {
            let mut groups: Vec<_> = self.central.iter().collect();
            groups.sort_by(|(a, _), (b, _)| super::text::cmp_culture(a, b));
            writer.object("centralTransitiveDependencyGroups", |writer| {
                for (framework, entries) in groups {
                    writer.object(framework, |writer| {
                        entries.iter().for_each(|entry| entry.write(writer));
                    });
                }
            });
        }
        writer.close('}');
        writer.out
    }
}

impl Central {
    fn write(&self, writer: &mut Writer) {
        writer.object(&self.name, |writer| {
            if self.include != Flags::ALL {
                writer.property("include", &self.include.to_string());
            }
            if self.suppress_parent != Flags::DEFAULT_SUPPRESS {
                writer.property("suppressParent", &self.suppress_parent.to_string());
            }
            writer.property("version", &self.range.to_string());
        });
    }
}

/// `project.nuget.cache`.
pub fn write_cache(hash: &str, project: &str, expected: &[String], log: &[Message]) -> String {
    let mut writer = Writer::pretty(Dialect::SystemText);
    writer.open('{');
    writer.number("version", 2);
    writer.property("dgSpecHash", hash);
    writer.flag("success", !log.iter().any(|it| it.is_error));
    writer.property("projectFilePath", project);
    writer.list("expectedPackageFiles", expected);
    writer.name("logs");
    writer.open('[');
    log.iter()
        .for_each(|message| message.write_cache(&mut writer, project));
    writer.close(']');
    writer.close('}');
    writer.out
}
