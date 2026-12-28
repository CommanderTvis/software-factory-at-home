//! Версии и диапазоны NuGet: разбор, сравнение, запись и выбор лучшей версии. Перенесено из NuGet.Versioning.

use std::cmp::Ordering;
use std::fmt;
use std::sync::Arc;

use super::text::{cmp_ignore_case, eq_ignore_case, starts_with_ignore_case};

#[derive(Clone, Debug)]
pub struct Version(Arc<Parts>);

#[derive(Debug)]
struct Parts {
    numbers: [i32; 4],
    release: String,
    /// Как версия написана в файле, если не так, как её пишет сам NuGet.
    written: Option<Box<str>>,
}

impl Version {
    pub fn new(numbers: [i32; 4], release: &str) -> Self {
        Self(Arc::new(Parts {
            numbers,
            release: release.to_owned(),
            written: None,
        }))
    }

    pub fn parse(text: &str) -> Option<Self> {
        let value = text.trim();
        if value.is_empty() {
            return None;
        }
        let (body, metadata) = split_at_sign(value, '+');
        // Плюс раньше дефиса: дефис принадлежит метаданным.
        let (numbers, release) = split_at_sign(body, '-');
        let numbers = parse_numbers(numbers)?;
        // Как в NuGet, знак в самом конце строки не отделяет пустую часть, а портит число версии.
        if let Some(release) = release
            && !release.split('.').all(|label| is_valid_label(label, false))
        {
            return None;
        }
        if let Some(metadata) = metadata
            && !metadata.split('.').all(|label| is_valid_label(label, true))
        {
            return None;
        }
        let mut version = Self::new(numbers, release.unwrap_or_default());
        // Версии с метаданными или с точкой в метке NuGet всегда пишет по-своему.
        if metadata.is_none()
            && !version.0.release.contains('.')
            && version.to_string() != value
            && let Some(parts) = Arc::get_mut(&mut version.0)
        {
            parts.written = Some(value.into());
        }
        Some(version)
    }

    /// Версия, как она написана в файле (`NuGetVersion.ToString`): так NuGet пишет её в части сообщений.
    pub fn written(&self) -> String {
        match &self.0.written {
            Some(text) => text.to_string(),
            None => self.to_string(),
        }
    }

    pub fn numbers(&self) -> [i32; 4] {
        self.0.numbers
    }

    pub fn release(&self) -> &str {
        &self.0.release
    }

    pub fn is_prerelease(&self) -> bool {
        !self.0.release.is_empty()
    }

    fn cmp_numbers(&self, other: &Self) -> Ordering {
        self.0.numbers.cmp(&other.0.numbers)
    }

    /// Запись только из чисел, без метки выпуска.
    fn number_text(&self) -> String {
        let [major, minor, patch, revision] = self.0.numbers;
        if revision > 0 {
            format!("{major}.{minor}.{patch}.{revision}")
        } else {
            format!("{major}.{minor}.{patch}")
        }
    }

    /// Имя папки версии в общей папке пакетов.
    pub fn folder(&self) -> String {
        self.to_string().to_lowercase()
    }
}

fn split_at_sign(text: &str, sign: char) -> (&str, Option<&str>) {
    match text.split_once(sign) {
        Some((head, tail)) => (head, Some(tail)),
        None => (text, None),
    }
}

/// Нормализованная запись: нулевая четвёртая часть и метаданные не пишутся.
impl fmt::Display for Version {
    fn fmt(&self, out: &mut fmt::Formatter<'_>) -> fmt::Result {
        out.write_str(&self.number_text())?;
        if self.is_prerelease() {
            write!(out, "-{}", self.0.release)?;
        }
        Ok(())
    }
}

impl PartialEq for Version {
    fn eq(&self, other: &Self) -> bool {
        Arc::ptr_eq(&self.0, &other.0)
            || (self.0.numbers == other.0.numbers
                && eq_ignore_case(&self.0.release, &other.0.release))
    }
}

