//! Целевые фреймворки: разбор имён, краткие имена, совместимость и выбор ближайшего. Перенесено из NuGet.Frameworks.

use std::cmp::Ordering;
use std::collections::HashMap;
use std::fmt;
use std::sync::{Arc, LazyLock, Mutex};

use super::text::{cmp_ignore_case, eq_ignore_case, starts_with_ignore_case};

type Numbers = [i32; 4];
const EMPTY: Numbers = [0; 4];
const MAX: Numbers = [i32::MAX, 0, 0, 0];

const CORE_APP: &str = ".NETCoreApp";
const STANDARD_APP: &str = ".NETStandardApp";
const STANDARD: &str = ".NETStandard";
const PLATFORM: &str = ".NETPlatform";
const NET: &str = ".NETFramework";
const NET_CORE: &str = ".NETCore";
const PORTABLE: &str = ".NETPortable";
const WINDOWS: &str = "Windows";
const PHONE: &str = "WindowsPhone";
const PHONE_APP: &str = "WindowsPhoneApp";
const SILVERLIGHT: &str = "Silverlight";
const DNX: &str = "DNX";
const DNX_CORE: &str = "DNXCore";
const ASP: &str = "ASP.NET";
const ASP_CORE: &str = "ASP.NETCore";
const WINRT: &str = "WinRT";
const UAP: &str = "UAP";
const TIZEN: &str = "Tizen";
const ANDROID: &str = "MonoAndroid";
const ANY: &str = "Any";
const AGNOSTIC: &str = "Agnostic";
const UNSUPPORTED: &str = "Unsupported";

const SHORT_NAMES: &[(&str, &str)] = &[
    (CORE_APP, "netcoreapp"),
    (STANDARD_APP, "netstandardapp"),
    (STANDARD, "netstandard"),
    (PLATFORM, "dotnet"),
    (NET, "net"),
    (".NETMicroFramework", "netmf"),
    (SILVERLIGHT, "sl"),
    (PORTABLE, "portable"),
    (PHONE, "wp"),
    (PHONE_APP, "wpa"),
    (WINDOWS, "win"),
    (ASP, "aspnet"),
    (ASP_CORE, "aspnetcore"),
    ("native", "native"),
    (ANDROID, "monoandroid"),
    ("MonoTouch", "monotouch"),
    ("MonoMac", "monomac"),
    ("Xamarin.iOS", "xamarinios"),
    ("Xamarin.Mac", "xamarinmac"),
    ("Xamarin.PlayStation3", "xamarinpsthree"),
    ("Xamarin.PlayStation4", "xamarinpsfour"),
    ("Xamarin.PlayStationVita", "xamarinpsvita"),
    ("Xamarin.WatchOS", "xamarinwatchos"),
    ("Xamarin.TVOS", "xamarintvos"),
    ("Xamarin.Xbox360", "xamarinxboxthreesixty"),
    ("Xamarin.XboxOne", "xamarinxboxone"),
    (DNX, "dnx"),
    (DNX_CORE, "dnxcore"),
    (NET_CORE, "netcore"),
    (WINRT, "winrt"),
    (UAP, "uap"),
    (TIZEN, "tizen"),
    (".NETnanoFramework", "netnano"),
];

const SYNONYMS: &[(&str, &str)] = &[
    ("NETFramework", NET),
    (".NET", NET),
    ("NETCore", NET_CORE),
    ("NETPortable", PORTABLE),
    ("asp.net", ASP),
    ("asp.netcore", ASP_CORE),
    ("Xamarin.PlayStationThree", "Xamarin.PlayStation3"),
    ("XamarinPlayStationThree", "Xamarin.PlayStation3"),
    ("Xamarin.PlayStationFour", "Xamarin.PlayStation4"),
    ("XamarinPlayStationFour", "Xamarin.PlayStation4"),
    ("XamarinPlayStationVita", "Xamarin.PlayStationVita"),
];

const PROFILES: &[(&str, &str)] = &[
    ("Client", "Client"),
    ("CF", "CompactFramework"),
    ("Full", ""),
    ("WP", "WindowsPhone"),
    ("WP71", "WindowsPhone71"),
];

/// Состав профилей переносимых библиотек.
const PORTABLE_PROFILES: &[(i32, &[&str])] = &[
    (31, &["win81", "wp81"]),
    (32, &["win81", "wpa81"]),
    (44, &["net451", "win81"]),
    (84, &["wp81", "wpa81"]),
    (151, &["net451", "win81", "wpa81"]),
    (157, &["win81", "wp81", "wpa81"]),
    (7, &["net45", "win8"]),
    (49, &["net45", "wp8"]),
    (78, &["net45", "win8", "wp8"]),
    (111, &["net45", "win8", "wpa81"]),
    (259, &["net45", "win8", "wpa81", "wp8"]),
    (2, &["net4", "win8", "sl4", "wp7"]),
    (3, &["net4", "sl4"]),
    (4, &["net45", "sl4", "win8", "wp7"]),
    (5, &["net4", "win8"]),
    (6, &["net403", "win8"]),
    (14, &["net4", "sl5"]),
    (18, &["net403", "sl4"]),
    (19, &["net403", "sl5"]),
    (23, &["net45", "sl4"]),
    (24, &["net45", "sl5"]),
    (36, &["net4", "sl4", "win8", "wp8"]),
    (37, &["net4", "sl5", "win8"]),
    (41, &["net403", "sl4", "win8"]),
    (42, &["net403", "sl5", "win8"]),
    (46, &["net45", "sl4", "win8"]),
    (47, &["net45", "sl5", "win8"]),
    (88, &["net4", "sl4", "win8", "wp75"]),
    (92, &["net4", "win8", "wpa81"]),
    (95, &["net403", "sl4", "win8", "wp7"]),
    (96, &["net403", "sl4", "win8", "wp75"]),
    (102, &["net403", "win8", "wpa81"]),
    (104, &["net45", "sl4", "win8", "wp75"]),
    (136, &["net4", "sl5", "win8", "wp8"]),
    (143, &["net403", "sl4", "win8", "wp8"]),
    (147, &["net403", "sl5", "win8", "wp8"]),
    (154, &["net45", "sl4", "win8", "wp8"]),
    (158, &["net45", "sl5", "win8", "wp8"]),
    (225, &["net4", "sl5", "win8", "wpa81"]),
    (240, &["net403", "sl5", "win8", "wpa81"]),
    (255, &["net45", "sl5", "win8", "wpa81"]),
    (328, &["net4", "sl5", "win8", "wpa81", "wp8"]),
    (336, &["net403", "sl5", "win8", "wpa81", "wp8"]),
    (344, &["net45", "sl5", "win8", "wpa81", "wp8"]),
];
const PROFILES_WITH_MONO: &[i32] = &[
    5, 6, 7, 14, 19, 24, 37, 42, 44, 47, 49, 78, 92, 102, 111, 136, 147, 151, 158, 225, 255, 259,
    328, 336, 344,
];
const MONO: &[&str] = &[
    ANDROID,
    "MonoTouch",
    "Xamarin.iOS",
    "Xamarin.Mac",
    "Xamarin.WatchOS",
    "Xamarin.TVOS",
];
/// Наибольший .NET Standard, который может использовать профиль.
const PROFILE_STANDARD: &[(i32, i32)] = &[
    (7, 1),
    (31, 0),
    (32, 2),
    (44, 2),
    (49, 0),
    (78, 0),
    (84, 0),
    (111, 1),
    (151, 2),
    (157, 0),
    (259, 0),
];

