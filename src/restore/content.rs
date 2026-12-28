//! Какие файлы пакета достаются проекту: перенос `ManagedCodeConventions`, `ContentItemCollection` и `LockFileUtils`.

use super::framework::{Framework, is_compatible, nearest};
use super::library::{Dependency, Flags, Kinds};
use super::nuspec::{ContentEntry, Nuspec};
use super::runtimes::RuntimeGraph;
use super::text::{
    cmp_culture, cmp_ignore_case, cmp_ordinal, ends_with_ignore_case, eq_ignore_case, key,
    starts_with_ignore_case,
};
use std::cmp::Ordering;
use std::collections::HashMap;
use std::sync::{Arc, LazyLock, OnceLock};

const EMPTY: &str = "_._";
const SLASH_EMPTY: &str = "/_._";

/// Файл в результате и его свойства.
#[derive(Clone, Debug, PartialEq)]
pub struct Item {
    pub path: Arc<str>,
    pub properties: Vec<(&'static str, Arc<str>)>,
}

impl Item {
    pub fn new(path: &str) -> Self {
        Self {
            path: path.into(),
            properties: Vec::new(),
        }
    }

    pub fn is_empty_folder(&self) -> bool {
        self.path.ends_with(SLASH_EMPTY)
    }

    pub fn file_name(&self) -> &str {
        file_name(&self.path)
    }
}

pub fn file_name(path: &str) -> &str {
    path.rsplit('/').next().unwrap_or(path)
}

/// Библиотека в разделе `targets` (`LockFileTargetLibrary`).
#[derive(Clone, Debug, Default)]
pub struct Selection {
    /// Полное имя фреймворка: только у проектов.
    pub framework: Option<String>,
    pub dependencies: Vec<(Arc<str>, String)>,
    pub framework_assemblies: Vec<String>,
    pub framework_references: Vec<String>,
    pub compile: Vec<Item>,
    pub runtime: Vec<Item>,
    pub embed: Vec<Item>,
    pub resource: Vec<Item>,
    pub native: Vec<Item>,
    pub analyzers: Vec<Item>,
    pub build: Vec<Item>,
    pub build_multi_targeting: Vec<Item>,
    pub content_files: Vec<Item>,
    pub runtime_targets: Vec<Item>,
    /// Файлы нашлись только у запасного фреймворка: повод для NU1701.
    pub used_fallback: bool,
    pub compile_framework: Option<Framework>,
    pub runtime_framework: Option<Framework>,
}

impl Selection {
    /// `CompatibilityChecker.HasCompatibleAssets`.
    pub fn is_compatible(&self) -> bool {
        !(self.runtime.is_empty()
            && self.compile.is_empty()
            && self.framework_assemblies.is_empty()
            && self.framework_references.is_empty()
            && self.content_files.is_empty()
            && self.resource.is_empty()
            && self.build.is_empty()
            && self.build_multi_targeting.is_empty())
    }
}

// ---- Шаблоны путей ----

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Token {
    Framework,
    Runtime,
    Any,
    Assembly,
    Locale,
    MsBuild,
    Satellite,
    Language,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum DefaultFramework {
    None,
    /// Файлы прямо в `lib` относятся к .NET Framework любой версии.
    Desktop,
    Any,
}

#[derive(Debug)]
enum Segment {
    Literal(&'static str),
    Token {
        token: Token,
        delimiter: Option<u8>,
        /// Значение проверяется, но в свойства не попадает.
        only_matches: bool,
    },
}

#[derive(Debug)]
struct Pattern {
    segments: Vec<Segment>,
    default: DefaultFramework,
    /// Папка `any` значит `dotnet`, а не «любой фреймворк».
    maps_any_to_dotnet: bool,
}

fn pattern(text: &'static str, default: DefaultFramework, maps_any_to_dotnet: bool) -> Pattern {
    let mut segments = Vec::new();
    let mut rest = text;
    while !rest.is_empty() {
        let Some(begin) = rest.find('{') else {
            segments.push(Segment::Literal(rest));
            break;
        };
        if begin > 0 {
            segments.push(Segment::Literal(&rest[..begin]));
        }
        let end = rest.find('}').expect("шаблон закрыт");
        let name = &rest[begin + 1..end];
        rest = &rest[end + 1..];
        segments.push(Segment::Token {
            token: match name.trim_end_matches('?') {
                "tfm" => Token::Framework,
                "rid" => Token::Runtime,
                "any" => Token::Any,
                "assembly" => Token::Assembly,
                "locale" => Token::Locale,
                "msbuild" => Token::MsBuild,
                "satelliteAssembly" => Token::Satellite,
                "codeLanguage" => Token::Language,
                other => unreachable!("неизвестное поле шаблона {other}"),
            },
            delimiter: rest.bytes().next(),
            only_matches: name.ends_with('?'),
        });
    }
    Pattern {
        segments,
        default,
        maps_any_to_dotnet,
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(usize)]
enum Set {
    Runtime,
    CompileRef,
    CompileLib,
    Native,
    Resource,
    Build,
    BuildMultiTargeting,
    ContentFiles,
    Embed,
    BuildTransitive,
}

const SETS: usize = 10;

struct PatternSet {
    groups: Vec<Pattern>,
    paths: Vec<Pattern>,
}

static PATTERNS: LazyLock<[PatternSet; SETS]> = LazyLock::new(|| {
    use DefaultFramework::{Any, Desktop, None};
    let set = |groups: &[(&'static str, DefaultFramework, bool)],
               paths: &[(&'static str, DefaultFramework, bool)]| {
        let build = |items: &[(&'static str, DefaultFramework, bool)]| {
            items
                .iter()
                .map(|(text, default, maps)| pattern(text, *default, *maps))
                .collect()
        };
        PatternSet {
            groups: build(groups),
            paths: build(paths),
        }
    };
    [
        set(
            &[
                ("runtimes/{rid}/lib/{tfm}/{any?}", None, true),
                ("lib/{tfm}/{any?}", None, true),
                ("lib/{assembly?}", Desktop, true),
            ],
            &[
                ("runtimes/{rid}/lib/{tfm}/{assembly}", None, true),
                ("lib/{tfm}/{assembly}", None, true),
                ("lib/{assembly}", Desktop, true),
            ],
        ),
        set(
            &[("ref/{tfm}/{any?}", None, true)],
            &[("ref/{tfm}/{assembly}", None, true)],
        ),
        set(
            &[
                ("lib/{tfm}/{any?}", None, true),
                ("lib/{assembly?}", Desktop, true),
            ],
            &[
                ("lib/{tfm}/{assembly}", None, true),
                ("lib/{assembly}", Desktop, true),
            ],
        ),
        set(
            &[
                ("runtimes/{rid}/nativeassets/{tfm}/{any?}", None, true),
                ("runtimes/{rid}/native/{any?}", Any, false),
            ],
            &[
                ("runtimes/{rid}/nativeassets/{tfm}/{any}", None, true),
                ("runtimes/{rid}/native/{any}", Any, false),
            ],
        ),
        set(
            &[
                ("runtimes/{rid}/lib/{tfm}/{locale?}/{any?}", None, true),
                ("lib/{tfm}/{locale?}/{any?}", None, true),
            ],
            &[
                (
                    "runtimes/{rid}/lib/{tfm}/{locale}/{satelliteAssembly}",
                    None,
                    true,
                ),
                ("lib/{tfm}/{locale}/{satelliteAssembly}", None, true),
            ],
        ),
        set(
            &[
                ("build/{tfm}/{msbuild?}", None, true),
                ("build/{msbuild?}", Any, false),
            ],
            &[
                ("build/{tfm}/{msbuild}", None, true),
                ("build/{msbuild}", Any, false),
            ],
        ),
        set(
            &[
                ("buildMultiTargeting/{msbuild?}", Any, false),
                ("buildCrossTargeting/{msbuild?}", Any, false),
            ],
            &[
                ("buildMultiTargeting/{msbuild}", Any, false),
                ("buildCrossTargeting/{msbuild}", Any, false),
            ],
        ),
        set(
            &[("contentFiles/{codeLanguage}/{tfm}/{any?}", None, false)],
            &[("contentFiles/{codeLanguage}/{tfm}/{any?}", None, false)],
        ),
        set(
            &[("embed/{tfm}/{any?}", None, true)],
            &[("embed/{tfm}/{assembly}", None, true)],
        ),
        set(
            &[
                ("buildTransitive/{tfm}/{msbuild?}", None, true),
                ("buildTransitive/{msbuild?}", Any, false),
            ],
            &[
                ("buildTransitive/{tfm}/{msbuild}", None, true),
                ("buildTransitive/{msbuild}", Any, false),
            ],
        ),
    ]
});

/// Свойства пути, найденные шаблоном.
#[derive(Clone, Debug, Default, PartialEq)]
struct Properties {
    framework: Option<Framework>,
    runtime: Option<String>,
    language: Option<String>,
    locale: Option<String>,
    has_assembly: bool,
}

fn is_file_with(value: &str, extensions: &[&str]) -> bool {
    let has_extension = || {
        extensions
            .iter()
            .any(|extension| ends_with_ignore_case(value, extension))
    };
    value == EMPTY || (!value.contains(['/', '\\']) && has_extension())
}

/// Имя папки фреймворка: неизвестное имя становится фреймворком с этим именем.
fn folder_framework(name: &str) -> Framework {
    if let Some(framework) = Framework::parse_folder(name).filter(|it| !it.is_unsupported()) {
        return framework;
    }
    Framework::parse_name(name)
        .filter(|framework| !framework.is_unsupported())
        .unwrap_or_else(|| Framework::named(name))
}

impl Pattern {
    fn matches(&self, path: &str) -> Option<Properties> {
        let mut found = Properties::default();
        let mut at = 0;
        for segment in &self.segments {
            match segment {
                Segment::Literal(text) => {
                    let part = path.get(at..at + text.len())?;
                    if !eq_ignore_case(part, text) {
                        return None;
                    }
                    at += text.len();
                }
                Segment::Token {
                    token,
                    delimiter,
                    only_matches,
                } => {
                    at = self.token(path, at, *token, *delimiter, *only_matches, &mut found)?;
                }
            }
        }
        if at != path.len() {
            return None;
        }
        match self.default {
            DefaultFramework::None => {}
            DefaultFramework::Any => found.framework = Some(Framework::any()),
            DefaultFramework::Desktop => found.framework = Some(Framework::desktop_any()),
        }
        Some(found)
    }

    /// Значение поля кончается на первом разделителе, а если оно не подошло, то на следующем.
    fn token(
        &self,
        path: &str,
        start: usize,
        token: Token,
        delimiter: Option<u8>,
        only_matches: bool,
        found: &mut Properties,
    ) -> Option<usize> {
        let bytes = path.as_bytes();
        let mut scan = start;
        while scan != bytes.len() {
            let end = delimiter.and_then(|delimiter| {
                let rest = bytes.get(scan + 1..)?;
                let at = rest.iter().position(|byte| *byte == delimiter)?;
                Some(scan + 1 + at)
            });
            let end = match (end, delimiter) {
                (Some(end), _) => end,
                (None, None) => bytes.len(),
                (None, Some(_)) => return None,
            };
            let value = &path[start..end];
            if self.accepts(token, value, only_matches, found) {
                return Some(end);
            }
            scan = end;
        }
        None
    }

    fn accepts(
        &self,
        token: Token,
        value: &str,
        only_matches: bool,
        found: &mut Properties,
    ) -> bool {
        if value.is_empty() {
            return false;
        }
        let is_valid = match token {
            Token::Framework | Token::Runtime | Token::Any => true,
            Token::Assembly => is_file_with(value, &[".dll", ".winmd", ".exe"]),
            Token::MsBuild => is_file_with(value, &[".targets", ".props"]),
            Token::Satellite => is_file_with(value, &[".resources.dll"]),
            Token::Locale => is_locale(value),
            Token::Language => value.chars().all(char::is_alphanumeric),
        };
        if !is_valid || only_matches {
            return is_valid;
        }
        match token {
            Token::Framework => {
                found.framework = Some(if self.maps_any_to_dotnet && value == "any" {
                    Framework::dotnet()
                } else {
                    folder_framework(value)
                });
            }
            Token::Runtime => found.runtime = Some(value.to_string()),
            Token::Language => found.language = Some(value.to_string()),
            Token::Locale => found.locale = Some(value.to_string()),
            Token::Assembly => found.has_assembly = true,
            Token::Any | Token::MsBuild | Token::Satellite => {}
        }
        true
    }
}

fn is_locale(name: &str) -> bool {
    let units: Vec<u16> = name.encode_utf16().collect();
    let dash = u16::from(b'-');
    matches!(units.len(), 2 | 3)
        || (units.len() >= 4 && units[2] == dash)
        || (units.len() >= 5 && units[3] == dash)
}

// ---- Группы файлов пакета ----

#[derive(Debug)]
struct Group {
    framework: Option<Framework>,
    runtime: Option<String>,
    language: Option<String>,
    items: Vec<Item>,
}

/// Файлы одного пакета, разложенные по группам. Группы не зависят от проекта, поэтому считаются один раз.
#[derive(Debug)]
pub struct Contents {
    assets: Vec<Arc<str>>,
    has_contract: bool,
    groups: [OnceLock<Vec<Group>>; SETS],
}

impl Contents {
    pub fn new<'a>(paths: impl IntoIterator<Item = &'a str>) -> Self {
        let mut assets = Vec::new();
        let mut has_contract = false;
        for path in paths {
            if !path.bytes().skip(1).any(|byte| byte == b'/') {
                continue;
            }
            assets.push(path.into());
            if let Some(rest) = path.strip_prefix("lib/contract") {
                has_contract = true;
                assets.push(format!("ref/any{rest}").into());
            }
        }
        Self {
            assets,
            has_contract,
            groups: Default::default(),
        }
    }

    fn groups(&self, set: Set) -> &[Group] {
        self.groups[set as usize].get_or_init(|| self.group(&PATTERNS[set as usize]))
    }

    fn group(&self, patterns: &PatternSet) -> Vec<Group> {
        let mut found: Vec<(Properties, Vec<&Arc<str>>)> = Vec::new();
        for asset in &self.assets {
            for pattern in &patterns.groups {
                let Some(properties) = pattern.matches(asset) else {
                    continue;
                };
                match found.iter_mut().find(|(other, _)| *other == properties) {
                    Some((_, assets)) => assets.push(asset),
                    None => found.push((properties, vec![asset])),
                }
            }
        }
        found
            .into_iter()
            .map(|(properties, assets)| Group {
                items: items(patterns, &assets),
                framework: properties.framework,
                runtime: properties.runtime,
                language: properties.language,
            })
            .collect()
    }

    /// `FindBestItemGroup`: лучшая группа первого набора, в котором нашлась хоть одна подходящая.
    fn best(&self, sets: &[Set], wanted: &Wanted) -> Option<&Group> {
        let runtimes: &[Option<&str>] = match wanted.runtime {
            Some(runtime) => &[Some(runtime), None],
            None => &[None],
        };
        for set in sets {
            for runtime in runtimes {
                let mut best: Option<&Group> = None;
                for group in self.groups(*set) {
                    if !wanted.accepts(group, *runtime) {
                        continue;
                    }
                    if best.is_none_or(|best| wanted.prefers(best, group, *runtime)) {
                        best = Some(group);
                    }
                }
                if best.is_some() {
                    return best;
                }
            }
        }
        None
    }
}

/// Файлы группы; у сборок рядом перечислены спутники с тем же именем (`.xml`, `.pdb`).
fn items(patterns: &PatternSet, assets: &[&Arc<str>]) -> Vec<Item> {
    let mut items = Vec::new();
    for path in assets {
        let Some(found) = patterns
            .paths
            .iter()
            .find_map(|pattern| pattern.matches(path))
        else {
            continue;
        };
        let mut item = Item {
            path: (*path).clone(),
            properties: Vec::new(),
        };
        if let Some(locale) = found.locale {
            item.properties.push(("locale", locale.into()));
        }
        if found.has_assembly
            && let Some(related) = related(path, assets)
        {
            item.properties.push(("related", related.into()));
        }
        items.push(item);
    }
    items
}

fn related(assembly: &str, assets: &[&Arc<str>]) -> Option<String> {
    let dot = assembly.rfind('.')?;
    let prefix = &assembly[..=dot];
    let mut extensions: Vec<&str> = Vec::new();
    for path in assets {
        let Some(extension) = path.rfind('.').map(|dot| &path[dot..]) else {
            continue;
        };
        let is_assembly = [".dll", ".exe", ".winmd"]
            .iter()
            .any(|other| eq_ignore_case(extension, other));
        if !is_assembly && path.starts_with(prefix) && !eq_ignore_case(path, assembly) {
            extensions.push(&path[dot..]);
        }
    }
    extensions.sort_by(|a, b| cmp_culture(a, b));
    (!extensions.is_empty()).then(|| extensions.join(";"))
}

struct Wanted<'a> {
    framework: &'a Framework,
    runtime: Option<&'a str>,
    graph: Option<&'a RuntimeGraph>,
}

/// Примет ли фреймворк чужие файлы: `any` в пакете подходит всем, `any` у проекта берёт только `any`.
fn accepts_framework(wanted: &Framework, available: &Framework) -> bool {
    if available.is_any() {
        return true;
    }
    !wanted.is_any() && is_compatible(wanted, available)
}

impl Wanted<'_> {
    fn accepts_runtime(&self, wanted: &str, available: &str) -> bool {
        match self.graph {
            None => wanted == available,
            Some(graph) => graph.accepts(wanted, available),
        }
    }

    fn accepts(&self, group: &Group, runtime: Option<&str>) -> bool {
        let framework = group.framework.as_ref();
        if !framework.is_some_and(|framework| accepts_framework(self.framework, framework)) {
            return false;
        }
        match (runtime, group.runtime.as_deref()) {
            (None, None) => true,
            (Some(wanted), Some(available)) => self.accepts_runtime(wanted, available),
            _ => false,
        }
    }

    /// Лучше ли вторая группа первой.
    fn prefers(&self, best: &Group, group: &Group, runtime: Option<&str>) -> bool {
        let (Some(first), Some(second)) = (&best.framework, &group.framework) else {
            return false;
        };
        let order = coverage(
            accepts_framework(first, second),
            accepts_framework(second, first),
        )
        .then_with(|| {
            if first == second {
                return Ordering::Equal;
            }
            match nearest(self.framework, &[first, second]) {
                Some(best) if best == first => Ordering::Less,
                Some(best) if best == second => Ordering::Greater,
                _ => Ordering::Equal,
            }
        });
        let order = order.then_with(|| match (runtime, &best.runtime, &group.runtime) {
            (Some(_), Some(first), Some(second)) => coverage(
                self.accepts_runtime(first, second),
                self.accepts_runtime(second, first),
            ),
            _ => Ordering::Equal,
        });
        order == Ordering::Greater
    }
}

/// Выигрывает тот, кто принимает другого, а сам другому не подходит: он точнее.
fn coverage(first_accepts_second: bool, second_accepts_first: bool) -> Ordering {
    match (first_accepts_second, second_accepts_first) {
        (true, false) => Ordering::Less,
        (false, true) => Ordering::Greater,
        _ => Ordering::Equal,
    }
}

// ---- Выбор для проекта ----

/// Пакет глазами выбора файлов.
pub struct Package<'a> {
    pub id: &'a str,
    pub files: &'a [String],
    pub contents: &'a Contents,
    pub nuspec: &'a Nuspec,
}

/// Для кого выбираются файлы.
pub struct Purpose<'a> {
    pub framework: &'a Framework,
    /// Запасные фреймворки (`AssetTargetFallback`).
    pub fallback: &'a [Framework],
    pub runtime: Option<&'a str>,
    pub graph: Option<&'a RuntimeGraph>,
    pub includes: Flags,
    pub aliases: Option<&'a str>,
    pub with_analyzers: bool,
}

pub fn select(
    package: &Package,
    purpose: &Purpose,
    dependencies: &[Dependency],
) -> Result<Selection, String> {
    let own = std::iter::once((purpose.framework, false));
    let all = own.chain(purpose.fallback.iter().map(|framework| (framework, true)));
    let mut selection = Selection::default();
    for (framework, is_fallback) in all {
        selection = select_for(package, purpose, framework)?;
        if selection.is_compatible() {
            selection.used_fallback = is_fallback;
            break;
        }
    }
    selection.dependencies = dependencies
        .iter()
        .filter(|it| it.reference.kinds.has(Kinds::PACKAGE_OR_PROJECT))
        .map(|it| {
            let range = it.reference.range.as_ref();
            let text = range.map(|range| range.legacy_short()).unwrap_or_default();
            (it.reference.name.clone(), text)
        })
        .collect();
    exclude(&mut selection, purpose.includes);
    Ok(selection)
}

fn nearest_group<'a, T>(
    framework: &Framework,
    groups: &'a [(Framework, T)],
) -> Option<&'a (Framework, T)> {
    let frameworks: Vec<&Framework> = groups.iter().map(|(framework, _)| framework).collect();
    let best = nearest(framework, &frameworks)?;
    groups.iter().find(|(framework, _)| framework == best)
}

fn select_for(
    package: &Package,
    purpose: &Purpose,
    wanted: &Framework,
) -> Result<Selection, String> {
    let framework = purpose.framework;
    let nuspec = package.nuspec;
    let mut selection = Selection::default();
    if !framework.is_package_based()
        && let Some((_, names)) = nearest_group(framework, &nuspec.framework_assemblies)
    {
        selection.framework_assemblies.clone_from(names);
    }
    if let Some((_, names)) = nearest_group(framework, &nuspec.framework_references) {
        selection.framework_references.clone_from(names);
    }
    let wanted = Wanted {
        framework: wanted,
        runtime: purpose.runtime,
        graph: purpose.graph,
    };
    let find = |sets: &[Set]| {
        let group = package.contents.best(sets, &wanted);
        let items = group.map(|group| group.items.clone()).unwrap_or_default();
        (items, group.and_then(|group| group.framework.clone()))
    };
    (selection.compile, selection.compile_framework) = find(&[Set::CompileRef, Set::CompileLib]);
    if let Some(aliases) = purpose.aliases.filter(|aliases| !aliases.is_empty()) {
        for item in &mut selection.compile {
            item.properties.push(("aliases", aliases.into()));
        }
    }
    (selection.runtime, selection.runtime_framework) = find(&[Set::Runtime]);
    selection.embed = find(&[Set::Embed]).0;
    selection.resource = find(&[Set::Resource]).0;
    if purpose.with_analyzers {
        selection.analyzers = analyzers(package.contents);
    }
    selection.native = find(&[Set::Native]).0;

    selection.build = for_package(&find(&[Set::BuildTransitive]).0, package.id);
    for item in for_package(&find(&[Set::Build]).0, package.id) {
        let is_known = selection
            .build
            .iter()
            .any(|other| eq_ignore_case(other.file_name(), item.file_name()));
        if !is_known {
            selection.build.push(item);
        }
    }
    selection.build_multi_targeting = for_package(&find(&[Set::BuildMultiTargeting]).0, package.id);

    selection.content_files = content_files(package, framework)?;
    if purpose.runtime.is_none() {
        for (set, kind, flag) in [
            (Set::Runtime, "runtime", Flags::RUNTIME),
            (Set::Resource, "resource", Flags::RUNTIME),
            (Set::Native, "native", Flags::NATIVE),
        ] {
            let mut items = runtime_targets(package.contents.groups(set), framework, kind);
            if !purpose.includes.has(flag) {
                clear(&mut items, true);
            }
            selection.runtime_targets.extend(items);
        }
    }
    if package.contents.has_contract && !selection.runtime.is_empty() && !framework.is_desktop() {
        let path = format!("lib/contract/{}.dll", package.id);
        if package.files.contains(&path) {
            selection.compile = vec![Item::new(&path)];
        }
    }
    if let Some((_, names)) = nearest_group(framework, &nuspec.references) {
        let is_allowed = |item: &Item| {
            !item.path.starts_with("lib/")
                || names
                    .iter()
                    .any(|name| eq_ignore_case(name, item.file_name()))
        };
        selection.runtime.retain(is_allowed);
        selection.compile.retain(is_allowed);
    }
    Ok(selection)
}

/// Из файлов сборки берутся только `<id>.props` и `<id>.targets`.
fn for_package(items: &[Item], id: &str) -> Vec<Item> {
    let mut ordered: Vec<&Item> = items.iter().collect();
    ordered.sort_by(|a, b| cmp_ignore_case(&a.path, &b.path));
    let named = |extension: &str| {
        let name = format!("{id}{extension}");
        ordered
            .iter()
            .find(|item| eq_ignore_case(item.file_name(), &name))
    };
    let found: Vec<Item> = [named(".props"), named(".targets")]
        .into_iter()
        .flatten()
        .map(|item| (*item).clone())
        .collect();
    if !found.is_empty() {
        return found;
    }
    let empty = ordered.iter().find(|item| item.is_empty_folder());
    empty.map(|item| (*item).clone()).into_iter().collect()
}

fn runtime_targets(groups: &[Group], framework: &Framework, kind: &'static str) -> Vec<Item> {
    let mut runtimes: Vec<(&str, Vec<&Group>)> = Vec::new();
    for group in groups {
        let Some(runtime) = group.runtime.as_deref() else {
            continue;
        };
        match runtimes.iter_mut().find(|(other, _)| *other == runtime) {
            Some((_, groups)) => groups.push(group),
            None => runtimes.push((runtime, vec![group])),
        }
    }
    let mut items = Vec::new();
    for (runtime, groups) in runtimes {
        let Some(group) = nearest_of(framework, &groups) else {
            continue;
        };
        items.extend(group.items.iter().map(|item| Item {
            path: item.path.clone(),
            properties: vec![("assetType", kind.into()), ("rid", runtime.into())],
        }));
    }
    items
}

fn nearest_of<'a>(framework: &Framework, groups: &[&'a Group]) -> Option<&'a Group> {
    let any = Framework::any();
    let of = |group: &'a Group| group.framework.as_ref();
    let frameworks: Vec<&Framework> = groups
        .iter()
        .map(|group| of(group).unwrap_or(&any))
        .collect();
    let best = nearest(framework, &frameworks)?;
    let at = frameworks.iter().position(|other| *other == best)?;
    Some(groups[at])
}

