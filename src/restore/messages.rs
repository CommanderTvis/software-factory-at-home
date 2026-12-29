//! Предупреждения NuGet: какие возникают на удачном пути, какие заглушены, а какие проект считает ошибками.
//!
//! Любая ошибка — повод отдать восстановление `dotnet restore`, поэтому здесь только предупреждения.

use super::json::{Value, Writer};
use super::library::{Dependency, Identity, Kinds, LibraryType};
use super::resolver::{Downgrade, Graph};
use super::spec::{Project, Section, Spec};
use super::text::{
    cmp_culture, cmp_ignore_case, cmp_ordinal, eq_ignore_case, key, starts_with_ignore_case,
};
use super::transitive;
use super::version::{Range, Version};
use std::collections::{BTreeSet, HashMap, HashSet};
use std::sync::Arc;

/// Предупреждения, которые движок умеет выдавать.
const KNOWN: [&str; 17] = [
    "NU1507", "NU1510", "NU1511", "NU1601", "NU1602", "NU1603", "NU1604", "NU1605", "NU1608",
    "NU1701", "NU1703", "NU1803", "NU1900", "NU1901", "NU1902", "NU1903", "NU1904",
];

#[derive(Clone, Debug, PartialEq)]
pub struct Message {
    pub code: &'static str,
    /// Предупреждение, которое проект считает ошибкой: файлы пишутся, но восстановление не удалось.
    pub is_error: bool,
    pub text: String,
    pub library: Option<String>,
    pub graphs: Vec<String>,
}

impl Message {
    pub fn new(code: &'static str, text: String) -> Self {
        Self {
            code,
            is_error: false,
            text,
            library: None,
            graphs: Vec::new(),
        }
    }

    pub fn about(code: &'static str, text: String, library: &str, graphs: Vec<String>) -> Self {
        Self {
            code,
            is_error: false,
            text,
            library: Some(library.to_string()),
            graphs,
        }
    }

    /// Запись из `project.nuget.cache`, чтобы показать её снова.
    pub fn read(json: &Value) -> Option<Self> {
        let code = KNOWN.iter().find(|code| **code == json.text("code"))?;
        Some(Self {
            code,
            is_error: json.text("level") == "Error",
            text: json.text("message").to_string(),
            library: Some(json.text("libraryId").to_string()).filter(|text| !text.is_empty()),
            graphs: json.texts("targetGraphs").map(str::to_string).collect(),
        })
    }

    fn level(&self) -> &'static str {
        if self.is_error { "Error" } else { "Warning" }
    }

    /// Запись в разделе `logs` файла `project.assets.json`.
    pub fn write_assets(&self, writer: &mut Writer) {
        writer.open('{');
        writer.property("code", self.code);
        writer.property("level", self.level());
        if !self.is_error {
            writer.number("warningLevel", 1);
        }
        writer.property("message", &self.text);
        if let Some(library) = &self.library {
            writer.property("libraryId", library);
        }
        if !self.graphs.is_empty() {
            writer.list("targetGraphs", &self.graphs);
        }
        writer.close('}');
    }

    /// Та же запись в `project.nuget.cache`: её пишет другой сериализатор и в другом порядке.
    pub fn write_cache(&self, writer: &mut Writer, project: &str) {
        writer.open('{');
        writer.property("code", self.code);
        writer.property("level", self.level());
        writer.property("message", &self.text);
        writer.property("projectPath", project);
        if !self.is_error {
            writer.number("warningLevel", 1);
        }
        writer.property("filePath", project);
        if let Some(library) = &self.library {
            writer.property("libraryId", library);
        }
        writer.list("targetGraphs", &self.graphs);
        writer.close('}');
    }
}

/// Одинаковые сообщения разных графов сливаются в одно (`MergeOnTargetGraph`).
fn merge(messages: Vec<Message>) -> Vec<Message> {
    let mut merged: Vec<Message> = Vec::new();
    for message in messages {
        let same = merged
            .iter_mut()
            .find(|other| other.code == message.code && other.text == message.text);
        match same {
            Some(other) => {
                other.graphs.extend(message.graphs);
                other.graphs.sort_by(|a, b| cmp_ordinal(a, b));
                other.graphs.dedup();
            }
            None => merged.push(message),
        }
    }
    merged
}

