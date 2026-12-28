//! Общие понятия графа: зависимость, её вид и части пакета, которые она пропускает.

use super::text::{cmp_ignore_case, eq_ignore_case};
use super::version::{Range, Version};
use std::cmp::Ordering;
use std::sync::Arc;

/// Части пакета, которые доходят до проекта (`LibraryIncludeFlags`).
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Flags(pub u8);

impl Flags {
    pub const NONE: Self = Self(0);
    pub const RUNTIME: Self = Self(1);
    pub const COMPILE: Self = Self(2);
    pub const BUILD: Self = Self(4);
    pub const NATIVE: Self = Self(8);
    pub const CONTENT_FILES: Self = Self(16);
    pub const ANALYZERS: Self = Self(32);
    pub const BUILD_TRANSITIVE: Self = Self(64);
    pub const ALL: Self = Self(127);
    /// Что по умолчанию не идёт дальше к тем, кто ссылается на проект.
    pub const DEFAULT_SUPPRESS: Self = Self(4 | 16 | 32);
    pub const NO_CONTENT: Self = Self(127 & !16);

    const NAMES: [(&'static str, Self); 7] = [
        ("Runtime", Self::RUNTIME),
        ("Compile", Self::COMPILE),
        ("Build", Self::BUILD),
        ("Native", Self::NATIVE),
        ("ContentFiles", Self::CONTENT_FILES),
        ("Analyzers", Self::ANALYZERS),
        ("BuildTransitive", Self::BUILD_TRANSITIVE),
    ];

    pub fn has(self, other: Self) -> bool {
        self.0 & other.0 != 0
    }

    pub fn with(self, other: Self) -> Self {
        Self(self.0 | other.0)
    }

    pub fn and(self, other: Self) -> Self {
        Self(self.0 & other.0)
    }

    pub fn without(self, other: Self) -> Self {
        Self(self.0 & !other.0)
    }

    /// Разбор значений из nuspec и MSBuild: `buildTransitive` там включает и `build`.
    pub fn read(texts: impl IntoIterator<Item = impl AsRef<str>>) -> Self {
        texts.into_iter().fold(Self::NONE, |flags, text| {
            let text = text.as_ref().trim();
            let one = if eq_ignore_case(text, "all") {
                Self::ALL
            } else if eq_ignore_case(text, "buildtransitive") {
                Self::BUILD_TRANSITIVE.with(Self::BUILD)
            } else {
                Self::exact(text)
            };
            flags.with(one)
        })
    }

    /// Разбор того, что записал сам NuGet: каждое имя значит ровно себя.
    pub fn read_written(text: &str) -> Self {
        text.split(',').fold(Self::NONE, |flags, part| {
            let part = part.trim();
            flags.with(if eq_ignore_case(part, "all") {
                Self::ALL
            } else {
                Self::exact(part)
            })
        })
    }

    fn exact(text: &str) -> Self {
        Self::NAMES
            .iter()
            .find(|(name, _)| eq_ignore_case(name, text))
            .map_or(Self::NONE, |(_, flag)| *flag)
    }
}

/// `LibraryIncludeFlags.ToString()`.
impl std::fmt::Display for Flags {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match *self {
            Self::NONE => return f.write_str("None"),
            Self::ALL => return f.write_str("All"),
            _ => {}
        }
        let names: Vec<&str> = Self::NAMES
            .iter()
            .filter(|(_, flag)| self.has(*flag))
            .map(|(name, _)| *name)
            .collect();
        f.write_str(&names.join(", "))
    }
}

/// Чем может оказаться зависимость (`LibraryDependencyTarget`).
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Kinds(pub u8);

impl Kinds {
    pub const PACKAGE: Self = Self(1);
    pub const PROJECT: Self = Self(2);
    pub const EXTERNAL_PROJECT: Self = Self(4);
    pub const REFERENCE: Self = Self(16);
    pub const PACKAGE_OR_PROJECT: Self = Self(7);
    pub const ALL: Self = Self(63);
    /// Как получается из строкового значения в `project.frameworks.*.dependencies`.
    pub const ALL_BUT_REFERENCE: Self = Self(63 & !16);

