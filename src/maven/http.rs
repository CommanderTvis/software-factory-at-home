//! Запросы к репозиториям от имени Gradle: его доверенные сертификаты, его прокси, его пароли.
//!
//! Отвечает только за чистые «есть» и «нет». Всё остальное — другие коды, ошибки TLS, перенаправление на http,
//! незнакомый способ входа — отдаётся обратно, и запрос делает сам Gradle со своими сообщениями об ошибках.

use super::store::{Entry, Store, hex, now};
use aws_lc_rs::digest;
use reqwest::header::{
    ACCEPT_ENCODING, CONTENT_ENCODING, HeaderName, HeaderValue, IF_MODIFIED_SINCE, IF_NONE_MATCH,
    LOCATION, WWW_AUTHENTICATE,
};
use reqwest::{Method, StatusCode, Url, redirect};
use std::collections::HashMap;
use std::io::Write;
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

/// Одно соединение HTTP/2 упирается в своё окно и в предел потоков, поэтому соединений несколько.
/// Новое стоит трёх обменов с узлом, поэтому открывается, только когда занято прежнее.
const CONNECTIONS: usize = 8;
/// Столько описаний сразу несёт первое соединение. Обычный предел потоков у серверов — 100.
const STREAMS: usize = 80;
const TRIES: u32 = 3;
const REDIRECTS: usize = 10;
const UNREACHABLE: Duration = Duration::from_secs(60);
/// Заголовки, по которым Gradle описывает файл.
const KEPT: [&str; 6] = [
    "etag",
    "last-modified",
    "content-type",
    "content-length",
    "content-disposition",
    "x-checksum-sha1",
];

/// Как Gradle ходит в сеть: приходит от него в начале сборки.
/// `Debug` не выведен нарочно: у прокси бывает пароль.
#[derive(Clone, Default, PartialEq, Eq, Hash)]
pub struct Route {
    /// Адрес прокси, пусто — напрямую.
    pub proxy: String,
    /// Готовый заголовок Proxy-Authorization.
    pub proxy_authorization: String,
    /// Хеш набора доверенных сертификатов.
    pub trust: String,
    pub agent: String,
}

/// Пароль репозитория. `Debug` не выведен нарочно: значение не должно попасть в журнал.
#[derive(Clone, Default, PartialEq, Eq, Hash)]
pub struct Secret {
    /// Имя заголовка, обычно `Authorization`.
    pub header: String,
    pub value: String,
    /// Слать сразу. Иначе, как у Gradle, только когда сервер попросил Basic.
    pub preemptive: bool,
}

impl Secret {
    pub fn text(&self) -> String {
        if self.value.is_empty() {
            String::new()
        } else {
            format!("{}: {}", self.header, self.value)
        }
    }
}

#[derive(Clone, Debug, PartialEq)]
pub enum Answer {
    Found(Arc<Entry>),
    Missing {
        at: u64,
    },
    /// Пусть спросит сам Gradle. Причина — для счёта, без адресов.
    Pass(&'static str),
}

/// Сколько запросов к узлу идёт по каждому из соединений.
type Loads = Arc<[AtomicUsize; CONNECTIONS]>;

/// Запрос занимает соединение, пока не получен ответ целиком.
struct Busy {
    loads: Loads,
    number: usize,
}

impl Busy {
    /// Описания маленькие, их ждёт Gradle, и они идут по первому соединению, уже открытому. Файлы — по остальным, чтобы не мешать описаниям.
    fn take(loads: &Loads, is_file: bool) -> Self {
        let load = |number: &usize| loads[*number].load(Ordering::Relaxed);
        // Из одинаково занятых берётся первое: оно скорее открыто.
        let number = if is_file {
            (1..CONNECTIONS).min_by_key(load).unwrap_or(0)
        } else if load(&0) < STREAMS {
            0
        } else {
            (0..CONNECTIONS).min_by_key(load).unwrap_or(0)
        };
        loads[number].fetch_add(1, Ordering::Relaxed);
        let loads = loads.clone();
        Self { loads, number }
    }
}

impl Drop for Busy {
    fn drop(&mut self) {
        self.loads[self.number].fetch_sub(1, Ordering::Relaxed);
    }
}

/// Файл компонента, а не описание. У метки плагина файла нет: ответ на вопрос о нём такой же короткий, как описание.
fn is_file(url: &str) -> bool {
    let name = url.rsplit('/').next().unwrap_or_default();
    let is_text = [
        ".pom", ".module", ".xml", ".sha1", ".sha256", ".sha512", ".md5", ".asc",
    ]
    .iter()
    .any(|it| name.ends_with(it));
    !is_text && !name.contains(".gradle.plugin-")
}

pub struct Client {
    pools: Mutex<HashMap<Route, Arc<Vec<reqwest::Client>>>>,
    trusts: Mutex<HashMap<String, Arc<rustls::RootCertStore>>>,
    /// Узлы, с которыми соединиться не вышло: каждый следующий запрос ждал бы того же.
    unreachable: Mutex<HashMap<(Route, String), Instant>>,
    loads: Mutex<HashMap<(Route, String), Loads>>,
    pub requests: AtomicU64,
    pub bytes: AtomicU64,
}

/// Чем кончилась одна попытка.
enum Attempt {
    Done(Answer),
    /// Сервер просит войти по Basic.
    Login,
    Again(&'static str),
    /// Соединения нет вовсе.
    Unreachable,
    Moved(String),
}

/// Что вышло из загрузки.
pub enum Fetched {
    Answer(Answer),
    /// Файл лежит по другому адресу, и его, возможно, уже скачали оттуда.
    Moved(String),
}

fn origin(url: &str) -> String {
    Url::parse(url).map_or_else(|_| String::new(), |it| it.origin().ascii_serialization())
}

impl Client {
    pub fn new() -> Self {
        Self {
            pools: Mutex::default(),
            trusts: Mutex::default(),
            unreachable: Mutex::default(),
            loads: Mutex::default(),
            requests: AtomicU64::new(0),
            bytes: AtomicU64::new(0),
        }
    }

