//! Граф проектов (`dgspec.json`): что MSBuild знает о ссылках каждого проекта. Это весь вход разрешения.

use super::engine::{Pieces, parallel};
use super::framework::{Framework, Target, nearest};
use super::json::{Value, Writer};
use super::library::{Dependency, Flags, Kinds};
use super::text::{cmp_ordinal, eq_ignore_case, key, starts_with_ignore_case, upper};
use super::version::{Range, Version};
use std::borrow::Cow;
use std::collections::{HashMap, HashSet};
use std::sync::{Arc, Mutex, OnceLock};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Style {
    PackageReference,
    PackagesConfig,
    /// Проект без пакетов: `restore` на нём ничего не пишет.
    Unknown,
    /// `project.json`, `DotnetCliToolReference` и подобное.
    Other,
}

#[derive(Debug)]
pub struct Project {
    pub unique_name: Arc<str>,
    pub name: Arc<str>,
    pub path: String,
    pub output: String,
    pub packages: String,
    pub style: Style,
    pub version: Version,
    pub config_files: Vec<String>,
    pub sources: Vec<String>,
    pub fallback_folders: Vec<String>,
    /// Файлы, которые проект объявил сам, вместо заглушки `bin/placeholder`.
    pub files: Vec<(String, String)>,
    pub frameworks: Vec<Section>,
    pub runtimes: Vec<Arc<str>>,
    pub has_supports: bool,
    pub warnings: Warnings,
    pub lock: Option<Lock>,
    pub audit: Audit,
    /// 100 × (100 × старшая + младшая) не хватает для `10.0.300`, поэтому версия целиком.
    pub sdk_analysis_level: Option<Version>,
    pub uses_sdk: bool,
    pub is_central: bool,
    pub crosses_targets: bool,
    pub pins_transitive: bool,
    pub validates_runtime: bool,
    pub skips_content: bool,
    pub uses_legacy_resolver: bool,
    pub enables_analyzers: bool,
    pub skips_spec_file: bool,
    raw: Value<'static>,
    compact: String,
    /// Он же с отступами, каким он стоит в `*.nuget.dgspec.json` каждого проекта, который от него зависит.
    indented: OnceLock<Arc<str>>,
}

#[derive(Debug, Default, Clone)]
pub struct Warnings {
    pub all_as_errors: bool,
    pub no_warn: HashSet<String>,
    pub as_errors: HashSet<String>,
    pub not_as_errors: HashSet<String>,
}

#[derive(Debug, Clone)]
pub struct Lock {
    pub is_enabled: Option<bool>,
    pub path: Option<String>,
    pub is_locked: bool,
}

#[derive(Debug, Default, Clone)]
pub struct Audit {
    pub enabled: Option<String>,
    pub level: Option<String>,
    pub mode: Option<String>,
    pub suppressed: Vec<String>,
}

/// Один целевой фреймворк проекта.
#[derive(Debug)]
pub struct Section {
    pub alias: Arc<str>,
    pub target: Target,
    /// Запасные фреймворки заданы устаревшим `PackageTargetFallback`, а не `AssetTargetFallback`.
    pub is_legacy_fallback: bool,
    pub has_secondary: bool,
    pub warns: bool,
    pub dependencies: Vec<Dependency>,
    pub central: Vec<(Arc<str>, Range)>,
    pub downloads: Vec<(String, Vec<Range>)>,
    /// Имя и закрыта ли ссылка от тех, кто ссылается на проект.
    pub framework_references: Vec<(String, bool)>,
    pub runtime_graph: Option<String>,
    /// Пакеты, которые уже есть в самом фреймворке, до этой версии включительно.
    pub prune: HashMap<String, Version>,
    pub projects: Vec<ProjectReference>,
}

#[derive(Debug)]
pub struct ProjectReference {
    pub unique_name: String,
    pub path: String,
    pub include: Flags,
    pub exclude: Flags,
    pub private: Flags,
}

impl Section {
    pub fn prunes(&self, dependency: &Dependency) -> bool {
        let Some(max) = self.prune.get(&key(dependency.name())) else {
            return false;
        };
        let range = dependency.reference.range.as_ref();
        range.is_some_and(|range| range.satisfies(max))
    }

