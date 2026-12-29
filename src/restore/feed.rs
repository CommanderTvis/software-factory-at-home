//! Источники пакетов: версии, nuspec без самого пакета, скачивание, уязвимости, требования к подписям.

use super::catalog::Remote;
use super::config::Settings;
use super::descriptions::Descriptions;
use super::engine::Network;
use super::http::{Access, Client, Hashed, shown};
use super::install::{self, Lock, Package};
use super::json::Value;
use super::messages::{Vulnerabilities, Vulnerability};
use super::nuspec::Nuspec;
use super::sign::{self, List, Trust};
use super::store::{Folder, relative};
use super::text::{ends_with_ignore_case, eq_ignore_case, key, starts_with_ignore_case};
use super::version::{Range, Version};
use std::collections::{HashMap, VecDeque};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex, OnceLock};
use std::time::{Duration, Instant};
use tokio::sync::OnceCell;

/// Сколько живут ответы, которые меняются. Столько же держит их NuGet.
const FRESH: Duration = Duration::from_secs(30 * 60);
/// Nuspec выпущенной версии на nuget.org не меняется никогда.
const FOREVER: Duration = Duration::from_secs(10 * 365 * 24 * 3600);
const WORKERS: usize = 48;
/// Сколько байт пакетов держать в памяти сразу.
const BUDGET: u64 = 1 << 30;

struct Index {
    packages: Option<String>,
    vulnerabilities: Option<String>,
    signatures: Option<String>,
}

enum Kind {
    Http(OnceCell<Result<Arc<Index>, String>>),
    /// Папка с пакетами и то, что в ней нашлось: имя, версия, файл.
    Folder(OnceLock<Result<Vec<Archive>, String>>),
    /// Источник, с которым движок говорить не умеет. Важно, только если к нему придётся обратиться.
    Unknown(String),
}

struct Archive {
    id: String,
    version: Version,
    path: PathBuf,
}

struct Feed {
    name: String,
    url: String,
    access: Access,
    kind: Kind,
    /// Отпечатки, которыми источник обязан подписывать пакеты.
    allowed: OnceLock<Result<Option<Vec<String>>, String>>,
}

/// Второе — номер источника, если он известен.
type Known = (Arc<Nuspec>, Option<usize>);

struct Shared {
    client: Arc<Client>,
    feeds: Vec<Arc<Feed>>,
    settings: Settings,
    trust: Option<PathBuf>,
    trusted: OnceLock<Result<Trust, String>>,
    root: PathBuf,
    descriptions: Descriptions,
    nuspecs: Mutex<HashMap<String, Known>>,
    queue: Mutex<Queue>,
    is_waiting: Condvar,
    memory: Mutex<u64>,
    is_freed: Condvar,
    pub unpacking: AtomicU64,
    pub installed: AtomicU64,
}

#[derive(Default)]
struct Queue {
    jobs: VecDeque<(Arc<str>, Version, Slot)>,
    known: HashMap<String, Slot>,
    workers: usize,
    idle: usize,
    is_closed: bool,
}

type Slot = Arc<(Mutex<Option<Result<(), String>>>, Condvar)>;

pub struct Feeds {
    shared: Arc<Shared>,
    names: Vec<String>,
    audit: Vec<Arc<Feed>>,
    vulnerabilities: OnceLock<Result<Option<Arc<Vulnerabilities>>, String>>,
}

impl Drop for Feeds {
    fn drop(&mut self) {
        self.shared.queue.lock().unwrap().is_closed = true;
        self.shared.is_waiting.notify_all();
    }
}

fn parse(bytes: &[u8], url: &str) -> Result<Value<'static>, String> {
    let fail = || format!("{}: source did not return JSON", shown(url));
    let text = std::str::from_utf8(bytes).map_err(|_| fail())?;
    let json = Value::parse(text.trim_start_matches('\u{feff}')).map_err(|_| fail())?;
    Ok(json.into_owned())
}