/// Анализаторы: только с NuGet 8 и только по желанию проекта.
fn analyzers(contents: &Contents) -> Vec<Item> {
    let mut items = Vec::new();
    for path in &contents.assets {
        let is_analyzer = starts_with_ignore_case(path, "analyzers/")
            && path.len() > "analyzers/".len()
            && ends_with_ignore_case(path, ".dll")
            && !ends_with_ignore_case(path, ".resources.dll");
        if !is_analyzer {
            continue;
        }
        let mut language = "any";
        let mut compiler = None;
        let folders = path.rsplit_once('/').map_or("", |(folders, _)| folders);
        for folder in folders.split('/') {
            if let Some(known) = ["cs", "vb", "fs"]
                .into_iter()
                .find(|known| eq_ignore_case(known, folder))
            {
                language = known;
            } else if compiler.is_none()
                && starts_with_ignore_case(folder, "roslyn")
                && folder[6..].starts_with(char::is_numeric)
            {
                compiler = Some(folder.to_lowercase());
            }
        }
        let mut properties = vec![("codeLanguage", language.into())];
        if let Some(compiler) = compiler {
            properties.push(("compilerApiVersion", compiler.into()));
        }
        items.push(Item {
            path: path.clone(),
            properties,
        });
    }
    items.sort_by(|a, b| cmp_ordinal(&a.path, &b.path));
    items
}