    pub fn central_version(&self, name: &str) -> Option<&Range> {
        self.central
            .iter()
            .find(|(other, _)| eq_ignore_case(other, name))
            .map(|(_, range)| range)
    }
}

fn strings(json: Option<&Value>, name: &str) -> Vec<String> {
    let Some(json) = json else {
        return Vec::new();
    };
    json.texts(name).map(str::to_string).collect()
}

fn filled(json: &Value, name: &str) -> Option<String> {
    Some(json.text(name).to_string()).filter(|text| !text.is_empty())
}

fn range(text: &str) -> Result<Range, String> {
    Range::parse(text).ok_or_else(|| format!("invalid version range '{text}'"))
}

impl Project {
    fn read(json: Value, uppercases_paths: bool) -> Result<Self, String> {
        let restore = json
            .get("restore")
            .ok_or("project has no restore section")?;
        let style = match restore.text("projectStyle") {
            "PackageReference" => Style::PackageReference,
            "PackagesConfig" => Style::PackagesConfig,
            "" | "Unknown" => Style::Unknown,
            _ => Style::Other,
        };
        let name = restore.text("projectName");
        let warnings = restore.get("warningProperties");
        let codes = |name| strings(warnings, name).into_iter().collect();
        let audit = restore.get("restoreAuditProperties");
        let references = restore.get("frameworks");
        let mut frameworks = Vec::new();
        for (header, body) in json
            .get("frameworks")
            .map(Value::entries)
            .unwrap_or_default()
        {
            let references = references.and_then(|all| all.get(header));
            frameworks.push(
                Section::read(header, body, references)
                    .map_err(|error| format!("{name}, {header}: {error}"))?,
            );
        }
        let version = match json.text("version") {
            "" => Version::new([1, 0, 0, 0], ""),
            text => Version::parse(text).ok_or("invalid project version")?,
        };
        let entries = |json: Option<&Value>| -> Vec<Arc<str>> {
            let entries = json.map(Value::entries).unwrap_or_default();
            entries
                .iter()
                .map(|(name, _)| name.as_ref().into())
                .collect()
        };
        let project = Self {
            unique_name: restore.text("projectUniqueName").into(),
            name: name.into(),
            path: restore.text("projectPath").to_string(),
            output: restore.text("outputPath").to_string(),
            packages: restore.text("packagesPath").to_string(),
            style,
            version,
            config_files: strings(Some(restore), "configFilePaths"),
            sources: entries(restore.get("sources"))
                .iter()
                .map(|source| source.to_string())
                .collect(),
            fallback_folders: strings(Some(restore), "fallbackFolders"),
            files: restore
                .get("files")
                .map(Value::entries)
                .unwrap_or_default()
                .iter()
                .filter_map(|(path, target)| Some((path.to_string(), target.as_str()?.to_string())))
                .collect(),
            frameworks,
            runtimes: entries(json.get("runtimes")),
            has_supports: !entries(json.get("supports")).is_empty(),
            warnings: Warnings {
                all_as_errors: warnings.is_some_and(|it| it.flag("allWarningsAsErrors")),
                no_warn: codes("noWarn"),
                as_errors: codes("warnAsError"),
                not_as_errors: codes("warnNotAsError"),
            },
            lock: restore.get("restoreLockProperties").map(|lock| Lock {
                is_enabled: match lock.text("restorePackagesWithLockFile") {
                    "" => None,
                    text => Some(eq_ignore_case(text, "true")),
                },
                path: filled(lock, "nuGetLockFilePath"),
                is_locked: lock.flag("restoreLockedMode"),
            }),
            audit: Audit {
                enabled: audit.and_then(|audit| filled(audit, "enableAudit")),
                level: audit.and_then(|audit| filled(audit, "auditLevel")),
                mode: audit.and_then(|audit| filled(audit, "auditMode")),
                suppressed: entries(audit.and_then(|audit| audit.get("suppressedAdvisories")))
                    .iter()
                    .map(|url| url.to_string())
                    .collect(),
            },
            sdk_analysis_level: Version::parse(restore.text("SdkAnalysisLevel")),
            uses_sdk: restore.get("UsingMicrosoftNETSdk") != Some(&Value::Bool(false)),
            crosses_targets: restore.flag("crossTargeting"),
            is_central: restore.flag("centralPackageVersionsManagementEnabled"),
            pins_transitive: restore.flag("CentralPackageTransitivePinningEnabled"),
            validates_runtime: restore.flag("validateRuntimeAssets"),
            skips_content: restore.flag("skipContentFileWrite"),
            uses_legacy_resolver: restore.flag("restoreUseLegacyDependencyResolver"),
            enables_analyzers: restore.flag("restoreEnableAnalyzerAssets"),
            skips_spec_file: restore.flag("restoreDoNotWriteDependencyGraphSpec"),
            compact: compact(&json, uppercases_paths),
            indented: OnceLock::new(),
            raw: json.into_owned(),
        };
        Ok(project)
    }

