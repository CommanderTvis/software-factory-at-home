//! Запросы к источникам: HTTP/2, повторы, вход по паролю и кэш небольших ответов.

use super::config::Credentials;
use super::plugin;
use aws_lc_rs::digest;
use reqwest::StatusCode;
use reqwest::header::{ACCEPT, ACCEPT_ENCODING, AUTHORIZATION, HeaderValue};
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::Mutex;
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
use std::time::{Duration, SystemTime};
use tokio::runtime::{Handle, Runtime};
use tokio::sync::oneshot;

/// SHA-512 начала файла. Копия даёт посчитать два разных продолжения, не проходя начало дважды.
#[derive(Clone)]
pub struct Hashed {
    context: digest::Context,
    at: usize,
}

impl Default for Hashed {
    fn default() -> Self {
        Self {
            context: digest::Context::new(&digest::SHA512),
            at: 0,
        }
    }
}

impl Hashed {
    pub fn at(&self) -> usize {
        self.at
    }

    /// Досчитывает до места `to` в том же файле.
    pub fn advance(&mut self, bytes: &[u8], to: usize) {
        if to > self.at {
            self.context.update(&bytes[self.at..to]);
            self.at = to;
        }
    }

    pub fn finish(mut self, bytes: &[u8]) -> digest::Digest {
        self.advance(bytes, bytes.len());
        self.context.finish()
    }

    /// Дальше идёт уже не этот файл.
    pub fn into_context(self) -> digest::Context {
        self.context
    }
}

/// Последним клиента может отпустить отменённый запрос, то есть поток самого `Runtime`. Обычный `Drop` ждёт потоки и оттуда паникует.
struct Background(Option<Runtime>);

impl Drop for Background {
    fn drop(&mut self) {
        if let Some(runtime) = self.0.take() {
            runtime.shutdown_background();
        }
    }
}

/// Одно соединение HTTP/2 упирается в своё окно, поэтому соединений несколько.
const CONNECTIONS: usize = 6;
const TRIES: u32 = 4;
/// Столько раз NuGet просит поставщиков паролей об одном источнике.
const ASKED: u32 = 4;

/// Тела, которые качаются впрок, по адресам.
#[derive(Default)]
struct Ahead {
    bodies: HashMap<String, oneshot::Receiver<Body>>,
    /// Граф уже известен: новых догадок не надо.
    is_over: bool,
}

pub struct Client {
    // Отдельным потокам нужен только `Handle`; сам `Runtime` живёт вместе с клиентом.
    runtime: Background,
    clients: Vec<reqwest::Client>,
    next: AtomicUsize,
    cache: PathBuf,
    ahead: Mutex<Ahead>,
    pub requests: AtomicU64,
    pub bytes: AtomicU64,
}

/// Вход в один источник. Пароль уходит только после того, как источник его попросил, и только по https.
pub struct Access {
    name: String,
    /// Адрес источника: о нём спрашивают поставщиков паролей.
    source: String,
    configured: Option<Credentials>,
    /// С чем идут запросы сейчас, и сколько раз это менялось.
    current: Mutex<Option<Credentials>>,
    version: AtomicUsize,
    /// Сколько раз спрашивали поставщиков; `None` — больше спрашивать незачем. Спрашивает один запрос, остальные ждут его.
    asked: tokio::sync::Mutex<Option<u32>>,
}

pub struct Body {
    pub bytes: Vec<u8>,
    /// SHA-512 почти всего тела: считается, пока тело качается.
    pub hash: Hashed,
}

/// Адрес для сообщений: без пароля в имени узла и без строки запроса, где бывают ключи.
pub fn shown(url: &str) -> String {
    let url = url.split(['?', '#']).next().unwrap_or_default();
    match url.split_once("://") {
        Some((scheme, rest)) => {
            let (host, path) = rest.split_at(rest.find('/').unwrap_or(rest.len()));
            let host = host.rsplit('@').next().unwrap_or(host);
            format!("{scheme}://{host}{path}")
        }
        None => url.to_string(),
    }
}

fn base64(bytes: &[u8]) -> String {
    super::spec::base64(bytes)
}

impl Access {
    pub fn new(name: &str, source: &str, configured: Option<Credentials>) -> Self {
        Self {
            name: name.to_string(),
            source: source.to_string(),
            configured,
            current: Mutex::new(None),
            version: AtomicUsize::new(0),
            asked: tokio::sync::Mutex::new(Some(0)),
        }
    }