    pub fn knows(&self, trust: &str) -> bool {
        self.trusts.lock().unwrap().contains_key(trust)
    }

    /// Запоминает доверенные сертификаты JVM. Хеш считается здесь: чужому имени набора верить нельзя.
    pub fn trust(&self, certificates: Vec<Vec<u8>>) -> String {
        let mut hash = digest::Context::new(&digest::SHA256);
        let mut roots = rustls::RootCertStore::empty();
        for certificate in certificates {
            hash.update(&(certificate.len() as u64).to_le_bytes());
            hash.update(&certificate);
            // Сертификат, который rustls не понимает, просто не поможет: такой узел спросит сам Gradle.
            let _ = roots.add(certificate.into());
        }
        let name = hex(hash.finish().as_ref());
        self.trusts
            .lock()
            .unwrap()
            .insert(name.clone(), Arc::new(roots));
        name
    }

    fn pool(&self, route: &Route) -> Result<Arc<Vec<reqwest::Client>>, &'static str> {
        if let Some(pool) = self.pools.lock().unwrap().get(route) {
            return Ok(pool.clone());
        }
        let roots = self.trusts.lock().unwrap().get(&route.trust).cloned();
        let roots = roots.ok_or("unknown certificates")?;
        let make = || {
            let provider = Arc::new(rustls::crypto::aws_lc_rs::default_provider());
            let mut tls = rustls::ClientConfig::builder_with_provider(provider)
                .with_safe_default_protocol_versions()
                .map_err(|_| "client settings")?
                .with_root_certificates(roots.clone())
                .with_no_client_auth();
            tls.alpn_protocols = vec![b"h2".to_vec(), b"http/1.1".to_vec()];
            let mut builder = reqwest::Client::builder()
                .tls_backend_preconfigured(tls)
                .no_proxy()
                .redirect(redirect::Policy::none())
                .user_agent(&route.agent)
                .connect_timeout(Duration::from_secs(30))
                .read_timeout(Duration::from_secs(30))
                .http2_initial_stream_window_size(4 << 20)
                .http2_initial_connection_window_size(32 << 20)
                .pool_max_idle_per_host(16);
            if !route.proxy.is_empty() {
                let mut proxy = reqwest::Proxy::all(&route.proxy).map_err(|_| "proxy address")?;
                if !route.proxy_authorization.is_empty() {
                    let value = HeaderValue::from_str(&route.proxy_authorization);
                    let mut value = value.map_err(|_| "proxy password")?;
                    value.set_sensitive(true);
                    proxy = proxy.custom_http_auth(value);
                }
                builder = builder.proxy(proxy);
            }
            builder.build().map_err(|_| "client settings")
        };
        let pool: Result<Vec<_>, _> = (0..CONNECTIONS).map(|_| make()).collect();
        let pool = Arc::new(pool?);
        self.pools
            .lock()
            .unwrap()
            .insert(route.clone(), pool.clone());
        Ok(pool)
    }

    /// Описание файла без самого файла.
    pub async fn describe(
        &self,
        url: &str,
        route: &Route,
        secret: &Secret,
        store: &Store,
    ) -> Answer {
        match self.ask(url, route, secret, store, "", None, true).await {
            Fetched::Answer(answer) => answer,
            Fetched::Moved(_) => Answer::Pass("redirect"),
        }
    }