/// Собирает предупреждения одного проекта с учётом его `NoWarn` и `WarningsAsErrors`.
pub struct Log<'a> {
    spec: &'a Spec,
    root: usize,
    closure: &'a [usize],
    pub messages: Vec<Message>,
    /// Графы, когда они уже построены: по ним видно, через какие проекты пришёл пакет.
    graphs: &'a [Graph],
    muted: Option<Muted<'a>>,
}

/// Для каждого имени фреймворка — коды, заглушённые для пакетов проектами по пути к ним.
type Muted<'a> = Vec<(&'a str, HashMap<String, BTreeSet<&'a str>>)>;

impl<'a> Log<'a> {
    pub fn new(spec: &'a Spec, root: usize, closure: &'a [usize]) -> Self {
        Self {
            spec,
            root,
            closure,
            messages: Vec::new(),
            graphs: &[],
            muted: None,
        }
    }

    /// С этого места учитывается и `NoWarn` проектов, на которые ссылается корень (`ApplyRestoreOutput`).
    pub fn use_graphs(&mut self, graphs: &'a [Graph]) {
        self.graphs = graphs;
    }

    /// Заглушили ли предупреждение проекты, через которые пришёл пакет.
    fn mute(&mut self, message: &mut Message, library: &str) -> bool {
        let is_possible = self.closure.iter().any(|at| {
            let other = &self.spec.projects[*at];
            let mut dependencies = other.frameworks.iter().flat_map(|it| &it.dependencies);
            *at != self.root
                && (other.warnings.no_warn.contains(message.code)
                    || dependencies.any(|it| it.no_warn.iter().any(|code| code == message.code)))
        });
        if !is_possible || self.graphs.is_empty() {
            return false;
        }
        let (spec, root, graphs) = (self.spec, self.root, self.graphs);
        let muted = self.muted.get_or_insert_with(|| {
            let main = graphs.iter().filter(|it| it.runtime.is_none());
            main.map(|it| (&*it.alias, transitive::muted(spec, root, it)))
                .collect()
        });
        let library = key(library);
        let is_muted = |codes: &HashMap<String, BTreeSet<&str>>| {
            codes
                .get(&library)
                .is_some_and(|codes| codes.contains(message.code))
        };
        if message.graphs.is_empty() {
            return !muted.is_empty() && muted.iter().all(|(_, codes)| is_muted(codes));
        }
        let mut kept = message.graphs.clone();
        kept.retain(|graph| {
            let alias = graph.split('/').next().unwrap_or(graph);
            !muted
                .iter()
                .any(|(other, codes)| eq_ignore_case(other, alias) && is_muted(codes))
        });
        message.graphs = kept;
        message.graphs.is_empty()
    }

    fn project(&self) -> &'a Project {
        &self.spec.projects[self.root]
    }

    fn has_package_no_warn(&self, message: &Message, library: &str, alias: &str) -> bool {
        let section = self.project().section(alias);
        section.is_some_and(|section| {
            section.dependencies.iter().any(|it| {
                it.is_named(library) && it.no_warn.iter().any(|code| code == message.code)
            })
        })
    }

    /// Ошибка значит, что штатный restore здесь не удался бы или решил бы по-своему.
    pub fn add(&mut self, mut message: Message) -> Result<(), String> {
        let project = self.project();
        if project.warnings.no_warn.contains(message.code) {
            return Ok(());
        }
        if let Some(library) = message.library.clone() {
            if message.graphs.is_empty() {
                let mut sections = project.frameworks.iter();
                if !project.frameworks.is_empty()
                    && sections.all(|it| self.has_package_no_warn(&message, &library, &it.alias))
                {
                    return Ok(());
                }
            } else {
                let kept = message.graphs.iter().filter(|graph| {
                    let alias = graph.split('/').next().unwrap_or(graph);
                    !self.has_package_no_warn(&message, &library, alias)
                });
                message.graphs = kept.cloned().collect();
                if message.graphs.is_empty() {
                    return Ok(());
                }
            }
            if self.mute(&mut message, &library) {
                return Ok(());
            }
        }
        let warnings = &project.warnings;
        if warnings.as_errors.contains(message.code)
            || (warnings.all_as_errors && !warnings.not_as_errors.contains(message.code))
        {
            // До разрешения такая ошибка его отменяет, и файлы получаются другими.
            if self.graphs.is_empty() {
                return Err(format!(
                    "{} is treated as an error: {}",
                    message.code, message.text
                ));
            }
            message.is_error = true;
            message.text = format!("Warning As Error: {}", message.text);
        }
        self.messages.push(message);
        Ok(())
    }

    fn add_all(&mut self, messages: Vec<Message>) -> Result<(), String> {
        messages.into_iter().try_for_each(|it| self.add(it))
    }
}