impl Feed {
    fn new(source: &super::config::Source) -> Result<Self, String> {
        let url = source.url.clone();
        let is_https = starts_with_ignore_case(&url, "https://");
        let refused = if starts_with_ignore_case(&url, "http://") {
            Some("is not encrypted")
        } else if is_https && !ends_with_ignore_case(&url, ".json") {
            Some("uses protocol v2")
        } else if !is_https && url.contains("://") {
            Some("has an unsupported address")
        } else {
            None
        };
        Ok(Self {
            name: source.name.clone(),
            access: Access::new(&source.name, &source.url, source.credentials.clone()),
            url,
            kind: match refused {
                Some(what) => Kind::Unknown(format!("source {} {what}", source.name)),
                None if is_https => Kind::Http(OnceCell::new()),
                None => Kind::Folder(OnceLock::new()),
            },
            allowed: OnceLock::new(),
        })
    }

    async fn index(&self, client: &Client) -> Result<Arc<Index>, String> {
        let slot = match &self.kind {
            Kind::Http(slot) => slot,
            Kind::Unknown(reason) => return Err(reason.clone()),
            Kind::Folder(_) => return Err("folder source has no index".to_string()),
        };
        // Первый запрос один, остальные ждут его ответа.
        let read = || async { self.read_index(client).await.map(Arc::new) };
        slot.get_or_init(read).await.clone()
    }

    async fn read_index(&self, client: &Client) -> Result<Index, String> {
        let bytes = client.text(&self.url, &self.access, FRESH).await?;
        let bytes = bytes.ok_or_else(|| format!("source {} does not exist", self.name))?;
        let json = parse(&bytes, &self.url)?;
        let resources = json.get("resources").map(Value::items).unwrap_or_default();
        // Порядок типов — предпочтение NuGet, а не порядок в файле.
        let find = |types: &[&str]| {
            types.iter().find_map(|wanted| {
                let found = resources
                    .iter()
                    .find(|resource| match resource.get("@type") {
                        Some(kind) if kind.as_str().is_some() => kind.as_str() == Some(wanted),
                        Some(kinds) => kinds
                            .items()
                            .iter()
                            .any(|kind| kind.as_str() == Some(wanted)),
                        None => false,
                    });
                Some(found?.text("@id").to_string())
            })
        };
        let slashed = |url: String| if url.ends_with('/') { url } else { url + "/" };
        Ok(Index {
            packages: find(&["PackageBaseAddress/Versioned", "PackageBaseAddress/3.0.0"])
                .map(slashed),
            vulnerabilities: find(&["VulnerabilityInfo/6.7.0"]),
            signatures: find(&[
                "RepositorySignatures/5.0.0",
                "RepositorySignatures/4.9.0",
                "RepositorySignatures/4.7.0",
            ]),
        })
    }

    async fn packages(&self, client: &Client) -> Result<String, String> {
        let index = self.index(client).await?;
        let packages = index.packages.clone();
        packages.ok_or_else(|| format!("source {} has no PackageBaseAddress", self.name))
    }

    fn is_permanent(url: &str) -> bool {
        url.starts_with("https://api.nuget.org/")
    }

    fn archives(&self) -> Result<Option<&[Archive]>, String> {
        let Kind::Folder(slot) = &self.kind else {
            return Ok(None);
        };
        let read = || list_folder(Path::new(&self.url));
        slot.get_or_init(read)
            .as_deref()
            .map(Some)
            .map_err(Clone::clone)
    }

    fn archive(&self, id: &str, version: &Version) -> Result<Option<&Path>, String> {
        let archives = self.archives()?.unwrap_or_default();
        let found = archives
            .iter()
            .find(|it| eq_ignore_case(&it.id, id) && it.version == *version);
        Ok(found.map(|it| it.path.as_path()))
    }

    async fn nuspec(
        &self,
        client: &Client,
        id: &str,
        version: &Version,
    ) -> Result<Option<Vec<u8>>, String> {
        if let Some(path) = self.archive(id, version)? {
            let bytes = read(path)?;
            return install::nuspec(&bytes).map(Some);
        }
        if let Kind::Folder(_) = self.kind {
            return Ok(None);
        }
        let (id, version) = (id.to_lowercase(), version.folder());
        let base = self.packages(client).await?;
        let url = format!("{base}{id}/{version}/{id}.nuspec");
        let age = if Self::is_permanent(&url) {
            FOREVER
        } else {
            FRESH
        };
        client.text(&url, &self.access, age).await
    }

