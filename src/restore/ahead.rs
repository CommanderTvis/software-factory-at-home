//! Скачивание впрок: пока MSBuild вычисляет граф проектов, пакеты с версиями, записанными в файлах прямо, уже едут.
//!
//! Это только догадка. Тело лежит в памяти под своим адресом и ставится, лишь когда решённый граф попросит этот адрес, со всеми
//! проверками. Спрашивается один nuget.org и только там, где его точно выбрал бы и NuGet: иначе имена закрытых пакетов ушли бы наружу.

use super::config::{Settings, Source};
use super::inputs::Inputs;
use super::store::relative;
use super::text::eq_ignore_case;
use super::version::Version;
use std::collections::HashSet;
use std::path::{Path, PathBuf};

pub const PUBLIC: &str = "https://api.nuget.org/v3/index.json";

/// Слова, после которых источники, папку пакетов или настройки выбирает уже не один nuget.config.
const OWN: [&str; 5] = [
    "restoresources",
    "restoreconfigfile",
    "restorepackagespath",
    "globalpackagesfolder",
    "restorefallbackfolders",
];

/// Говорит ли текст файла проекта или настроек, что источники или папки у него свои.
pub fn is_own(text: &str) -> bool {
    let text = text.to_ascii_lowercase();
    OWN.iter().any(|it| text.contains(it))
}

/// Файлы настроек решения от ближнего к дальнему или `None`, если у какой-то папки ниже решения они свои.
fn chain(entry: &Path, configs: &[PathBuf]) -> Option<Vec<String>> {
    let folder = entry.parent()?;
    let is_local = |path: &Path| {
        let name = path.file_name().and_then(|it| it.to_str());
        name.is_some_and(|it| eq_ignore_case(it, "nuget.config"))
            && path.parent().is_some_and(|it| folder.starts_with(it))
    };
    let (mut near, far): (Vec<&PathBuf>, Vec<&PathBuf>) =
        configs.iter().partition(|it| is_local(it));
    near.sort_by_key(|it| std::cmp::Reverse(it.components().count()));
    if near.windows(2).any(|it| it[0].parent() == it[1].parent()) {
        return None;
    }
    let root = crate::paths::worktree_root(folder);
    if far.iter().any(|it| it.starts_with(&root)) {
        return None;
    }
    let all = near.into_iter().chain(far);
    all.map(|it| it.to_str().map(str::to_string)).collect()
}

/// Настройки, в которых один источник — nuget.org, если NuGet выбрал бы его.
fn public(entry: &Path, inputs: &Inputs) -> Option<Settings> {
    let files = chain(entry, &inputs.configs)?;
    let has_user = files.iter().any(|it| it.ends_with("/NuGet/NuGet.Config"));
    let known = Settings::addresses(files.iter().map(String::as_str), !has_user).ok()?;
    let url = known
        .into_iter()
        .find(|it| eq_ignore_case(it.trim_end_matches('/'), PUBLIC))?;
    let settings = Settings::read(files.iter().map(String::as_str), &[url]).ok()?;
    (settings.sources[0].credentials.is_none()).then_some(settings)
}

/// Что качать и откуда. Пусто, если хоть что-то в источниках непросто.
pub fn wanted(
    entry: &Path,
    properties: &[String],
    inputs: &Inputs,
) -> Option<(Source, Vec<(String, Version)>)> {
    let is_plain = !inputs.has_own_sources
        && !properties.iter().any(|it| is_own(it))
        && !std::env::vars_os().any(|(name, _)| name.to_str().is_some_and(is_own));
    if !is_plain {
        return None;
    }
    let settings = public(entry, inputs)?;
    let packages = match std::env::var_os("NUGET_PACKAGES") {
        Some(folder) => PathBuf::from(folder),
        None => std::env::home_dir()?.join(".nuget/packages"),
    };
    let mut seen = HashSet::new();
    let is_name = |id: &str| {
        !id.is_empty()
            && id
                .chars()
                .all(|it| it.is_alphanumeric() || matches!(it, '.' | '_' | '-'))
    };
    let literals = inputs.literals.iter();
    let wanted = literals.filter(|it| is_name(&it.id) && settings.allows(&it.id) == [true]);
    let wanted = wanted.filter_map(|it| Some((it.id.to_lowercase(), Version::parse(&it.version)?)));
    let wanted = wanted.filter(|(id, version)| {
        seen.insert((id.clone(), version.folder()))
            && !packages
                .join(relative(id, version))
                .join(".nupkg.metadata")
                .exists()
    });
    let wanted: Vec<_> = wanted.collect();
    Some((settings.sources.into_iter().next()?, wanted))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sources(files: &[(&str, &str)]) -> Option<Settings> {
        let folder = tempfile::tempdir().unwrap();
        let root = folder.path().join("root");
        std::fs::create_dir_all(root.join("a/.git")).unwrap();
        let mut configs = Vec::new();
        for (path, inner) in files {
            let path = root.join(path);
            std::fs::create_dir_all(path.parent().unwrap()).unwrap();
            let text = format!("<configuration>{inner}</configuration>");
            std::fs::write(&path, text).unwrap();
            configs.push(path);
        }
        let inputs = Inputs {
            configs,
            ..Inputs::default()
        };
        public(&root.join("a/a.sln"), &inputs)
    }

    #[test]
    fn only_a_chosen_public_source_is_asked() {
        const CLEAR: &str = "<packageSources><clear/></packageSources>";
        const MIRROR: &str = r#"<packageSources><add key="nuget.org" value="https://mirror.test/v3/index.json"/></packageSources>"#;
        const PUBLIC: &str = r#"<packageSources><clear/><add key="N" value="https://api.nuget.org/v3/index.json"/></packageSources>"#;
        let is_asked = |files: &[(&str, &str)]| sources(files).is_some();
        // Без настроек NuGet сам создаёт файл с nuget.org.
        assert!(is_asked(&[]));
        assert!(is_asked(&[("a/nuget.config", PUBLIC)]));
        assert!(is_asked(&[
            ("a/nuget.config", PUBLIC),
            ("nuget.config", CLEAR)
        ]));
        assert!(!is_asked(&[("a/nuget.config", CLEAR)]));
        assert!(!is_asked(&[("a/nuget.config", MIRROR)]));
        assert!(!is_asked(&[("NuGet/NuGet.Config", CLEAR)]));
        assert!(!is_asked(&[("NuGet/NuGet.Config", MIRROR)]));
        // Своё у папки ниже решения: чьи это проекты, до вычисления неизвестно.
        assert!(!is_asked(&[
            ("a/nuget.config", PUBLIC),
            ("a/b/nuget.config", CLEAR)
        ]));
        let off = r#"<disabledPackageSources><add key="N" value="true"/></disabledPackageSources>"#;
        assert!(!is_asked(&[("a/nuget.config", &format!("{PUBLIC}{off}"))]));
        let mapped = r#"<packageSourceMapping><packageSource key="N"><package pattern="Open.*"/></packageSource>
            <packageSource key="Own"><package pattern="*"/></packageSource></packageSourceMapping>"#;
        let settings = sources(&[("a/nuget.config", &format!("{PUBLIC}{mapped}"))]).unwrap();
        assert_eq!(settings.allows("Open.Source"), [true]);
        assert_eq!(settings.allows("Secret.Name"), [false]);
        assert!(is_own("<RestoreSources>x</RestoreSources>"));
        assert!(!is_own(
            "<RestoreAdditionalProjectSources>x</RestoreAdditionalProjectSources>"
        ));
    }
}
