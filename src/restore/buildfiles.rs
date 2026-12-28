//! `*.nuget.g.props` и `*.nuget.g.targets`: перенос `BuildAssetsUtils`.

use super::assets::{Assets, Library, TargetEntry};
use super::content::Item;
use super::library::LibraryType;
use super::resolver::{Found, Graph};
use super::spec::Project;
use super::store::Local;
use super::text::{cmp_ignore_case, cmp_ordinal, ends_with_ignore_case, eq_ignore_case, key};
use std::collections::{BTreeSet, HashMap, HashSet};
use std::sync::Arc;

const SEPARATOR: &str = std::path::MAIN_SEPARATOR_STR;

/// Элемент XML. Обычного писателя для этого хватает, лишь бы он писал как `XDocument.Save`.
#[derive(Clone, Default)]
struct Element {
    name: String,
    attributes: Vec<(&'static str, String)>,
    text: Option<String>,
    children: Vec<Element>,
}

fn escape(out: &mut String, text: &str, is_attribute: bool) {
    for letter in text.chars() {
        match letter {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '"' if is_attribute => out.push_str("&quot;"),
            '\t' if is_attribute => out.push_str("&#x9;"),
            '\n' if is_attribute => out.push_str("&#xA;"),
            '\r' => out.push_str("&#xD;"),
            other => out.push(other),
        }
    }
}

impl Element {
    fn new(name: &str) -> Self {
        Self {
            name: name.to_string(),
            ..Self::default()
        }
    }

    fn with(mut self, name: &'static str, value: String) -> Self {
        self.attributes.push((name, value));
        self
    }

    fn leaf(name: &str, text: &str) -> Self {
        Self {
            text: Some(text.to_string()),
            ..Self::new(name)
        }
    }

    fn property(name: &str, text: &str) -> Self {
        Self::leaf(name, text).with("Condition", format!(" '$({name})' == '' "))
    }

    fn write(&self, out: &mut String, depth: usize) {
        out.push_str(super::json::NEW_LINE);
        (0..depth).for_each(|_| out.push_str("  "));
        out.push('<');
        out.push_str(&self.name);
        for (name, value) in &self.attributes {
            out.push(' ');
            out.push_str(name);
            out.push_str("=\"");
            escape(out, value, true);
            out.push('"');
        }
        if self.children.is_empty() && self.text.is_none() {
            out.push_str(" />");
            return;
        }
        out.push('>');
        if let Some(text) = &self.text {
            escape(out, text, false);
        } else {
            self.children
                .iter()
                .for_each(|child| child.write(out, depth + 1));
            out.push_str(super::json::NEW_LINE);
            (0..depth).for_each(|_| out.push_str("  "));
        }
        out.push_str("</");
        out.push_str(&self.name);
        out.push('>');
    }
}

const NOT_EXCLUDED: &str = "'$(ExcludeRestorePackageImports)' != 'true'";

struct Group {
    name: &'static str,
    position: i32,
    conditions: Vec<String>,
    items: Vec<Element>,
}

fn write(groups: Vec<Group>, header: Vec<Element>) -> String {
    let mut out =
        String::from("\u{feff}<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"no\"?>");
    let mut groups: Vec<(i32, String, Group)> = groups
        .into_iter()
        .filter(|group| !group.items.is_empty())
        .map(|group| {
            let conditions = group.conditions.iter().map(String::as_str);
            let conditions: Vec<&str> = conditions.chain([NOT_EXCLUDED]).collect();
            (
                group.position,
                format!(" {} ", conditions.join(" AND ")),
                group,
            )
        })
        .collect();
    groups.sort_by(|a, b| a.0.cmp(&b.0).then_with(|| cmp_ignore_case(&a.1, &b.1)));
    let mut root = Element::new("Project")
        .with("ToolsVersion", "14.0".to_string())
        .with(
            "xmlns",
            "http://schemas.microsoft.com/developer/msbuild/2003".to_string(),
        );
    root.children = header;
    for (_, condition, group) in groups {
        let mut element = Element::new(group.name).with("Condition", condition);
        element.children = group.items;
        root.children.push(element);
    }
    root.write(&mut out, 0);
    out
}

/// Зависимости раньше тех, кому они нужны (`TopologicalSortUtility`).
fn ordered(graph: &Graph) -> Vec<&Arc<Found>> {
    let mut libraries: Vec<&Arc<Found>> = Vec::new();
    let mut index: HashMap<String, usize> = HashMap::new();
    for library in graph.libraries() {
        index.entry(key(&library.identity.name)).or_insert_with(|| {
            libraries.push(library);
            libraries.len() - 1
        });
    }
    let mut ranks: Vec<usize> = (0..libraries.len()).collect();
    ranks.sort_by(|a, b| {
        cmp_ignore_case(&libraries[*a].identity.name, &libraries[*b].identity.name)
    });
    let mut rank = vec![0; ranks.len()];
    ranks
        .iter()
        .enumerate()
        .for_each(|(place, at)| rank[*at] = place);
    let mut parents = vec![0_i32; libraries.len()];
    let children: Vec<Vec<usize>> = libraries
        .iter()
        .map(|library| {
            library
                .dependencies
                .iter()
                .filter_map(|it| index.get(&key(it.name())).copied())
                .collect()
        })
        .collect();
    children
        .iter()
        .flatten()
        .for_each(|child| parents[*child] += 1);
    let mut left: BTreeSet<(i32, usize, usize)> = (0..libraries.len())
        .map(|at| (parents[at], rank[at], at))
        .collect();
    let mut sorted = Vec::with_capacity(libraries.len());
    while let Some((_, _, at)) = left.pop_first() {
        sorted.push(libraries[at]);
        for child in &children[at] {
            let was = left.remove(&(parents[*child], rank[*child], *child));
            parents[*child] -= 1;
            if was {
                left.insert((parents[*child], rank[*child], *child));
            }
        }
    }
    sorted.reverse();
    sorted
}

struct Placed<'a> {
    local: &'a Arc<Local>,
    selection: &'a super::content::Selection,
}