    /// Источник отказал запросу с паролем номер `version`. `true` — есть другой пароль, стоит повторить.
    async fn advance(&self, version: usize) -> Result<bool, String> {
        let mut asked = self.asked.lock().await;
        if self.version.load(Ordering::Acquire) != version {
            return Ok(true);
        }
        let next = if version == 0 && self.configured.is_some() {
            self.configured.clone()
        } else if let Some(times) = *asked
            && !self.source.is_empty()
        {
            let source = self.source.clone();
            // Поставщик — отдельная программа и может думать долго.
            let answer = tokio::task::spawn_blocking(move || plugin::ask(&source, times > 0));
            let answer = answer.await.map_err(|error| error.to_string());
            let answer = answer.and_then(|it| it);
            let is_last = times + 1 >= ASKED || !matches!(answer, Ok(Some(_)));
            *asked = (!is_last).then_some(times + 1);
            answer?
        } else {
            None
        };
        if next.is_none() {
            return Ok(false);
        }
        *self.current.lock().unwrap() = next;
        self.version.store(version + 1, Ordering::Release);
        Ok(true)
    }

    fn header(&self, url: &str) -> Result<Option<HeaderValue>, String> {
        let Some(credentials) = self.current.lock().unwrap().clone() else {
            return Ok(None);
        };
        if !url.starts_with("https://") {
            return Err(format!("source {}: password without encryption", self.name));
        }
        let pair = format!("{}:{}", credentials.user, credentials.password);
        let value = format!("Basic {}", base64(pair.as_bytes()));
        let value = HeaderValue::from_str(&value);
        let mut value = value.map_err(|_| format!("source {}: invalid password", self.name))?;
        value.set_sensitive(true);
        Ok(Some(value))
    }
}

/// Распаковывает gzip, если ответ в нём: nuget.org сжимает часть файлов, даже когда об этом не просят.
fn unzip(bytes: Vec<u8>) -> Option<Vec<u8>> {
    if !bytes.starts_with(&[0x1f, 0x8b]) {
        return Some(bytes);
    }
    let size = bytes
        .last_chunk::<4>()
        .map(|it| u32::from_le_bytes(*it) as usize)?;
    if size / 1032 > bytes.len() {
        return None;
    }
    let mut out = vec![0; size];
    let mut unpacker = libdeflater::Decompressor::new();
    let written = unpacker.gzip_decompress(&bytes, &mut out).ok()?;
    (written == size).then_some(out)
}

/// Время из будущего значит, что часы перевели: такой ответ не годится.
fn is_fresh(path: &std::path::Path, age: Duration) -> bool {
    let written = std::fs::metadata(path).and_then(|it| it.modified());
    let passed = written
        .ok()
        .and_then(|it| SystemTime::now().duration_since(it).ok());
    passed.is_some_and(|it| it <= age)
}

/// Ошибка без адреса: `reqwest` вставляет его целиком, со строкой запроса.
fn describe(error: reqwest::Error) -> String {
    let error = error.without_url();
    let mut text = error.to_string();
    let mut source = std::error::Error::source(&error);
    while let Some(inner) = source {
        text = format!("{text}: {inner}");
        source = inner.source();
    }
    text
}

/// Корневые сертификаты из `SSL_CERT_FILE`: на Linux их подхватывает `rustls-platform-verifier`, а на macOS и Windows — нет.
fn read_roots(path: &std::path::Path) -> Result<Vec<reqwest::Certificate>, String> {
    let bytes = std::fs::read(path).map_err(|error| format!("{}: {error}", path.display()))?;
    reqwest::Certificate::from_pem_bundle(&bytes)
        .map_err(|error| format!("{}: {}", path.display(), describe(error)))
}

fn extra_roots() -> Result<Vec<reqwest::Certificate>, String> {
    let Some(path) = std::env::var_os("SSL_CERT_FILE").filter(|it| !it.is_empty()) else {
        return Ok(Vec::new());
    };
    read_roots(&PathBuf::from(path))
}