impl Eq for Version {}

impl std::hash::Hash for Version {
    fn hash<H: std::hash::Hasher>(&self, state: &mut H) {
        self.0.numbers.hash(state);
        super::text::key(&self.0.release).hash(state);
    }
}

impl PartialOrd for Version {
    fn partial_cmp(&self, other: &Self) -> Option<Ordering> {
        Some(self.cmp(other))
    }
}

impl Ord for Version {
    fn cmp(&self, other: &Self) -> Ordering {
        self.cmp_numbers(other)
            .then_with(|| match (self.is_prerelease(), other.is_prerelease()) {
                (false, false) => Ordering::Equal,
                (true, false) => Ordering::Less,
                (false, true) => Ordering::Greater,
                (true, true) => cmp_labels(&self.0.release, &other.0.release),
            })
    }
}

fn cmp_labels(a: &str, b: &str) -> Ordering {
    let (mut left, mut right) = (a.split('.'), b.split('.'));
    loop {
        let order = match (left.next(), right.next()) {
            (None, None) => return Ordering::Equal,
            (None, Some(_)) => return Ordering::Less,
            (Some(_), None) => return Ordering::Greater,
            (Some(a), Some(b)) => match (a.parse::<i32>(), b.parse::<i32>()) {
                (Ok(a), Ok(b)) => a.cmp(&b),
                (Ok(_), Err(_)) => Ordering::Less,
                (Err(_), Ok(_)) => Ordering::Greater,
                (Err(_), Err(_)) => cmp_ignore_case(a, b),
            },
        };
        if order != Ordering::Equal {
            return order;
        }
    }
}

fn is_valid_label(label: &str, leading_zeros: bool) -> bool {
    if label.is_empty()
        || !label
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || byte == b'-')
    {
        return false;
    }
    leading_zeros
        || label.len() == 1
        || !label.starts_with('0')
        || !label.bytes().all(|byte| byte.is_ascii_digit())
}