struct Paths<'a> {
    root: &'a str,
    /// На Windows домашняя папка заменяется на `$(UserProfile)`.
    home: Option<String>,
}

impl Paths<'_> {
    fn with_home(&self, path: &str) -> String {
        match &self.home {
            Some(home) if super::text::starts_with_ignore_case(path, home) => {
                format!("$(UserProfile){}", &path[home.len()..])
            }
            _ => path.to_string(),
        }
    }

    fn of(&self, local: &Local, item: &str) -> String {
        let path = native(&format!("{}{item}", local.folder));
        match path.strip_prefix(self.root) {
            Some(rest) => format!("$(NuGetPackageRoot){rest}"),
            None => self.with_home(&path),
        }
    }
}

fn native(path: &str) -> String {
    if cfg!(windows) {
        path.replace('/', "\\")
    } else {
        path.to_string()
    }
}

fn imports(paths: &Paths, packages: &[Placed], extension: &str) -> Vec<Element> {
    let mut found = Vec::new();
    for package in packages {
        for item in &package.selection.build {
            if ends_with_ignore_case(item.file_name(), extension) {
                found.push(import(&paths.of(package.local, &item.path)));
            }
        }
    }
    found
}

fn import(path: &str) -> Element {
    Element::new("Import")
        .with("Project", path.to_string())
        .with("Condition", format!("Exists('{path}')"))
}

/// Что проект импортирует вне сборки отдельного фреймворка. Один файл импортируется один раз на проект.
fn outer_imports(
    paths: &Paths,
    packages: &[Placed],
    extension: &str,
    added: &mut HashSet<String>,
) -> Vec<Element> {
    let mut found = Vec::new();
    for package in packages {
        for item in &package.selection.build_multi_targeting {
            let path = format!("{}{}", package.local.folder, item.path);
            if ends_with_ignore_case(item.file_name(), extension) && added.insert(key(&path)) {
                found.push(import(&paths.of(package.local, &item.path)));
            }
        }
    }
    found
}