/// Фреймворк. Запасные фреймворки сюда не входят, они лежат в [`Target`].
#[derive(Clone, Debug)]
pub struct Framework {
    pub name: Arc<str>,
    pub version: Numbers,
    pub profile: Arc<str>,
    pub platform: Arc<str>,
    pub platform_version: Numbers,
}

/// Как `NuGetFrameworkFullComparer`: «Unsupported» не равен даже себе, но здесь он нужен как значение, поэтому равен.
impl PartialEq for Framework {
    fn eq(&self, other: &Self) -> bool {
        self.version == other.version
            && self.platform_version == other.platform_version
            && eq_ignore_case(&self.name, &other.name)
            && eq_ignore_case(&self.profile, &other.profile)
            && eq_ignore_case(&self.platform, &other.platform)
    }
}

impl Eq for Framework {}

impl std::hash::Hash for Framework {
    fn hash<H: std::hash::Hasher>(&self, state: &mut H) {
        self.version.hash(state);
        self.name.to_ascii_lowercase().hash(state);
        self.profile.to_ascii_lowercase().hash(state);
        self.platform.to_ascii_lowercase().hash(state);
    }
}

impl Framework {
    fn with_profile(name: &str, version: Numbers, profile: &str) -> Self {
        Self {
            name: name.into(),
            version,
            profile: profile.into(),
            platform: "".into(),
            platform_version: EMPTY,
        }
    }

    fn plain(name: &str, version: Numbers) -> Self {
        Self::with_profile(name, version, "")
    }

    fn with_platform(version: Numbers, platform: &str, platform_version: Numbers) -> Self {
        Self {
            platform: platform.into(),
            platform_version,
            ..Self::plain(CORE_APP, version)
        }
    }

    pub fn any() -> Self {
        Self::plain(ANY, EMPTY)
    }

    pub fn unsupported() -> Self {
        Self::plain(UNSUPPORTED, EMPTY)
    }

    /// Фреймворк, про который известно только имя папки.
    pub fn named(name: &str) -> Self {
        Self::plain(name, EMPTY)
    }

    /// Чем в пакете становится папка `any` (`CommonFrameworks.DotNet`).
    pub fn dotnet() -> Self {
        Self::plain(PLATFORM, EMPTY)
    }

    /// .NET Framework любой версии.
    pub fn desktop_any() -> Self {
        Self::plain(NET, EMPTY)
    }

    pub fn is_desktop(&self) -> bool {
        [NET, ASP, DNX]
            .iter()
            .any(|name| eq_ignore_case(&self.name, name))
    }

    pub fn is_any(&self) -> bool {
        eq_ignore_case(&self.name, ANY)
    }

    pub fn is_unsupported(&self) -> bool {
        eq_ignore_case(&self.name, UNSUPPORTED)
    }

    fn is_agnostic(&self) -> bool {
        eq_ignore_case(&self.name, AGNOSTIC)
    }

    pub fn is_specific(&self) -> bool {
        !self.is_any() && !self.is_unsupported() && !self.is_agnostic()
    }

    pub fn is_core_app(&self) -> bool {
        eq_ignore_case(&self.name, CORE_APP)
    }

    /// .NET 5 и новее.
    pub fn is_net5_era(&self) -> bool {
        self.version[0] >= 5 && self.is_core_app()
    }

    fn is_net6_era(&self) -> bool {
        self.version[0] >= 6 && self.is_core_app()
    }

    fn is_portable(&self) -> bool {
        self.version[0] < 5 && eq_ignore_case(&self.name, PORTABLE)
    }

    fn has_platform(&self) -> bool {
        !self.platform.is_empty()
    }

    pub fn is_package_based(&self) -> bool {
        [
            DNX_CORE,
            PLATFORM,
            STANDARD,
            STANDARD_APP,
            CORE_APP,
            UAP,
            TIZEN,
        ]
        .iter()
        .any(|name| eq_ignore_case(&self.name, name))
            || self.is_net_core_50()
    }

    fn is_net_core_50(&self) -> bool {
        self.version[0] >= 5 && eq_ignore_case(&self.name, NET_CORE)
    }

    /// Разбор имени папки (`net8.0`) или полного имени (`.NETCoreApp,Version=v8.0`).
    pub fn parse(text: &str) -> Option<Self> {
        if text.contains(',') {
            Self::parse_full(text, None)
        } else {
            Self::parse_folder(text)
        }
    }

    /// Разбор полного имени без догадок об именах папок.
    pub fn parse_name(text: &str) -> Option<Self> {
        Self::parse_full(text, None)
    }

    fn parse_full(text: &str, platform: Option<&str>) -> Option<Self> {
        let parts = parts(text);
        let first = parts.first()?;
        if let Some(special) = special(first) {
            return Some(special);
        }
        let name = identifier(first).unwrap_or((*first).to_owned());
        let version = version_part(&parts)?;
        let mut profile = parts
            .iter()
            .find_map(|part| {
                starts_with_ignore_case(part, "Profile=")
                    .then(|| part["Profile=".len()..].to_owned())
            })
            .unwrap_or_default();
        if let Some(long) = long_profile(&profile) {
            profile = long;
        }
        if version[0] >= 5 && eq_ignore_case(&name, CORE_APP) {
            let platform = parts_of_platform(platform.unwrap_or(""))?;
            return Some(Self::with_platform(version, &platform.0, platform.1));
        }
        Some(Self::with_profile(&name, version, &profile))
    }