/// Проверки до разрешения (`BeforeGraphResolutionValidations`). Ошибка — причина отдать проект штатному restore.
pub fn before(log: &mut Log, sources: &[String], has_mapping: bool) -> Result<(), String> {
    let project = log.project();
    let is_http = |url: &str| {
        starts_with_ignore_case(url, "http://") || starts_with_ignore_case(url, "https://")
    };
    if project.is_central {
        let named = sources
            .iter()
            .zip(&project.sources)
            .filter(|(_, url)| is_http(url));
        let sources: Vec<&str> = named.map(|(name, _)| name.as_str()).collect();
        let count = sources.len();
        if !has_mapping && count > 1 {
            let text = format!(
                "There are {} package sources defined in your configuration. When using central package management, map your package sources with package source mapping (https://aka.ms/nuget-package-source-mapping) or specify a single package source. The following sources are defined: {}",
                count,
                sources.join(", ")
            );
            log.add(Message::new("NU1507", text))?;
        }
        for section in &project.frameworks {
            for dependency in &section.dependencies {
                let name = dependency.name();
                if dependency.is_auto_referenced {
                    if section.central_version(name).is_some() {
                        return Err(format!(
                            "NU1009: {name} is set by both the SDK and PackageVersion"
                        ));
                    }
                    continue;
                }
                let is_plain = dependency.version_override.is_none();
                if !dependency.is_centrally_managed
                    && is_plain
                    && dependency.reference.range.is_some()
                {
                    return Err(format!("NU1008: {name} specifies a version in the project"));
                }
            }
        }
    }
    for section in &project.frameworks {
        let framework = &section.target.framework;
        if !framework.platform.is_empty() && framework.platform_version == [0; 4] {
            return Err(format!("NU1012: {framework} has no platform version"));
        }
        if section.alias.contains(['/', '\\']) || !section.alias.is_ascii() {
            return Err(format!("NU1019: invalid framework name {}", section.alias));
        }
        for dependency in &section.dependencies {
            let range = dependency.reference.range.as_ref();
            if range.is_none_or(|range| *range == Range::all() && !range.is_floating())
                && dependency.reference.kinds != Kinds::REFERENCE
            {
                return Err(format!("NU1015: {} has no version", dependency.name()));
            }
        }
    }
    Ok(())
}

/// NU1510: прямая ссылка на пакет, который уже есть во фреймворке.
pub fn prunable(log: &mut Log) -> Result<(), String> {
    let project = log.project();
    let is_new = |section: &Section| {
        section.target.framework.is_core_app() && section.target.framework.version[0] >= 10
    };
    if !project.frameworks.iter().any(is_new) {
        return Ok(());
    }
    let mut pruned: Vec<(Arc<str>, Vec<&Section>)> = Vec::new();
    for section in &project.frameworks {
        for dependency in section.dependencies.iter().filter(|it| section.prunes(it)) {
            match pruned
                .iter_mut()
                .find(|(name, _)| eq_ignore_case(name, dependency.name()))
            {
                Some((_, sections)) => sections.push(section),
                None => pruned.push((dependency.reference.name.clone(), vec![section])),
            }
        }
    }
    for (name, sections) in pruned {
        let stays = project.frameworks.iter().any(|section| {
            !sections.iter().any(|other| other.alias == section.alias)
                && section.dependencies.iter().any(|it| it.is_named(&name))
        });
        if stays {
            continue;
        }
        let graphs = sections
            .iter()
            .map(|it| it.target.framework.to_string())
            .collect();
        let text = format!(
            "PackageReference {name} will not be pruned. This package is automatically available and does not need to be referenced explicitly. Remove the PackageReference item."
        );
        log.add(Message::about("NU1510", text, &name, graphs))?;
    }
    Ok(())
}

fn identity(identity: &Identity) -> String {
    match &identity.version {
        Some(version) if identity.kind == LibraryType::Package => {
            format!("{} {version}", identity.name)
        }
        _ => identity.name.to_string(),
    }
}

fn dependency_text(name: &str, range: &Range) -> String {
    if range.min.is_none() && range.max.is_none() {
        return name.to_string();
    }
    format!("{name} {}", range.pretty())
}

fn lacks_lower_bound(range: &Range) -> bool {
    !range.is_floating() && (!range.includes_min() || range.min.is_none())
}