    /// Включено ли поведение, появившееся в этом SDK (`SdkAnalysisLevelMinimums.IsEnabled`).
    pub fn has_level(&self, major: i32, minor: i32, patch: i32) -> bool {
        match &self.sdk_analysis_level {
            Some(level) => *level >= Version::new([major, minor, patch, 0], ""),
            None => !self.uses_sdk,
        }
    }

    /// Файл результата четвёртой версии: разделы названы так, как фреймворк назвал проект.
    pub fn is_aliased(&self) -> bool {
        self.uses_sdk && self.has_level(10, 0, 300)
    }

    /// Раздел `project` файла `project.assets.json`: тот же проект, но в третьей версии ключи — имена папок.
    pub fn write(&self, writer: &mut Writer) {
        if self.is_aliased() {
            writer.value(&self.raw);
        } else {
            write_unaliased(writer, &self.raw, 0);
        }
    }

    pub fn section(&self, alias: &str) -> Option<&Section> {
        self.frameworks
            .iter()
            .find(|section| eq_ignore_case(&section.alias, alias))
    }

    /// `GetNearestTargetFramework`: раздел проекта, на который ссылается проект с фреймворком `target`.
    pub fn nearest_section(&self, target: &Target, alias: &str) -> Option<&Section> {
        let matching = |framework: &Framework| -> Vec<&Section> {
            self.frameworks
                .iter()
                .filter(|section| section.target.framework == *framework)
                .collect()
        };
        let pick = |found: Vec<&'_ Section>| match found.len() {
            0 | 1 => found.first().map(|section| section.alias.clone()),
            _ => found
                .iter()
                .find(|section| eq_ignore_case(&section.alias, alias))
                .map(|section| section.alias.clone()),
        };
        let exact = matching(&target.framework);
        if !exact.is_empty() {
            return pick(exact).and_then(|alias| self.section(&alias));
        }
        let own: Vec<&Framework> = self
            .frameworks
            .iter()
            .map(|section| &section.target.framework)
            .collect();
        let best = nearest(&target.framework, &own).or_else(|| target.nearest(&own))?;
        pick(matching(best)).and_then(|alias| self.section(&alias))
    }
}

/// Разделы `frameworks` лежат на глубине 1 и внутри `restore`; их ключи меняются на имя папки фреймворка.
fn write_unaliased(writer: &mut Writer, value: &Value, depth: usize) {
    writer.open('{');
    for (name, value) in value.entries() {
        writer.name(name);
        match (name.as_ref(), depth) {
            ("restore", 0) => write_unaliased(writer, value, 1),
            ("frameworks", _) => {
                writer.open('{');
                for (header, body) in value.entries() {
                    let folder = body.text("framework");
                    writer.name(if folder.is_empty() { header } else { folder });
                    writer.value(body);
                }
                writer.close('}');
            }
            _ => writer.value(value),
        }
    }
    writer.close('}');
}