    async fn versions(&self, client: &Client, id: &str) -> Result<Vec<Version>, String> {
        if let Some(archives) = self.archives()? {
            let own = archives.iter().filter(|it| eq_ignore_case(&it.id, id));
            return Ok(own.map(|it| it.version.clone()).collect());
        }
        let url = format!(
            "{}{}/index.json",
            self.packages(client).await?,
            id.to_lowercase()
        );
        let Some(bytes) = client.text(&url, &self.access, FRESH).await? else {
            return Ok(Vec::new());
        };
        let json = parse(&bytes, &url)?;
        let versions = json.texts("versions").map(|text| {
            Version::parse(text).ok_or_else(|| format!("{}: invalid version {text:?}", shown(&url)))
        });
        versions.collect()
    }

    async fn download(
        &self,
        client: &Client,
        id: &str,
        version: &Version,
    ) -> Result<Option<Bytes>, String> {
        if let Some(path) = self.archive(id, version)? {
            let bytes = read(path)?;
            return Ok(Some((bytes, Hashed::default())));
        }
        if let Kind::Folder(_) = self.kind {
            return Ok(None);
        }
        let (id, version) = (id.to_lowercase(), version.folder());
        let base = self.packages(client).await?;
        let url = format!("{base}{id}/{version}/{id}.{version}.nupkg");
        let body = client.archive(&url, &self.access).await?;
        Ok(body.map(|body| (body.bytes, body.hash)))
    }

    async fn allowed(&self, client: &Client) -> Result<Option<Vec<String>>, String> {
        if let Some(allowed) = self.allowed.get() {
            return allowed.clone();
        }
        let allowed = self.read_allowed(client).await;
        self.allowed.get_or_init(|| allowed).clone()
    }

    /// Обязан ли источник подписывать все пакеты и какими сертификатами.
    async fn read_allowed(&self, client: &Client) -> Result<Option<Vec<String>>, String> {
        if let Kind::Folder(_) = self.kind {
            return Ok(None);
        }
        let Some(url) = self.index(client).await?.signatures.clone() else {
            return Ok(None);
        };
        let bytes = client.text(&url, &self.access, FRESH).await?;
        let json = parse(
            &bytes.ok_or_else(|| format!("{}: no response", shown(&url)))?,
            &url,
        )?;
        if !json.flag("allRepositorySigned") {
            return Ok(None);
        }
        let certificates = json.get("signingCertificates").map(Value::items);
        let prints = certificates.unwrap_or_default().iter().filter_map(|it| {
            let print = it.get("fingerprints")?.text("2.16.840.1.101.3.4.2.1");
            Some(print.to_ascii_lowercase()).filter(|print| !print.is_empty())
        });
        Ok(Some(prints.collect()))
    }

    async fn vulnerabilities(
        &self,
        client: &Client,
    ) -> Result<Option<Vec<Value<'static>>>, String> {
        if !matches!(self.kind, Kind::Http(_)) {
            return Ok(None);
        }
        let Some(url) = self.index(client).await?.vulnerabilities.clone() else {
            return Ok(None);
        };
        let fail = |url: &str| format!("NU1900: {}", shown(url));
        let index = client
            .text(&url, &self.access, FRESH)
            .await?
            .ok_or_else(|| fail(&url))?;
        let index = parse(&index, &url)?;
        let pages = index.items().iter().map(async |entry| {
            let url = entry.text("@id");
            let age = if Self::is_permanent(url) {
                FOREVER
            } else {
                FRESH
            };
            let page = client.text(url, &self.access, age).await?;
            parse(&page.ok_or_else(|| fail(url))?, url)
        });
        let pages = together(pages).await;
        pages.into_iter().collect::<Result<_, _>>().map(Some)
    }
}

/// Ждёт все ответы сразу; порядок прежний.
async fn together<F: Future>(futures: impl Iterator<Item = F>) -> Vec<F::Output> {
    let mut waiting: Vec<_> = futures.map(|it| (Box::pin(it), None)).collect();
    std::future::poll_fn(|context| {
        for (future, answer) in &mut waiting {
            if answer.is_none()
                && let std::task::Poll::Ready(ready) = future.as_mut().poll(context)
            {
                *answer = Some(ready);
            }
        }
        if waiting.iter().all(|(_, answer)| answer.is_some()) {
            std::task::Poll::Ready(())
        } else {
            std::task::Poll::Pending
        }
    })
    .await;
    waiting.into_iter().filter_map(|(_, it)| it).collect()
}