fn property<'a>(item: &'a Item, name: &str) -> Option<&'a str> {
    let found = item.properties.iter().find(|(other, _)| *other == name);
    found.map(|(_, value)| value.as_ref())
}

fn content_item(paths: &Paths, local: &Local, item: &Item) -> Element {
    let path = paths.of(local, &item.path);
    let action = property(item, "buildAction").unwrap_or("None");
    let mut element = Element::new(action)
        .with("Include", path.clone())
        .with("Condition", format!("Exists('{path}')"));
    let version = local.version.to_string();
    for (name, text) in [
        ("NuGetPackageId", local.id.as_ref()),
        ("NuGetPackageVersion", version.as_str()),
        ("NuGetItemType", action),
        ("Pack", "false"),
    ] {
        element.children.push(Element::leaf(name, text));
    }
    let output = property(item, "outputPath").or_else(|| property(item, "ppOutputPath"));
    let copies = property(item, "copyToOutput").is_some_and(|it| eq_ignore_case(it, "true"));
    let is_private = copies && output.is_some();
    if let Some(output) = output.filter(|_| copies) {
        let output = native(output);
        element
            .children
            .push(Element::leaf("CopyToOutputDirectory", "PreserveNewest"));
        element.children.push(Element::leaf("TargetPath", &output));
        if let Some(at) = output.rfind(std::path::is_separator).filter(|at| *at > 0) {
            let folder = format!("{}{SEPARATOR}", &output[..at]);
            element
                .children
                .push(Element::leaf("DestinationSubDirectory", &folder));
        }
    }
    let text = if is_private { "True" } else { "False" };
    element.children.push(Element::leaf("Private", text));
    let link: Vec<&str> = item
        .path
        .split('/')
        .filter(|part| !part.is_empty())
        .skip(3)
        .collect();
    element
        .children
        .push(Element::leaf("Link", &link.join(SEPARATOR)));
    element
}

fn language(name: &str) -> String {
    match name.to_ascii_uppercase().as_str() {
        "CS" => "C#".to_string(),
        "FS" => "F#".to_string(),
        other => other.to_string(),
    }
}

/// Файлы `contentFiles` пакета, разложенные по языкам программирования.
fn content_groups(paths: &Paths, package: &Placed) -> Vec<(Vec<String>, Vec<Element>)> {
    let mut items: Vec<&Item> = package.selection.content_files.iter().collect();
    items.sort_by(|a, b| cmp_ordinal(&a.path, &b.path));
    let code = |item: &Item| property(item, "codeLanguage").unwrap_or("any").to_string();
    let is_any = |code: &str| eq_ignore_case(code, "any");
    let mut languages: Vec<String> = Vec::new();
    let mut groups: Vec<(String, Vec<&Item>)> = Vec::new();
    for item in items {
        let code = code(item);
        if !is_any(&code) && !languages.iter().any(|other| eq_ignore_case(other, &code)) {
            languages.push(code.clone());
        }
        match groups
            .iter_mut()
            .find(|(other, _)| eq_ignore_case(other, &code))
        {
            Some((_, items)) => items.push(item),
            None => groups.push((code, vec![item])),
        }
    }
    languages.sort_by(|a, b| cmp_ignore_case(a, b));
    groups
        .into_iter()
        .map(|(code, items)| {
            let conditions = if is_any(&code) {
                let others = languages.iter();
                others
                    .map(|it| format!("'$(Language)' != '{}'", language(it)))
                    .collect()
            } else {
                vec![format!("'$(Language)' == '{}'", language(&code))]
            };
            let is_file = |item: &&&Item| {
                !item.is_empty_folder() && !ends_with_ignore_case(&item.path, ".pp")
            };
            let elements = items.iter().filter(is_file);
            let elements = elements.map(|item| content_item(paths, package.local, item));
            (conditions, elements.collect())
        })
        .collect()
}