impl Section {
    fn read(header: &str, json: &Value, references: Option<&Value>) -> Result<Self, String> {
        let framework = |text: &str| {
            Framework::parse(text).ok_or_else(|| format!("unknown framework '{text}'"))
        };
        let fallback = json
            .texts("imports")
            .map(framework)
            .collect::<Result<_, _>>()?;
        let mut dependencies = Vec::new();
        for (name, kinds) in [
            ("dependencies", Kinds::ALL_BUT_REFERENCE),
            ("frameworkAssemblies", Kinds::REFERENCE),
        ] {
            for (name, body) in json.get(name).map(Value::entries).unwrap_or_default() {
                dependencies.push(read_dependency(name, body, kinds)?);
            }
        }
        let mut central = Vec::new();
        let versions = json.get("centralPackageVersions").map(Value::entries);
        for (name, version) in versions.unwrap_or_default() {
            central.push((
                name.as_ref().into(),
                range(version.as_str().unwrap_or_default())?,
            ));
        }
        let mut prune = HashMap::new();
        let pruned = json.get("packagesToPrune").map(Value::entries);
        for (name, version) in pruned.unwrap_or_default() {
            let range = range(version.as_str().unwrap_or_default())?;
            prune.insert(
                key(name),
                range.max.ok_or("packagesToPrune without an upper bound")?,
            );
        }
        let mut downloads = Vec::new();
        for item in json
            .get("downloadDependencies")
            .map(Value::items)
            .unwrap_or_default()
        {
            let versions = item.text("version").split(';').map(range);
            let versions = versions.collect::<Result<_, _>>()?;
            downloads.push((item.text("name").to_string(), versions));
        }
        let flags = |json: &Value, name, default| match json.text(name) {
            "" => default,
            text => Flags::read_written(text),
        };
        let projects = references
            .and_then(|references| references.get("projectReferences"))
            .map(Value::entries)
            .unwrap_or_default()
            .iter()
            .map(|(name, body)| ProjectReference {
                unique_name: name.to_string(),
                path: body.text("projectPath").to_string(),
                include: flags(body, "includeAssets", Flags::ALL),
                exclude: flags(body, "excludeAssets", Flags::NONE),
                private: flags(body, "privateAssets", Flags::DEFAULT_SUPPRESS),
            })
            .collect();
        let alias = match json.text("targetAlias") {
            "" => header,
            alias => alias,
        };
        let is_asset_fallback = json.flag("assetTargetFallback");
        let target = Target {
            framework: framework(json.text("framework"))?,
            fallback,
        };
        Ok(Self {
            alias: alias.into(),
            is_legacy_fallback: !target.fallback.is_empty() && !is_asset_fallback,
            target,
            has_secondary: json.get("secondaryFramework").is_some(),
            warns: json.flag("warn"),
            dependencies,
            central,
            downloads,
            framework_references: json
                .get("frameworkReferences")
                .map(Value::entries)
                .unwrap_or_default()
                .iter()
                .map(|(name, body)| (name.to_string(), body.text("privateAssets") == "all"))
                .collect(),
            runtime_graph: filled(json, "runtimeIdentifierGraphPath"),
            prune,
            projects,
        })
    }
}

fn read_dependency(name: &str, body: &Value, kinds: Kinds) -> Result<Dependency, String> {
    if let Some(text) = body.as_str() {
        return Ok(Dependency::new(name, Some(range(text)?), kinds));
    }
    let flags = |name, default| match body.text(name) {
        "" => default,
        text => Flags::read_written(text),
    };
    let kinds = match body.text("target") {
        "" => kinds,
        text => Kinds::read(text),
    };
    let version = match body.text("version") {
        "" => Range::all(),
        text => range(text)?,
    };
    let version_override = match body.text("versionOverride") {
        "" => None,
        text => Some(range(text)?),
    };
    Ok(Dependency {
        include: flags("include", Flags::ALL),
        suppress_parent: flags("suppressParent", Flags::DEFAULT_SUPPRESS),
        no_warn: strings(Some(body), "noWarn"),
        is_auto_referenced: body.flag("autoReferenced"),
        is_centrally_managed: body.flag("versionCentrallyManaged"),
        generates_path: body.flag("generatePathProperty"),
        aliases: filled(body, "aliases").map(Arc::from),
        version_override,
        ..Dependency::new(name, Some(version), kinds)
    })
}