/// Начинает качать пакеты, о которых решение ещё не просило: см. `ahead.rs`.
pub fn guess(client: &Arc<Client>, source: &super::config::Source, wanted: Vec<(String, Version)>) {
    /// Столько тел едет сразу.
    const LANES: usize = 16;
    let Ok(feed) = Feed::new(source).map(Arc::new) else {
        return;
    };
    let wanted = Arc::new(Mutex::new(VecDeque::from(wanted)));
    for _ in 0..LANES {
        let (client, feed, wanted) = (client.clone(), feed.clone(), wanted.clone());
        client.clone().handle().spawn(async move {
            let Ok(base) = feed.packages(&client).await else {
                return;
            };
            loop {
                let next = wanted.lock().unwrap().pop_front();
                let Some((id, version)) = next else {
                    return;
                };
                let version = version.folder();
                let url = format!("{base}{id}/{version}/{id}.{version}.nupkg");
                client.guess(url, &feed.access).await;
            }
        });
    }
}

type Bytes = (Vec<u8>, Hashed);

fn read(path: &Path) -> Result<Vec<u8>, String> {
    std::fs::read(path).map_err(|error| format!("{}: {error}", path.display()))
}

/// Пакеты в папке-источнике: плоской, `<id>/<файл>` или `<id>/<версия>/<файл>`.
fn list_folder(root: &Path) -> Result<Vec<Archive>, String> {
    fn walk(folder: &Path, depth: usize, found: &mut Vec<Archive>) -> Result<(), String> {
        let fail = |error: std::io::Error| format!("NU1301: {}: {error}", folder.display());
        for entry in std::fs::read_dir(folder).map_err(fail)? {
            let path = entry.map_err(fail)?.path();
            if path.is_dir() {
                if depth < 2 {
                    walk(&path, depth + 1, found)?;
                }
            } else if ends_with_ignore_case(&path.to_string_lossy(), ".nupkg")
                && !ends_with_ignore_case(&path.to_string_lossy(), ".symbols.nupkg")
            {
                let nuspec = Nuspec::parse(&install::nuspec(&read(&path)?)?)
                    .map_err(|error| format!("{}: {error}", path.display()))?;
                found.push(Archive {
                    id: nuspec.id,
                    version: nuspec
                        .version
                        .ok_or_else(|| format!("{}: missing version", path.display()))?,
                    path,
                });
            }
        }
        Ok(())
    }
    let mut found = Vec::new();
    walk(root, 0, &mut found)?;
    Ok(found)
}

impl Shared {
    /// Источники, где можно искать этот пакет. Папки впереди: NuGet сначала спрашивает их и, если версия нашлась, к серверам не идёт.
    fn allowed(&self, id: &str) -> Vec<usize> {
        let allows = self.settings.allows(id);
        let mut feeds: Vec<usize> = (0..self.feeds.len()).filter(|at| allows[*at]).collect();
        feeds.sort_by_key(|at| !self.is_folder(*at));
        feeds
    }

    fn is_folder(&self, at: usize) -> bool {
        matches!(self.feeds[at].kind, Kind::Folder(_))
    }