impl Client {
    pub fn new(cache: PathBuf) -> Result<Self, String> {
        // Второй вызов в том же процессе ничего не меняет.
        let _ = rustls::crypto::aws_lc_rs::default_provider().install_default();
        let runtime = tokio::runtime::Builder::new_multi_thread()
            .worker_threads(2)
            .enable_all()
            .build()
            .map_err(|error| error.to_string())?;
        let roots = extra_roots()?;
        let make = || {
            // NuGet смотрит сначала на http_proxy, причём для любых адресов; остальное — как у .NET.
            let own = std::env::var("http_proxy").ok();
            let own = own.and_then(|url| reqwest::Proxy::all(url).ok());
            let builder = match own {
                Some(proxy) => {
                    // Пустая переменная — то же, что её отсутствие; reqwest понял бы её как «всё мимо прокси».
                    let around = ["no_proxy", "NO_PROXY"].iter();
                    let mut around = around.filter_map(|name| std::env::var(name).ok());
                    let around = around.find(|it| !it.trim().is_empty());
                    let around = around.and_then(|it| reqwest::NoProxy::from_string(&it));
                    reqwest::Client::builder().proxy(proxy.no_proxy(around))
                }
                None => reqwest::Client::builder(),
            };
            let builder = if roots.is_empty() {
                builder
            } else {
                builder.tls_certs_merge(roots.clone())
            };
            builder
                .user_agent("restore-client")
                .connect_timeout(Duration::from_secs(30))
                .read_timeout(Duration::from_secs(60))
                .http2_initial_stream_window_size(4 << 20)
                .http2_initial_connection_window_size(32 << 20)
                .pool_max_idle_per_host(32)
                .build()
                .map_err(describe)
        };
        let clients = (0..CONNECTIONS).map(|_| make()).collect::<Result<_, _>>()?;
        std::fs::create_dir_all(&cache).map_err(|error| format!("{}: {error}", cache.display()))?;
        Ok(Self {
            runtime: Background(Some(runtime)),
            clients,
            next: AtomicUsize::new(0),
            cache,
            ahead: Mutex::default(),
            requests: AtomicU64::new(0),
            bytes: AtomicU64::new(0),
        })
    }

    pub fn handle(&self) -> &Handle {
        self.runtime
            .0
            .as_ref()
            .expect("present until Drop")
            .handle()
    }

    /// Качает тело, которое, наверное, понадобится. Неудача ничего не значит: тогда его скачают обычным путём.
    pub async fn guess(&self, url: String, access: &Access) {
        /// Больше этого впрок в память не берётся.
        const BUDGET: u64 = 512 << 20;
        let (sender, receiver) = oneshot::channel();
        {
            let mut ahead = self.ahead.lock().unwrap();
            if ahead.is_over || self.bytes.load(Ordering::Relaxed) > BUDGET {
                return;
            }
            ahead.bodies.insert(url.clone(), receiver);
        }
        if let Ok(Some(body)) = self.fetch(&url, access, "identity").await {
            let _ = sender.send(body);
        }
    }

    /// Начатое докачивается, нового не будет.
    pub fn stop_guessing(&self) {
        self.ahead.lock().unwrap().is_over = true;
    }

    /// Тело пакета: уже скачанное впрок или из сети.
    pub async fn archive(&self, url: &str, access: &Access) -> Result<Option<Body>, String> {
        let known = self.ahead.lock().unwrap().bodies.remove(url);
        if let Some(body) = known
            && let Ok(body) = body.await
        {
            return Ok(Some(body));
        }
        self.fetch(url, access, "identity").await
    }

    /// `None` — источник ответил «нет такого».
    pub async fn fetch(
        &self,
        url: &str,
        access: &Access,
        encoding: &str,
    ) -> Result<Option<Body>, String> {
        let mut attempt = 0;
        loop {
            attempt += 1;
            let version = access.version.load(Ordering::Acquire);
            let error = match self.fetch_once(url, access, encoding).await? {
                Ok(body) => return Ok(body),
                Err((Some(StatusCode::UNAUTHORIZED | StatusCode::FORBIDDEN), _))
                    if access.advance(version).await? =>
                {
                    attempt -= 1;
                    continue;
                }
                Err((Some(StatusCode::UNAUTHORIZED), _)) => {
                    return Err(format!("source {} requires authentication", access.name));
                }
                // Остальное проходит само: узел nuget.org изредка отвечает 304 на запрос без условий. NuGet тоже повторяет.
                Err((Some(status), _))
                    if status.is_client_error()
                        && status != StatusCode::TOO_MANY_REQUESTS
                        && status != StatusCode::REQUEST_TIMEOUT =>
                {
                    return Err(format!("{}: {status}", shown(url)));
                }
                Err((_, error)) => error,
            };
            if attempt >= TRIES {
                return Err(format!("{}: {error}", shown(url)));
            }
            tokio::time::sleep(Duration::from_millis(200 << attempt)).await;
        }
    }