/// Запись проекта для хеша. На дисках без учёта регистра NuGet 8 приводит в ней пути к прописным буквам.
fn compact(json: &Value, uppercases_paths: bool) -> String {
    let mut writer = Writer::compact();
    if uppercases_paths {
        writer.value(&uppercase_paths(json));
    } else {
        writer.value(json);
    }
    writer.out
}

fn uppercase_paths<'a>(json: &Value<'a>) -> Value<'a> {
    let up = |text: &str| -> Cow<'a, str> { text.chars().map(upper).collect::<String>().into() };
    let change = |value: &Value<'a>, names: &[&str]| {
        let entries = value.entries().iter().map(|(name, value)| {
            let value = match value {
                Value::Text(text) if names.contains(&name.as_ref()) => Value::Text(up(text)),
                other => other.clone(),
            };
            (name.clone(), value)
        });
        Value::Object(entries.collect())
    };
    let mut json = json.clone();
    let Value::Object(entries) = &mut json else {
        return json;
    };
    let Some((_, restore)) = entries.iter_mut().find(|(name, _)| name == "restore") else {
        return json;
    };
    *restore = change(restore, &["projectUniqueName", "projectPath", "outputPath"]);
    let Value::Object(entries) = restore else {
        return json;
    };
    let frameworks = entries.iter_mut().find(|(name, _)| name == "frameworks");
    if let Some((_, Value::Object(frameworks))) = frameworks {
        for (_, framework) in frameworks {
            let Value::Object(entries) = framework else {
                continue;
            };
            let references = entries
                .iter_mut()
                .find(|(name, _)| name == "projectReferences");
            if let Some((_, Value::Object(references))) = references {
                for (name, body) in references {
                    *name = up(name);
                    *body = change(body, &["projectPath"]);
                }
            }
        }
    }
    json
}

/// Элементы `_RestoreGraphEntry` в том порядке, в котором их отдал MSBuild. В строке через табуляцию:
/// вид, проект, фреймворки, имя, `NoWarn`, версия, `VersionOverride`.
struct Order<'a>(HashMap<&'a str, Vec<Item<'a>>>);

struct Item<'a> {
    kind: &'a str,
    frameworks: &'a str,
    name: &'a str,
    no_warn: &'a str,
    versions: [&'a str; 2],
}

impl<'a> Order<'a> {
    fn read(text: &'a str) -> Self {
        let mut projects: HashMap<&str, Vec<Item>> = HashMap::new();
        for line in text.lines() {
            let mut parts = line.split('\t');
            let mut next = || parts.next().unwrap_or_default();
            let (kind, project) = (next(), next());
            projects.entry(project).or_default().push(Item {
                kind,
                frameworks: next(),
                name: next(),
                no_warn: next(),
                versions: [next(), next()],
            });
        }
        Self(projects)
    }
}

/// Место имени среди элементов; чего там нет, остаётся в конце.
fn place(names: &[&str], name: &str) -> usize {
    names
        .iter()
        .position(|it| eq_ignore_case(it, name))
        .unwrap_or(usize::MAX)
}