// ---- contentFiles ----

const BUILD_ACTIONS: [&str; 14] = [
    "None",
    "Compile",
    "Content",
    "EmbeddedResource",
    "ApplicationDefinition",
    "Page",
    "Resource",
    "SplashScreen",
    "DesignData",
    "DesignDataWithDesignTimeCreatableTypes",
    "CodeAnalysisDictionary",
    "AndroidAsset",
    "AndroidResource",
    "BundleResource",
];

fn content_files(package: &Package, framework: &Framework) -> Result<Vec<Item>, String> {
    let groups = package.contents.groups(Set::ContentFiles);
    if groups.is_empty() {
        return Ok(Vec::new());
    }
    let mut languages: Vec<(String, Vec<&Group>)> = Vec::new();
    for group in groups {
        let language = key(group.language.as_deref().unwrap_or_default());
        match languages.iter_mut().find(|(other, _)| *other == language) {
            Some((_, groups)) => groups.push(group),
            None => languages.push((language, vec![group])),
        }
    }
    let mut results = Vec::new();
    let mut seen = HashMap::new();
    for (_, groups) in &languages {
        let Some(group) = nearest_of(framework, groups) else {
            continue;
        };
        let language = group.language.as_deref().unwrap_or_default().to_lowercase();
        for item in &group.items {
            if seen.insert(key(&item.path), ()).is_none() {
                results.push(content_file(package.nuspec, &item.path, &language)?);
            }
        }
    }
    Ok(results)
}

