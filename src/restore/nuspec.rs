//! Описание пакета (`.nuspec`): то, что из него нужно восстановлению.

use super::framework::{Framework, cmp_sorted};
use super::library::{Dependency, Flags, Kinds};
use super::text::{cmp_ignore_case, eq_ignore_case};
use super::version::{Range, Version};
use roxmltree::{Document, Node};

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Nuspec {
    pub id: String,
    pub version: Option<Version>,
    pub dependencies: Vec<(Framework, Vec<Dependency>)>,
    pub framework_assemblies: Vec<(Framework, Vec<String>)>,
    pub framework_references: Vec<(Framework, Vec<String>)>,
    pub references: Vec<(Framework, Vec<String>)>,
    pub content_files: Vec<ContentEntry>,
    pub package_types: Vec<String>,
    pub is_serviceable: bool,
}

/// Строка `<files>` из `<contentFiles>`.
#[derive(Clone, Debug, PartialEq)]
pub struct ContentEntry {
    pub include: String,
    pub exclude: Option<String>,
    pub build_action: Option<String>,
    pub copies: Option<bool>,
    pub flattens: Option<bool>,
}

impl Nuspec {
    pub fn parse(bytes: &[u8]) -> Result<Self, String> {
        let text = decode(bytes)?;
        let options = roxmltree::ParsingOptions {
            allow_dtd: false,
            ..Default::default()
        };
        let document =
            Document::parse_with_options(&text, options).map_err(|error| error.to_string())?;
        let metadata = document
            .root_element()
            .children()
            .find(|node| node.is_element() && node.tag_name().name() == "metadata")
            .ok_or("nuspec has no metadata element")?;
        let reader = Reader {
            space: metadata.default_namespace(),
        };
        let value = |name| {
            reader
                .children(metadata, name)
                .next()
                .map(|node| content(node))
        };
        let version = value("version");
        let is_true = |text: String| matches!(text.trim(), "true" | "1");
        Ok(Self {
            id: value("id").ok_or("nuspec has no id")?,
            version: version.as_deref().and_then(Version::parse),
            dependencies: reader.dependencies(metadata)?,
            framework_assemblies: reader.framework_assemblies(metadata)?,
            framework_references: reader.framework_references(metadata)?,
            references: reader.references(metadata)?,
            content_files: reader.content_files(metadata)?,
            package_types: reader
                .nested(metadata, "packageTypes", "packageType")
                .filter_map(|node| node.attribute("name"))
                .map(|name| name.trim().to_string())
                .collect(),
            is_serviceable: value("serviceable").is_some_and(is_true),
        })
    }

    pub fn has_type(&self, name: &str) -> bool {
        self.package_types
            .iter()
            .any(|other| eq_ignore_case(other, name))
    }
}

/// UTF-8 или UTF-16: старые пакеты бывают в обеих.
fn decode(bytes: &[u8]) -> Result<String, String> {
    let units = |read: fn([u8; 2]) -> u16| {
        let units: Vec<u16> = bytes[2..]
            .as_chunks::<2>()
            .0
            .iter()
            .map(|pair| read(*pair))
            .collect();
        String::from_utf16(&units).map_err(|error| error.to_string())
    };
    match bytes {
        [0xff, 0xfe, ..] => units(u16::from_le_bytes),
        [0xfe, 0xff, ..] => units(u16::from_be_bytes),
        _ => {
            let bytes = bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(bytes);
            let text = std::str::from_utf8(bytes).map_err(|error| error.to_string())?;
            Ok(text.to_string())
        }
    }
}

/// Весь текст внутри элемента (`XElement.Value`).
fn content(node: Node) -> String {
    node.descendants()
        .filter(Node::is_text)
        .filter_map(|node| node.text())
        .collect()
}

fn framework(text: Option<&str>) -> Result<Framework, String> {
    match text {
        None | Some("") => Ok(Framework::any()),
        Some(text) => Framework::parse(text).ok_or_else(|| format!("unknown framework '{text}'")),
    }
}