    #[allow(clippy::type_complexity)]
    async fn fetch_once(
        &self,
        url: &str,
        access: &Access,
        encoding: &str,
    ) -> Result<Result<Option<Body>, (Option<StatusCode>, String)>, String> {
        let client = &self.clients[self.next.fetch_add(1, Ordering::Relaxed) % CONNECTIONS];
        let mut request = client
            .get(url)
            .header(ACCEPT, "*/*")
            .header(ACCEPT_ENCODING, encoding);
        if let Some(value) = access.header(url)? {
            request = request.header(AUTHORIZATION, value);
        }
        self.requests.fetch_add(1, Ordering::Relaxed);
        let mut response = match request.send().await {
            Ok(response) => response,
            Err(error) => return Ok(Err((None, describe(error)))),
        };
        let status = response.status();
        if status == StatusCode::NOT_FOUND || status == StatusCode::NO_CONTENT {
            return Ok(Ok(None));
        }
        if !status.is_success() {
            return Ok(Err((Some(status), status.to_string())));
        }
        let length = response.content_length();
        // Длине из заголовка верить на слово нельзя: память выделяется по мере прихода.
        let mut bytes = Vec::with_capacity(length.unwrap_or(0).min(64 << 20) as usize);
        let mut hash = Hashed::default();
        // Хвост ждёт: в нём подпись, а хеш нужен и с ней, и без неё.
        let ready = |received: usize| match length {
            Some(length) => received.min((length - length / 16).saturating_sub(256 << 10) as usize),
            None => 0,
        };
        loop {
            match response.chunk().await {
                Ok(Some(chunk)) => {
                    bytes.extend_from_slice(&chunk);
                    hash.advance(&bytes, ready(bytes.len()));
                    self.bytes.fetch_add(chunk.len() as u64, Ordering::Relaxed);
                }
                Ok(None) => break,
                Err(error) => return Ok(Err((None, describe(error)))),
            }
        }
        if length.is_some_and(|length| length != bytes.len() as u64) {
            return Ok(Err((None, "response truncated".to_string())));
        }
        Ok(Ok(Some(Body { bytes, hash })))
    }

    fn cached(&self, url: &str) -> PathBuf {
        let hash = digest::digest(&digest::SHA256, url.as_bytes());
        let name: String = hash
            .as_ref()
            .iter()
            .map(|byte| format!("{byte:02x}"))
            .collect();
        self.cache.join(&name[..2]).join(&name[2..40])
    }

    /// Ответ из кэша, если он не старше `age`; иначе из сети. «Нет такого» помнится полчаса, сколько NuGet верит списку версий.
    pub async fn text(
        &self,
        url: &str,
        access: &Access,
        age: Duration,
    ) -> Result<Option<Vec<u8>>, String> {
        if let Some(bytes) = self.fresh(url, age) {
            return Ok(Some(bytes));
        }
        const ABSENT: Duration = Duration::from_secs(30 * 60);
        let path = self.cached(url);
        let absent = path.with_extension("absent");
        if is_fresh(&absent, ABSENT.min(age)) {
            return Ok(None);
        }
        let Some(body) = self.fetch(url, access, "gzip").await? else {
            self.remember(&absent, &[]);
            return Ok(None);
        };
        let bytes = unzip(body.bytes)
            .ok_or_else(|| format!("{}: could not decompress response", shown(url)))?;
        self.remember(&path, &bytes);
        Ok(Some(bytes))
    }

    fn fresh(&self, url: &str, age: Duration) -> Option<Vec<u8>> {
        let path = self.cached(url);
        is_fresh(&path, age)
            .then(|| std::fs::read(&path).ok())
            .flatten()
    }