impl Project {
    fn reorder(&mut self, items: &[Item]) {
        let of = |kind: &str| -> Vec<&Item> { items.iter().filter(|it| it.kind == kind).collect() };
        let names: Vec<&str> = of("TargetFrameworkInformation")
            .iter()
            .map(|it| it.frameworks)
            .collect();
        self.frameworks
            .sort_by_key(|section| place(&names, &section.alias));
        let (packages, downloads, projects) = (
            of("Dependency"),
            of("DownloadDependency"),
            of("ProjectReference"),
        );
        for section in &mut self.frameworks {
            let alias = section.alias.clone();
            let is_here = |it: &&&Item| {
                let mut names = it.frameworks.split(';').map(str::trim);
                it.frameworks.is_empty() || names.any(|name| eq_ignore_case(name, &alias))
            };
            let names = |items: &[&'_ Item]| -> Vec<String> {
                let names = items.iter().filter(is_here).map(|it| it.name.to_string());
                names.collect()
            };
            let packages: Vec<&Item> = packages.iter().filter(is_here).copied().collect();
            let own: Vec<&str> = packages.iter().map(|it| it.name).collect();
            section
                .dependencies
                .sort_by_key(|it| place(&own, it.name()));
            for dependency in &mut section.dependencies {
                let item = packages
                    .iter()
                    .find(|it| eq_ignore_case(it.name, dependency.name()));
                // В файле графа версия ссылки приведена к общему виду, а в сообщениях NuGet пишет её как в проекте.
                let own = item.iter().flat_map(|it| it.versions).map(Range::parse);
                let central = section.central.iter();
                let central = central.filter(|(name, _)| eq_ignore_case(name, dependency.name()));
                let mut written = own.flatten().chain(central.map(|(_, range)| range.clone()));
                let same = written.find(|it| Some(it) == dependency.reference.range.as_ref());
                drop(written);
                if same.is_some() {
                    dependency.reference.range = same;
                }
                // `NoWarn` без других признаков NuGet в файл графа не пишет, хотя сам его учитывает.
                if dependency.no_warn.is_empty()
                    && let Some(item) = item
                {
                    let codes = item.no_warn.split([';', ',']).map(str::trim);
                    dependency.no_warn = codes
                        .filter(|code| starts_with_ignore_case(code, "NU"))
                        .map(str::to_ascii_uppercase)
                        .collect();
                }
            }
            let own = names(&downloads);
            let own: Vec<&str> = own.iter().map(String::as_str).collect();
            section.downloads.sort_by_key(|(name, _)| place(&own, name));
            let own = names(&projects);
            let own: Vec<&str> = own.iter().map(String::as_str).collect();
            section
                .projects
                .sort_by_key(|it| place(&own, &it.unique_name));
        }
    }
}

/// Все проекты и те из них, которые надо восстановить.
#[derive(Debug)]
pub struct Spec {
    pub projects: Vec<Project>,
    pub roots: Vec<usize>,
    /// NuGet из SDK 10 берёт и неточную версию из общей папки пакетов, если источники ближе не знают; в SDK 11 уже нет.
    pub takes_local_versions: bool,
    index: HashMap<Arc<str>, usize>,
    uppercases_paths: bool,
}

impl Spec {
    /// `uppercases_paths` — считает ли хеш NuGet этого SDK пути без учёта регистра.
    /// `order` — строки `Order`: граф в файле отсортирован по именам, а NuGet решает в порядке MSBuild.
    pub fn parse(text: &str, order: &str, uppercases_paths: bool) -> Result<Self, String> {
        Self::read(Value::parse(text)?, order, uppercases_paths)
    }

    pub fn read(mut json: Value, order: &str, uppercases_paths: bool) -> Result<Self, String> {
        let Some(Value::Object(entries)) = json.take("projects") else {
            return Err("project graph has no projects section".to_string());
        };
        let order = Order::read(order);
        // Граф большого решения — десятки мегабайт, а проекты друг от друга не зависят.
        let entries: Vec<Mutex<Value>> = entries.into_iter().map(|it| Mutex::new(it.1)).collect();
        let mut projects = parallel(entries.len(), 4, |at| {
            let entry = std::mem::replace(&mut *entries[at].lock().unwrap(), Value::Null);
            let mut project = Project::read(entry, uppercases_paths)?;
            if let Some(items) = order.0.get(&*project.unique_name) {
                project.reorder(items);
            }
            Ok(project)
        })?;
        projects.sort_by(|a, b| cmp_ordinal(&a.unique_name, &b.unique_name));
        let index: HashMap<_, _> = projects
            .iter()
            .enumerate()
            .map(|(at, project)| (project.unique_name.clone(), at))
            .collect();
        let roots = json.get("restore").map(Value::entries).unwrap_or_default();
        Ok(Self {
            takes_local_versions: !projects.iter().any(|it| it.has_level(11, 0, 100)),
            roots: roots
                .iter()
                .filter_map(|(name, _)| index.get(name.as_ref()).copied())
                .collect(),
            projects,
            index,
            uppercases_paths,
        })
    }

    pub fn find(&self, unique_name: &str) -> Option<usize> {
        self.index.get(unique_name).copied()
    }