fn content_file(nuspec: &Nuspec, path: &str, language: &str) -> Result<Item, String> {
    let mut action = "Compile";
    let (mut copies, mut flattens) = (false, false);
    if path.ends_with(SLASH_EMPTY) {
        action = "None";
    } else {
        let relative = &path["contentFiles/".len()..];
        for entry in &nuspec.content_files {
            if !entry.applies(relative)? {
                continue;
            }
            if let Some(name) = &entry.build_action {
                action = BUILD_ACTIONS
                    .into_iter()
                    .find(|known| eq_ignore_case(known, name))
                    .ok_or_else(|| format!("{}: неизвестное действие «{name}»", nuspec.id))?;
            }
            copies = entry.copies.unwrap_or(copies);
            flattens = entry.flattens.unwrap_or(flattens);
        }
    }
    let mut item = Item::new(path);
    item.properties.push(("buildAction", action.into()));
    item.properties.push(("codeLanguage", language.into()));
    let copies_text = if copies { "True" } else { "False" };
    item.properties.push(("copyToOutput", copies_text.into()));
    let is_template = ends_with_ignore_case(path, ".pp") && file_name(path).len() > ".pp".len();
    if copies {
        let target = if flattens {
            file_name(path)
        } else {
            after_framework(path)
        };
        let cut = if is_template { ".pp".len() } else { 0 };
        let target = &target[..target.len() - cut];
        item.properties.push(("outputPath", target.into()));
    }
    if is_template {
        let target = after_framework(&path[..path.len() - ".pp".len()]);
        item.properties.push(("ppOutputPath", target.into()));
    }
    Ok(item)
}