/// От одной до четырёх частей, пробелы вокруг чисел допустимы.
fn parse_numbers(text: &str) -> Option<[i32; 4]> {
    let mut numbers = [0; 4];
    for (index, part) in text.split('.').enumerate() {
        let part = part.trim();
        if part.is_empty() || !part.bytes().all(|byte| byte.is_ascii_digit()) {
            return None;
        }
        *numbers.get_mut(index)? = part.parse().ok()?;
    }
    Some(numbers)
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Behavior {
    None,
    Prerelease,
    Revision,
    Patch,
    Minor,
    Major,
    AbsoluteLatest,
    PrereleaseRevision,
    PrereleasePatch,
    PrereleaseMinor,
    PrereleaseMajor,
}

/// Плавающая версия: `1.*`, `1.2.*-beta*`, `*-*`.
#[derive(Clone, Debug)]
pub struct Float {
    pub behavior: Behavior,
    pub min: Version,
    pub prefix: Option<String>,
}

impl PartialEq for Float {
    fn eq(&self, other: &Self) -> bool {
        self.behavior == other.behavior && self.min == other.min
    }
}

impl Float {
    /// Плавающая часть при сравнении диапазонов считается самой большой: `1.*` выше, чем `1.13.2`.
    fn highest(&self) -> [i32; 4] {
        let mut numbers = self.min.numbers();
        let fixed = match self.behavior {
            Behavior::None | Behavior::Prerelease => 4,
            Behavior::Revision | Behavior::PrereleaseRevision => 3,
            Behavior::Patch | Behavior::PrereleasePatch => 2,
            Behavior::Minor | Behavior::PrereleaseMinor => 1,
            Behavior::Major | Behavior::PrereleaseMajor => {
                return [i32::MAX, i32::MAX, i32::MAX, 0];
            }
            Behavior::AbsoluteLatest => 0,
        };
        numbers[fixed..].fill(i32::MAX);
        numbers
    }

    fn new(behavior: Behavior, min: Version, prefix: Option<String>) -> Self {
        let prefix = prefix.or_else(|| min.is_prerelease().then(|| min.release().to_owned()));
        Self {
            behavior,
            min,
            prefix,
        }
    }

    pub fn parse(text: &str) -> Option<Self> {
        if text.trim().is_empty() {
            return None;
        }
        if text == "*" {
            return Some(Self::new(
                Behavior::Major,
                Version::new([0, 0, 0, 0], ""),
                None,
            ));
        }
        if text == "*-*" {
            return Some(Self::new(
                Behavior::AbsoluteLatest,
                Version::new([0, 0, 0, 0], "0"),
                Some(String::new()),
            ));
        }
        let (first, last) = (text.find('*'), text.rfind('*'));
        let ends_with_star = last == Some(text.len() - 1);
        let has_metadata = text.contains('+');
        if first != last && !has_metadata {
            let dash = text.find('-')?;
            if !ends_with_star || first? + 1 != dash {
                return None;
            }
            let stable = format!("{}0", &text[..dash - 1]);
            let behavior = match stable.split('.').count() {
                1 => Behavior::PrereleaseMajor,
                2 => Behavior::PrereleaseMinor,
                3 => Behavior::PrereleasePatch,
                4 => Behavior::PrereleaseRevision,
                _ => Behavior::None,
            };
            let prefix = &text[dash + 1..text.len() - 1];
            let zero = if prefix.is_empty() || prefix.ends_with('.') {
                "0"
            } else {
                ""
            };
            let min = Version::parse(&format!("{stable}-{prefix}{zero}"))?;
            return Some(Self::new(behavior, min, Some(prefix.to_owned())));
        }
        if ends_with_star && !has_metadata {
            let mut actual = text[..text.len() - 1].to_owned();
            let mut prefix = None;
            let behavior = if !text.contains('-') {
                actual.push('0');
                match actual.split('.').count() {
                    2 => Behavior::Minor,
                    3 => Behavior::Patch,
                    4 => Behavior::Revision,
                    _ => Behavior::None,
                }
            } else {
                if text.find('-') == text.rfind('-') {
                    let label = &actual[actual.rfind('-').map_or(0, |dash| dash + 1)..];
                    let is_open = label.is_empty() || actual.ends_with('.');
                    prefix = Some(label.to_owned());
                    if is_open {
                        actual.push('0');
                    }
                }
                Behavior::Prerelease
            };
            return Some(Self::new(behavior, Version::parse(&actual)?, prefix));
        }
        Some(Self::new(Behavior::None, Version::parse(text)?, None))
    }

    fn satisfies(&self, version: &Version) -> bool {
        let (own, their) = (self.min.numbers(), version.numbers());
        let same = |count: usize| own[..count] == their[..count];
        let is_stable = !version.is_prerelease();
        let is_labelled = is_stable
            || starts_with_ignore_case(version.release(), self.prefix.as_deref().unwrap_or(""));
        match self.behavior {
            Behavior::None => false,
            Behavior::AbsoluteLatest => true,
            Behavior::Major => is_stable,
            Behavior::Minor => same(1) && is_stable,
            Behavior::Patch => same(2) && is_stable,
            Behavior::Revision => same(3) && is_stable,
            Behavior::Prerelease => same(4) && is_labelled,
            Behavior::PrereleaseRevision => same(3) && is_labelled,
            Behavior::PrereleasePatch => same(2) && is_labelled,
            Behavior::PrereleaseMinor => same(1) && is_labelled,
            Behavior::PrereleaseMajor => is_labelled,
        }
    }

    pub fn includes_prerelease(&self) -> bool {
        !matches!(
            self.behavior,
            Behavior::None
                | Behavior::Major
                | Behavior::Minor
                | Behavior::Patch
                | Behavior::Revision
        )
    }
}

impl fmt::Display for Float {
    fn fmt(&self, out: &mut fmt::Formatter<'_>) -> fmt::Result {
        let [major, minor, patch, _] = self.min.numbers();
        let prefix = self.prefix.as_deref().unwrap_or("");
        match self.behavior {
            Behavior::None => write!(out, "{}", self.min),
            Behavior::Prerelease => write!(out, "{}-{prefix}*", self.min.number_text()),
            Behavior::Revision => write!(out, "{major}.{minor}.{patch}.*"),
            Behavior::Patch => write!(out, "{major}.{minor}.*"),
            Behavior::Minor => write!(out, "{major}.*"),
            Behavior::Major => out.write_str("*"),
            Behavior::PrereleaseRevision => write!(out, "{major}.{minor}.{patch}.*-{prefix}*"),
            Behavior::PrereleasePatch => write!(out, "{major}.{minor}.*-{prefix}*"),
            Behavior::PrereleaseMinor => write!(out, "{major}.*-{prefix}*"),
            Behavior::PrereleaseMajor => write!(out, "*-{prefix}*"),
            Behavior::AbsoluteLatest => out.write_str("*-*"),
        }
    }
}

#[derive(Clone, Debug)]
pub struct Range {
    pub min: Option<Version>,
    pub max: Option<Version>,
    includes_min: bool,
    includes_max: bool,
    pub float: Option<Float>,
}

impl PartialEq for Range {
    fn eq(&self, other: &Self) -> bool {
        self.includes_min() == other.includes_min()
            && self.includes_max() == other.includes_max()
            && self.min == other.min
            && self.max == other.max
            && self.is_floating() == other.is_floating()
            && self.float == other.float
    }
}

impl Range {
    /// `VersionRange.All`.
    pub fn all() -> Self {
        Self {
            min: None,
            max: None,
            includes_min: true,
            includes_max: true,
            float: None,
        }
    }

    pub fn at_least(min: Version) -> Self {
        Self {
            min: Some(min),
            ..Self::all_exclusive_max()
        }
    }

    fn all_exclusive_max() -> Self {
        Self {
            includes_max: false,
            ..Self::all()
        }
    }

    pub fn parse(text: &str) -> Option<Self> {
        let value = text.trim();
        let (first, last) = (value.chars().next()?, value.chars().last()?);
        if value == "*" {
            return Some(Self {
                min: Some(Version::new([0; 4], "")),
                float: Float::parse(value),
                ..Self::all()
            });
        }
        let (min_text, max_text, includes_min, includes_max) = if first == '[' || first == '(' {
            if last != ']' && last != ')' || value.len() < 2 {
                return None;
            }
            let (includes_min, includes_max) = (first == '[', last == ']');
            let parts: Vec<&str> = value[1..value.len() - 1].split(',').collect();
            if parts.iter().all(|part| part.is_empty()) {
                return None;
            }
            match parts[..] {
                [single] if includes_min && includes_max => (single, single, true, true),
                [min, max] => (min, max, includes_min, includes_max),
                _ => return None,
            }
        } else {
            (value, "", true, false)
        };
        let (mut min, mut max, mut float) = (None, None, None);
        if !min_text.trim().is_empty() {
            if min_text.contains('*') {
                let parsed = Float::parse(min_text)?;
                min = Some(parsed.min.clone());
                float = Some(parsed);
            } else {
                min = Some(Version::parse(min_text)?);
            }
        }
        if !max_text.trim().is_empty() {
            max = Some(Version::parse(max_text)?);
        }
        if let (Some(min), Some(max)) = (&min, &max) {
            match min.cmp(max) {
                Ordering::Greater => return None,
                Ordering::Equal if includes_min != includes_max => return None,
                _ => {}
            }
        }
        Some(Self {
            min,
            max,
            includes_min,
            includes_max,
            float,
        })
    }

    pub fn includes_min(&self) -> bool {
        self.min.is_some() && self.includes_min
    }

    pub fn includes_max(&self) -> bool {
        self.max.is_some() && self.includes_max
    }

    pub fn is_floating(&self) -> bool {
        self.float
            .as_ref()
            .is_some_and(|float| float.behavior != Behavior::None)
    }

    fn has_prerelease_bounds(&self) -> bool {
        self.min.as_ref().is_some_and(Version::is_prerelease)
            || self.max.as_ref().is_some_and(Version::is_prerelease)
    }

    pub fn satisfies(&self, version: &Version) -> bool {
        self.min.as_ref().is_none_or(|min| match min.cmp(version) {
            Ordering::Less => true,
            Ordering::Equal => self.includes_min,
            Ordering::Greater => false,
        }) && self.max.as_ref().is_none_or(|max| match max.cmp(version) {
            Ordering::Greater => true,
            Ordering::Equal => self.includes_max,
            Ordering::Less => false,
        })
    }

    pub fn is_better(&self, current: Option<&Version>, considering: &Version) -> bool {
        if !self.has_prerelease_bounds()
            && considering.is_prerelease()
            && !self.float.as_ref().is_some_and(Float::includes_prerelease)
        {
            return false;
        }
        if !self.satisfies(considering) {
            return false;
        }
        let Some(current) = current else {
            return true;
        };
        if self.is_floating()
            && let Some(float) = &self.float
        {
            return match (float.satisfies(current), float.satisfies(considering)) {
                (true, false) => false,
                (false, true) => true,
                (true, true) => current < considering,
                (false, false) => match (*current < float.min, *considering < float.min) {
                    (true, false) => true,
                    (false, true) => false,
                    (false, false) => current > considering,
                    (true, true) => current < considering,
                },
            };
        }
        current > considering
    }

    pub fn best<'a>(&self, versions: impl IntoIterator<Item = &'a Version>) -> Option<&'a Version> {
        let mut best = None;
        for version in versions {
            if self.is_better(best, version) {
                best = Some(version);
            }
        }
        best
    }

    /// Запись `>= 1.0.0 < 2.0.0` из раздела projectFileDependencyGroups.
    pub fn group_text(&self) -> String {
        let mut text = String::new();
        if let Some(min) = &self.min {
            text.push_str(if self.includes_min { " >= " } else { " > " });
            match &self.float {
                Some(float) if self.is_floating() => text.push_str(&float.to_string()),
                _ => text.push_str(&min.to_string()),
            }
        }
        if let Some(max) = &self.max {
            text.push_str(if self.includes_max { " <= " } else { " < " });
            text.push_str(&max.to_string());
        }
        text
    }

    /// `ToNonSnapshotRange().PrettyPrint()`: так диапазон показывают сообщения.
    pub fn pretty(&self) -> String {
        let min = self.min.as_ref().map(|min| match &self.float {
            Some(float) if float.behavior == Behavior::Prerelease => without_snapshot(min),
            _ => min.clone(),
        });
        match (&min, &self.max) {
            (None, None) => String::new(),
            (Some(min), Some(max)) if min == max && self.includes_min && self.includes_max => {
                format!("(= {min})")
            }
            _ => {
                let mut parts = Vec::new();
                if let Some(min) = &min {
                    parts.push(format!(
                        ">{} {min}",
                        if self.includes_min { "=" } else { "" }
                    ));
                }
                if let Some(max) = &self.max {
                    parts.push(format!(
                        "<{} {max}",
                        if self.includes_max { "=" } else { "" }
                    ));
                }
                format!("({})", parts.join(" && "))
            }
        }
    }

    /// `ToNonSnapshotRange().ToLegacyShortString()`: эта запись стоит у зависимостей в project.assets.json.
    pub fn legacy_short(&self) -> String {
        if let (Some(min), Some(float)) = (&self.min, &self.float)
            && float.behavior == Behavior::Prerelease
        {
            let plain = Range {
                min: Some(without_snapshot(min)),
                float: None,
                ..self.clone()
            };
            return plain.legacy_short();
        }
        match (&self.min, &self.max) {
            (Some(min), None) if self.includes_min => min.to_string(),
            (Some(min), Some(max)) if self.includes_min && self.includes_max && min == max => {
                format!("[{min}]")
            }
            _ => self.bracketed(false),
        }
    }

    fn bracketed(&self, shows_float: bool) -> String {
        let min = match (&self.min, &self.float) {
            (Some(_), Some(float)) if shows_float && self.is_floating() => float.to_string(),
            (Some(min), _) => min.to_string(),
            (None, _) => String::new(),
        };
        format!(
            "{}{min}, {}{}",
            if self.includes_min() { '[' } else { '(' },
            self.max
                .as_ref()
                .map(ToString::to_string)
                .unwrap_or_default(),
            if self.includes_max() { ']' } else { ')' },
        )
    }

    /// Не ниже ли этот диапазон дальнего: от ответа зависит предупреждение о понижении версии.
    pub fn is_at_least(&self, far: &Range) -> bool {
        let Some(near_min) = &self.min else {
            return true;
        };
        let Some(far_min) = &far.min else {
            return false;
        };
        if !self.is_floating() && !far.is_floating() {
            return near_min >= far_min;
        }
        let split = |range: &Range, min: &Version| match &range.float {
            Some(float) if range.is_floating() => {
                (float.highest(), float.prefix.clone().unwrap_or_default())
            }
            _ => (min.numbers(), min.release().to_owned()),
        };
        let is_any = |range: &Range| {
            range.is_floating()
                && range
                    .float
                    .as_ref()
                    .is_some_and(|float| float.behavior == Behavior::Major)
        };
        if is_any(self) {
            return true;
        }
        if is_any(far) {
            return false;
        }
        let ((near_numbers, near_label), (far_numbers, far_label)) =
            (split(self, near_min), split(far, far_min));
        match near_numbers.cmp(&far_numbers) {
            Ordering::Equal => {}
            order => return order == Ordering::Greater,
        }
        if near_label.is_empty() {
            return true;
        }
        if far_label.is_empty() {
            return false;
        }
        let length = near_label.len().min(far_label.len());
        match cmp_ignore_case(&near_label[..length], &far_label[..length]) {
            Ordering::Greater => true,
            Ordering::Less => false,
            Ordering::Equal => match (self.is_floating(), far.is_floating()) {
                (true, false) => true,
                (false, true) => false,
                _ => near_label.len() <= far_label.len(),
            },
        }
    }
}