    pub fn parse_folder(text: &str) -> Option<Self> {
        let unescaped;
        let text = if text.contains('%') {
            unescaped = unescape(text);
            unescaped.as_str()
        } else {
            text
        };
        if let Some(special) = special(text) {
            return Some(special);
        }
        let lower = text.to_ascii_lowercase();
        // Короткие имена, которые общий разбор понял бы иначе.
        match lower.as_str() {
            "dotnet" => return Some(Self::plain(PLATFORM, [5, 0, 0, 0])),
            "45" | "4.5" => return Some(Self::plain(NET, [4, 5, 0, 0])),
            "40" | "4.0" | "4" => return Some(Self::plain(NET, [4, 0, 0, 0])),
            "35" | "3.5" => return Some(Self::plain(NET, [3, 5, 0, 0])),
            "20" | "2" | "2.0" => return Some(Self::plain(NET, [2, 0, 0, 0])),
            _ => {}
        }
        let unsupported = Some(Self::unsupported());
        let letters = text
            .bytes()
            .take_while(|byte| byte.is_ascii_alphabetic() || *byte == b'.')
            .count();
        let digits = text[letters..]
            .bytes()
            .take_while(|byte| byte.is_ascii_digit() || *byte == b'.')
            .count();
        let (name, rest) = text.split_at(letters);
        let (number, rest) = rest.split_at(digits);
        let profile = match rest.strip_prefix('-') {
            Some("") => return unsupported,
            Some(profile)
                if profile
                    .bytes()
                    .all(|byte| byte.is_ascii_alphanumeric() || b".+-".contains(&byte)) =>
            {
                profile
            }
            None if rest.is_empty() => "",
            _ => return unsupported,
        };
        let Some(name) = (!name.is_empty()).then(|| identifier(name)).flatten() else {
            return unsupported;
        };
        let version = if number.is_empty() {
            EMPTY
        } else {
            match folder_version(number) {
                Some(version) => version,
                None => return unsupported,
            }
        };
        if version[0] >= 5 && (eq_ignore_case(&name, NET) || eq_ignore_case(&name, CORE_APP)) {
            let split = profile
                .bytes()
                .take_while(|byte| byte.is_ascii_alphabetic() || *byte == b'.')
                .count();
            let (platform, platform_version) = if split > 0 {
                profile.split_at(split)
            } else {
                (profile, "")
            };
            let platform_version = if platform_version.is_empty() {
                EMPTY
            } else {
                match dotted_version(platform_version) {
                    Some(version) => version,
                    None => return unsupported,
                }
            };
            return Some(Self::with_platform(version, platform, platform_version));
        }
        if eq_ignore_case(&name, PORTABLE) {
            let Some(frameworks) = portable_frameworks(profile, true) else {
                return unsupported;
            };
            let profile = portable_profile(&frameworks)
                .map_or_else(|| profile.to_owned(), |number| format!("Profile{number}"));
            return Some(Self::with_profile(&name, version, &profile));
        }
        let profile = long_profile(profile).unwrap_or_else(|| profile.to_owned());
        Some(Self::with_profile(&name, version, &profile))
    }

    /// Имя папки: `net8.0-windows7.0`, `portable-net45+win8`.
    pub fn short(&self) -> String {
        if !self.is_specific() {
            return self.name.to_lowercase();
        }
        let replaced = if eq_ignore_case(&self.name, PLATFORM) && self.version == [5, 0, 0, 0] {
            EMPTY
        } else {
            self.version
        };
        let name = if self.is_net5_era() { NET } else { &self.name };
        let mut text = SHORT_NAMES
            .iter()
            .find(|(long, short)| eq_ignore_case(long, name) || eq_ignore_case(short, name))
            .map_or_else(
                || {
                    name.chars()
                        .filter(|letter| letter.is_alphanumeric())
                        .collect()
                },
                |(_, short)| (*short).to_owned(),
            );
        if self.version != EMPTY {
            text.push_str(&version_text(&self.name, replaced));
        }
        if self.is_portable() {
            let mut names: Vec<String> = portable_frameworks(&self.profile, false)
                .unwrap_or_default()
                .iter()
                .map(Self::short)
                .collect();
            names.sort_by(|a, b| cmp_ignore_case(a, b));
            names.dedup();
            text.push('-');
            text.push_str(&names.join("+"));
        } else if self.is_net5_era() {
            if self.has_platform() {
                text.push('-');
                text.push_str(&self.platform.to_lowercase());
                text.push_str(&version_text(&self.name, self.platform_version));
            }
        } else {
            let profile = PROFILES
                .iter()
                .find(|(_, long)| !self.profile.is_empty() && eq_ignore_case(long, &self.profile))
                .map_or(&*self.profile, |(short, _)| short);
            if !profile.is_empty() {
                text.push('-');
                text.push_str(profile);
            }
        }
        text.to_lowercase()
    }

    /// Полное имя без платформы: `.NETCoreApp,Version=v8.0`.
    pub fn full_name(&self) -> String {
        if !self.is_specific() {
            return format!("{},Version=v0.0", self.name);
        }
        let version = if eq_ignore_case(&self.name, PLATFORM) && self.version == EMPTY {
            [5, 0, 0, 0]
        } else {
            self.version
        };
        let mut text = format!("{},Version=v{}", self.name, display_version(version));
        if !self.profile.is_empty() {
            text.push_str(",Profile=");
            text.push_str(&self.profile);
        }
        text
    }

    /// `TargetPlatformMoniker`: `Windows,Version=7.0`.
    pub fn platform_name(&self) -> String {
        if self.has_platform() {
            format!(
                "{},Version={}",
                self.platform,
                display_version(self.platform_version)
            )
        } else {
            String::new()
        }
    }
}

/// `NuGetFramework.ToString()`.
impl fmt::Display for Framework {
    fn fmt(&self, out: &mut fmt::Formatter<'_>) -> fmt::Result {
        out.write_str(&if self.is_net5_era() {
            self.short()
        } else {
            self.full_name()
        })
    }
}