/// Путь после `contentFiles/<язык>/<фреймворк>/`.
fn after_framework(path: &str) -> &str {
    path.splitn(4, '/').nth(3).unwrap_or(path)
}

impl ContentEntry {
    fn applies(&self, path: &str) -> Result<bool, String> {
        if !glob(&self.include, path)? {
            return Ok(false);
        }
        match &self.exclude {
            Some(exclude) => Ok(!glob(exclude, path)?),
            None => Ok(true),
        }
    }
}

/// Шаблон `Microsoft.Extensions.FileSystemGlobbing` без учёта регистра.
fn glob(pattern: &str, path: &str) -> Result<bool, String> {
    let mut text = pattern.replace('\\', "/");
    if text.ends_with('/') {
        text.push_str("**");
    }
    let mut parts = Vec::new();
    for part in text
        .split('/')
        .filter(|part| !part.is_empty() && *part != ".")
    {
        match part {
            ".." => return Err(format!("шаблон с выходом наверх: «{pattern}»")),
            "*.*" => parts.push("*"),
            part if part != "**" && part.contains("**") => {
                return Err(format!("незнакомый шаблон: «{pattern}»"));
            }
            part => parts.push(part),
        }
    }
    let folders: Vec<&str> = path.split('/').collect();
    Ok(glob_parts(&parts, &folders))
}