    pub fn has(self, other: Self) -> bool {
        self.0 & other.0 != 0
    }

    pub fn read(text: &str) -> Self {
        let mut kinds = Self(0);
        let mut any = false;
        for part in text
            .split(',')
            .map(str::trim)
            .filter(|part| !part.is_empty())
        {
            any = true;
            kinds.0 |= match part.to_ascii_lowercase().as_str() {
                "package" => 1,
                "project" => 2,
                "externalproject" => 4,
                "assembly" => 8,
                "reference" => 16,
                "winmd" => 32,
                "all" => 63,
                _ => 0,
            };
        }
        if any { kinds } else { Self::ALL }
    }
}

/// Имя, диапазон версий и допустимый вид (`LibraryRange`).
#[derive(Clone, Debug, PartialEq)]
pub struct Reference {
    pub name: Arc<str>,
    pub range: Option<Range>,
    pub kinds: Kinds,
}

/// `LibraryDependency`.
#[derive(Clone, Debug, PartialEq)]
pub struct Dependency {
    pub reference: Reference,
    pub include: Flags,
    pub suppress_parent: Flags,
    pub no_warn: Vec<String>,
    pub is_auto_referenced: bool,
    pub is_centrally_managed: bool,
    pub generates_path: bool,
    pub aliases: Option<Arc<str>>,
    pub version_override: Option<Range>,
}

impl Dependency {
    pub fn new(name: &str, range: Option<Range>, kinds: Kinds) -> Self {
        Self {
            reference: Reference {
                name: name.into(),
                range,
                kinds,
            },
            include: Flags::ALL,
            suppress_parent: Flags::DEFAULT_SUPPRESS,
            no_warn: Vec::new(),
            is_auto_referenced: false,
            is_centrally_managed: false,
            generates_path: false,
            aliases: None,
            version_override: None,
        }
    }

    pub fn name(&self) -> &str {
        &self.reference.name
    }

    pub fn is_named(&self, name: &str) -> bool {
        eq_ignore_case(&self.reference.name, name)
    }
}

/// Порядок объявления совпадает с порядком строк `LibraryType` без учёта регистра: package, project, unresolved.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub enum LibraryType {
    Package,
    Project,
    Unresolved,
}

/// Выбранная библиотека (`LibraryIdentity`).
#[derive(Clone, Debug)]
pub struct Identity {
    pub kind: LibraryType,
    pub name: Arc<str>,
    pub version: Option<Version>,
}

impl PartialEq for Identity {
    fn eq(&self, other: &Self) -> bool {
        self.cmp(other) == Ordering::Equal
    }
}

impl Eq for Identity {}

impl PartialOrd for Identity {
    fn partial_cmp(&self, other: &Self) -> Option<Ordering> {
        Some(self.cmp(other))
    }
}

impl Ord for Identity {
    fn cmp(&self, other: &Self) -> Ordering {
        self.kind
            .cmp(&other.kind)
            .then_with(|| cmp_ignore_case(&self.name, &other.name))
            .then_with(|| self.version.cmp(&other.version))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn flags_are_read_and_written() {
        assert_eq!(Flags::read(["buildTransitive"]), Flags(68));
        assert_eq!(Flags::read_written("BuildTransitive"), Flags(64));
        assert_eq!(
            Flags::read(["Runtime", " compile"]).to_string(),
            "Runtime, Compile"
        );
        assert_eq!(
            Flags::ALL.without(Flags::BUILD).to_string(),
            "Runtime, Compile, Native, ContentFiles, Analyzers, BuildTransitive"
        );
        assert_eq!(Flags::read_written("Runtime, Compile"), Flags(3));
        assert_eq!(Kinds::read("Package"), Kinds::PACKAGE);
        assert_eq!(Kinds::read(""), Kinds::ALL);
    }
}
