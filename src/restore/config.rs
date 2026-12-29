//! То из `nuget.config`, чего нет в графе проектов: имена источников, учётные данные, привязка пакетов к источникам.

use super::sign::{Policy, Trusted};
use super::text::{eq_ignore_case, key};
use std::path::Path;

/// Пароли не показываются даже в отладочной печати.
#[derive(Clone, PartialEq)]
pub struct Credentials {
    pub user: String,
    pub password: String,
}

impl std::fmt::Debug for Credentials {
    fn fmt(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
        formatter.write_str("Credentials(…)")
    }
}

#[derive(Clone, Debug)]
pub struct Source {
    pub name: String,
    pub url: String,
    pub credentials: Option<Credentials>,
}

#[derive(Debug, Default)]
pub struct Settings {
    pub sources: Vec<Source>,
    pub audit: Vec<Source>,
    /// Имя источника и шаблоны имён пакетов, которые он отдаёт.
    pub mapping: Vec<(String, Vec<String>)>,
    pub policy: Policy,
}

struct Item {
    name: String,
    url: String,
}

struct Secret {
    source: String,
    user: String,
    password: String,
    is_clear: bool,
    kinds: String,
}

#[derive(Default)]
struct Merged {
    sources: Vec<Item>,
    audit: Vec<Item>,
    secrets: Vec<Secret>,
    mapping: Vec<(String, Vec<String>)>,
    policy: Policy,
}

/// `%ИМЯ%` заменяется переменной окружения; неизвестная остаётся как есть.
fn expand(text: &str) -> String {
    let mut out = String::new();
    let mut rest = text;
    while let Some(start) = rest.find('%') {
        out.push_str(&rest[..start]);
        let tail = &rest[start + 1..];
        let value = tail
            .find('%')
            .and_then(|end| Some((end, std::env::var(&tail[..end]).ok()?)));
        match value {
            Some((end, value)) => {
                out.push_str(&value);
                rest = &tail[end + 1..];
            }
            None => {
                out.push('%');
                rest = tail;
            }
        }
    }
    out.push_str(rest);
    out
}

/// Имена элементов XML не терпят пробелов, и NuGet пишет их как `_x0020_`.
fn decode_name(name: &str) -> String {
    let mut out = String::new();
    let mut rest = name;
    while let Some(start) = rest.find("_x") {
        let code = rest.get(start + 2..start + 6);
        let letter = code
            .filter(|_| rest.as_bytes().get(start + 6) == Some(&b'_'))
            .and_then(|code| u32::from_str_radix(code, 16).ok())
            .and_then(char::from_u32);
        match letter {
            Some(letter) => {
                out.push_str(&rest[..start]);
                out.push(letter);
                rest = &rest[start + 7..];
            }
            None => {
                out.push_str(&rest[..start + 2]);
                rest = &rest[start + 2..];
            }
        }
    }
    out.push_str(rest);
    out
}

fn is_url(text: &str) -> bool {
    text.contains("://")
}