    /// Спрашивает все источники сразу. Хватает первого удачного ответа; ошибка важна, только если никто не ответил.
    fn first<T: Send + 'static, F>(
        &self,
        feeds: &[usize],
        ask: impl Fn(Arc<Client>, Arc<Feed>) -> F,
    ) -> Result<Option<(T, usize)>, String>
    where
        F: Future<Output = Result<Option<T>, String>> + Send + 'static,
    {
        self.client.handle().block_on(async {
            let mut tasks = tokio::task::JoinSet::new();
            for at in feeds.iter().copied() {
                let future = ask(self.client.clone(), self.feeds[at].clone());
                tasks.spawn(async move { (at, future.await) });
            }
            let mut failure = None;
            while let Some(done) = tasks.join_next().await {
                let (at, answer) = done.map_err(|error| error.to_string())?;
                match answer {
                    Ok(Some(found)) => return Ok(Some((found, at))),
                    Ok(None) => {}
                    Err(error) => failure = Some(error),
                }
            }
            failure.map_or(Ok(None), Err)
        })
    }

    fn known(id: &str, version: &Version) -> String {
        format!("{}/{}", key(id), version.folder())
    }

    /// Nuspec из источников; его наличие значит, что такая версия есть.
    fn nuspec(&self, id: &str, version: &Version) -> Result<Option<Known>, String> {
        let known = Self::known(id, version);
        if let Some(found) = self.nuspecs.lock().unwrap().get(&known) {
            return Ok(Some(found.clone()));
        }
        let (bytes, at) = match self.descriptions.get(id, version) {
            Some(bytes) => (bytes, None),
            None => {
                let ask = |feeds: &[usize]| {
                    self.first(feeds, |client, feed| {
                        let (id, version) = (id.to_string(), version.clone());
                        async move { feed.nuspec(&client, &id, &version).await }
                    })
                };
                let feeds = self.allowed(id);
                let (folders, servers) =
                    feeds.split_at(feeds.partition_point(|at| self.is_folder(*at)));
                let found = match ask(folders)? {
                    Some(found) => Some(found),
                    None => ask(servers)?,
                };
                let Some((bytes, at)) = found else {
                    return Ok(None);
                };
                self.descriptions.add(id, version, &bytes);
                (bytes, Some(at))
            }
        };
        let nuspec = Nuspec::parse(&bytes).map_err(|error| format!("{id} {version}: {error}"))?;
        if !eq_ignore_case(&nuspec.id, id) || nuspec.version.as_ref() != Some(version) {
            return Err(format!(
                "{id} {version}: source returned another package, {}",
                nuspec.id
            ));
        }
        let found = (Arc::new(nuspec), at);
        self.nuspecs.lock().unwrap().insert(known, found.clone());
        Ok(Some(found))
    }

    fn versions(&self, id: &str) -> Result<Vec<Version>, String> {
        let feeds = self.allowed(id);
        self.client.handle().block_on(async {
            let mut tasks = tokio::task::JoinSet::new();
            for at in feeds {
                let (client, feed, id) =
                    (self.client.clone(), self.feeds[at].clone(), id.to_string());
                tasks.spawn(async move { feed.versions(&client, &id).await });
            }
            let mut versions = Vec::new();
            while let Some(done) = tasks.join_next().await {
                versions.extend(done.map_err(|error| error.to_string())??);
            }
            Ok(versions)
        })
    }

    fn trust(&self) -> Result<Option<&Trust>, String> {
        let Some(folder) = &self.trust else {
            return Ok(None);
        };
        let trust = self.trusted.get_or_init(|| {
            let client = self.client.clone();
            let mode = std::env::var("NUGET_CERT_REVOCATION_MODE").unwrap_or_default();
            let is_offline = mode.eq_ignore_ascii_case("offline");
            let fetch = move |url: &str| {
                let parse = |bytes: &[u8]| List::parse(bytes).ok().filter(List::is_current);
                let list = client.list(url, parse);
                (!is_offline)
                    .then(|| client.handle().block_on(list))
                    .flatten()
            };
            Trust::read(folder, self.settings.policy.clone(), Box::new(fetch))
        });
        trust.as_ref().map(Some).map_err(Clone::clone)
    }

    fn install(&self, id: &str, version: &Version) -> Result<(), String> {
        let relative = relative(id, version);
        let target = self.root.join(&relative);
        let marker = target.join(".nupkg.metadata");
        if marker.exists() {
            return Ok(());
        }
        let file = format!("{}.{}.nupkg", id.to_lowercase(), version.folder());
        // Блокировка до скачивания: из многих процессов качает один.
        let _lock = Lock::take(&target.join(file))?;
        if marker.exists() {
            return Ok(());
        }
        let known = self
            .nuspecs
            .lock()
            .unwrap()
            .get(&Self::known(id, version))
            .cloned();
        let feeds = match &known {
            Some((_, Some(at))) => vec![*at],
            _ => self.allowed(id),
        };
        let _memory = self.reserve();
        let mut found = None;
        for at in feeds {
            let feed = &self.feeds[at];
            let download = feed.download(&self.client, id, version);
            if let Some(body) = self.client.handle().block_on(download)? {
                found = Some((body, feed));
                break;
            }
        }
        let ((bytes, hash), feed) =
            found.ok_or_else(|| format!("{id} {version}: could not download"))?;
        let start = Instant::now();
        let trust = self.trust()?;
        let allowed = match trust {
            Some(_) => self.client.handle().block_on(feed.allowed(&self.client))?,
            None => None,
        };
        let package = Package {
            id,
            version,
            bytes: &bytes,
            hash,
            source: &feed.url,
            nuspec: known.as_ref().map(|(nuspec, _)| nuspec.as_ref()),
        };
        install::install(&package, &self.root, trust, allowed.as_deref())
            .map_err(|error| format!("{id} {version}: {error}"))?;
        self.unpacking
            .fetch_add(start.elapsed().as_micros() as u64, Ordering::Relaxed);
        self.installed.fetch_add(1, Ordering::Relaxed);
        Ok(())
    }

    /// Ждёт, пока в памяти не слишком много недописанных пакетов.
    fn reserve(&self) -> Reserved<'_> {
        const SHARE: u64 = BUDGET / WORKERS as u64;
        let mut used = self.memory.lock().unwrap();
        while *used + SHARE > BUDGET {
            used = self.is_freed.wait(used).unwrap();
        }
        *used += SHARE;
        Reserved(self, SHARE)
    }

    fn work(self: Arc<Self>) {
        loop {
            let (id, version, slot) = {
                let mut queue = self.queue.lock().unwrap();
                loop {
                    if queue.is_closed {
                        return;
                    }
                    if let Some(job) = queue.jobs.pop_front() {
                        break job;
                    }
                    queue.idle += 1;
                    queue = self.is_waiting.wait(queue).unwrap();
                    queue.idle -= 1;
                }
            };
            let result = self.install(&id, &version);
            *slot.0.lock().unwrap() = Some(result);
            slot.1.notify_all();
        }
    }

    fn begin(self: &Arc<Self>, id: &Arc<str>, version: &Version) -> Slot {
        let known = Self::known(id, version);
        let mut queue = self.queue.lock().unwrap();
        if let Some(slot) = queue.known.get(&known) {
            return slot.clone();
        }
        let slot = Slot::default();
        queue.known.insert(known, slot.clone());
        queue
            .jobs
            .push_back((id.clone(), version.clone(), slot.clone()));
        if queue.idle < queue.jobs.len() && queue.workers < WORKERS {
            queue.workers += 1;
            let shared = self.clone();
            std::thread::spawn(move || shared.work());
        }
        drop(queue);
        self.is_waiting.notify_one();
        slot
    }
}