fn glob_parts(parts: &[&str], folders: &[&str]) -> bool {
    match (parts.split_first(), folders.split_first()) {
        (None, None) => true,
        (Some((&"**", rest)), _) => {
            if rest.is_empty() {
                return !folders.is_empty();
            }
            (0..folders.len()).any(|skipped| glob_parts(rest, &folders[skipped..]))
        }
        (Some((part, parts)), Some((folder, folders))) => {
            glob_name(&key(part), &key(folder)) && glob_parts(parts, folders)
        }
        _ => false,
    }
}

fn glob_name(pattern: &str, name: &str) -> bool {
    let Some((prefix, rest)) = pattern.split_once('*') else {
        return pattern == name;
    };
    let Some(mut name) = name.strip_prefix(prefix) else {
        return false;
    };
    let mut middle: Vec<&str> = rest.split('*').collect();
    let suffix = middle.pop().unwrap_or_default();
    for part in middle {
        let Some(at) = name.find(part) else {
            return false;
        };
        name = &name[at + part.len()..];
    }
    name.ends_with(suffix)
}

// ---- Исключение частей ----

fn has_files(items: &[Item]) -> bool {
    items.iter().any(|item| !item.is_empty_folder())
}

/// Оставляет от группы пустую папку: по ней видно, что файлы были, но исключены.
fn clear(items: &mut Vec<Item>, keeps_properties: bool) {
    if !has_files(items) {
        return;
    }
    let first = items
        .iter()
        .min_by(|a, b| {
            let depth = |item: &Item| item.path.rfind('/');
            depth(a)
                .cmp(&depth(b))
                .then_with(|| cmp_ignore_case(&a.path, &b.path))
        })
        .expect("группа не пуста");
    let folder = first.path.rfind('/').map_or(0, |at| at + 1);
    let properties = if keeps_properties {
        first.properties.clone()
    } else {
        Vec::new()
    };
    *items = vec![Item {
        path: format!("{}{EMPTY}", &first.path[..folder]).into(),
        properties,
    }];
}