struct Reader<'a> {
    space: Option<&'a str>,
}

impl<'a> Reader<'a> {
    fn children<'n>(
        &self,
        node: Node<'n, 'n>,
        name: &'static str,
    ) -> impl Iterator<Item = Node<'n, 'n>> + use<'n, 'a> {
        let space = self.space.map(str::to_string);
        node.children().filter(move |node| {
            node.is_element()
                && node.tag_name().name() == name
                && node.tag_name().namespace().unwrap_or_default()
                    == space.as_deref().unwrap_or_default()
        })
    }

    fn nested<'n>(
        &self,
        node: Node<'n, 'n>,
        outer: &'static str,
        inner: &'static str,
    ) -> impl Iterator<Item = Node<'n, 'n>> {
        let outers: Vec<_> = self.children(node, outer).collect();
        let inners: Vec<_> = outers
            .into_iter()
            .flat_map(|node| self.children(node, inner))
            .collect();
        inners.into_iter()
    }

    fn dependencies(&self, metadata: Node) -> Result<Vec<(Framework, Vec<Dependency>)>, String> {
        let mut groups = Vec::new();
        for group in self.nested(metadata, "dependencies", "group") {
            groups.push((
                framework(group.attribute("targetFramework"))?,
                self.packages(self.children(group, "dependency"))?,
            ));
        }
        if groups.is_empty() {
            let packages = self.packages(self.nested(metadata, "dependencies", "dependency"))?;
            if !packages.is_empty() {
                groups.push((Framework::any(), packages));
            }
        }
        Ok(groups)
    }

    fn packages<'n>(
        &self,
        nodes: impl Iterator<Item = Node<'n, 'n>>,
    ) -> Result<Vec<Dependency>, String> {
        let mut packages: Vec<Dependency> = Vec::new();
        for node in nodes {
            let id = node.attribute("id").ok_or("dependency without id")?;
            // Неверная версия читается как «любая»: так делает нестрогая проверка NuGet.
            let range = node
                .attribute("version")
                .and_then(Range::parse)
                .unwrap_or_else(Range::all);
            let flags = |name| {
                let texts = node.attribute(name).unwrap_or_default().split(',');
                texts
                    .map(str::trim)
                    .filter(|text| !text.is_empty())
                    .collect::<Vec<_>>()
            };
            let (include, exclude) = (flags("include"), flags("exclude"));
            let mut allowed = if include.is_empty() {
                Flags::NO_CONTENT
            } else {
                Flags::read(include)
            };
            allowed = allowed.without(Flags::read(exclude));
            let dependency = Dependency {
                include: allowed,
                suppress_parent: Flags::NONE,
                ..Dependency::new(id, Some(range), Kinds::PACKAGE_OR_PROJECT)
            };
            let is_repeated = packages.iter().any(|other| {
                other.is_named(id)
                    && other.reference.range == dependency.reference.range
                    && other.include == dependency.include
            });
            if !is_repeated {
                packages.push(dependency);
            }
        }
        Ok(packages)
    }

    fn references(&self, metadata: Node) -> Result<Vec<(Framework, Vec<String>)>, String> {
        let files = |nodes: Vec<Node>| -> Vec<String> {
            nodes
                .iter()
                .filter_map(|node| node.attribute("file"))
                .filter(|file| !file.is_empty())
                .map(str::to_string)
                .collect()
        };
        let mut groups = Vec::new();
        for group in self.nested(metadata, "references", "group") {
            let items = files(self.children(group, "reference").collect());
            groups.push((framework(group.attribute("targetFramework"))?, items));
        }
        if groups.is_empty() {
            let items = files(self.nested(metadata, "references", "reference").collect());
            if !items.is_empty() {
                groups.push((Framework::any(), items));
            }
        }
        Ok(groups)
    }

    fn framework_assemblies(
        &self,
        metadata: Node,
    ) -> Result<Vec<(Framework, Vec<String>)>, String> {
        let mut groups: Vec<(Framework, Vec<String>)> = Vec::new();
        for node in self.nested(metadata, "frameworkAssemblies", "frameworkAssembly") {
            let names = node.attribute("targetFramework").unwrap_or_default();
            let mut frameworks = Vec::new();
            if names.is_empty() {
                frameworks.push(Framework::any());
            }
            for name in names.split(',').filter(|name| !name.is_empty()) {
                frameworks.push(framework(Some(name.trim()))?);
            }
            for framework in frameworks {
                let at = groups.iter().position(|(other, _)| *other == framework);
                let at = at.unwrap_or_else(|| {
                    groups.push((framework, Vec::new()));
                    groups.len() - 1
                });
                let items = &mut groups[at].1;
                let name = node.attribute("assemblyName").unwrap_or_default();
                if !name.is_empty() && !items.iter().any(|item| eq_ignore_case(item, name)) {
                    items.push(name.to_string());
                }
            }
        }
        groups.sort_by(|(a, _), (b, _)| cmp_sorted(a, b));
        for (_, items) in &mut groups {
            items.sort_by(|a, b| cmp_ignore_case(a, b));
        }
        Ok(groups)
    }

    fn framework_references(
        &self,
        metadata: Node,
    ) -> Result<Vec<(Framework, Vec<String>)>, String> {
        let mut groups = Vec::new();
        for group in self.nested(metadata, "frameworkReferences", "group") {
            let mut names: Vec<String> = Vec::new();
            for node in self.children(group, "frameworkReference") {
                let name = node.attribute("name").unwrap_or_default();
                if !names.iter().any(|other| eq_ignore_case(other, name)) {
                    names.push(name.to_string());
                }
            }
            groups.push((framework(group.attribute("targetFramework"))?, names));
        }
        Ok(groups)
    }

    fn content_files(&self, metadata: Node) -> Result<Vec<ContentEntry>, String> {
        let flag = |node: Node, name| match node.attribute(name) {
            None => Ok(None),
            Some(text) if eq_ignore_case(text, "true") => Ok(Some(true)),
            Some(text) if eq_ignore_case(text, "false") => Ok(Some(false)),
            Some(text) => Err(format!("invalid value for {name}: '{text}'")),
        };
        let mut entries = Vec::new();
        for node in self.nested(metadata, "contentFiles", "files") {
            let filled = |name| {
                let text = node.attribute(name).filter(|text| !text.is_empty());
                text.map(str::to_string)
            };
            let include = node
                .attribute("include")
                .ok_or("files entry without include")?;
            entries.push(ContentEntry {
                include: include.to_string(),
                exclude: filled("exclude"),
                build_action: filled("buildAction"),
                copies: flag(node, "copyToOutput")?,
                flattens: flag(node, "flatten")?,
            });
        }
        Ok(entries)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn groups_flags_and_namespaces_are_read() {
        let text = r#"<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata>
  <id>A</id><version>1.2</version>
  <dependencies>
    <group targetFramework=".NETStandard2.0"><dependency id="B" version="1.0" exclude="Build,Analyzers" /></group>
    <group targetFramework="net8.0" />
  </dependencies>
  <frameworkAssemblies><frameworkAssembly assemblyName="System.Xml" targetFramework="net45, net46" /></frameworkAssemblies>
</metadata></package>"#;
        let nuspec = Nuspec::parse(text.as_bytes()).unwrap();
        assert_eq!(nuspec.dependencies.len(), 2);
        let dependency = &nuspec.dependencies[0].1[0];
        assert_eq!(
            dependency.include.to_string(),
            "Runtime, Compile, Native, BuildTransitive"
        );
        assert_eq!(nuspec.framework_assemblies.len(), 2);
        assert_eq!(nuspec.version.unwrap().to_string(), "1.2.0");
    }
}