/// Тексты обоих файлов: props и targets.
pub fn build(project: &Project, assets: &Assets, folders: &[&str]) -> (String, String) {
    let paths = Paths {
        root: folders[0],
        home: std::env::var("UserProfile")
            .ok()
            .filter(|home| !home.is_empty()),
    };
    let is_multi = project.crosses_targets || project.frameworks.len() > 1;
    let with_tools: HashSet<String> = assets
        .libraries
        .iter()
        .filter(|library| matches!(library, Library::Package(local) if local.has_tools()))
        .map(|library| key(library.name()))
        .collect();
    let (mut props, mut targets) = (Vec::new(), Vec::new());
    let mut added = HashSet::new();
    let group = |name, position, conditions: &[String], items| Group {
        name,
        position,
        conditions: conditions.to_vec(),
        items,
    };
    for target in &assets.targets {
        let graph = target.graph;
        if graph.runtime.is_some() {
            continue;
        }
        let own = match is_multi {
            true => vec![format!("'$(TargetFramework)' == '{}'", graph.alias)],
            false => Vec::new(),
        };
        let packages = placed(target);
        targets.push(group(
            "ImportGroup",
            2,
            &own,
            imports(&paths, &packages, ".targets"),
        ));
        props.push(group(
            "ImportGroup",
            2,
            &own,
            imports(&paths, &packages, ".props"),
        ));
        let root = &graph.nodes[0].library;
        let has_property = |local: &Local| {
            let mut asked = root.dependencies.iter().filter(|it| it.generates_path);
            with_tools.contains(&key(&local.id)) || asked.any(|it| it.is_named(&local.id))
        };
        let properties = packages
            .iter()
            .filter(|package| has_property(package.local));
        let properties = properties.map(|package| {
            let folder = native(package.local.folder.trim_end_matches('/'));
            Element::property(
                &format!("Pkg{}", package.local.id.replace('.', "_")),
                &folder,
            )
        });
        props.push(group("PropertyGroup", 1000, &own, properties.collect()));
        if is_multi {
            let outer = ["'$(TargetFramework)' == ''".to_string()];
            let items = outer_imports(&paths, &packages, ".targets", &mut added);
            targets.push(group("ImportGroup", 0, &outer, items));
            let items = outer_imports(&paths, &packages, ".props", &mut added);
            props.push(group("ImportGroup", 0, &outer, items));
        }
        if !project.skips_content {
            for package in &packages {
                for (mut conditions, items) in content_groups(&paths, package) {
                    conditions.extend_from_slice(&own);
                    props.push(group("ItemGroup", 1, &conditions, items));
                }
            }
        }
    }
    let condition = || format!(" {NOT_EXCLUDED} ");
    let mut properties = Element::new("PropertyGroup").with("Condition", condition());
    for (name, text) in [
        ("RestoreSuccess", "True".to_string()),
        ("RestoreTool", "NuGet".to_string()),
        (
            "ProjectAssetsFile",
            "$(MSBuildThisFileDirectory)project.assets.json".to_string(),
        ),
        ("NuGetPackageRoot", paths.with_home(folders[0])),
        ("NuGetPackageFolders", folders.join(";")),
        ("NuGetProjectStyle", "PackageReference".to_string()),
        ("NuGetToolVersion", "7.0.0".to_string()),
    ] {
        properties.children.push(Element::property(name, &text));
    }
    let mut roots = Element::new("ItemGroup").with("Condition", condition());
    for folder in folders {
        let folder = match folder.ends_with(std::path::is_separator) {
            true => folder.to_string(),
            false => format!("{folder}{SEPARATOR}"),
        };
        roots
            .children
            .push(Element::new("SourceRoot").with("Include", folder));
    }
    (
        write(props, vec![properties, roots]),
        write(targets, Vec::new()),
    )
}

fn placed<'a>(target: &'a TargetEntry) -> Vec<Placed<'a>> {
    let entries: HashMap<String, &super::assets::Entry> = target
        .libraries
        .iter()
        .map(|entry| (key(&entry.identity.name), entry.as_ref()))
        .collect();
    let packages = ordered(target.graph).into_iter().filter_map(|library| {
        if library.identity.kind != LibraryType::Package {
            return None;
        }
        let entry = entries.get(&key(&library.identity.name))?;
        Some(Placed {
            local: entry.local.as_ref()?,
            selection: &entry.selection,
        })
    });
    packages.collect()
}