    /// Проект и всё, на что он ссылается, в порядке путей.
    pub fn closure(&self, root: usize) -> Vec<usize> {
        let mut seen = HashSet::from([root]);
        let mut stack = vec![root];
        while let Some(at) = stack.pop() {
            for section in &self.projects[at].frameworks {
                for reference in &section.projects {
                    if let Some(next) = self.find(&reference.unique_name)
                        && seen.insert(next)
                    {
                        stack.push(next);
                    }
                }
            }
        }
        let mut closure: Vec<usize> = seen.into_iter().collect();
        closure.sort_unstable();
        closure
    }

    /// Граф одного проекта текстом, которым его хеширует NuGet.
    fn compact(&self, root: usize, closure: &[usize], text: &mut String) {
        let name = |project: &Project| {
            let mut writer = Writer::compact();
            if self.uppercases_paths {
                let text: String = project.unique_name.chars().map(upper).collect();
                writer.text(&text);
            } else {
                writer.text(&project.unique_name);
            }
            writer.out
        };
        let size: usize = closure
            .iter()
            .map(|at| self.projects[*at].compact.len() + 200)
            .sum();
        text.clear();
        text.reserve(size + 200);
        text.push_str("{\"format\":1,\"restore\":{");
        text.push_str(&name(&self.projects[root]));
        text.push_str(":{}},\"projects\":{");
        for (count, at) in closure.iter().enumerate() {
            if count > 0 {
                text.push(',');
            }
            text.push_str(&name(&self.projects[*at]));
            text.push(':');
            text.push_str(&self.projects[*at].compact);
        }
        text.push_str("}}");
    }

    /// `dgSpecHash`: по нему NuGet узнаёт, что входы проекта не менялись.
    pub fn hash(&self, root: usize, closure: &[usize]) -> String {
        // Текст большого решения — мегабайты на каждый проект; память под него у потока одна.
        thread_local!(static TEXT: std::cell::RefCell<String> = const { std::cell::RefCell::new(String::new()) });
        TEXT.with_borrow_mut(|text| {
            self.compact(root, closure, text);
            base64(&fnv(text).to_le_bytes())
        })
    }

    /// `obj/<проект>.nuget.dgspec.json`.
    pub fn write(&self, root: usize, closure: &[usize]) -> Pieces {
        let mut writer = Writer::pretty(super::json::Dialect::Newtonsoft);
        writer.open('{');
        writer.number("format", 1);
        writer.object("restore", |writer| {
            writer.object(&self.projects[root].unique_name, |_| {});
        });
        writer.name("projects");
        writer.open('{');
        let mut pieces = vec![Arc::from(std::mem::take(&mut writer.out))];
        let comma: Arc<str> = Arc::from(",");
        for (count, at) in closure.iter().enumerate() {
            if count > 0 {
                pieces.push(comma.clone());
            }
            let project = &self.projects[*at];
            let text = project.indented.get_or_init(|| {
                let mut writer = Writer::inside(super::json::Dialect::Newtonsoft, 2);
                writer.name(&project.unique_name);
                writer.value(&project.raw);
                Arc::from(writer.out)
            });
            pieces.push(text.clone());
        }
        // Проектов в замыкании не бывает ноль, поэтому скобка встаёт на новую строку.
        let mut end = Writer::inside(super::json::Dialect::Newtonsoft, 2);
        end.fragment("");
        end.close('}');
        end.close('}');
        pieces.push(Arc::from(end.out));
        Pieces(pieces)
    }
}

const BUFFER: usize = 4096;
/// Столько единиц UTF-16 `StreamWriter` отдаёт за раз.
const BLOCK: usize = 1024;
const OFFSET: u64 = 14_695_981_039_346_656_037;
const PRIME: u64 = 1_099_511_628_211;

/// FNV-1a по кускам в 4096 байт, как его считает NuGet: текст идёт через кольцевой буфер.
pub fn fnv(text: &str) -> u64 {
    if text.is_ascii() {
        return fnv_chunks(text.as_bytes());
    }
    fnv_chunks(&through_buffer(text))
}

