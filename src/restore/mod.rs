//! Восстановление пакетов NuGet без `dotnet restore`: те же входы, те же файлы, другой исполнитель.
//!
//! Правила перенесены из NuGet.Client (Apache-2.0, см. `LICENSE-NuGet.txt` рядом). Всё, чего движок не умеет,
//! он открыто отдаёт `dotnet restore`: неверный результат хуже медленного.

mod ahead;
mod assets;
mod buildfiles;
mod catalog;
mod config;
mod content;
mod descriptions;
mod engine;
mod evaluate;
mod feed;
mod framework;
mod http;
mod inputs;
mod install;
mod json;
mod library;
mod lockfile;
mod messages;
mod nuspec;
mod plugin;
mod resolver;
mod runtimes;
mod sign;
mod spec;
mod state;
mod store;
mod text;
mod transitive;
mod version;

use crate::csharp::Sdk;
use config::Settings;
use engine::Engine;
use evaluate::{Evaluator, Source};
use feed::Feeds;
use http::Client;
use messages::Message;
use spec::Spec;
use std::io::Write;
use std::path::{Component, Path, PathBuf};
use std::sync::Arc;
use std::sync::atomic::Ordering;
use std::time::{Duration, Instant};
use store::Folder;

const THREADS: usize = 4;
/// SDK, правила NuGet которых перенесены и сверены: NuGet 7.9 и 8.0.
const SDKS: [&str; 2] = ["10.0.4", "11.0.1"];
/// Свойства, которые меняют сам restore, а не граф проектов. Движок их не исполняет.
const FOREIGN: [&str; 7] = [
    "RestorePackagesConfig",
    "RestoreNoCache",
    "RestoreNoHttpCache",
    "RestoreIgnoreFailedSources",
    "RestoreForceEvaluate",
    "NuGetInteractive",
    "NuGetRestoreTargets",
];

/// Что восстановить.
pub struct Request<'a> {
    pub entry: &'a Path,
    pub cwd: &'a Path,
    /// Свойства командной строки, «Имя=значение».
    pub properties: &'a [String],
    pub is_forced: bool,
}