/// `LockFileUtils.ExcludeItems`.
pub fn exclude(selection: &mut Selection, includes: Flags) {
    if !includes.has(Flags::RUNTIME) {
        clear(&mut selection.runtime, true);
        selection.framework_assemblies.clear();
        selection.resource.clear();
    }
    if !includes.has(Flags::COMPILE) {
        clear(&mut selection.compile, true);
        clear(&mut selection.embed, true);
    }
    if !includes.has(Flags::NATIVE) {
        clear(&mut selection.native, true);
    }
    if !includes.has(Flags::ANALYZERS) {
        clear(&mut selection.analyzers, false);
    }
    if !includes.has(Flags::CONTENT_FILES) && has_files(&selection.content_files) {
        selection.content_files = vec![Item {
            path: "contentFiles/any/any/_._".into(),
            properties: vec![
                ("buildAction", "None".into()),
                ("codeLanguage", "any".into()),
                ("copyToOutput", "False".into()),
            ],
        }];
    }
    if includes.has(Flags::BUILD) {
        return;
    }
    let is_transitive = |item: &Item| starts_with_ignore_case(&item.path, "buildTransitive/");
    if !includes.has(Flags::BUILD_TRANSITIVE) || !selection.build.iter().any(is_transitive) {
        clear(&mut selection.build, true);
        clear(&mut selection.build_multi_targeting, true);
        return;
    }
    let mut kept = Vec::new();
    for item in std::mem::take(&mut selection.build) {
        if !starts_with_ignore_case(&item.path, "build/") {
            kept.push(item);
            continue;
        }
        let multi = &mut selection.build_multi_targeting;
        if let Some(at) = multi
            .iter()
            .position(|other| eq_ignore_case(other.file_name(), item.file_name()))
        {
            multi.remove(at);
        }
    }
    selection.build = kept;
}