fn parts(text: &str) -> Vec<&str> {
    text.split(',')
        .filter(|part| !part.is_empty())
        .map(str::trim)
        .collect()
}

fn version_part(parts: &[&str]) -> Option<Numbers> {
    match parts
        .iter()
        .find(|part| starts_with_ignore_case(part, "Version="))
    {
        Some(part) => dotted_version(part["Version=".len()..].trim_start_matches('v')),
        None => Some(EMPTY),
    }
}

fn parts_of_platform(text: &str) -> Option<(String, Numbers)> {
    let parts = parts(text);
    match parts.first() {
        Some(name) => Some(((*name).to_owned(), version_part(&parts)?)),
        None => Some((String::new(), EMPTY)),
    }
}

fn special(text: &str) -> Option<Framework> {
    [ANY, AGNOSTIC, UNSUPPORTED]
        .iter()
        .find(|name| eq_ignore_case(name, text))
        .map(|name| Framework::plain(name, EMPTY))
}

fn identifier(text: &str) -> Option<String> {
    SYNONYMS
        .iter()
        .find(|(name, _)| eq_ignore_case(name, text))
        .map(|(_, long)| *long)
        .or_else(|| {
            SHORT_NAMES
                .iter()
                .find(|(long, short)| eq_ignore_case(short, text) || eq_ignore_case(long, text))
                .map(|(long, _)| *long)
        })
        .map(str::to_owned)
}

fn long_profile(text: &str) -> Option<String> {
    PROFILES
        .iter()
        .find(|(short, long)| eq_ignore_case(short, text) || eq_ignore_case(long, text))
        .map(|(_, long)| (*long).to_owned())
}

/// `45` читается как 4.5, `4.5.1` как есть.
fn folder_version(text: &str) -> Option<Numbers> {
    if text.contains('.') {
        return dotted_version(text);
    }
    let mut numbers = EMPTY;
    for (number, digit) in numbers.iter_mut().zip(text.bytes()) {
        *number = i32::from(digit - b'0');
    }
    Some(numbers)
}

fn dotted_version(text: &str) -> Option<Numbers> {
    let mut numbers = EMPTY;
    for (index, part) in text.split('.').enumerate() {
        *numbers.get_mut(index)? = part.trim().parse().ok().filter(|number| *number >= 0)?;
    }
    // `System.Version` требует хотя бы двух частей, а одиночное число NuGet дополняет сам.
    Some(numbers)
}

fn display_version(version: Numbers) -> String {
    let [major, minor, build, revision] = version;
    match (build > 0, revision > 0) {
        (_, true) => format!("{major}.{minor}.{build}.{revision}"),
        (true, false) => format!("{major}.{minor}.{build}"),
        _ => format!("{major}.{minor}"),
    }
}

fn version_text(name: &str, version: Numbers) -> String {
    if version == EMPTY {
        return String::new();
    }
    let is_one_of = |names: &[&str]| names.iter().any(|other| eq_ignore_case(name, other));
    let mut count = version
        .iter()
        .rposition(|part| *part > 0)
        .map_or(1, |last| last + 1);
    if count == 1 && !is_one_of(&[WINDOWS, PHONE, SILVERLIGHT]) {
        count = 2;
    }
    let has_dots = is_one_of(&[CORE_APP, STANDARD, ".NETnanoFramework"])
        || version.iter().any(|part| *part > 9);
    if has_dots {
        count = count.max(2);
    }
    version[..count]
        .iter()
        .map(ToString::to_string)
        .collect::<Vec<_>>()
        .join(if has_dots { "." } else { "" })
}

fn unescape(text: &str) -> String {
    let bytes = text.as_bytes();
    let mut result = Vec::with_capacity(bytes.len());
    let mut index = 0;
    while index < bytes.len() {
        let code = (bytes[index] == b'%')
            .then(|| text.get(index + 1..index + 3))
            .flatten()
            .and_then(|code| u8::from_str_radix(code, 16).ok());
        match code {
            Some(code) => {
                result.push(code);
                index += 3;
            }
            None => {
                result.push(bytes[index]);
                index += 1;
            }
        }
    }
    String::from_utf8(result).unwrap_or_else(|_| text.to_owned())
}

fn profile_number(profile: &str) -> Option<i32> {
    starts_with_ignore_case(profile, "Profile")
        .then(|| profile["Profile".len()..].parse().ok())
        .flatten()
}

/// Фреймворки профиля: по номеру или по списку `net45+win8`.
fn portable_frameworks(profile: &str, with_optional: bool) -> Option<Vec<Framework>> {
    if starts_with_ignore_case(profile, "Profile")
        && let Some(number) = profile_number(profile)
    {
        let mut frameworks: Vec<Framework> = PORTABLE_PROFILES
            .iter()
            .find(|(other, _)| *other == number)?
            .1
            .iter()
            .filter_map(|name| Framework::parse_folder(name))
            .collect();
        if with_optional && PROFILES_WITH_MONO.contains(&number) {
            frameworks.extend(MONO.iter().map(|name| Framework::plain(name, EMPTY)));
        }
        return Some(frameworks);
    }
    let frameworks: Vec<Framework> = profile
        .split('+')
        .filter(|name| !name.is_empty())
        .map(Framework::parse_folder)
        .collect::<Option<_>>()?;
    (!frameworks.is_empty()
        && frameworks
            .iter()
            .all(|framework| framework.profile.is_empty()))
    .then_some(frameworks)
}

fn portable_profile(supported: &[Framework]) -> Option<i32> {
    let mut unique: Vec<Framework> = Vec::new();
    let mut existing: Vec<Framework> = Vec::new();
    for framework in supported {
        if !existing.contains(framework) {
            unique.push(framework.clone());
            existing.push(framework.clone());
            existing.extend(TABLES.equivalent(framework));
        }
    }
    PORTABLE_PROFILES.iter().find_map(|(number, names)| {
        if names.len() > unique.len() {
            return None;
        }
        let has_mono = PROFILES_WITH_MONO.contains(number);
        let reduced: Vec<&Framework> = unique
            .iter()
            .filter(|framework| {
                !(has_mono
                    && framework.profile.is_empty()
                    && MONO
                        .iter()
                        .any(|name| eq_ignore_case(name, &framework.name)))
            })
            .collect();
        let profile: Vec<Framework> = names
            .iter()
            .filter_map(|name| Framework::parse_folder(name))
            .collect();
        let matches = |framework: &Framework, other: &Framework| {
            framework == other || TABLES.equivalent(other).contains(framework)
        };
        (reduced.len() == profile.len()
            && profile
                .iter()
                .all(|own| reduced.iter().any(|framework| matches(framework, own))))
        .then_some(*number)
    })
}