    /// Качает файл в хранилище. С `known` спрашивает, не изменился ли он. Без `follow` о переадресации только сообщает.
    #[allow(clippy::too_many_arguments)]
    pub async fn fetch(
        &self,
        url: &str,
        route: &Route,
        secret: &Secret,
        store: &Store,
        key: &str,
        known: Option<&Entry>,
        follow: bool,
    ) -> Fetched {
        self.ask(url, route, secret, store, key, known, follow)
            .await
    }

    /// Без имени записи `key` файл не нужен, и запрос идёт как HEAD.
    #[allow(clippy::too_many_arguments)]
    async fn ask(
        &self,
        url: &str,
        route: &Route,
        secret: &Secret,
        store: &Store,
        key: &str,
        known: Option<&Entry>,
        follow: bool,
    ) -> Fetched {
        let pass = |reason| Fetched::Answer(Answer::Pass(reason));
        let pool = match self.pool(route) {
            Ok(pool) => pool,
            Err(reason) => return pass(reason),
        };
        let place = (route.clone(), origin(url));
        if let Some(at) = self.unreachable.lock().unwrap().get(&place)
            && at.elapsed() < UNREACHABLE
        {
            return pass("no connection");
        }
        let loads = {
            let mut loads = self.loads.lock().unwrap();
            loads.entry(place.clone()).or_default().clone()
        };
        let mut with_secret = secret.preemptive && !secret.value.is_empty();
        let mut attempt = 1;
        loop {
            let busy = Busy::take(&loads, is_file(url));
            let client = &pool[busy.number];
            let used = with_secret.then_some(secret);
            match self
                .once(client, url, used, store, key, known, follow)
                .await
            {
                Attempt::Done(answer) => return Fetched::Answer(answer),
                Attempt::Moved(url) => return Fetched::Moved(url),
                Attempt::Login if !with_secret && !secret.value.is_empty() => with_secret = true,
                Attempt::Login => return pass("login refused"),
                Attempt::Unreachable if attempt >= TRIES => {
                    self.unreachable
                        .lock()
                        .unwrap()
                        .insert(place, Instant::now());
                    return pass("no connection");
                }
                Attempt::Again(reason) if attempt >= TRIES => return pass(reason),
                Attempt::Again(_) | Attempt::Unreachable => {
                    tokio::time::sleep(Duration::from_millis(100 << attempt)).await;
                    attempt += 1;
                }
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    async fn once(
        &self,
        client: &reqwest::Client,
        url: &str,
        secret: Option<&Secret>,
        store: &Store,
        key: &str,
        known: Option<&Entry>,
        follow: bool,
    ) -> Attempt {
        let Ok(mut target) = Url::parse(url) else {
            return Attempt::Done(Answer::Pass("address"));
        };
        let start = target.origin();
        let mut redirects = 0;
        let response = loop {
            let method = if key.is_empty() {
                Method::HEAD
            } else {
                Method::GET
            };
            let mut request = client
                .request(method, target.clone())
                .header(ACCEPT_ENCODING, "identity");
            // Пароль — только тому узлу, для которого он задан.
            if let Some(secret) = secret
                && target.origin() == start
            {
                let name = HeaderName::from_bytes(secret.header.as_bytes());
                let value = HeaderValue::from_str(&secret.value);
                let (Ok(name), Ok(mut value)) = (name, value) else {
                    return Attempt::Done(Answer::Pass("password characters"));
                };
                value.set_sensitive(true);
                request = request.header(name, value);
            }
            if let Some(known) = known {
                if let Some(tag) = known.headers.get("etag") {
                    request = request.header(IF_NONE_MATCH, tag);
                } else if let Some(date) = known.headers.get("last-modified") {
                    request = request.header(IF_MODIFIED_SINCE, date);
                }
            }
            self.requests.fetch_add(1, Ordering::Relaxed);
            let response = match request.send().await {
                Ok(response) => response,
                Err(error) if error.is_connect() => return Attempt::Unreachable,
                Err(_) => return Attempt::Again("connection"),
            };
            if !matches!(response.status().as_u16(), 301 | 302 | 303 | 307 | 308) {
                break response;
            }
            let next = response
                .headers()
                .get(LOCATION)
                .and_then(|it| target.join(it.to_str().ok()?).ok());
            redirects += 1;
            match next {
                // С https на http Gradle не идёт. Пусть он сам об этом и скажет.
                Some(next)
                    if redirects <= REDIRECTS
                        && (next.scheme() == "https" || target.scheme() == "http") =>
                {
                    if !follow {
                        return Attempt::Moved(next.into());
                    }
                    target = next;
                }
                _ => return Attempt::Done(Answer::Pass("redirect")),
            }
        };
        let status = response.status();
        if status == StatusCode::NOT_MODIFIED
            && let Some(known) = known
        {
            let entry = Entry {
                confirmed: now(),
                ..known.clone()
            };
            // Не записалось — в следующий раз будет ещё один вопрос, и только.
            let _ = store.describe(key, &entry);
            return Attempt::Done(Answer::Found(Arc::new(entry)));
        }
        if status == StatusCode::NOT_FOUND {
            return Attempt::Done(Answer::Missing { at: now() });
        }
        if status == StatusCode::UNAUTHORIZED {
            let asks_basic = response
                .headers()
                .get_all(WWW_AUTHENTICATE)
                .iter()
                .filter_map(|it| it.to_str().ok())
                .any(|it| it.to_ascii_lowercase().starts_with("basic"));
            return if asks_basic {
                Attempt::Login
            } else {
                Attempt::Done(Answer::Pass("login"))
            };
        }
        if status.is_server_error() || status == StatusCode::TOO_MANY_REQUESTS {
            return Attempt::Again("server error");
        }
        if status != StatusCode::OK || response.headers().contains_key(CONTENT_ENCODING) {
            return Attempt::Done(Answer::Pass("status"));
        }
        self.receive(response, store, key).await
    }

    async fn receive(&self, mut response: reqwest::Response, store: &Store, key: &str) -> Attempt {
        let headers = response.headers();
        let kept = KEPT.iter().filter_map(|name| {
            let value = headers.get(*name)?.to_str().ok()?;
            Some(((*name).to_string(), value.to_string()))
        });
        let mut entry = Entry {
            headers: kept.collect(),
            name: response
                .url()
                .path()
                .rsplit('/')
                .next()
                .unwrap_or_default()
                .to_string(),
            ..Entry::default()
        };
        if key.is_empty() {
            return Attempt::Done(Answer::Found(Arc::new(entry)));
        }
        let promised = response.content_length();
        let temporary = store.temporary();
        let result = async {
            let mut file = std::fs::File::create(&temporary).map_err(|_| "disk")?;
            let mut sha256 = digest::Context::new(&digest::SHA256);
            let mut sha1 = digest::Context::new(&digest::SHA1_FOR_LEGACY_USE_ONLY);
            loop {
                match response.chunk().await {
                    Ok(Some(chunk)) => {
                        sha256.update(&chunk);
                        sha1.update(&chunk);
                        entry.size += chunk.len() as u64;
                        self.bytes.fetch_add(chunk.len() as u64, Ordering::Relaxed);
                        file.write_all(&chunk).map_err(|_| "disk")?;
                    }
                    Ok(None) => break,
                    Err(_) => return Err("connection"),
                }
            }
            if promised.is_some_and(|it| it != entry.size) {
                return Err("short answer");
            }
            entry.sha1 = hex(sha1.finish().as_ref());
            // Сервер сам назвал сумму, значит, файл обязан ей отвечать. Gradle этого не проверяет.
            if let Some(expected) = entry.headers.get("x-checksum-sha1")
                && !expected.eq_ignore_ascii_case(&entry.sha1)
            {
                return Err("checksum");
            }
            entry.file = hex(sha256.finish().as_ref());
            entry.confirmed = now();
            store.save(key, &entry, &temporary).map_err(|_| "disk")
        };
        match result.await {
            Ok(()) => Attempt::Done(Answer::Found(Arc::new(entry))),
            Err(reason) => {
                let _ = std::fs::remove_file(&temporary);
                Attempt::Again(reason)
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn new_connection_is_opened_only_when_the_known_one_is_busy() {
        let loads = Loads::default();
        let first = Busy::take(&loads, false);
        let file = Busy::take(&loads, true);
        assert_eq!((first.number, file.number), (0, 1));
        assert_eq!(Busy::take(&loads, true).number, 2);
        drop(file);
        assert_eq!(Busy::take(&loads, true).number, 1);
        let many: Vec<_> = (1..STREAMS).map(|_| Busy::take(&loads, false)).collect();
        assert!(many.iter().all(|it| it.number == 0));
        assert_eq!(Busy::take(&loads, false).number, 1);
    }

    #[test]
    fn marker_of_a_plugin_has_no_file() {
        assert!(is_file("https://h/g/a/1.0/a-1.0.jar"));
        assert!(!is_file("https://h/g/a/1.0/a-1.0.pom"));
        assert!(!is_file(
            "https://h/x/x.gradle.plugin/1/x.gradle.plugin-1.jar"
        ));
    }
}