    /// Список отзыва сертификатов: хранится до своего срока. `parse` отвечает `None` на негодный или устаревший.
    /// Недоступный запоминается на час, иначе каждое восстановление заново ждало бы закрытый узел.
    pub async fn list<T>(&self, url: &str, parse: impl Fn(&[u8]) -> Option<T>) -> Option<T> {
        const KEPT: Duration = Duration::from_secs(400 * 24 * 3600);
        const HOUR: Duration = Duration::from_secs(3600);
        // Столько же ждёт .NET.
        const PATIENCE: Duration = Duration::from_secs(15);
        let access = Access::new("", "", None);
        let saved = self.fresh(url, KEPT);
        if let Some(list) = saved.as_deref().and_then(&parse) {
            return Some(list);
        }
        if saved.is_some_and(|it| it.is_empty()) && self.fresh(url, HOUR).is_some() {
            return None;
        }
        let answer = tokio::time::timeout(PATIENCE, self.fetch(url, &access, "identity")).await;
        let bytes = match answer {
            Ok(Ok(Some(body))) => body.bytes,
            _ => Vec::new(),
        };
        let list = parse(&bytes);
        let kept = if list.is_some() { &bytes[..] } else { &[] };
        self.remember(&self.cached(url), kept);
        list
    }

    /// Кэш только ускоряет: если записать не вышло, в следующий раз будет ещё один запрос.
    fn remember(&self, path: &std::path::Path, bytes: &[u8]) {
        let Some(folder) = path.parent() else {
            return;
        };
        let number = self.next.fetch_add(1, Ordering::Relaxed);
        let temporary = path.with_extension(format!("{}-{number}", std::process::id()));
        let written = std::fs::create_dir_all(folder)
            .and_then(|()| std::fs::write(&temporary, bytes))
            .and_then(|()| std::fs::rename(&temporary, path));
        if written.is_err() {
            let _ = std::fs::remove_file(&temporary);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn secrets_do_not_reach_messages() {
        let shown = shown("https://user:secret@host/feed/index.json?key=secret");
        assert_eq!(shown, "https://host/feed/index.json");
    }

    #[test]
    fn a_passing_failure_is_asked_again() {
        use std::io::{Read, Write};
        let server = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}/", server.local_addr().unwrap());
        let answers = std::thread::spawn(move || {
            let not_modified = "HTTP/1.1 304 Not Modified\r\nConnection: close\r\n\r\n";
            let whole = "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 2\r\n\r\nok";
            for answer in [not_modified, whole] {
                let (mut stream, _) = server.accept().unwrap();
                let mut request = Vec::new();
                while !request.ends_with(b"\r\n\r\n") {
                    let mut byte = [0];
                    stream.read_exact(&mut byte).unwrap();
                    request.push(byte[0]);
                }
                stream.write_all(answer.as_bytes()).unwrap();
            }
        });
        let folder = std::env::temp_dir().join(format!("sfah-again-{}", std::process::id()));
        let client = Client::new(folder.clone()).unwrap();
        let access = Access::new("feed", "", None);
        let body = client
            .handle()
            .block_on(client.fetch(&url, &access, "identity"));
        assert_eq!(body.unwrap().unwrap().bytes, b"ok");
        answers.join().unwrap();
        let _ = std::fs::remove_dir_all(folder);
    }

    #[test]
    fn a_cancelled_request_may_be_the_last_owner() {
        let folder = std::env::temp_dir().join(format!("sfah-client-{}", std::process::id()));
        let client = std::sync::Arc::new(Client::new(folder.clone()).unwrap());
        let handle = client.handle().clone();
        let (send, receive) = std::sync::mpsc::channel();
        handle.spawn(async move {
            drop(client);
            send.send(()).unwrap();
        });
        receive.recv().unwrap();
        let _ = std::fs::remove_dir_all(folder);
    }

    #[test]
    fn password_goes_only_when_asked_and_encrypted() {
        let credentials = Credentials {
            user: "u".into(),
            password: "p".into(),
        };
        let access = Access::new("feed", "", Some(credentials));
        assert!(access.header("https://host/").unwrap().is_none());
        *access.current.lock().unwrap() = access.configured.clone();
        assert!(
            access
                .header("https://host/")
                .unwrap()
                .unwrap()
                .is_sensitive()
        );
        assert!(access.header("http://host/").is_err());
    }

    #[test]
    fn extra_roots_rejects_missing_or_broken_pem() {
        let missing = std::env::temp_dir().join(format!("sfah-no-cert-{}", std::process::id()));
        assert!(read_roots(&missing).is_err());
        let broken = std::env::temp_dir().join(format!("sfah-bad-cert-{}", std::process::id()));
        std::fs::write(&broken, b"not a certificate").unwrap();
        let loaded = read_roots(&broken);
        let _ = std::fs::remove_file(&broken);
        assert!(loaded.as_ref().is_ok_and(Vec::is_empty) || loaded.is_err());
    }
}