struct Mapping {
    target: (Framework, Framework),
    supported: (Framework, Framework),
}

struct Tables {
    equivalents: Vec<Vec<Framework>>,
    mappings: Vec<Mapping>,
}

static TABLES: LazyLock<Tables> = LazyLock::new(Tables::new);

impl Tables {
    fn new() -> Self {
        let phone = |version, profile| Framework::with_profile(SILVERLIGHT, version, profile);
        let plain = Framework::plain;
        let pairs = [
            (plain(UAP, EMPTY), plain(UAP, [10, 0, 0, 0])),
            (plain(WINDOWS, EMPTY), plain(WINDOWS, [8, 0, 0, 0])),
            (plain(WINDOWS, [8, 0, 0, 0]), plain(NET_CORE, [4, 5, 0, 0])),
            (plain(NET_CORE, [4, 5, 0, 0]), plain(WINRT, [4, 5, 0, 0])),
            (plain(NET_CORE, EMPTY), plain(NET_CORE, [4, 5, 0, 0])),
            (plain(WINRT, EMPTY), plain(WINRT, [4, 5, 0, 0])),
            (plain(WINDOWS, [8, 1, 0, 0]), plain(NET_CORE, [4, 5, 1, 0])),
            (plain(PHONE, EMPTY), plain(PHONE, [7, 0, 0, 0])),
            (
                plain(PHONE, [7, 0, 0, 0]),
                phone([3, 0, 0, 0], "WindowsPhone"),
            ),
            (
                plain(PHONE, [7, 1, 0, 0]),
                phone([4, 0, 0, 0], "WindowsPhone71"),
            ),
            (
                plain(PHONE, [8, 0, 0, 0]),
                phone([8, 0, 0, 0], "WindowsPhone"),
            ),
            (
                plain(PHONE, [8, 1, 0, 0]),
                phone([8, 1, 0, 0], "WindowsPhone"),
            ),
            (plain(PHONE_APP, EMPTY), plain(PHONE_APP, [8, 1, 0, 0])),
            (plain(TIZEN, EMPTY), plain(TIZEN, [3, 0, 0, 0])),
            (plain(DNX, EMPTY), plain(DNX, [4, 5, 0, 0])),
            (plain(DNX_CORE, EMPTY), plain(DNX_CORE, [5, 0, 0, 0])),
            (plain(PLATFORM, EMPTY), plain(PLATFORM, [5, 0, 0, 0])),
            (plain(ASP, EMPTY), plain(ASP, [5, 0, 0, 0])),
            (plain(ASP_CORE, EMPTY), plain(ASP_CORE, [5, 0, 0, 0])),
            (plain(DNX, [4, 5, 0, 0]), plain(ASP, [5, 0, 0, 0])),
            (plain(DNX_CORE, [5, 0, 0, 0]), plain(ASP_CORE, [5, 0, 0, 0])),
        ];
        let mut equivalents: Vec<Vec<Framework>> = Vec::new();
        for (left, right) in pairs {
            let mut merged = vec![left, right];
            equivalents.retain(|group: &Vec<Framework>| {
                let is_shared = group
                    .iter()
                    .any(|framework| merged[..2].contains(framework));
                if is_shared {
                    for framework in group {
                        if !merged.contains(framework) {
                            merged.push(framework.clone());
                        }
                    }
                }
                !is_shared
            });
            equivalents.push(merged);
        }

        let range = |name: &'static str, from, to| (plain(name, from), plain(name, to));
        let mut mappings = Vec::new();
        for (target, name, to) in [
            (UAP, WINDOWS, [8, 1, 0, 0]),
            (UAP, PHONE_APP, [8, 1, 0, 0]),
            (WINDOWS, WINRT, [4, 5, 0, 0]),
        ] {
            mappings.push(Mapping {
                target: range(target, EMPTY, MAX),
                supported: range(name, EMPTY, to),
            });
        }
        mappings.push(Mapping {
            target: range(UAP, EMPTY, MAX),
            supported: range(NET_CORE, [5, 0, 0, 0], [5, 0, 0, 0]),
        });
        let standard = |name: &'static str, from: Numbers, to: (i32, i32)| Mapping {
            target: range(name, from, MAX),
            supported: range(STANDARD, [1, 0, 0, 0], [to.0, to.1, 0, 0]),
        };
        for (name, from, to) in [
            (TIZEN, [3, 0, 0, 0], (1, 6)),
            (TIZEN, [4, 0, 0, 0], (2, 0)),
            (TIZEN, [6, 0, 0, 0], (2, 1)),
            (UAP, [10, 0, 15064, 0], (2, 0)),
            (CORE_APP, [1, 0, 0, 0], (1, 6)),
            (CORE_APP, [1, 1, 0, 0], (1, 7)),
            (CORE_APP, [2, 0, 0, 0], (2, 0)),
            (CORE_APP, [3, 0, 0, 0], (2, 1)),
            (NET, [4, 6, 3, 0], (2, 0)),
        ] {
            mappings.push(standard(name, from, to));
        }
        // Поколение dotnet5.x и .NET Standard вместе.
        for (name, from, generation, to) in [
            (DNX_CORE, EMPTY, 6, (1, 5)),
            (UAP, EMPTY, 5, (1, 4)),
            (NET_CORE, [5, 0, 0, 0], 5, (1, 4)),
            (PHONE_APP, [8, 1, 0, 0], 3, (1, 2)),
            (PHONE, [8, 0, 0, 0], 1, (1, 0)),
            (NET, [4, 5, 0, 0], 2, (1, 1)),
            (NET, [4, 5, 1, 0], 3, (1, 2)),
            (NET, [4, 6, 0, 0], 4, (1, 3)),
            (NET, [4, 6, 1, 0], 5, (2, 0)),
            (NET, [4, 6, 2, 0], 6, (2, 0)),
            (NET_CORE, [4, 5, 0, 0], 2, (1, 1)),
            (NET_CORE, [4, 5, 1, 0], 3, (1, 2)),
            (ANDROID, EMPTY, 6, (2, 1)),
            ("MonoMac", EMPTY, 6, (2, 1)),
            ("MonoTouch", EMPTY, 6, (2, 1)),
            ("Xamarin.iOS", EMPTY, 6, (2, 1)),
            ("Xamarin.Mac", EMPTY, 6, (2, 1)),
            ("Xamarin.PlayStation3", EMPTY, 6, (2, 0)),
            ("Xamarin.PlayStation4", EMPTY, 6, (2, 0)),
            ("Xamarin.PlayStationVita", EMPTY, 6, (2, 0)),
            ("Xamarin.Xbox360", EMPTY, 6, (2, 0)),
            ("Xamarin.XboxOne", EMPTY, 6, (2, 0)),
            ("Xamarin.TVOS", EMPTY, 6, (2, 1)),
            ("Xamarin.WatchOS", EMPTY, 6, (2, 1)),
        ] {
            mappings.push(standard(name, from, to));
            mappings.push(Mapping {
                target: range(name, from, MAX),
                supported: range(PLATFORM, EMPTY, [5, generation, 0, 0]),
            });
        }
        Self {
            equivalents,
            mappings,
        }
    }

    fn equivalent(&self, framework: &Framework) -> Vec<Framework> {
        let mut result: Vec<Framework> = self
            .equivalents
            .iter()
            .find(|group| group.contains(framework))
            .cloned()
            .unwrap_or_default();
        let mut bases = result.clone();
        bases.push(framework.clone());
        for base in &bases {
            for profile in equivalent_profiles(&base.name, &base.profile) {
                let other = Framework::with_profile(&base.name, base.version, profile);
                if !result.contains(&other) {
                    result.push(other);
                }
            }
        }
        result.retain(|other| other != framework);
        result
    }

    fn expand_once(&self, framework: &Framework) -> Vec<Framework> {
        let mut result = self.equivalent(framework);
        for known in self.equivalents.iter().flatten() {
            if eq_ignore_case(&known.name, &framework.name)
                && eq_ignore_case(&known.profile, &framework.profile)
                && known.version <= framework.version
            {
                result.extend(self.equivalent(known));
            }
        }
        if framework.profile.is_empty() {
            for (subset, name) in [(NET, DNX), (PLATFORM, DNX_CORE), (STANDARD, STANDARD_APP)] {
                if eq_ignore_case(name, &framework.name) {
                    result.push(Framework::plain(subset, framework.version));
                }
            }
        }
        for mapping in &self.mappings {
            let (min, max) = &mapping.target;
            if eq_ignore_case(&min.name, &framework.name)
                && framework.profile.is_empty()
                && (min.version..=max.version).contains(&framework.version)
            {
                result.push(mapping.supported.0.clone());
                result.push(mapping.supported.1.clone());
            }
        }
        result
    }

    fn expand(&self, framework: &Framework) -> Vec<Framework> {
        let mut seen = closure(framework, |next| self.expand_once(next));
        if framework.is_portable()
            && let Some(number) = profile_number(&framework.profile)
            && let Some((_, minor)) = PROFILE_STANDARD.iter().find(|(other, _)| *other == number)
        {
            seen.push(Framework::plain(STANDARD, [1, 0, 0, 0]));
            seen.push(Framework::plain(STANDARD, [1, *minor, 0, 0]));
        }
        seen
    }
}