struct Reserved<'a>(&'a Shared, u64);

impl Drop for Reserved<'_> {
    fn drop(&mut self) {
        *self.0.memory.lock().unwrap() -= self.1;
        self.0.is_freed.notify_one();
    }
}

impl Feeds {
    /// `trust` — папка `trustedroots` из SDK.
    pub fn new(
        client: Arc<Client>,
        settings: Settings,
        root: &str,
        home: &Path,
        trust: Option<PathBuf>,
    ) -> Result<Self, String> {
        let make = |sources: &[super::config::Source]| -> Result<Vec<Arc<Feed>>, String> {
            sources
                .iter()
                .map(|it| Feed::new(it).map(Arc::new))
                .collect()
        };
        let feeds = make(&settings.sources)?;
        let audit = make(&settings.audit)?;
        if sign::is_required() && trust.is_none() {
            return Err("could not find SDK trusted roots".to_string());
        }
        let mut urls: Vec<String> = settings.sources.iter().map(|it| it.url.clone()).collect();
        let mapping = settings.mapping.iter();
        urls.extend(mapping.map(|(name, patterns)| format!("{name}: {}", patterns.join(" "))));
        let descriptions = Descriptions::new(home, Path::new(root), &urls);
        Ok(Self {
            names: settings.sources.iter().map(|it| it.name.clone()).collect(),
            shared: Arc::new(Shared {
                client,
                feeds,
                settings,
                trust: trust.filter(|_| sign::is_required()),
                trusted: OnceLock::new(),
                root: PathBuf::from(root),
                descriptions,
                nuspecs: Mutex::new(HashMap::new()),
                queue: Mutex::new(Queue::default()),
                is_waiting: Condvar::new(),
                memory: Mutex::new(0),
                is_freed: Condvar::new(),
                unpacking: AtomicU64::new(0),
                installed: AtomicU64::new(0),
            }),
            audit,
            vulnerabilities: OnceLock::new(),
        })
    }