/// Файлы проекта, на который ссылаются: заглушка или то, что он объявил сам (`files`).
pub fn select_project(
    name: &str,
    files: &[(String, String)],
    framework: &Framework,
    runtime: Option<&str>,
    graph: Option<&RuntimeGraph>,
) -> (Vec<Item>, Vec<Item>) {
    let any = format!("lib/{}/any.dll", framework.short());
    let wanted = Wanted {
        framework,
        runtime,
        graph,
    };
    let find = |contents: &Contents, sets: &[Set]| {
        let group = contents.best(sets, &wanted);
        group.map(|group| group.items.clone()).unwrap_or_default()
    };
    if files.is_empty() {
        let contents = Contents::new([any.as_str()]);
        if find(&contents, &[Set::CompileLib]).is_empty() {
            return (Vec::new(), Vec::new());
        }
        let item = Item::new(&format!("bin/placeholder/{name}.dll"));
        return (vec![item.clone()], vec![item]);
    }
    let mut lookup: Vec<(&str, &str)> = Vec::new();
    for (path, target) in files {
        let path = if path == "lib/any/any.dll" {
            &any
        } else {
            path
        };
        if !lookup.iter().any(|(other, _)| eq_ignore_case(other, path)) {
            lookup.push((path, target));
        }
    }
    let contents = Contents::new(lookup.iter().map(|(path, _)| *path));
    let convert = |items: Vec<Item>| -> Vec<Item> {
        items
            .iter()
            .filter_map(|item| {
                let found = lookup
                    .iter()
                    .find(|(path, _)| eq_ignore_case(path, &item.path));
                found.map(|(_, target)| Item::new(target))
            })
            .collect()
    };
    (
        convert(find(&contents, &[Set::CompileRef, Set::CompileLib])),
        convert(find(&contents, &[Set::Runtime])),
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    fn nuspec(body: &str) -> Nuspec {
        let text = format!(
            "<package><metadata><id>A</id><version>1.0.0</version>{body}</metadata></package>"
        );
        Nuspec::parse(text.as_bytes()).unwrap()
    }

    fn run(files: &[&str], nuspec: &Nuspec, framework: &str, includes: Flags) -> Selection {
        let files: Vec<String> = files.iter().map(|file| file.to_string()).collect();
        let contents = Contents::new(files.iter().map(String::as_str));
        let package = Package {
            id: "A",
            files: &files,
            contents: &contents,
            nuspec,
        };
        let purpose = Purpose {
            framework: &Framework::parse(framework).unwrap(),
            fallback: &[],
            runtime: None,
            graph: None,
            includes,
            aliases: None,
            with_analyzers: false,
        };
        select(&package, &purpose, &[]).unwrap()
    }

    fn paths(items: &[Item]) -> Vec<&str> {
        items.iter().map(|item| &*item.path).collect()
    }

    #[test]
    fn nearest_folder_wins_and_companions_are_listed() {
        let files = [
            "lib/netstandard2.0/A.dll",
            "lib/net6.0/A.dll",
            "lib/net6.0/A.xml",
            "lib/net6.0/A.pdb",
            "lib/net6.0/ru/A.resources.dll",
            "ref/netstandard2.0/A.dll",
            "build/A.targets",
            "build/B.targets",
            "runtimes/win/native/a.dll",
        ];
        let selection = run(&files, &nuspec(""), "net8.0", Flags::ALL);
        assert_eq!(paths(&selection.compile), ["ref/netstandard2.0/A.dll"]);
        assert_eq!(paths(&selection.runtime), ["lib/net6.0/A.dll"]);
        assert_eq!(&*selection.runtime[0].properties[0].1, ".pdb;.xml");
        assert_eq!(&*selection.resource[0].properties[0].1, "ru");
        assert_eq!(paths(&selection.build), ["build/A.targets"]);
        assert_eq!(
            paths(&selection.runtime_targets),
            ["runtimes/win/native/a.dll"]
        );
    }

    #[test]
    fn excluded_parts_leave_an_empty_folder() {
        let files = ["lib/net6.0/A.dll", "build/net6.0/A.props"];
        let selection = run(&files, &nuspec(""), "net8.0", Flags::COMPILE);
        assert_eq!(paths(&selection.runtime), ["lib/net6.0/_._"]);
        assert_eq!(paths(&selection.build), ["build/net6.0/_._"]);
        assert_eq!(paths(&selection.compile), ["lib/net6.0/A.dll"]);
    }

    #[test]
    fn content_files_follow_the_nuspec() {
        let nuspec = nuspec(
            r#"<contentFiles><files include="cs/**/*.txt" buildAction="content" copyToOutput="true" /></contentFiles>"#,
        );
        let files = ["contentFiles/cs/any/x/a.txt", "contentFiles/cs/any/b.cs.pp"];
        let selection = run(&files, &nuspec, "net8.0", Flags::ALL);
        let first = &selection.content_files[0].properties;
        assert_eq!(&*first[0].1, "Content");
        assert_eq!(&*first[3].1, "x/a.txt");
        let last = selection.content_files[1].properties.last().unwrap();
        assert_eq!((last.0, &*last.1), ("ppOutputPath", "b.cs"));
    }

    #[test]
    fn globs_cover_folders() {
        for (pattern, path, expected) in [
            ("**", "a/b/c.txt", true),
            ("**/*", "c.txt", true),
            ("any/any/*.txt", "any/any/c.TXT", true),
            ("any/", "any/any/c.txt", true),
            ("any", "any/any/c.txt", false),
            ("**/b/*.cs", "a/b/c.cs", true),
            ("**/a*c.cs", "a/abbc.cs", true),
        ] {
            assert_eq!(glob(pattern, path), Ok(expected), "{pattern} {path}");
        }
    }
}