fn equivalent_profiles(name: &str, profile: &str) -> Vec<&'static str> {
    let pairs: &[(&str, &str)] = if eq_ignore_case(name, NET) {
        &[("Client", ""), ("Full", "")]
    } else if eq_ignore_case(name, SILVERLIGHT) || eq_ignore_case(name, PHONE) {
        &[("WindowsPhone71", "WindowsPhone")]
    } else {
        &[]
    };
    pairs
        .iter()
        .flat_map(|(a, b)| [(*a, *b), (*b, *a)])
        .filter(|(from, _)| eq_ignore_case(from, profile))
        .map(|(_, to)| to)
        .collect()
}

/// Исходный фреймворк и всё, до чего можно дойти от него.
fn closure(start: &Framework, step: impl Fn(&Framework) -> Vec<Framework>) -> Vec<Framework> {
    let mut seen = vec![start.clone()];
    let mut queue = vec![start.clone()];
    while let Some(next) = queue.pop() {
        for framework in step(&next) {
            if !seen.contains(&framework) {
                seen.push(framework.clone());
                queue.push(framework);
            }
        }
    }
    seen
}

type Pair = (Framework, Framework);

/// Подходит ли библиотека для `candidate` проекту для `target`.
pub fn is_compatible(target: &Framework, candidate: &Framework) -> bool {
    static KNOWN: LazyLock<Mutex<HashMap<Pair, bool>>> = LazyLock::new(Mutex::default);
    if target == candidate {
        return !target.is_unsupported() || candidate.is_unsupported();
    }
    let pair = (target.clone(), candidate.clone());
    let lookup = |known: &HashMap<Pair, bool>| known.get(&pair).copied();
    if let Some(answer) = KNOWN.lock().ok().and_then(|known| lookup(&known)) {
        return answer;
    }
    let answer = compute_compatible(target, candidate);
    if let Ok(mut known) = KNOWN.lock() {
        known.insert(pair, answer);
    }
    answer
}

fn compute_compatible(target: &Framework, candidate: &Framework) -> bool {
    if target.is_any() || candidate.is_any() {
        return true;
    }
    if target.is_unsupported() {
        return false;
    }
    if candidate.is_agnostic() {
        return true;
    }
    if candidate.is_unsupported() {
        return false;
    }
    if candidate.is_portable() {
        let targets = if target.is_portable() {
            portable_frameworks(&target.profile, false).unwrap_or_default()
        } else {
            vec![target.clone()]
        };
        let candidates = portable_frameworks(&candidate.profile, true).unwrap_or_default();
        return targets.len() <= candidates.len()
            && targets
                .iter()
                .all(|target| candidates.iter().any(|other| is_compatible(target, other)));
    }
    let targets = TABLES.expand(target);
    closure(candidate, |next| TABLES.equivalent(next))
        .iter()
        .any(|candidate| {
            targets
                .iter()
                .any(|target| is_directly_compatible(target, candidate))
        })
}