/// Не-ASCII текст в буфере NuGet портится: кусок, не влезший до края, после переноса пишется снова с начала.
/// Хеш обязан повторить и это, иначе штатный restore сочтёт входы изменившимися.
fn through_buffer(text: &str) -> Vec<u8> {
    let mut bytes = Vec::with_capacity(text.len());
    let mut block = String::with_capacity(BLOCK * 3);
    let mut units = 0;
    let mut flush = |block: &mut String| {
        let written = block.as_bytes();
        let mut left = written.len();
        while left > 0 {
            let count = left.min(BUFFER - bytes.len() % BUFFER);
            bytes.extend_from_slice(&written[..count]);
            left -= count;
        }
        block.clear();
    };
    for letter in text.chars() {
        // Пара суррогатов на границе блока остаётся в кодировщике до следующего блока.
        if units + letter.len_utf16() > BLOCK {
            flush(&mut block);
            units = if units < BLOCK { 1 } else { 0 };
            if units == 1 {
                block.push(letter);
                continue;
            }
        }
        block.push(letter);
        units += letter.len_utf16();
        if units == BLOCK {
            flush(&mut block);
            units = 0;
        }
    }
    flush(&mut block);
    bytes
}

/// Куски независимы, поэтому считаются по четыре сразу: у процессора умножения идут внахлёст.
fn fnv_chunks(bytes: &[u8]) -> u64 {
    let step = |hash: u64, byte: u8| (hash ^ u64::from(byte)).wrapping_mul(PRIME);
    let one = |chunk: &[u8]| chunk.iter().fold(OFFSET, |hash, byte| step(hash, *byte));
    let mut result: Option<u64> = None;
    let mut add = |hash: u64| {
        result = Some(match result {
            None => hash,
            Some(result) => (result ^ hash).wrapping_mul(PRIME),
        });
    };
    let (fours, rest) = bytes.as_chunks::<{ BUFFER * 4 }>();
    for four in fours {
        let (chunks, _) = four.as_chunks::<BUFFER>();
        let mut hashes = [OFFSET; 4];
        let [a, b, c, d] = [&chunks[0], &chunks[1], &chunks[2], &chunks[3]];
        for (((a, b), c), d) in a.iter().zip(b).zip(c).zip(d) {
            hashes[0] = step(hashes[0], *a);
            hashes[1] = step(hashes[1], *b);
            hashes[2] = step(hashes[2], *c);
            hashes[3] = step(hashes[3], *d);
        }
        hashes.into_iter().for_each(&mut add);
    }
    rest.chunks(BUFFER).for_each(|chunk| add(one(chunk)));
    result.unwrap_or(OFFSET)
}

pub fn base64(bytes: &[u8]) -> String {
    const LETTERS: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut text = String::with_capacity(bytes.len().div_ceil(3) * 4);
    for chunk in bytes.chunks(3) {
        let mut group = [0; 3];
        group[..chunk.len()].copy_from_slice(chunk);
        let bits = u32::from_be_bytes([0, group[0], group[1], group[2]]);
        for at in 0..4 {
            if at <= chunk.len() {
                let letter = LETTERS[(bits >> (18 - 6 * at)) as usize & 63];
                text.push(letter as char);
            } else {
                text.push('=');
            }
        }
    }
    text
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hashing_by_four_equals_hashing_one_by_one() {
        let text = "0123456789abcdef".repeat(5000);
        let mut expected: Option<u64> = None;
        for chunk in text.as_bytes().chunks(BUFFER) {
            let hash = chunk.iter().fold(OFFSET, |hash, byte| {
                (hash ^ u64::from(*byte)).wrapping_mul(PRIME)
            });
            expected = Some(match expected {
                None => hash,
                Some(result) => (result ^ hash).wrapping_mul(PRIME),
            });
        }
        assert_eq!(Some(fnv(&text)), expected);
    }

    #[test]
    fn base64_is_padded() {
        assert_eq!(base64(b"any carnal pleas"), "YW55IGNhcm5hbCBwbGVhcw==");
        assert_eq!(base64(b"any carnal pleasu"), "YW55IGNhcm5hbCBwbGVhc3U=");
    }
}
