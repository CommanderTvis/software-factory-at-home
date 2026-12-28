//! Чтение POM и метаданных Gradle ровно настолько, чтобы угадать следующие запросы.
//!
//! Версии выбирает Gradle. Ошибка здесь стоит лишнего или недостающего скачивания, но не неверной версии,
//! поэтому непонятное молча пропускается.

use serde::Deserialize;
use std::collections::HashMap;

/// Метка в POM: рядом лежит `.module`, и читать надо его.
const MARKER: &str = "published-with-gradle-metadata";

const SNAPSHOT: &str = "-SNAPSHOT";

/// Начало версии снимка с датой: `1.0` у `1.0-20260102.030405-6`.
fn dated(version: &str) -> Option<&str> {
    let is_number = |text: &str| !text.is_empty() && text.bytes().all(|it| it.is_ascii_digit());
    let (rest, build) = version.rsplit_once('-')?;
    let (base, time) = rest.rsplit_once('-')?;
    let (day, time) = time.split_once('.')?;
    let is_time = day.len() == 8 && time.len() == 6 && is_number(day) && is_number(time);
    (is_number(build) && is_time).then_some(base)
}

/// Версия последнего файла снимка по его `maven-metadata.xml`.
pub fn last_snapshot(version: &str, bytes: &[u8]) -> Option<String> {
    let source = String::from_utf8_lossy(bytes);
    let document = roxmltree::Document::parse(source.trim_start_matches('\u{feff}')).ok()?;
    let snapshot = child(child(document.root_element(), "versioning")?, "snapshot")?;
    let (time, build) = (text(snapshot, "timestamp"), text(snapshot, "buildNumber"));
    let full = format!("{}-{time}-{build}", version.strip_suffix(SNAPSHOT)?);
    dated(&full).is_some().then_some(full)
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct Module {
    pub group: String,
    pub name: String,
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct Component {
    pub module: Module,
    pub version: String,
}

impl Component {
    pub fn new(group: &str, name: &str, version: &str) -> Self {
        let module = Module {
            group: group.trim().into(),
            name: name.trim().into(),
        };
        Self {
            module,
            version: version.trim().into(),
        }
    }

    /// Точная версия, а не диапазон, не `latest.release`, не снимок без даты и не невычисленное свойство, и имена годятся для пути.
    pub fn is_exact(&self) -> bool {
        self.is_named() && !self.is_snapshot()
    }

    /// Снимок, у которого ещё не выбран файл: какой последний, написано в `maven-metadata.xml` рядом.
    pub fn is_snapshot(&self) -> bool {
        self.version.ends_with(SNAPSHOT)
    }

    /// То же, что `is_exact`, но годится и снимок.
    pub fn is_named(&self) -> bool {
        let plain = |text: &str| {
            !text.is_empty()
                && !text.contains("..")
                && text
                    .bytes()
                    .all(|it| it.is_ascii_alphanumeric() || b"._-+".contains(&it))
        };
        plain(&self.module.group)
            && plain(&self.module.name)
            && plain(&self.version)
            && !self.version.ends_with('+')
            && !self.version.starts_with("latest.")
    }

    /// О чём меняющийся файл по этому пути: снимок или, без версии, список версий модуля.
    pub fn of_changing(path: &str) -> Option<Self> {
        let (folder, file) = path.rsplit_once('/')?;
        let (rest, last) = folder.rsplit_once('/')?;
        if last.ends_with(SNAPSHOT) {
            let (group, name) = rest.rsplit_once('/')?;
            return Some(Self::new(&group.replace('/', "."), name, last));
        }
        (file == "maven-metadata.xml").then(|| Self::new(&rest.replace('/', "."), last, ""))
    }

    /// Версия, как её пишет сборка: у снимка без даты.
    pub fn declared(&self) -> Self {
        let mut result = self.clone();
        if let Some(base) = dated(&self.version) {
            result.version = format!("{base}{SNAPSHOT}");
        }
        result
    }

    /// Имя файла в репозитории: в описании снимка даты нет, а Gradle её подставляет.
    pub fn dated_file(&self, file: &str) -> String {
        let (name, version) = (&self.module.name, &self.version);
        let plain = format!("{name}-{}", self.declared().version);
        match file.strip_prefix(&plain) {
            Some(rest) => format!("{name}-{version}{rest}"),
            None => file.into(),
        }
    }

    /// Путь папки компонента в репозитории Maven. Файлы снимка с датой `1.0-20260102.030405-6` лежат в `1.0-SNAPSHOT`.
    pub fn folder(&self) -> String {
        let (group, name) = (self.module.group.replace('.', "/"), &self.module.name);
        match dated(&self.version) {
            Some(base) => format!("{group}/{name}/{base}{SNAPSHOT}"),
            None => format!("{group}/{name}/{}", self.version),
        }
    }

    pub fn file(&self, extension: &str) -> String {
        let (name, version) = (&self.module.name, &self.version);
        format!("{}/{name}-{version}.{extension}", self.folder())
    }
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Dependency {
    pub component: Component,
    pub scope: String,
    pub kind: String,
    pub classifier: String,
    pub optional: bool,
}

/// Зависимость, за описанием которой Gradle пойдёт дальше.
#[derive(Clone, Debug, Default, PartialEq, Eq, PartialOrd, Ord)]
pub struct Next {
    pub component: Component,
    /// Конец имени файла, если нужен не обычный `.jar`: `-classes.jar`.
    pub file: String,
}

impl From<Component> for Next {
    fn from(component: Component) -> Self {
        Self {
            component,
            file: String::new(),
        }
    }
}

#[derive(Clone, Debug, Default)]
pub struct Pom {
    pub own: Component,
    pub parent: Option<Component>,
    pub packaging: String,
    pub properties: HashMap<String, String>,
    pub managed: Vec<Dependency>,
    pub dependencies: Vec<Dependency>,
    pub relocation: Option<Component>,
    pub has_module: bool,
}

type Node<'a> = roxmltree::Node<'a, 'a>;

fn child<'a>(node: Node<'a>, name: &str) -> Option<Node<'a>> {
    node.children().find(|it| it.tag_name().name() == name)
}

fn text(node: Node, name: &str) -> String {
    let found = child(node, name).and_then(|it| it.text());
    found.unwrap_or_default().trim().to_string()
}

fn component(node: Node) -> Component {
    Component::new(
        &text(node, "groupId"),
        &text(node, "artifactId"),
        &text(node, "version"),
    )
}

fn dependencies(node: Option<Node>) -> Vec<Dependency> {
    let items = node.and_then(|it| child(it, "dependencies"));
    let items = items.into_iter().flat_map(|it| it.children());
    items
        .filter(|it| it.tag_name().name() == "dependency")
        .map(|it| Dependency {
            component: component(it),
            scope: text(it, "scope"),
            kind: text(it, "type"),
            classifier: text(it, "classifier"),
            optional: text(it, "optional") == "true",
        })
        .collect()
}

impl Pom {
    pub fn read(bytes: &[u8]) -> Option<Self> {
        let source = String::from_utf8_lossy(bytes);
        // DTD roxmltree не разбирает нарочно, и такой POM просто не помогает угадывать.
        let document = roxmltree::Document::parse(source.trim_start_matches('\u{feff}')).ok()?;
        let project = document.root_element();
        let parent = child(project, "parent").map(component);
        let mut own = component(project);
        if let Some(parent) = &parent {
            if own.module.group.is_empty() {
                own.module.group.clone_from(&parent.module.group);
            }
            if own.version.is_empty() {
                own.version.clone_from(&parent.version);
            }
        }
        let relocation = child(project, "distributionManagement")
            .and_then(|it| child(it, "relocation"))
            .map(|it| {
                let to = component(it);
                let or = |new: String, old: &str| if new.is_empty() { old.into() } else { new };
                Component {
                    module: Module {
                        group: or(to.module.group, &own.module.group),
                        name: or(to.module.name, &own.module.name),
                    },
                    version: or(to.version, &own.version),
                }
            });
        let properties = child(project, "properties").into_iter();
        let properties = properties
            .flat_map(|it| it.children())
            .filter(Node::is_element);
        Some(Self {
            parent,
            packaging: text(project, "packaging"),
            properties: properties
                .map(|it| {
                    let value = it.text().unwrap_or_default().trim();
                    (it.tag_name().name().to_string(), value.to_string())
                })
                .collect(),
            managed: dependencies(child(project, "dependencyManagement")),
            dependencies: dependencies(Some(project)),
            relocation,
            has_module: source.contains(MARKER),
            own,
        })
    }
}

/// POM вместе с родителями: ближний к началу главнее.
pub struct Effective {
    chain: Vec<Pom>,
    properties: HashMap<String, String>,
    managed: HashMap<Module, String>,
}

impl Effective {
    pub fn new(chain: Vec<Pom>) -> Self {
        let mut properties = HashMap::new();
        for pom in chain.iter().rev() {
            properties.extend(pom.properties.clone());
        }
        if let Some(own) = chain.first() {
            for prefix in ["project.", "pom.", ""] {
                let mut set = |name: &str, value: &str| {
                    properties.insert(format!("{prefix}{name}"), value.to_string());
                };
                set("groupId", &own.own.module.group);
                set("artifactId", &own.own.module.name);
                set("version", &own.own.version);
                if let Some(parent) = &own.parent {
                    set("parent.groupId", &parent.module.group);
                    set("parent.version", &parent.version);
                }
            }
        }
        let mut result = Self {
            chain,
            properties,
            managed: HashMap::new(),
        };
        for item in result.all(|pom| &pom.managed) {
            if item.scope != "import" {
                let known = result.managed.entry(item.component.module);
                known.or_insert(item.component.version);
            }
        }
        result
    }

    fn fill(&self, text: &str) -> String {
        let mut text = text.to_string();
        // Свойства ссылаются друг на друга. Предел спасает от ссылок по кругу.
        for _ in 0..16 {
            let Some(start) = text.find("${") else { break };
            let Some(length) = text[start..].find('}') else {
                break;
            };
            let Some(value) = self.properties.get(&text[start + 2..start + length]) else {
                break;
            };
            text = format!("{}{value}{}", &text[..start], &text[start + length + 1..]);
        }
        text
    }

    fn filled(&self, item: &Component) -> Component {
        Component::new(
            &self.fill(&item.module.group),
            &self.fill(&item.module.name),
            &self.fill(&item.version),
        )
    }

    fn all<'a>(&'a self, pick: impl Fn(&'a Pom) -> &'a Vec<Dependency>) -> Vec<Dependency> {
        let items = self.chain.iter().flat_map(pick);
        items
            .map(|it| Dependency {
                component: self.filled(&it.component),
                ..it.clone()
            })
            .collect()
    }

    /// Импортированные BOM по порядку.
    pub fn imports(&self) -> Vec<Component> {
        let items = self.all(|pom| &pom.managed).into_iter();
        items
            .filter(|it| it.scope == "import")
            .map(|it| it.component)
            .collect()
    }

    /// Версии из импортированного BOM. Уже известное главнее.
    pub fn import(&mut self, bom: &HashMap<Module, String>) {
        for (module, version) in bom {
            self.managed
                .entry(module.clone())
                .or_insert_with(|| version.clone());
        }
    }

    pub fn managed(&self) -> &HashMap<Module, String> {
        &self.managed
    }

    pub fn relocation(&self) -> Option<Component> {
        let to = self.chain.first()?.relocation.as_ref()?;
        Some(self.filled(to))
    }

    /// За чем Gradle пойдёт дальше: compile и runtime без необязательных.
    pub fn next(&self) -> Vec<Next> {
        let items = self.all(|pom| &pom.dependencies).into_iter();
        items
            .filter(|it| !it.optional && matches!(it.scope.as_str(), "" | "compile" | "runtime"))
            .map(|mut it| {
                if it.component.version.is_empty()
                    && let Some(version) = self.managed.get(&it.component.module)
                {
                    it.component.version.clone_from(version);
                }
                let file = match (it.classifier.as_str(), it.kind.as_str()) {
                    ("", _) => String::new(),
                    (classifier, "" | "jar") => format!("-{classifier}.jar"),
                    (classifier, kind) => format!("-{classifier}.{kind}"),
                };
                Next {
                    component: it.component,
                    file,
                }
            })
            .collect()
    }
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct RawModule {
    component: RawComponent,
    variants: Vec<RawVariant>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct RawComponent {
    group: String,
    module: String,
    version: String,
}

#[derive(Deserialize, Default)]
#[serde(default, rename_all = "camelCase")]
struct RawVariant {
    attributes: HashMap<String, serde_json::Value>,
    capabilities: Vec<RawCapability>,
    dependencies: Vec<RawDependency>,
    dependency_constraints: Vec<RawDependency>,
    files: Vec<RawFile>,
    #[serde(rename = "available-at")]
    available_at: Option<RawComponent>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct RawCapability {
    group: String,
    name: String,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct RawDependency {
    group: String,
    module: String,
    version: RawVersion,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct RawVersion {
    strictly: String,
    requires: String,
    prefers: String,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct RawFile {
    url: String,
}

impl RawDependency {
    fn component(&self) -> Component {
        let version = &self.version;
        let version = [&version.strictly, &version.requires, &version.prefers]
            .into_iter()
            .find(|it| !it.is_empty())
            .map_or("", String::as_str);
        Component::new(&self.group, &self.module, version)
    }
}

/// То же из `.module`.
#[derive(Clone, Debug, Default)]
pub struct Published {
    pub own: Component,
    pub next: Vec<Component>,
    /// Версии, которые компонент требует от других: из них состоят платформы.
    pub managed: HashMap<Module, String>,
    /// Файлы вариантов библиотеки, без исходников и документации.
    pub files: Vec<String>,
}

impl Published {
    pub fn read(bytes: &[u8]) -> Option<Self> {
        let raw: RawModule = serde_json::from_slice(bytes).ok()?;
        let mut result = Self {
            own: Component::new(
                &raw.component.group,
                &raw.component.module,
                &raw.component.version,
            ),
            ..Self::default()
        };
        for variant in &raw.variants {
            let category = variant.attributes.get("org.gradle.category");
            if category.is_some_and(|it| it == "documentation" || it == "verification") {
                continue;
            }
            // Варианты с чужими возможностями (test-fixtures, дополнительные функции) нужны только по прямому запросу.
            if !variant.capabilities.is_empty()
                && !variant.capabilities.iter().any(|it| {
                    it.group == result.own.module.group && it.name == result.own.module.name
                })
            {
                continue;
            }
            if let Some(it) = &variant.available_at {
                let to = Component::new(&it.group, &it.module, &it.version);
                // Варианты других платформ (js, native) сборке JVM не нужны, а описание Gradle берёт только у выбранного.
                let platform = variant.attributes.get("org.jetbrains.kotlin.platform.type");
                if platform.is_none_or(|it| it == "jvm") {
                    result.next.push(to);
                }
            }
            for item in &variant.dependency_constraints {
                let item = item.component();
                if !item.version.is_empty() {
                    result.managed.entry(item.module).or_insert(item.version);
                }
            }
            let items = variant.dependencies.iter();
            result.next.extend(items.map(RawDependency::component));
            let files = variant.files.iter().map(|it| it.url.clone());
            result.files.extend(files);
        }
        for item in &mut result.next {
            if item.version.is_empty()
                && let Some(version) = result.managed.get(&item.module)
            {
                item.version.clone_from(version);
            }
        }
        result.next.sort();
        result.next.dedup();
        result.files.sort();
        result.files.dedup();
        Some(result)
    }
}

/// Сравнение версий как у Gradle в обычных случаях: по частям, числа больше слов, `-rc` меньше выпуска.
/// Нужно только чтобы угадать победителя: настоящий выбор делает Gradle.
pub fn is_newer(left: &str, right: &str) -> bool {
    fn parts(text: &str) -> Vec<(bool, u64, String)> {
        let mut result = Vec::new();
        let mut current = String::new();
        let mut digits = false;
        let push = |text: &mut String, digits: bool, to: &mut Vec<_>| {
            if !text.is_empty() {
                let number = text.parse().unwrap_or(u64::MAX);
                to.push((
                    digits,
                    if digits { number } else { 0 },
                    std::mem::take(text),
                ));
            }
        };
        for symbol in text.chars() {
            if "._-+".contains(symbol) || symbol.is_ascii_digit() != digits {
                push(&mut current, digits, &mut result);
            }
            digits = symbol.is_ascii_digit();
            if !"._-+".contains(symbol) {
                current.push(symbol);
            }
        }
        push(&mut current, digits, &mut result);
        result
    }
    let (left, right) = (parts(left), parts(right));
    for index in 0..left.len().max(right.len()) {
        let order = match (left.get(index), right.get(index)) {
            (Some(a), Some(b)) => a.0.cmp(&b.0).then(a.1.cmp(&b.1)).then_with(|| {
                if a.0 {
                    std::cmp::Ordering::Equal
                } else {
                    a.2.cmp(&b.2)
                }
            }),
            // Лишнее число делает версию больше, лишнее слово — меньше.
            (Some(a), None) if a.0 => std::cmp::Ordering::Greater,
            (Some(_), None) => std::cmp::Ordering::Less,
            (None, Some(b)) if b.0 => std::cmp::Ordering::Less,
            (None, _) => std::cmp::Ordering::Greater,
        };
        if order.is_ne() {
            return order.is_gt();
        }
    }
    false
}

#[cfg(test)]
mod tests {
    use super::*;

    const CHILD: &str = r#"<?xml version="1.0"?>
<project xmlns="http://maven.apache.org/POM/4.0.0">
  <parent><groupId>g</groupId><artifactId>p</artifactId><version>1</version></parent>
  <artifactId>a</artifactId>
  <dependencies>
    <dependency><groupId>${project.groupId}</groupId><artifactId>b</artifactId><version>${b.version}</version></dependency>
    <dependency><groupId>x</groupId><artifactId>managed</artifactId></dependency>
    <dependency><groupId>x</groupId><artifactId>test</artifactId><version>1</version><scope>test</scope></dependency>
    <dependency><groupId>x</groupId><artifactId>opt</artifactId><version>1</version><optional>true</optional></dependency>
  </dependencies>
</project>"#;
    const PARENT: &str = r"<project><groupId>g</groupId><artifactId>p</artifactId><version>1</version>
  <properties><b.version>${c}</b.version><c>7</c></properties>
  <dependencyManagement><dependencies>
    <dependency><groupId>x</groupId><artifactId>managed</artifactId><version>3</version></dependency>
    <dependency><groupId>x</groupId><artifactId>bom</artifactId><version>4</version><type>pom</type><scope>import</scope></dependency>
  </dependencies></dependencyManagement></project>";

    #[test]
    fn names_of_changing_files() {
        let snapshot = Some(Component::new("a.b", "c", "1-SNAPSHOT"));
        for file in ["maven-metadata.xml", "c-1-20260102.030405-6.jar"] {
            let path = format!("a/b/c/1-SNAPSHOT/{file}");
            assert_eq!(Component::of_changing(&path), snapshot);
        }
        let list = Some(Component::new("a.b", "c", ""));
        assert_eq!(Component::of_changing("a/b/c/maven-metadata.xml"), list);
        assert_eq!(Component::of_changing("a/b/c/1/c-1.jar"), None);
    }

    #[test]
    fn versions_come_from_parent_properties_and_management() {
        let chain = [CHILD, PARENT].map(|it| Pom::read(it.as_bytes()).unwrap());
        let pom = Effective::new(chain.into());
        let expected = [
            Component::new("g", "b", "7"),
            Component::new("x", "managed", "3"),
        ];
        assert_eq!(pom.next(), expected.map(Next::from));
        assert_eq!(pom.imports(), [Component::new("x", "bom", "4")]);
    }

    #[test]
    fn properties_in_a_circle_do_not_hang() {
        let source = "<project><groupId>g</groupId><artifactId>a</artifactId><version>${a}</version><properties><a>${b}</a><b>${a}</b></properties><dependencies><dependency><groupId>g</groupId><artifactId>z</artifactId><version>${a}</version></dependency></dependencies></project>";
        let pom = Effective::new(vec![Pom::read(source.as_bytes()).unwrap()]);
        assert!(pom.next().iter().all(|it| !it.component.is_exact()));
    }

    #[test]
    fn module_metadata_skips_documentation_and_other_platforms() {
        let source = br#"{"component":{"group":"g","module":"a","version":"1"},"variants":[
          {"attributes":{"org.gradle.category":"library"},"dependencies":[{"group":"g","module":"b"},{"group":"g","module":"c","version":{"strictly":"2","requires":"2"}}],
           "dependencyConstraints":[{"group":"g","module":"b","version":{"requires":"5"}}],"files":[{"url":"a-1.jar"}]},
          {"attributes":{"org.gradle.category":"documentation"},"files":[{"url":"a-1-sources.jar"}]},
          {"attributes":{"org.jetbrains.kotlin.platform.type":"js"},"available-at":{"group":"g","module":"a-js","version":"1"}},
          {"attributes":{"org.jetbrains.kotlin.platform.type":"jvm"},"available-at":{"group":"g","module":"a-jvm","version":"1"}}]}"#;
        let module = Published::read(source).unwrap();
        let expected = [("a-jvm", "1"), ("b", "5"), ("c", "2")];
        let expected = expected.map(|(name, version)| Component::new("g", name, version));
        assert_eq!(module.next, expected);
        assert_eq!(module.files, ["a-1.jar"]);
    }

    #[test]
    fn versions_compare_like_in_gradle() {
        for (newer, older) in [
            ("1.10", "1.9"),
            ("1.0", "1.0-rc1"),
            ("1.0.1", "1.0"),
            ("2.0", "1.9.9"),
            ("1.0-rc2", "1.0-rc1"),
        ] {
            assert!(is_newer(newer, older), "{newer} > {older}");
            assert!(!is_newer(older, newer), "{older} < {newer}");
        }
        assert!(!is_newer("1.0", "1.0"));
    }

    #[test]
    fn inexact_versions_are_not_guessed() {
        for version in [
            "[1,2)",
            "1.+",
            "latest.release",
            "${x}",
            "",
            "1-SNAPSHOT",
            "../1",
        ] {
            assert!(!Component::new("g", "a", version).is_exact(), "{version}");
        }
        assert!(Component::new("g", "a", "1.0+build.5").is_exact());
    }

    #[test]
    fn a_dated_snapshot_lies_in_the_folder_of_its_version() {
        let xml = b"<metadata><versioning><snapshot><timestamp>20260102.030405</timestamp><buildNumber>6</buildNumber></snapshot></versioning></metadata>";
        let version = last_snapshot("1.0-SNAPSHOT", xml).unwrap();
        assert_eq!(version, "1.0-20260102.030405-6");
        let own = Component::new("g.h", "a", &version);
        assert!(own.is_exact());
        assert_eq!(
            own.file("jar"),
            "g/h/a/1.0-SNAPSHOT/a-1.0-20260102.030405-6.jar"
        );
        assert_eq!(Component::new("g", "a", "1.0-2").folder(), "g/a/1.0-2");
    }
}