fn is_directly_compatible(target: &Framework, candidate: &Framework) -> bool {
    let is_same_name = eq_ignore_case(&target.name, &candidate.name);
    if target.is_net6_era() && target.has_platform() && !is_same_name {
        return (eq_ignore_case(&candidate.name, ANDROID)
            && eq_ignore_case(&target.platform, "android"))
            || (eq_ignore_case(&candidate.name, TIZEN)
                && eq_ignore_case(&target.platform, "tizen"));
    }
    let fits = |target: Numbers, candidate: Numbers| candidate == EMPTY || candidate <= target;
    if !is_same_name
        || !fits(target.version, candidate.version)
        || !eq_ignore_case(&target.profile, &candidate.profile)
    {
        return false;
    }
    if target.is_net5_era() && candidate.has_platform() {
        let (own, their) = (target.platform_version, candidate.platform_version);
        if target.version[0] >= 10
            && eq_ignore_case(&target.platform, "windows")
            && own[0] >= 10
            && their[0] >= 10
            && own[3] != their[3]
        {
            return false;
        }
        return eq_ignore_case(&target.platform, &candidate.platform) && fits(own, their);
    }
    true
}

/// Фреймворк проекта вместе с запасными.
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub struct Target {
    pub framework: Framework,
    pub fallback: Vec<Framework>,
}

impl Target {
    #[cfg(test)]
    pub fn plain(framework: Framework) -> Self {
        Self {
            framework,
            fallback: Vec::new(),
        }
    }

    /// Ближайший из возможных с учётом запасных фреймворков.
    pub fn nearest<'a>(&self, possible: &[&'a Framework]) -> Option<&'a Framework> {
        let own = nearest(&self.framework, possible);
        if self.fallback.is_empty() || own.is_some_and(|framework| !framework.is_any()) {
            return own;
        }
        self.fallback
            .iter()
            .find_map(|fallback| nearest(fallback, possible))
    }
}

pub fn nearest<'a>(framework: &Framework, possible: &[&'a Framework]) -> Option<&'a Framework> {
    let supported: Vec<&Framework> = possible
        .iter()
        .copied()
        .filter(|other| !other.is_unsupported())
        .collect();
    let possible = if supported.is_empty() {
        possible.to_vec()
    } else {
        supported
    };
    if let Some(same) = possible
        .iter()
        .find(|other| **other == framework && !framework.is_unsupported())
    {
        return Some(same);
    }
    let compatible: Vec<&Framework> = possible
        .iter()
        .copied()
        .filter(|other| is_compatible(framework, other))
        .collect();
    let mut reduced = reduce_upwards(&compatible);
    let is_same_name = |other: &Framework| eq_ignore_case(&other.name, &framework.name);
    let is_device = |other: &Framework| {
        eq_ignore_case(&other.name, ANDROID) || eq_ignore_case(&other.name, TIZEN)
    };
    let is_modern_platform = framework.is_net6_era() && framework.has_platform();
    if reduced.len() > 1 && reduced.iter().any(|other| is_same_name(other)) {
        reduced.retain(|other| is_same_name(other) || (is_modern_platform && is_device(other)));
    }
    if reduced.len() > 1 {
        let portable = reduced.iter().filter(|other| other.is_portable()).count();
        if portable == reduced.len() {
            reduced = nearest_portable(framework, &reduced);
            if reduced.len() > 1 {
                let best = reduced.iter().copied().reduce(|current, next| {
                    if is_better_portable(current, next) {
                        next
                    } else {
                        current
                    }
                });
                reduced = best.into_iter().collect();
            }
        } else if portable > 0 {
            reduced.retain(|other| !other.is_portable());
        }
    }
    if reduced.len() > 1
        && !framework.is_package_based()
        && reduced.iter().any(|other| !other.is_package_based())
    {
        reduced.retain(|other| !other.is_package_based());
    }
    if reduced.len() > 1 && !reduced.iter().any(|other| other.is_portable()) {
        let is_same_profile = |other: &Framework| {
            is_same_name(other) && eq_ignore_case(&framework.profile, &other.profile)
        };
        if !framework.profile.is_empty() && reduced.iter().any(|other| is_same_profile(other)) {
            reduced.retain(|other| is_same_profile(other));
        }
        if reduced.len() > 1 && reduced.iter().any(|other| other.profile.is_empty()) {
            reduced.retain(|other| other.profile.is_empty());
        }
    }
    if reduced.len() > 1 && framework.has_platform() {
        if !framework.is_net6_era()
            || reduced
                .iter()
                .any(|other| is_same_name(other) && other.version[0] >= 6)
        {
            reduced.retain(|other| is_same_name(other));
            if let Some(highest) = reduced.iter().map(|other| other.version).max() {
                reduced.retain(|other| other.version == highest);
            }
        } else if let Some(name) = reduced
            .iter()
            .filter(|other| is_device(other))
            .map(|other| other.name.clone())
            .max()
        {
            reduced.retain(|other| other.name == name);
        }
    }
    reduced.into_iter().reduce(|best, next| {
        match cmp_precedence(best, next).then_with(|| cmp_sorted(next, best)) {
            Ordering::Greater => next,
            _ => best,
        }
    })
}

/// Убирает фреймворки, которые покрыты более близкими.
fn reduce_upwards<'a>(frameworks: &[&'a Framework]) -> Vec<&'a Framework> {
    let has_specific = frameworks.iter().any(|framework| !framework.is_any());
    let mut input: Vec<&Framework> = Vec::new();
    for framework in frameworks {
        if (!has_specific || !framework.is_any()) && !input.contains(framework) {
            input.push(framework);
        }
    }
    let is_covered = |x: &Framework, y: &Framework| {
        if !is_compatible(y, x) {
            return false;
        }
        if !is_compatible(x, y) {
            return true;
        }
        eq_ignore_case(&x.name, &y.name) && x.version == EMPTY && y.version != EMPTY
    };
    let mut results: Vec<&Framework> = input
        .iter()
        .enumerate()
        .filter(|(index, x)| {
            !input
                .iter()
                .enumerate()
                .any(|(other, y)| other != *index && is_covered(x, y))
        })
        .map(|(_, framework)| *framework)
        .collect();
    results.sort_by(|a, b| {
        cmp_ignore_case(&a.name, &b.name)
            .then_with(|| super::text::cmp_culture(&a.to_string(), &b.to_string()))
    });
    results
}