/// Нормализованная запись `[1.0.0, )`.
impl fmt::Display for Range {
    fn fmt(&self, out: &mut fmt::Formatter<'_>) -> fmt::Result {
        out.write_str(&self.bracketed(true))
    }
}

/// Нижняя граница `1.0.0-beta-*` без служебного нуля или дефиса в конце.
fn without_snapshot(version: &Version) -> Version {
    let labels: Vec<&str> = version.release().split('.').collect();
    let Some((last, head)) = labels.split_last() else {
        return version.clone();
    };
    let fixed = if *last == "0" {
        ""
    } else if let Some(cut) = last.strip_suffix("--").or_else(|| last.strip_suffix('-')) {
        cut
    } else {
        return version.clone();
    };
    let mut labels = head.to_vec();
    if !fixed.is_empty() {
        labels.push(fixed);
    }
    Version::new(version.numbers(), &labels.join("."))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn version(text: &str) -> Version {
        Version::parse(text).unwrap()
    }

    fn best(range: &str, versions: &[&str]) -> Option<String> {
        let versions: Vec<Version> = versions.iter().map(|text| version(text)).collect();
        Range::parse(range)
            .unwrap()
            .best(&versions)
            .map(ToString::to_string)
    }

    #[test]
    fn versions_are_normalized() {
        assert_eq!(version("1").to_string(), "1.0.0");
        assert_eq!(version("1.0.0.0").to_string(), "1.0.0");
        assert_eq!(version("1.02.0.4-Beta.1+abc").to_string(), "1.2.0.4-Beta.1");
        assert!(Version::parse("1.0.0-01").is_none());
        assert!(Version::parse("1.0.0-").is_none());
        assert!(Version::parse("1..0").is_none());
        assert!(Version::parse("$(X)").is_none());
    }

    #[test]
    fn written_versions_keep_their_spelling() {
        for (text, written) in [
            ("2.0", "2.0"),
            ("1.2.3.0", "1.2.3.0"),
            ("1.0-Beta", "1.0-Beta"),
            ("1.0-beta.1", "1.0.0-beta.1"),
            ("1.0+build", "1.0.0"),
            ("1.2.3", "1.2.3"),
        ] {
            assert_eq!(version(text).written(), written);
        }
        assert_eq!(Range::parse("2.*").unwrap().min.unwrap().written(), "2.0");
        assert_eq!(Range::parse("*").unwrap().min.unwrap().written(), "0.0.0");
    }

    #[test]
    fn versions_are_ordered() {
        let sorted = [
            "1.0.0-2",
            "1.0.0-10",
            "1.0.0-alpha",
            "1.0.0-alpha.1",
            "1.0.0-beta",
            "1.0.0",
            "1.0.0.1",
        ];
        for pair in sorted.windows(2) {
            assert!(version(pair[0]) < version(pair[1]), "{pair:?}");
        }
    }

    #[test]
    fn ranges_are_written_as_nuget_does() {
        for (text, normal, short) in [
            ("1.0", "[1.0.0, )", "1.0.0"),
            ("[1.0]", "[1.0.0, 1.0.0]", "[1.0.0]"),
            ("(,2.0)", "(, 2.0.0)", "(, 2.0.0)"),
            ("1.*", "[1.*, )", "1.0.0"),
            ("[1.0,2.0)", "[1.0.0, 2.0.0)", "[1.0.0, 2.0.0)"),
            ("*", "[*, )", "0.0.0"),
            ("2.86.0-*", "[2.86.0-*, )", "2.86.0"),
            ("1.0.0-beta-*", "[1.0.0-beta-*, )", "1.0.0-beta"),
        ] {
            let range = Range::parse(text).unwrap();
            assert_eq!(range.to_string(), normal);
            assert_eq!(range.legacy_short(), short);
        }
    }

    #[test]
    fn floating_part_counts_as_the_highest() {
        let is_at_least = |near: &str, far: &str| {
            let read = |text| Range::parse(text).unwrap();
            read(near).is_at_least(&read(far))
        };
        for (high, low) in [
            ("1.*", "1.13.2"),
            ("2.0.0", "1.*"),
            ("1.13.*", "1.13.2"),
            ("1.*", "1.13.*"),
            ("1.13.2.*", "1.13.2.5"),
            ("*", "999.0.0"),
            ("*-*", "999.0.0"),
            ("1.0.0-beta*", "1.0.0-beta"),
        ] {
            assert!(is_at_least(high, low), "{high} {low}");
            assert!(!is_at_least(low, high), "{low} {high}");
        }
        // Без метки NuGet считает их равными.
        assert!(is_at_least("2.86.0-*", "2.86.0") && is_at_least("2.86.0", "2.86.0-*"));
    }

    #[test]
    fn best_version_follows_the_range() {
        let versions = ["1.0.0", "1.1.0", "1.2.0-beta", "2.0.0", "3.0.0-rc.1"];
        assert_eq!(best("1.0.5", &versions).as_deref(), Some("1.1.0"));
        assert_eq!(best("1.*", &versions).as_deref(), Some("1.1.0"));
        assert_eq!(best("*", &versions).as_deref(), Some("2.0.0"));
        assert_eq!(best("*-*", &versions).as_deref(), Some("3.0.0-rc.1"));
        assert_eq!(best("1.2.0-*", &versions).as_deref(), Some("1.2.0-beta"));
        assert_eq!(best("[4.0,)", &versions), None);
    }
}