/// Сколько времени ушло на каждый этап.
#[derive(Default)]
pub struct Times(Vec<(&'static str, Duration)>);

impl Times {
    fn add(&mut self, name: &'static str, start: &mut Instant) {
        self.0.push((name, start.elapsed()));
        *start = Instant::now();
    }

    /// Строка «имя=миллисекунды» для замеров.
    pub fn text(&self) -> String {
        let parts = self.0.iter();
        let parts = parts.map(|(name, time)| format!("{name}={:.1}", time.as_secs_f64() * 1000.0));
        parts.collect::<Vec<_>>().join(" ")
    }
}

/// Проект, файлы которого пришлось пересчитать.
pub struct Restored {
    pub path: String,
    pub has_errors: bool,
}

/// Чем кончилось восстановление.
#[derive(Default)]
pub struct Report {
    pub projects: usize,
    /// Проекты, файлы которых пришлось пересчитать.
    pub restored: Vec<Restored>,
    /// Есть ли среди сообщений ошибки: файлы записаны, но восстановление не удалось.
    pub has_errors: bool,
    /// Готовые строки предупреждений в том виде, в котором их печатает MSBuild.
    pub warnings: Vec<String>,
    pub times: Times,
    /// Откуда взят граф проектов: `state`, `stored`, `patched`, `evaluated`.
    pub graph: &'static str,
    pub requests: u64,
    pub bytes: u64,
    pub packages: u64,
}

/// Результат решения готового графа.
struct Solved {
    outputs: Vec<engine::Output>,
    requests: u64,
    bytes: u64,
    packages: u64,
}

fn home() -> Result<PathBuf, String> {
    let home = crate::paths::home().map_err(|error| error.to_string())?;
    Ok(home.join("restore"))
}

/// Разрешает граф, докачивает пакеты и возвращает файлы проектов. Ничего, кроме папки пакетов, не меняет.
fn solve(
    spec: &Spec,
    home: &Path,
    client: &Arc<Client>,
    is_forced: bool,
) -> Result<Solved, String> {
    // Рядом с частью проектов может лежать свой nuget.config: у них свои источники, а иногда и папка пакетов.
    let mut groups: Vec<Vec<usize>> = Vec::new();
    for root in &spec.roots {
        let project = &spec.projects[*root];
        let same = groups.iter_mut().find(|group| {
            let other = &spec.projects[group[0]];
            other.packages == project.packages
                && other.fallback_folders == project.fallback_folders
                && other.sources == project.sources
                && other.config_files == project.config_files
        });
        match same {
            Some(group) => group.push(*root),
            None => groups.push(vec![*root]),
        }
    }
    let mut outputs = Vec::new();
    let mut packages = 0;
    for group in groups {
        let (own, installed) = solve_group(spec, group.clone(), client, home, is_forced)?;
        outputs.extend(group.into_iter().zip(own));
        packages += installed;
    }
    let place = |root: &usize| spec.roots.iter().position(|it| it == root);
    outputs.sort_by_key(|(root, _)| place(root));
    Ok(Solved {
        outputs: outputs.into_iter().map(|(_, output)| output).collect(),
        requests: client.requests.load(Ordering::Relaxed),
        bytes: client.bytes.load(Ordering::Relaxed),
        packages,
    })
}

fn solve_group(
    spec: &Spec,
    roots: Vec<usize>,
    client: &Arc<Client>,
    home: &Path,
    is_forced: bool,
) -> Result<(Vec<engine::Output>, u64), String> {
    let project = &spec.projects[roots[0]];
    let mut folders = vec![Arc::new(Folder::new(&project.packages, false))];
    let fallback = project.fallback_folders.iter();
    folders.extend(fallback.map(|it| Arc::new(Folder::new(it, true))));
    let settings = Settings::read(
        project.config_files.iter().map(String::as_str),
        &project.sources,
    )?;
    let sdk = project
        .frameworks
        .iter()
        .find_map(|it| it.runtime_graph.as_deref());
    let trust = sdk.and_then(|path| Some(Path::new(path).parent()?.join("trustedroots")));
    install::clean(Path::new(&project.packages));
    let feeds = Feeds::new(client.clone(), settings, &project.packages, home, trust)?;
    let engine = Engine::new(spec, roots, folders, &feeds);
    let outputs = engine.run(is_forced, THREADS)?;
    feeds.remember();
    Ok((outputs, feeds.spent().0))
}

fn write(outputs: &[engine::Output], into: Option<&Path>) -> Result<(), String> {
    engine::parallel(outputs.len(), THREADS, |at| {
        for (path, text) in &outputs[at].files {
            let text: Vec<&[u8]> = text.0.iter().map(|it| it.as_bytes()).collect();
            if !path.is_absolute() {
                return Err(format!("{}: path is not rooted", path.display()));
            }
            let path = match into {
                Some(into) => into.join(path.strip_prefix("/").unwrap_or(path)),
                None => path.clone(),
            };
            if path.ends_with("project.assets.json") {
                engine::write_assets(&path, &text)?;
            } else {
                engine::write_pieces(&path, &text)?;
            }
        }
        Ok(())
    })?;
    Ok(())
}

/// Считает ли NuGet файловую систему безразличной к регистру (`PathUtility.IsFileSystemCaseInsensitive`): тогда пути проектов
/// в хеше графа прописные. На Linux ответ всегда «нет», на Windows «да», а на macOS том бывает и таким, и таким,
/// поэтому проверяются три папки, каждая или ближайшая существующая над ней.
fn ignores_case() -> bool {
    if !cfg!(target_os = "macos") {
        return cfg!(windows);
    }
    let home = std::env::home_dir().map(|home| home.join(".nuget"));
    [
        home,
        Some(std::env::temp_dir()),
        std::env::current_dir().ok(),
    ]
    .into_iter()
    .flatten()
    .filter_map(|folder| {
        let folder = folder.ancestors().find(|folder| folder.is_dir())?;
        let name = folder.to_str()?;
        Some(Path::new(&name.to_lowercase()).is_dir() && Path::new(&name.to_uppercase()).is_dir())
    })
    .all(|is_ignored| is_ignored)
}

/// Восстанавливает готовый граф и складывает файлы под `into`. `order` — порядок элементов MSBuild.
/// Это и есть узкий вход для движка сборки, который заменит MSBuild: ссылки проектов сюда, файлы отсюда.
pub fn run(
    graph: &Path,
    order: Option<&Path>,
    into: Option<&Path>,
    is_forced: bool,
) -> Result<(), String> {
    let mut start = Instant::now();
    let mut times = Times::default();
    let read = |path: &Path| {
        std::fs::read_to_string(path).map_err(|error| format!("{}: {error}", path.display()))
    };
    let order = order.map(read).transpose()?.unwrap_or_default();
    let spec = Spec::parse(&read(graph)?, &order, ignores_case())?;
    times.add("graph", &mut start);
    let home = home()?;
    let client = Arc::new(Client::new(home.join("http"))?);
    let solved = solve(&spec, &home, &client, is_forced)?;
    times.add("solve", &mut start);
    write(&solved.outputs, into)?;
    times.add("write", &mut start);
    eprintln!(
        "{} requests={} bytes={} packages={}",
        times.text(),
        solved.requests,
        solved.bytes,
        solved.packages
    );
    Ok(())
}

fn shown(message: &Message, project: &str, entry: &Path) -> String {
    let kind = if message.is_error { "error" } else { "warning" };
    // MSBuild повторяет начало и конец у каждой строки сообщения.
    let lines = message.text.lines().map(|line| {
        format!(
            "{project} : {kind} {}: {line} [{}]",
            message.code,
            entry.display()
        )
    });
    lines.collect::<Vec<_>>().join("\n")
}

/// Решение или проект, который взял бы `dotnet restore`: в папке он должен быть один.
pub fn entry(path: &Path) -> Result<PathBuf, String> {
    // Ссылки не раскрываются: MSBuild записывает в файлы путь таким, каким его назвали.
    let mut real = PathBuf::new();
    for part in path.components() {
        match part {
            Component::CurDir => {}
            Component::ParentDir => {
                real.pop();
            }
            part => real.push(part),
        }
    }
    if !real.exists() {
        return Err(format!("{}: no such file or folder", real.display()));
    }
    if real.is_file() {
        return Ok(real);
    }
    let entries = std::fs::read_dir(&real).map_err(|error| error.to_string())?;
    let mut found: Vec<PathBuf> = entries.flatten().map(|it| it.path()).collect();
    found.retain(|path| {
        path.is_file()
            && path
                .file_name()
                .and_then(|it| it.to_str())
                .is_some_and(inputs::is_entry)
    });
    match found.as_slice() {
        [one] => Ok(one.clone()),
        [] => Err(format!("{}: no solution or project here", real.display())),
        _ => Err(format!(
            "{}: more than one solution or project",
            real.display()
        )),
    }
}

/// Восстанавливает решение или проект. Ошибка — причина, по которой это должен сделать `dotnet restore`;
/// файлы проектов при этом не тронуты.
pub fn restore(request: &Request) -> Result<Report, String> {
    let mut start = Instant::now();
    let mut times = Times::default();
    let name = |property: &str| property.split('=').next().unwrap_or_default().to_string();
    for property in request.properties {
        let name = name(property);
        if FOREIGN.iter().any(|it| text::eq_ignore_case(it, &name)) {
            return Err(format!("the property {name} is not supported"));
        }
    }
    if std::env::var_os("NuGetRestoreTargets").is_some() {
        return Err("the variable NuGetRestoreTargets is not supported".into());
    }
    let home = home()?;
    let sdk = Sdk::find(request.cwd).map_err(|error| error.to_string())?;
    if !SDKS.iter().any(|it| sdk.version.starts_with(it)) {
        return Err(format!(
            "the NuGet rules of SDK {} are not ported",
            sdk.version
        ));
    }
    let inputs =
        inputs::Inputs::collect(request.entry, request.cwd, request.properties, &sdk, &home)?;
    times.add("inputs", &mut start);
    let state = state::State::at(&home, request.entry, request.properties);
    if !request.is_forced
        && inputs.volatile.is_none()
        && let Some((projects, warnings)) = state.current(&inputs.key)
    {
        times.add("state", &mut start);
        return Ok(Report {
            projects,
            warnings,
            times,
            graph: "state",
            ..Report::default()
        });
    }
    let client = Arc::new(Client::new(home.join("http"))?);
    let evaluator = Evaluator {
        client: &client,
        entry: request.entry,
        cwd: request.cwd,
        properties: request.properties,
        sdk: &sdk,
        home: &home,
    };
    let graph = evaluator.get(&inputs, false)?;
    let source = match graph.source {
        Source::Stored => "stored",
        Source::Patched => "patched",
        Source::Evaluated => "evaluated",
    };
    times.add("evaluate", &mut start);
    // NuGet из SDK 10 путей в хеше не меняет.
    let mut spec = Spec::parse(
        &graph.spec,
        &graph.order,
        !sdk.version.starts_with("10.") && ignores_case(),
    )?;
    spec.takes_local_versions = sdk.version.starts_with("10.");
    times.add("graph", &mut start);
    let solved = solve(&spec, &home, &client, request.is_forced)?;
    times.add("solve", &mut start);
    write(&solved.outputs, None)?;
    times.add("write", &mut start);
    let mut warnings: Vec<String> = graph.warnings.lines().map(str::to_string).collect();
    for (root, output) in spec.roots.iter().zip(&solved.outputs) {
        let path = &spec.projects[*root].path;
        let messages = output.messages.iter();
        warnings.extend(messages.map(|it| shown(it, path, request.entry)));
    }
    let files = spec.roots.iter();
    let files = files.flat_map(|root| engine::outputs(&spec.projects[*root]));
    let expected = solved.outputs.iter().flat_map(|it| &it.expected);
    let mut messages = solved.outputs.iter().flat_map(|it| &it.messages);
    let has_errors = messages.any(|it| it.is_error);
    // Неудачу NuGet не запоминает: следующий раз всё проверяется снова.
    if !has_errors {
        state.write(&inputs.key, spec.roots.len(), files, expected, &warnings)?;
    }
    times.add("remember", &mut start);
    Ok(Report {
        projects: spec.roots.len(),
        restored: (spec.roots.iter().zip(&solved.outputs))
            .filter(|(_, it)| !it.was_current)
            .map(|(root, it)| Restored {
                path: spec.projects[*root].path.clone(),
                has_errors: it.messages.iter().any(|it| it.is_error),
            })
            .collect(),
        has_errors,
        warnings,
        times,
        graph: source,
        requests: solved.requests,
        bytes: solved.bytes,
        packages: solved.packages,
    })
}

/// Записывает, что восстановление отдано `dotnet restore` и почему. Возвращает, сколько раз так уже было.
pub fn hand_over(entry: &Path, reason: &str) -> Result<usize, String> {
    let path = home()?.join("handed-over.tsv");
    let fail = |error: std::io::Error| format!("{}: {error}", path.display());
    std::fs::create_dir_all(path.parent().unwrap_or(&path)).map_err(fail)?;
    let mut file = std::fs::OpenOptions::new()
        .create(true)
        .append(true)
        .open(&path)
        .map_err(fail)?;
    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default();
    let reason = reason.replace(['\t', '\n', '\r'], " ");
    writeln!(file, "{}\t{}\t{reason}", now.as_secs(), entry.display()).map_err(fail)?;
    let text = std::fs::read_to_string(&path).map_err(fail)?;
    Ok(text.lines().count())
}