fn cmp_precedence(a: &Framework, b: &Framework) -> Ordering {
    let is_package_based =
        |framework: &Framework| framework.is_package_based() && !framework.is_net_core_50();
    let (left, right) = (is_package_based(a), is_package_based(b));
    if left != right {
        return left.cmp(&right);
    }
    if eq_ignore_case(&a.name, &b.name) {
        return Ordering::Equal;
    }
    let names: &[&str] = if left {
        &[CORE_APP, STANDARD_APP, STANDARD, PLATFORM]
    } else {
        &[NET, NET_CORE, WINDOWS, PHONE_APP]
    };
    let rank = |framework: &Framework| {
        names
            .iter()
            .position(|name| eq_ignore_case(name, &framework.name))
            .unwrap_or(usize::MAX)
    };
    rank(a).cmp(&rank(b))
}

pub fn cmp_sorted(a: &Framework, b: &Framework) -> Ordering {
    b.is_any()
        .cmp(&a.is_any())
        .then_with(|| a.is_unsupported().cmp(&b.is_unsupported()))
        .then_with(|| cmp_ignore_case(&a.name, &b.name))
        .then_with(|| a.version.cmp(&b.version))
        .then_with(|| cmp_ignore_case(&a.profile, &b.profile))
        .then_with(|| cmp_ignore_case(&a.platform, &b.platform))
        .then_with(|| a.platform_version.cmp(&b.platform_version))
}

fn nearest_portable<'a>(framework: &Framework, reduced: &[&'a Framework]) -> Vec<&'a Framework> {
    let exploded: Vec<(&'a Framework, Vec<Framework>)> = reduced
        .iter()
        .map(|portable| {
            (
                *portable,
                portable_frameworks(&portable.profile, true).unwrap_or_default(),
            )
        })
        .collect();
    let all: Vec<&Framework> = exploded
        .iter()
        .flat_map(|(_, frameworks)| frameworks)
        .collect();
    let wanted = if framework.is_portable() {
        portable_frameworks(&framework.profile, true).unwrap_or_default()
    } else {
        vec![framework.clone()]
    };
    let mut scores = vec![0; exploded.len()];
    for own in &wanted {
        if let Some(best) = nearest(own, &all) {
            for (score, (_, frameworks)) in scores.iter_mut().zip(&exploded) {
                *score += usize::from(frameworks.contains(best));
            }
        }
    }
    let highest = scores.iter().copied().max().unwrap_or(0);
    exploded
        .into_iter()
        .zip(scores)
        .filter(|(_, score)| *score == highest)
        .map(|((portable, _), _)| portable)
        .collect()
}

fn is_better_portable(current: &Framework, considering: &Framework) -> bool {
    let list =
        |framework: &Framework| portable_frameworks(&framework.profile, false).unwrap_or_default();
    let (old, new) = (list(current), list(considering));
    if old.len() != new.len() {
        return new.len() < old.len();
    }
    let (mut old_wins, mut new_wins) = (0, 0);
    let mut net = Ordering::Equal;
    for framework in &new {
        if let Some(other) = old
            .iter()
            .find(|other| eq_ignore_case(&other.name, &framework.name))
        {
            let order = framework.version.cmp(&other.version);
            old_wins += i32::from(order == Ordering::Less);
            new_wins += i32::from(order == Ordering::Greater);
            if eq_ignore_case(&framework.name, NET) {
                net = order;
            }
        }
    }
    match new_wins.cmp(&old_wins).then(net) {
        Ordering::Greater => true,
        Ordering::Less => false,
        Ordering::Equal => {
            cmp_ignore_case(&considering.short(), &current.short()) == Ordering::Less
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn framework(text: &str) -> Framework {
        Framework::parse(text).unwrap()
    }

    #[test]
    fn names_are_read_and_written() {
        for (text, short, full) in [
            ("net8.0", "net8.0", ".NETCoreApp,Version=v8.0"),
            ("net472", "net472", ".NETFramework,Version=v4.7.2"),
            ("net4", "net40", ".NETFramework,Version=v4.0"),
            (
                "net10.0-windows10.0.19041.0",
                "net10.0-windows10.0.19041",
                ".NETCoreApp,Version=v10.0",
            ),
            (
                "netstandard2.0",
                "netstandard2.0",
                ".NETStandard,Version=v2.0",
            ),
            ("netcoreapp3.1", "netcoreapp3.1", ".NETCoreApp,Version=v3.1"),
            (
                "portable-net45+win8",
                "portable-net45+win8",
                ".NETPortable,Version=v0.0,Profile=Profile7",
            ),
            ("uap10.0", "uap10.0", "UAP,Version=v10.0"),
            (
                "net40-client",
                "net40-client",
                ".NETFramework,Version=v4.0,Profile=Client",
            ),
            ("dotnet5.4", "dotnet54", ".NETPlatform,Version=v5.4"),
        ] {
            let parsed = framework(text);
            assert_eq!(parsed.short(), short, "{text}");
            assert_eq!(parsed.full_name(), full, "{text}");
        }
        assert!(framework("nonsense1").is_unsupported());
    }

    #[test]
    fn nearest_follows_nuget() {
        for (project, options, expected) in [
            (
                "net8.0",
                &["netstandard2.0", "net6.0", "net9.0", "net462"][..],
                Some("net6.0"),
            ),
            (
                "net472",
                &["netstandard2.0", "net461", "net45"],
                Some("net461"),
            ),
            (
                "netstandard2.0",
                &["net45", "netstandard1.3", "netstandard1.0"],
                Some("netstandard1.3"),
            ),
            (
                "net8.0-windows7.0",
                &["net8.0", "net6.0-windows7.0"],
                Some("net8.0"),
            ),
            ("net8.0", &["net461"], None),
            (
                "net45",
                &["portable-net45+win8", "portable-net40+sl4+win8+wp71"],
                Some("portable-net45+win8"),
            ),
            (
                "net462",
                &["netstandard1.3", "portable-net45+win8+wp8"],
                Some("netstandard1.3"),
            ),
        ] {
            let options: Vec<Framework> = options.iter().map(|text| framework(text)).collect();
            let options: Vec<&Framework> = options.iter().collect();
            assert_eq!(
                nearest(&framework(project), &options)
                    .map(Framework::short)
                    .as_deref(),
                expected,
                "{project}"
            );
        }
    }
}