/// Сообщения о том, что версия вышла не такой, какую просили (`UnexpectedDependencyMessages`).
pub fn unexpected(log: &mut Log, graphs: &[Graph], is_locked: bool) -> Result<(), String> {
    let project = log.project();
    for graph in graphs {
        let is_new =
            graph.target.framework.is_core_app() && graph.target.framework.version[0] >= 10;
        for name in graph.prunable_projects.iter().filter(|_| is_new) {
            let text = format!("A ProjectReference cannot be pruned, {name}.");
            log.add(Message::about("NU1511", text, name, vec![graph.name()]))?;
        }
    }
    let mut ignored: HashSet<String> = HashSet::new();
    let mut unbounded: Vec<(&Dependency, Vec<String>)> = Vec::new();
    for section in &project.frameworks {
        for dependency in &section.dependencies {
            let Some(range) = &dependency.reference.range else {
                continue;
            };
            if dependency.reference.kinds == Kinds::REFERENCE || !lacks_lower_bound(range) {
                continue;
            }
            // Одинаковая ссылка нескольких фреймворков — одно сообщение, фреймворки в порядке проекта.
            let alias = section.alias.to_string();
            match unbounded.iter_mut().find(|(other, _)| *other == dependency) {
                Some((_, graphs)) => graphs.push(alias),
                None => unbounded.push((dependency, vec![alias])),
            }
        }
    }
    unbounded.sort_by(|(a, _), (b, _)| cmp_ignore_case(a.name(), b.name()));
    let messages = unbounded.into_iter().map(|(dependency, graphs)| {
        let name = dependency.name();
        let range = dependency.reference.range.as_ref().expect("range is present");
        ignored.insert(key(name));
        let text = format!(
            "Project dependency {} does not contain an inclusive lower bound. Include a lower bound in the dependency version to ensure consistent restore results.",
            dependency_text(name, range)
        );
        Message::about("NU1604", text, name, graphs)
    });
    let messages = merge(messages.collect());
    log.add_all(messages)?;
    if !is_locked {
        let messages = missing(graphs, &ignored);
        ignored.extend(
            messages
                .iter()
                .flat_map(|it| &it.library)
                .map(|name| key(name)),
        );
        log.add_all(merge(messages))?;
    }
    let mut messages = Vec::new();
    for graph in graphs {
        let section = project
            .section(&graph.alias)
            .expect("graph built from section");
        for dependency in &section.dependencies {
            let name = dependency.name();
            let Some(range) = &dependency.reference.range else {
                continue;
            };
            if ignored.contains(&key(name))
                || !dependency.reference.kinds.has(Kinds::PACKAGE)
                || range.is_floating()
                || !range.includes_min()
            {
                continue;
            }
            let Some(found) = graph.package(name) else {
                continue;
            };
            let version = found.identity.version.as_ref();
            if let (Some(version), Some(min)) = (version, &range.min)
                && version > min
            {
                let text = format!(
                    "Dependency specified was {name} {} but ended up with {} {version}.",
                    range.pretty(),
                    found.identity.name
                );
                messages.push(Message::about(
                    "NU1601",
                    text,
                    &found.identity.name,
                    vec![graph.name()],
                ));
            }
        }
    }
    log.add_all(merge(messages))?;
    let mut messages = Vec::new();
    for graph in graphs {
        for library in graph.libraries() {
            for dependency in library.dependencies.iter() {
                let Some(range) = &dependency.reference.range else {
                    continue;
                };
                let Some(max) = &range.max else {
                    continue;
                };
                let Some(found) = graph.package(dependency.name()) else {
                    continue;
                };
                let is_above = found.identity.version.as_ref().is_some_and(|version| {
                    version > max || (version == max && !range.includes_max())
                });
                if is_above {
                    let text = format!(
                        "Detected package version outside of dependency constraint: {} requires {} but version {} was resolved.",
                        identity(&library.identity),
                        dependency_text(dependency.name(), range),
                        identity(&found.identity)
                    );
                    let graphs = vec![graph.name()];
                    messages.push(Message::about("NU1608", text, dependency.name(), graphs));
                }
            }
        }
    }
    log.add_all(merge(messages))
}