fn apply(merged: &mut Merged, file: &str) -> Result<(), String> {
    // Содержимое файла в ошибку не попадает: в нём бывают пароли.
    let text = std::fs::read_to_string(file).map_err(|error| format!("{file}: {error}"))?;
    let text = text.trim_start_matches('\u{feff}');
    let document = roxmltree::Document::parse(text).map_err(|_| format!("{file}: cannot parse"))?;
    let folder = Path::new(file).parent().unwrap_or(Path::new("/"));
    let attribute = |node: roxmltree::Node, name: &str| node.attribute(name).map(expand);
    let refuse = |what: &str| Err(format!("{file}: {what}"));
    for section in document
        .root_element()
        .children()
        .filter(|it| it.is_element())
    {
        let items = section.children().filter(|it| it.is_element());
        match section.tag_name().name() {
            name @ ("packageSources" | "auditSources") => {
                let sources = match name {
                    "auditSources" => &mut merged.audit,
                    _ => &mut merged.sources,
                };
                for item in items {
                    if item.has_tag_name("clear") {
                        sources.clear();
                        continue;
                    }
                    let (Some(name), Some(value)) =
                        (attribute(item, "key"), attribute(item, "value"))
                    else {
                        return refuse("source without a name or address");
                    };
                    for (flag, what) in [
                        (
                            "disableTLSCertificateValidation",
                            "source without TLS verification",
                        ),
                        ("allowInsecureConnections", "source without encryption"),
                    ] {
                        if attribute(item, flag).is_some_and(|it| eq_ignore_case(it.trim(), "true"))
                        {
                            return refuse(what);
                        }
                    }
                    if item.has_attribute("minPublishAgeHours") {
                        return refuse("source with minPublishAgeHours");
                    }
                    let url = match is_url(&value) {
                        true => value,
                        false => folder.join(value).to_string_lossy().into_owned(),
                    };
                    match sources
                        .iter_mut()
                        .find(|it| eq_ignore_case(&it.name, &name))
                    {
                        Some(known) => known.url = url,
                        None => sources.push(Item { name, url }),
                    }
                }
            }
            "packageSourceCredentials" => {
                for item in items {
                    if item.has_tag_name("clear") {
                        merged.secrets.clear();
                        continue;
                    }
                    let mut secret = Secret {
                        source: decode_name(item.tag_name().name()),
                        user: String::new(),
                        password: String::new(),
                        is_clear: false,
                        kinds: String::new(),
                    };
                    for entry in item.children().filter(|it| it.is_element()) {
                        let name = attribute(entry, "key").unwrap_or_default();
                        let value = attribute(entry, "value").unwrap_or_default();
                        match name.to_ascii_lowercase().as_str() {
                            "username" => secret.user = value,
                            "password" => secret.password = value,
                            "cleartextpassword" => {
                                (secret.password, secret.is_clear) = (value, true)
                            }
                            "validauthenticationtypes" => secret.kinds = value,
                            _ => {}
                        }
                    }
                    merged.secrets.retain(|other| other.source != secret.source);
                    merged.secrets.push(secret);
                }
            }
            "packageSourceMapping" => {
                for item in items {
                    if item.has_tag_name("clear") {
                        merged.mapping.clear();
                        continue;
                    }
                    let name = attribute(item, "key").unwrap_or_default();
                    let patterns = item.children().filter(|it| it.has_tag_name("package"));
                    let patterns: Vec<String> = patterns
                        .filter_map(|it| attribute(it, "pattern"))
                        .map(|it| it.trim().to_lowercase())
                        .collect();
                    merged
                        .mapping
                        .retain(|(other, _)| !eq_ignore_case(other, &name));
                    merged.mapping.push((name, patterns));
                }
            }
            "clientCertificates" if items.clone().next().is_some() => {
                return refuse("client certificates");
            }
            "trustedSigners" if items.clone().next().is_some() => {
                // NuGet сливает разделы по именам подписавших; два раздела сразу — редкость.
                if !merged.policy.trusted.is_empty()
                    && !items.clone().any(|it| it.has_tag_name("clear"))
                {
                    merged.policy.refused =
                        Some(format!("{file}: trustedSigners in multiple files"));
                }
                merged.policy.trusted = signers(section);
            }
            "config" => {
                for item in items {
                    if item.has_tag_name("clear") {
                        merged.policy.is_required = false;
                    }
                    let name = attribute(item, "key").unwrap_or_default();
                    let value = attribute(item, "value").unwrap_or_default();
                    if name.to_ascii_lowercase().starts_with("http_proxy") {
                        return refuse("proxy in nuget.config");
                    }
                    if eq_ignore_case(&name, "signatureValidationMode") {
                        merged.policy.is_required = eq_ignore_case(&value, "require");
                    }
                }
            }
            _ => {}
        }
    }
    Ok(())
}

/// Раздел `trustedSigners`: авторы и источники со своими сертификатами.
fn signers(section: roxmltree::Node) -> Vec<Trusted> {
    let mut found: Vec<Trusted> = Vec::new();
    for item in section.children().filter(|it| it.is_element()) {
        if item.has_tag_name("clear") {
            found.clear();
        }
        let is_author = item.has_tag_name("author");
        if !is_author && !item.has_tag_name("repository") {
            continue;
        }
        let owners = item.children().find(|it| it.has_tag_name("owners"));
        let owners = owners.and_then(|it| it.text()).unwrap_or_default();
        let owners = owners.split(';').map(str::trim).filter(|it| !it.is_empty());
        let owners: Vec<String> = owners.map(str::to_string).collect();
        for certificate in item.children().filter(|it| it.has_tag_name("certificate")) {
            let read = |name: &str| certificate.attribute(name).unwrap_or_default().trim();
            let trusted = Trusted {
                algorithm: read("hashAlgorithm").to_uppercase(),
                fingerprint: read("fingerprint").to_lowercase(),
                is_author,
                owners: owners.clone(),
            };
            // Один сертификат у двух источников: владельцы складываются, как в NuGet.
            let known = found.iter_mut().find(|it| {
                it.is_author == is_author
                    && it.algorithm == trusted.algorithm
                    && it.fingerprint == trusted.fingerprint
            });
            match known {
                Some(known) => known.owners.extend(trusted.owners),
                None => found.push(trusted),
            }
        }
    }
    found
}