    fn read_vulnerabilities(&self) -> Result<Option<Arc<Vulnerabilities>>, String> {
        let feeds = if self.audit.is_empty() {
            &self.shared.feeds
        } else {
            &self.audit
        };
        let mut merged = Vulnerabilities::default();
        let mut is_known = false;
        let answers = feeds
            .iter()
            .map(|it| it.vulnerabilities(&self.shared.client));
        let answers = self.shared.client.handle().block_on(together(answers));
        for (feed, answer) in feeds.iter().zip(answers) {
            let Some(pages) = answer? else {
                if !self.audit.is_empty() {
                    return Err(format!(
                        "NU1905: source {} has no vulnerability data",
                        feed.name
                    ));
                }
                continue;
            };
            is_known = true;
            for (id, entries) in pages.iter().flat_map(Value::entries) {
                let list = merged.0.entry(key(id)).or_default();
                for entry in entries.items() {
                    let range = Range::parse(entry.text("versions"));
                    list.push(Vulnerability {
                        url: entry.text("url").to_string(),
                        severity: match entry.get("severity") {
                            Some(Value::Number(text)) => text.parse().unwrap_or(-1),
                            _ => -1,
                        },
                        versions: range.ok_or_else(|| format!("NU1900: invalid range for {id}"))?,
                    });
                }
            }
        }
        Ok(is_known.then(|| Arc::new(merged)))
    }

    /// Запоминает описания версий, которые ставить не пришлось.
    pub fn remember(&self) {
        self.shared.descriptions.save();
    }

    pub fn spent(&self) -> (u64, Duration) {
        let unpacking = self.shared.unpacking.load(Ordering::Relaxed);
        (
            self.shared.installed.load(Ordering::Relaxed),
            Duration::from_micros(unpacking),
        )
    }
}

impl Remote for Feeds {
    fn choose(&self, id: &str, range: &Range) -> Result<Option<Version>, String> {
        if self.shared.allowed(id).is_empty() {
            return Ok(None);
        }
        if !range.is_floating()
            && range.includes_min()
            && let Some(min) = &range.min
            && self.shared.nuspec(id, min)?.is_some()
        {
            return Ok(Some(min.clone()));
        }
        let versions = self.shared.versions(id)?;
        Ok(range.best(versions.iter()).cloned())
    }

    fn nuspec(&self, id: &str, version: &Version) -> Result<Arc<Nuspec>, String> {
        let found = self.shared.nuspec(id, version)?;
        let (nuspec, _) =
            found.ok_or_else(|| format!("{id} {version}: source does not serve nuspec"))?;
        Ok(nuspec)
    }
}

impl Network for Feeds {
    fn begin(&self, id: &Arc<str>, version: &Version) {
        self.shared.begin(id, version);
    }

    fn install(&self, packages: &[(Arc<str>, Version)], into: &Folder) -> Result<(), String> {
        let slots: Vec<Slot> = packages
            .iter()
            .map(|(id, version)| self.shared.begin(id, version))
            .collect();
        for slot in &slots {
            let mut result = slot.0.lock().unwrap();
            while result.is_none() {
                result = slot.1.wait(result).unwrap();
            }
            result.clone().unwrap_or(Ok(()))?;
        }
        packages
            .iter()
            .for_each(|(id, version)| into.forget(id, version));
        Ok(())
    }

    fn vulnerabilities(&self) -> Result<Option<Arc<Vulnerabilities>>, String> {
        let read = || self.read_vulnerabilities();
        self.vulnerabilities.get_or_init(read).clone()
    }

    fn sources(&self) -> &[String] {
        &self.names
    }

    fn has_mapping(&self) -> bool {
        !self.shared.settings.mapping.is_empty()
    }
}