/// NU1602 и NU1603: самой нижней версии диапазона не нашлось.
fn missing(graphs: &[Graph], ignored: &HashSet<String>) -> Vec<Message> {
    let mut messages = Vec::new();
    for graph in graphs {
        let mut found: Vec<&(Identity, Range, Identity)> = graph
            .resolved
            .iter()
            .filter(|(_, range, child)| {
                !ignored.contains(&key(&child.name))
                    && child.kind == LibraryType::Package
                    && !range.is_floating()
                    && (!range.includes_min() || range.min != child.version)
            })
            .collect();
        found.sort_by(|(a_parent, _, a), (b_parent, _, b)| {
            cmp_ignore_case(&a.name, &b.name)
                .then_with(|| a.version.cmp(&b.version))
                .then_with(|| cmp_ignore_case(&a_parent.name, &b_parent.name))
        });
        for (parent, range, child) in found {
            let parent = identity(parent);
            let wanted = dependency_text(&child.name, range);
            let resolved = identity(child);
            let (code, text) = match &range.min {
                Some(min) if range.includes_min() => (
                    "NU1603",
                    format!(
                        "{parent} depends on {wanted} but {} {min} was not found. {resolved} was resolved instead.",
                        child.name
                    ),
                ),
                _ => (
                    "NU1602",
                    format!(
                        "{parent} does not provide an inclusive lower bound for dependency {wanted}. {resolved} was resolved instead."
                    ),
                ),
            };
            messages.push(Message::about(code, text, &child.name, vec![graph.name()]));
        }
    }
    messages
}

/// Известная уязвимость.
#[derive(Clone, Debug)]
pub struct Vulnerability {
    pub url: String,
    pub severity: i32,
    pub versions: Range,
}

/// Уязвимости по имени пакета (ключ без учёта регистра).
#[derive(Debug, Default)]
pub struct Vulnerabilities(pub HashMap<String, Vec<Vulnerability>>);

pub fn has_audit(project: &Project) -> Result<bool, String> {
    let Some(text) = project.audit.enabled.as_deref().map(str::trim) else {
        return Ok(true);
    };
    // `NuGetAudit` понимает и `true`/`false`, и `enable`/`disable`.
    match text.to_ascii_lowercase().as_str() {
        "" | "true" | "enable" | "default" => Ok(true),
        "false" | "disable" => Ok(false),
        _ => Err(format!("NU1014: invalid NuGetAudit value '{text}'")),
    }
}

/// NU1901–NU1904 (`AuditUtility`).
pub fn audit(log: &mut Log, graphs: &[Graph], known: &Vulnerabilities) -> Result<(), String> {
    let audit = &log.project().audit;
    let lower =
        |text: &Option<String>| text.as_deref().map(|text| text.trim().to_ascii_lowercase());
    let min = match lower(&audit.level).as_deref() {
        None | Some("low") => 0,
        Some("moderate") => 1,
        Some("high") => 2,
        Some("critical") => 3,
        Some(other) => return Err(format!("NU1014: invalid NuGetAuditLevel '{other}'")),
    };
    let is_all = match lower(&audit.mode).as_deref() {
        None | Some("direct") => false,
        Some("all") => true,
        Some(other) => return Err(format!("NU1014: invalid NuGetAuditMode '{other}'")),
    };
    struct Affected<'a> {
        library: &'a Identity,
        is_direct: bool,
        advisories: Vec<(&'a Vulnerability, Vec<String>)>,
    }
    let mut affected: Vec<Affected> = Vec::new();
    for graph in graphs {
        let direct = &graph.nodes[0].library.dependencies;
        for library in graph.libraries() {
            let own = &library.identity;
            let Some(version) = own
                .version
                .as_ref()
                .filter(|_| own.kind == LibraryType::Package)
            else {
                continue;
            };
            for advisory in known.0.get(&key(&own.name)).into_iter().flatten() {
                if !advisory.versions.satisfies(version)
                    || (advisory.severity < min && advisory.severity != -1)
                    || audit.suppressed.contains(&advisory.url)
                {
                    continue;
                }
                let at = affected
                    .iter()
                    .position(|it| it.library == own)
                    .unwrap_or_else(|| {
                        affected.push(Affected {
                            library: own,
                            is_direct: false,
                            advisories: Vec::new(),
                        });
                        affected.len() - 1
                    });
                let entry = &mut affected[at];
                entry.is_direct |= direct.iter().any(|it| it.is_named(&own.name));
                let name = graph.name();
                let is_same = |other: &Vulnerability| {
                    other.url == advisory.url
                        && other.severity == advisory.severity
                        && other.versions == advisory.versions
                };
                match entry
                    .advisories
                    .iter_mut()
                    .find(|(other, _)| is_same(other))
                {
                    Some((_, graphs)) if graphs.contains(&name) => {}
                    Some((_, graphs)) => graphs.push(name),
                    None => entry.advisories.push((advisory, vec![name])),
                }
            }
        }
    }
    affected.sort_by(|a, b| cmp_culture(&a.library.name, &b.library.name));
    for mut package in affected {
        if !package.is_direct && !is_all {
            continue;
        }
        package
            .advisories
            .sort_by(|(a, _), (b, _)| cmp_culture(&a.url, &b.url));
        for (advisory, mut graphs) in package.advisories {
            let (label, code) = match advisory.severity {
                0 => ("low", "NU1901"),
                1 => ("moderate", "NU1902"),
                2 => ("high", "NU1903"),
                3 => ("critical", "NU1904"),
                _ => ("unknown", "NU1900"),
            };
            graphs.sort_by(|a, b| cmp_culture(a, b));
            let name = &package.library.name;
            let version = package
                .library
                .version
                .as_ref()
                .expect("package has a version");
            let text = format!(
                "Package '{name}' {version} has a known {label} severity vulnerability, {}",
                advisory.url
            );
            log.add(Message::about(code, text, name, graphs))?;
        }
    }
    Ok(())
}