fn environment(name: &str) -> Option<Credentials> {
    let text = std::env::var(format!("NuGetPackageSourceCredentials_{name}")).ok()?;
    let text = text.trim();
    let is_prefix = |text: &str, prefix: &str| {
        text.get(..prefix.len())
            .is_some_and(|it| it.eq_ignore_ascii_case(prefix))
    };
    if !is_prefix(text, "Username=") {
        return None;
    }
    let (user, rest) = text["Username=".len()..].split_once(';')?;
    let rest = rest.trim_start();
    if !is_prefix(rest, "Password=") {
        return None;
    }
    let rest = &rest["Password=".len()..];
    let end = rest.to_ascii_lowercase().find(";validauthenticationtypes=");
    Some(Credentials {
        user: user.to_string(),
        password: rest[..end.unwrap_or(rest.len())].to_string(),
    })
}

impl Settings {
    /// `files` — от самого близкого к проекту к самому далёкому, `urls` — источники, которые выбрал NuGet.
    pub fn read<'a>(
        files: impl DoubleEndedIterator<Item = &'a str>,
        urls: &[String],
    ) -> Result<Self, String> {
        let mut merged = Merged::default();
        for file in files.rev() {
            apply(&mut merged, file)?;
        }
        let find = |name: String, url: String| -> Result<Source, String> {
            let mut credentials = environment(&name);
            if credentials.is_none()
                && let Some(secret) = merged.secrets.iter().find(|it| it.source == name)
            {
                let kinds = secret.kinds.to_ascii_lowercase();
                if !kinds.trim().is_empty() && !kinds.split(',').any(|it| it.trim() == "basic") {
                    return Err(format!("source {name}: authentication is not basic"));
                }
                if !secret.is_clear {
                    return Err(format!("source {name}: encrypted password"));
                }
                credentials = Some(Credentials {
                    user: secret.user.clone(),
                    password: secret.password.clone(),
                });
            }
            Ok(Source {
                name,
                url,
                credentials,
            })
        };
        let trim = |url: &str| url.trim_end_matches(['/', '\\']).to_string();
        let mut sources = Vec::with_capacity(urls.len());
        for url in urls {
            let known = merged.sources.iter();
            let known = known
                .rev()
                .find(|it| eq_ignore_case(&trim(&it.url), &trim(url)));
            let name = known.map_or_else(|| url.clone(), |it| it.name.clone());
            sources.push(find(name, url.clone())?);
        }
        let audit = merged.audit.iter();
        let audit = audit.map(|it| find(it.name.clone(), it.url.clone()));
        Ok(Self {
            sources,
            audit: audit.collect::<Result<_, _>>()?,
            mapping: merged.mapping,
            policy: merged.policy,
        })
    }

    /// Адреса источников, которые выбрал бы сам NuGet. `is_new` — файла пользователя ещё нет: NuGet создаст его с nuget.org.
    /// Выключенные источники бывают по-разному, поэтому с ними ответа нет.
    pub fn addresses<'a>(
        files: impl DoubleEndedIterator<Item = &'a str> + Clone,
        is_new: bool,
    ) -> Result<Vec<String>, String> {
        let mut merged = Merged::default();
        if is_new {
            merged.sources.push(Item {
                name: "nuget.org".to_string(),
                url: super::ahead::PUBLIC.to_string(),
            });
        }
        for file in files.rev() {
            apply(&mut merged, file)?;
            let text = std::fs::read_to_string(file).map_err(|error| format!("{file}: {error}"))?;
            let document = roxmltree::Document::parse(text.trim_start_matches('\u{feff}'))
                .map_err(|_| format!("{file}: cannot parse"))?;
            let mut nodes = document.descendants();
            let is_off = |it: roxmltree::Node| {
                it.has_tag_name("disabledPackageSources")
                    && it.children().any(|it| it.has_tag_name("add"))
            };
            if nodes.any(is_off) {
                return Err(format!("{file}: disabled sources"));
            }
        }
        Ok(merged.sources.into_iter().map(|it| it.url).collect())
    }

    /// Каким источникам разрешено отдавать пакет: решает самый длинный подошедший шаблон (`SearchTree`).
    pub fn allows(&self, id: &str) -> Vec<bool> {
        if self.mapping.is_empty() {
            return vec![true; self.sources.len()];
        }
        let id = id.to_lowercase();
        // Точное имя важнее любого шаблона со звёздочкой.
        let weight = |pattern: &str| match pattern.split_once('*') {
            Some((prefix, _)) => id.starts_with(prefix).then_some(prefix.len()),
            None => (id == pattern).then_some(usize::MAX),
        };
        let patterns = self.mapping.iter().flat_map(|(_, patterns)| patterns);
        let Some(best) = patterns.filter_map(|it| weight(it)).max() else {
            return vec![false; self.sources.len()];
        };
        let is_chosen = |source: &Source| {
            self.mapping.iter().any(|(name, patterns)| {
                key(name.trim()) == key(&source.name)
                    && patterns.iter().any(|pattern| weight(pattern) == Some(best))
            })
        };
        self.sources.iter().map(is_chosen).collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn settings(files: &[&str], urls: &[&str]) -> Result<Settings, String> {
        let folder = tempfile::tempdir().unwrap();
        let mut paths = Vec::new();
        for (at, text) in files.iter().enumerate() {
            let path = folder.path().join(format!("{at}.config"));
            std::fs::write(&path, format!("<configuration>{text}</configuration>")).unwrap();
            paths.push(path.to_string_lossy().into_owned());
        }
        let urls: Vec<String> = urls.iter().map(|it| it.to_string()).collect();
        Settings::read(paths.iter().map(String::as_str), &urls)
    }

    #[test]
    fn longest_pattern_wins() {
        let settings = settings(
            &[r#"<packageSources><add key="a" value="https://a/index.json"/><add key="b" value="https://b/index.json"/></packageSources>
                <packageSourceMapping><packageSource key="a"><package pattern="*"/><package pattern="My.Exact"/></packageSource>
                <packageSource key="b"><package pattern="My.*"/></packageSource></packageSourceMapping>"#],
            &["https://a/index.json", "https://b/index.json"],
        )
        .unwrap();
        assert_eq!(settings.allows("Other"), [true, false]);
        assert_eq!(settings.allows("My.Package"), [false, true]);
        assert_eq!(settings.allows("my.exact"), [true, false]);
    }

    #[test]
    fn signature_policy_is_noticed() {
        let source =
            r#"<packageSources><add key="a" value="https://a/index.json"/></packageSources>"#;
        let policy = |more: &str| {
            let text = format!("{source}{more}");
            settings(&[&text], &["https://a/index.json"])
                .unwrap()
                .policy
        };
        let mode = |value: &str| {
            format!(r#"<config><add key="signatureValidationMode" value="{value}"/></config>"#)
        };
        assert!(policy(&mode("require")).is_required);
        assert!(!policy(&mode("accept")).is_required && !policy("").is_required);
        let signers = r#"<trustedSigners>
            <author name="x"><certificate fingerprint="AB" hashAlgorithm="SHA256" allowUntrustedRoot="false"/></author>
            <repository name="y" serviceIndex="https://a/index.json">
                <certificate fingerprint="CD" hashAlgorithm="SHA256" allowUntrustedRoot="false"/><owners>one; two</owners>
            </repository></trustedSigners>"#;
        let trusted = policy(signers).trusted;
        let trusted: Vec<_> = trusted
            .iter()
            .map(|it| (it.is_author, it.fingerprint.as_str(), it.owners.join(",")))
            .collect();
        assert_eq!(
            trusted,
            [
                (true, "ab", String::new()),
                (false, "cd", "one,two".to_string())
            ]
        );
    }

    #[test]
    fn closer_file_wins_and_clear_forgets() {
        let near = r#"<packageSourceCredentials><clear/><my_x0020_feed><add key="Username" value="u"/><add key="ClearTextPassword" value="p"/></my_x0020_feed></packageSourceCredentials>
            <packageSources><add key="my feed" value="https://near/index.json"/></packageSources>"#;
        let far = r#"<packageSourceCredentials><my_x0020_feed><add key="Username" value="old"/><add key="Password" value="encrypted"/></my_x0020_feed></packageSourceCredentials>
            <packageSources><add key="my feed" value="https://far/index.json"/></packageSources>"#;
        let settings = settings(&[near, far], &["https://near/index.json"]).unwrap();
        assert_eq!(settings.sources[0].name, "my feed");
        assert_eq!(settings.sources[0].credentials.as_ref().unwrap().user, "u");
        assert!(!format!("{settings:?}").contains("\"p\""));
    }

    #[test]
    fn insecure_sources_are_refused() {
        let text = r#"<packageSources><add key="a" value="https://a/index.json" disableTLSCertificateValidation="True"/></packageSources>"#;
        assert!(settings(&[text], &[]).is_err());
    }
}