/// Понижения версий пакетов; одноимённые проекты не в счёт.
fn lowered(graph: &Graph) -> impl Iterator<Item = &Downgrade> {
    graph.downgrades.iter().filter(|downgrade| {
        !graph.libraries().any(|it| {
            it.identity.kind != LibraryType::Package
                && eq_ignore_case(&it.identity.name, &downgrade.name)
        })
    })
}

/// NU1605 (`LogDowngradeWarningsOrErrorsAsync`). У проектов SDK это обычно ошибка, но её можно отключить.
pub fn downgrades(log: &mut Log, graphs: &[Graph]) -> Result<(), String> {
    let mut messages = Vec::new();
    for graph in graphs {
        // Путь от проекта: имена с версиями, у последнего звена — диапазон.
        let path = |mut at: usize, last: String| {
            let mut steps = vec![last];
            loop {
                let node = &graph.nodes[at];
                steps.push(identity(&node.library.identity));
                match node.outer {
                    Some(outer) => at = outer,
                    None => break,
                }
            }
            steps.reverse();
            steps.join(" -> ")
        };
        for it in lowered(graph) {
            let zero = || Version::parse("0.0.0").expect("valid version");
            let from = it.wanted.min.clone().unwrap_or_else(zero);
            // Найденный пакет назван своей версией, как она написана в его nuspec, ненайденный — тем, что написано в проекте.
            let to = match &it.chosen.version {
                Some(version) => version.written(),
                None => it.chosen_range.min.clone().unwrap_or_else(zero).written(),
            };
            let text = format!(
                "Detected package downgrade: {} from {} to {}. Reference the package directly from the project to select a different version. \n {} \n {}",
                it.name,
                from.written(),
                to,
                path(it.from, dependency_text(&it.name, &it.wanted)),
                path(it.to, dependency_text(&it.chosen.name, &it.chosen_range)),
            );
            messages.push(Message::about("NU1605", text, &it.name, vec![graph.name()]));
        }
    }
    log.add_all(merge(messages))
}

/// Ошибки графа и совместимости: они значат, что отвечать должен штатный restore.
pub fn errors(graphs: &[Graph], spec: &Spec) -> Result<(), String> {
    for graph in graphs {
        let name = graph.name();
        if let Some(missing) = graph.unresolved.first() {
            let range = missing
                .range
                .as_ref()
                .map(Range::to_string)
                .unwrap_or_default();
            return Err(format!("{name}: could not find {} {range}", missing.name));
        }
        for (code, found) in [("NU1108", &graph.cycles), ("NU1107", &graph.conflicts)] {
            if let Some(library) = found.first() {
                return Err(format!("{code}, {name}: {library}"));
            }
        }
        let mut central = lowered(graph).filter(|it| it.is_central_transitive);
        if let Some(library) = central.next() {
            return Err(format!(
                "NU1109, {name}: package downgrade for {}",
                library.name
            ));
        }
        for library in graph.libraries() {
            if let Some(at) = library.project {
                let project = &spec.projects[at];
                if project.style == super::spec::Style::PackageReference
                    && project
                        .nearest_section(&graph.target, &graph.alias)
                        .is_none()
                {
                    return Err(format!(
                        "NU1201, {name}: incompatible project {}",
                        project.name
                    ));
                }
            }
        }
    }
    Ok(())
}
