//! Разговор с Gradle и общий для всех сборок учёт загрузок.
//!
//! Кадр в обе стороны: число полей (4 байта, little-endian), затем у каждого поля длина и байты.
//! В полях бывают пароли, поэтому ни поля, ни адреса в журнал не попадают.

use super::fault;
#[cfg(feature = "faults")]
use super::fault::is;
use super::http::{Answer, Client, Fetched, Route, Secret};
use super::store::{Entry, Store, now};
use super::walk::{Question, Root, Walk};
use aws_lc_rs::digest;
use std::collections::{BTreeMap, HashMap, HashSet};
use std::io::{self, Read, Write};
use std::path::PathBuf;
use std::pin::Pin;
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex, Weak};
use std::time::Duration;
use tokio::sync::OnceCell;

const MAX_FIELDS: u32 = 1 << 16;
const MAX_FIELD: u32 = 1 << 20;
/// Столько выпущенная версия считается неизменной без вопроса. У Gradle это срок и для меняющихся модулей.
const FRESH: u64 = 24 * 3600 * 1000;

/// Сколько ждать файл по адресу, на который отослал репозиторий, прежде чем пойти туда самому.
const MOVED: Duration = Duration::from_secs(60);

/// Одна загрузка. Кто пришёл, пока она идёт, ждёт её же.
#[derive(Default)]
struct Flight {
    answer: OnceCell<Answer>,
    /// Начата по догадке, и Gradle за ней ещё не пришёл.
    guessed: AtomicBool,
}

#[derive(Default)]
struct Counters {
    asked: AtomicU64,
    /// Ответы без обращения к сети в этот момент.
    ready: AtomicU64,
    guessed: AtomicU64,
    guessed_used: AtomicU64,
}

/// Одна сборка Gradle: у неё бывает много соединений.
pub struct Session {
    id: String,
    /// Ответ репозитория новее начала сборки не хуже полученного ею самой.
    started: u64,
    trust: String,
    agent: String,
    pub walk: Walk,
    trail: Mutex<Trail>,
}

/// Что сборка спросила из меняющегося: снимки версий и списки версий. Их Gradle перепроверяет каждый раз, по одному.
#[derive(Default)]
struct Trail {
    asked: Vec<String>,
    /// Уже перепроверяется.
    expected: HashSet<String>,
}

/// Сколько прошлых сборок помнить и сколько адресов у каждой.
const TRAILS: usize = 32;
const TRAIL: usize = 4096;

pub struct Service {
    store: Store,
    client: Client,
    runtime: tokio::runtime::Runtime,
    flights: Mutex<HashMap<String, Arc<Flight>>>,
    sessions: Mutex<HashMap<String, Weak<Session>>>,
    /// Файлы, содержимое которых этот демон уже сверил с именем.
    checked: Mutex<HashSet<String>>,
    counters: Counters,
    passes: Mutex<BTreeMap<String, u64>>,
    /// Сколько прямых запросов Gradle прямо сейчас ждут сеть: фоновые файлы уступают им канал.
    pub urgent: AtomicUsize,
    /// Меняющиеся файлы прошлых сборок, последняя — в конце.
    trails: Mutex<Vec<(String, Vec<String>)>>,
    trails_file: PathBuf,
}

/// Выпущенная версия: `…/имя/версия/имя-версия….расширение`. Такие файлы не меняются.
pub fn is_released(url: &str) -> bool {
    let path = url.split(['?', '#']).next().unwrap_or_default();
    let mut parts = path.rsplit('/');
    let (Some(file), Some(version), Some(name)) = (parts.next(), parts.next(), parts.next()) else {
        return false;
    };
    !version.contains("SNAPSHOT")
        && !url.contains('?')
        && file
            .strip_prefix(name)
            .and_then(|it| it.strip_prefix('-'))
            .is_some_and(|it| it.starts_with(version))
}

/// Файл метки плагина: `…/x.gradle.plugin-1.0`.
fn is_marker(url: &str) -> bool {
    let name = url.rsplit('/').next().unwrap_or_default();
    name.contains(".gradle.plugin-") && !url.contains('?')
}

impl Service {
    pub fn new(root: PathBuf) -> io::Result<Self> {
        let trails_file = root.join("trails.json");
        let trails = std::fs::read(&trails_file).unwrap_or_default();
        let store = Store::open(root)?;
        Ok(Self {
            // Испорченный список стоит только догадок.
            trails: Mutex::new(serde_json::from_slice(&trails).unwrap_or_default()),
            trails_file,
            store,
            client: Client::new(),
            runtime: tokio::runtime::Builder::new_multi_thread()
                .worker_threads(4)
                .thread_name("maven")
                .enable_all()
                .build()?,
            flights: Mutex::default(),
            sessions: Mutex::default(),
            checked: Mutex::default(),
            counters: Counters::default(),
            passes: Mutex::default(),
            urgent: AtomicUsize::new(0),
        })
    }

    pub fn sweep(&self) {
        self.store.sweep();
    }

    /// Обслуживает соединение, пока Gradle его не закроет.
    pub fn serve(self: &Arc<Self>, stream: &mut (impl Read + Write)) -> io::Result<()> {
        let mut session: Option<Arc<Session>> = None;
        let mut questions = Vec::new();
        while let Some(fields) = read(stream)? {
            let reply = self.reply(&fields, &mut session, &mut questions);
            write(stream, &reply)?;
        }
        if let Some(session) = session {
            let asked = session.trail.lock().unwrap().asked.clone();
            self.keep(&session.id, asked);
        }
        self.forget();
        Ok(())
    }

    fn reply(
        self: &Arc<Self>,
        fields: &[Vec<u8>],
        session: &mut Option<Arc<Session>>,
        questions: &mut Vec<Question>,
    ) -> Vec<String> {
        let text = |index: usize| -> String {
            let field = fields.get(index).map(Vec::as_slice);
            String::from_utf8_lossy(field.unwrap_or_default()).into_owned()
        };
        match text(0).as_str() {
            "hello" => {
                let known = self.client.knows(&text(2));
                let mut sessions = self.sessions.lock().unwrap();
                let found = sessions.get(&text(1)).and_then(Weak::upgrade);
                *session = Some(found.unwrap_or_else(|| {
                    let new = Arc::new(Session {
                        id: text(1),
                        started: now(),
                        trust: text(2),
                        agent: text(3),
                        walk: Walk::default(),
                        trail: Mutex::default(),
                    });
                    sessions.insert(text(1), Arc::downgrade(&new));
                    new
                }));
                vec![if known { "ok" } else { "trust" }.into()]
            }
            "trust" => {
                self.client.trust(fields[1..].to_vec());
                vec!["ok".into()]
            }
            // Запрос, который Gradle сделал сам, не спросив демон.
            "note" => {
                self.pass(&text(1));
                vec!["ok".into()]
            }
            "plan" => {
                let Some(session) = session else {
                    return vec!["pass".into(), "no session".into()];
                };
                let fields: Vec<_> = (1..fields.len()).map(text).collect();
                self.plan(session, &fields);
                vec!["ok".into()]
            }
            // Подмена приносит решения фильтров о прошлых именах и ждёт следующих.
            "filter" => {
                let Some(session) = session else {
                    return vec!["idle".into()];
                };
                for (index, question) in questions.drain(..).enumerate() {
                    if index + 1 < fields.len() {
                        question.answer(&text(index + 1));
                    }
                }
                let next = self.questions(session);
                *questions = self.runtime.handle().clone().block_on(next);
                if questions.is_empty() {
                    return vec!["idle".into()];
                }
                let names = questions.iter().flat_map(Question::fields);
                std::iter::once("ask".to_string()).chain(names).collect()
            }
            "get" | "head" => {
                let Some(session) = session else {
                    return vec!["pass".into(), "no session".into()];
                };
                let root = Root {
                    base: String::new(),
                    proxy: text(3),
                    proxy_authorization: text(4),
                    secret: Arc::new(Secret {
                        header: text(5),
                        value: text(6),
                        preemptive: text(7) == "1",
                    }),
                };
                let head = text(0) == "head";
                self.answer(session, &text(1), text(2) == "1", root, head)
            }
            "status" => vec![format!("{:#}", self.status())],
            _ => vec!["pass".into(), "unknown request".into()],
        }
    }

    fn answer(
        self: &Arc<Self>,
        session: &Arc<Session>,
        url: &str,
        revalidate: bool,
        root: Root,
        head: bool,
    ) -> Vec<String> {
        self.counters.asked.fetch_add(1, Ordering::Relaxed);
        if !is_released(url) && !url.contains('?') {
            self.follow(session, url);
        }
        // За описанием метки плагина Gradle сразу спрашивает и её файл, в том же репозитории.
        if !head && let Some(start) = url.strip_suffix(".pom").filter(|it| is_marker(it)) {
            self.guess_small(session, format!("{start}.jar"), &root);
        }
        let handle = self.runtime.handle().clone();
        let key = Store::key(url, &root.secret.text());
        let in_flight = self.flights.lock().unwrap().contains_key(&key);
        let answer = if head && !in_flight && self.store.find(&key).is_none() {
            // Качать файл ради его описания незачем. Дальше Gradle спросит его сумму, чтобы найти такой же у себя.
            self.guess(session, format!("{url}.sha1"), &root);
            let route = Self::route(session, &root);
            handle.block_on(self.client.describe(url, &route, &root.secret, &self.store))
        } else {
            handle.block_on(self.get(session, url, &root, revalidate, false))
        };
        let answer = self.spoil(session, url, &root, answer);
        if !head {
            self.walk_asked(session, url, &answer);
        }
        match answer {
            Answer::Missing { .. } => vec!["missing".into()],
            Answer::Pass(reason) => {
                self.pass(reason);
                vec!["pass".into(), reason.into()]
            }
            Answer::Found(entry) => {
                let file = if entry.file.is_empty() {
                    String::new()
                } else {
                    self.store.file(&entry).to_string_lossy().into_owned()
                };
                let header = |name: &str| entry.headers.get(name).cloned().unwrap_or_default();
                vec![
                    "found".into(),
                    file,
                    header("last-modified"),
                    header("content-type"),
                    header("etag"),
                    header("content-length"),
                    header("content-disposition"),
                    // Описание Gradle просит, чтобы найти такой же файл у себя, и без суммы пошёл бы за `.sha1`.
                    if head && !entry.sha1.is_empty() {
                        entry.sha1.clone()
                    } else {
                        header("x-checksum-sha1")
                    },
                    entry.name.clone(),
                ]
            }
        }
    }

    /// Сборка спросила меняющийся файл. Если прошлая спрашивала его вместе с другими, все они перепроверяются сразу,
    /// но только там, куда их пустили бы репозитории и фильтры этой сборки.
    fn follow(self: &Arc<Self>, session: &Arc<Session>, url: &str) {
        let asked: HashSet<String> = {
            let mut trail = session.trail.lock().unwrap();
            if trail.asked.len() < TRAIL {
                trail.asked.push(url.to_string());
            }
            if !trail.expected.insert(url.to_string()) {
                return;
            }
            let trails = self.trails.lock().unwrap();
            let mut trails = trails.iter().rev().map(|it| &it.1);
            let same = trails.find(|it| it.iter().any(|it| it == url));
            same.into_iter().flatten().cloned().collect()
        };
        let asked = Arc::new(asked);
        for url in asked.iter() {
            if session.trail.lock().unwrap().expected.contains(url) {
                continue;
            }
            let (service, session) = (self.clone(), session.clone());
            let (url, asked) = (url.clone(), asked.clone());
            self.spawn(async move {
                let Some(root) = service.allowed(&session, &url, &asked).await else {
                    return;
                };
                // Чего в хранилище нет, то Gradle спрашивал без самого файла.
                let key = Store::key(&url, &root.secret.text());
                if service.store.find(&key).is_some()
                    && session.trail.lock().unwrap().expected.insert(url.clone())
                {
                    service.guess_again(&session, url, &root);
                }
            });
        }
    }

    fn keep(&self, build: &str, mut asked: Vec<String>) {
        asked.sort();
        asked.dedup();
        if asked.is_empty() {
            return;
        }
        let text = {
            let mut trails = self.trails.lock().unwrap();
            trails.retain(|it| it.0 != build && it.1 != asked);
            trails.push((build.to_string(), asked));
            let extra = trails.len().saturating_sub(TRAILS);
            trails.drain(..extra);
            serde_json::to_vec(&*trails).unwrap_or_default()
        };
        let temporary = self.store.temporary();
        let _ = std::fs::write(&temporary, text)
            .and_then(|()| std::fs::rename(&temporary, &self.trails_file));
    }

    #[cfg(not(feature = "faults"))]
    fn spoil(&self, _: &Session, _: &str, _: &Root, answer: Answer) -> Answer {
        answer
    }

    /// Портит ответ одной из нарочных ошибок.
    #[cfg(feature = "faults")]
    fn spoil(&self, session: &Session, url: &str, root: &Root, answer: Answer) -> Answer {
        let missing = Answer::Missing { at: now() };
        let again = |url: &str| {
            let answer = self.get(session, url, root, false, false);
            self.runtime.block_on(answer)
        };
        let changed = |entry: &Entry, change: &dyn Fn(&mut Vec<u8>)| {
            let Some(mut bytes) = self.read(entry) else {
                return Answer::Found(Arc::new(entry.clone()));
            };
            change(&mut bytes);
            let mut entry = entry.clone();
            entry.size = bytes.len() as u64;
            entry.file = super::store::hex(digest::digest(&digest::SHA256, &bytes).as_ref());
            let temporary = self.store.temporary();
            let _ = std::fs::write(&temporary, bytes);
            let _ = self.store.save(&"f".repeat(64), &entry, &temporary);
            Answer::Found(Arc::new(entry))
        };
        let is_jar = url.ends_with(".jar");
        match &answer {
            // Описание одного модуля из четырёх «не найдено».
            Answer::Found(_)
                if is("missing") && url.ends_with(".pom") && url.len().is_multiple_of(4) =>
            {
                missing
            }
            Answer::Found(_) if is("no-module") && url.ends_with(".module") => missing,
            Answer::Pass("server error") if is("server-error") => missing,
            // Порядок репозиториев забыт: отвечает любой.
            Answer::Missing { .. } if is("order") => {
                let hosts = ["https://open.lab/", "https://second.lab/"];
                let path = url.splitn(4, '/').nth(3).unwrap_or_default();
                let others = hosts.iter().map(|it| again(&format!("{it}{path}")));
                let mut found = others.filter(|it| matches!(it, Answer::Found(_)));
                found.next().unwrap_or(answer)
            }
            Answer::Found(entry) if is("truncated") && is_jar => changed(entry, &|it| {
                it.pop();
            }),
            Answer::Found(entry) if is("flipped") && is_jar => changed(entry, &|it| {
                if let Some(last) = it.last_mut() {
                    *last ^= 1;
                }
            }),
            Answer::Found(_) if is("classifier") && url.ends_with("-extra.jar") => {
                again(&url.replace("-extra.jar", ".jar"))
            }
            // Список версий без последней.
            Answer::Found(entry) if is("versions") && url.ends_with("maven-metadata.xml") => {
                changed(entry, &|it| {
                    let text = String::from_utf8_lossy(it).into_owned();
                    if let (Some(start), Some(end)) =
                        (text.rfind("<version>"), text.rfind("</version>"))
                    {
                        *it = format!("{}{}", &text[..start], &text[end + 10..]).into_bytes();
                    }
                })
            }
            // Описание соседней версии.
            Answer::Found(entry) if is("version") && url.ends_with(".pom") => {
                changed(entry, &|it| {
                    let text =
                        String::from_utf8_lossy(it).replace("<version>1.0<", "<version>2.0<");
                    *it = text.into_bytes();
                })
            }
            _ => answer,
        }
    }

    fn route(session: &Session, root: &Root) -> Route {
        Route {
            proxy: root.proxy.clone(),
            proxy_authorization: root.proxy_authorization.clone(),
            trust: session.trust.clone(),
            agent: session.agent.clone(),
        }
    }

    fn pass(&self, reason: &str) {
        *self
            .passes
            .lock()
            .unwrap()
            .entry(reason.into())
            .or_default() += 1;
    }

    /// Ответ репозитория: готовый, если он не старше, чем вправе ожидать сборка, иначе новый.
    pub async fn get(
        &self,
        session: &Session,
        url: &str,
        root: &Root,
        revalidate: bool,
        guess: bool,
    ) -> Answer {
        #[cfg(feature = "faults")]
        let begun = std::time::Instant::now();
        let key = Store::key(url, &root.secret.text());
        let released = is_released(url);
        // Просьба перепроверить снимает только доверие к давности: ответ, полученный этой же сборкой, уже перепроверен.
        // Меняющиеся файлы по такой просьбе спрашиваются всегда.
        let is_fresh = |answer: &Answer| match answer {
            Answer::Found(_) if fault::is("stale") => true,
            _ if revalidate && !released => false,
            Answer::Missing { .. } if fault::is("kept-missing") => true,
            Answer::Found(entry) if revalidate => entry.confirmed >= session.started,
            Answer::Found(entry) => {
                entry.confirmed >= session.started
                    || (released && now().saturating_sub(entry.confirmed) < FRESH)
            }
            Answer::Missing { at } => *at >= session.started,
            Answer::Pass(_) => false,
        };
        // Ответ на заранее заданный вопрос получен этой сборкой и ещё никем не взят: он и есть перепроверка.
        let is_answered = |flight: &Flight| {
            let is_new = match flight.answer.get() {
                None => return true,
                Some(Answer::Found(entry)) => entry.confirmed >= session.started,
                Some(Answer::Missing { at }) => *at >= session.started,
                Some(Answer::Pass(_)) => false,
            };
            is_new && flight.guessed.load(Ordering::Relaxed)
        };
        let flight = {
            let mut flights = self.flights.lock().unwrap();
            match flights.get(&key) {
                Some(flight)
                    if is_answered(flight) || flight.answer.get().is_some_and(is_fresh) =>
                {
                    flight.clone()
                }
                _ => {
                    let flight = Arc::new(Flight::default());
                    if guess {
                        flight.guessed.store(true, Ordering::Relaxed);
                        self.counters.guessed.fetch_add(1, Ordering::Relaxed);
                    }
                    flights.insert(key.clone(), flight.clone());
                    flight
                }
            }
        };
        if !guess {
            if flight.guessed.swap(false, Ordering::Relaxed) {
                self.counters.guessed_used.fetch_add(1, Ordering::Relaxed);
            }
            if flight.answer.initialized() {
                self.counters.ready.fetch_add(1, Ordering::Relaxed);
            }
        }
        let load = async {
            let mut known = self.store.find(&key);
            if known.as_ref().is_some_and(|it| !self.is_whole(it)) {
                known = None;
            }
            if let Some(entry) = &known
                && is_fresh(&Answer::Found(Arc::new(entry.clone())))
            {
                return Answer::Found(Arc::new(entry.clone()));
            }
            let route = Self::route(session, root);
            let load = |follow| {
                let (store, known) = (&self.store, known.as_ref());
                self.client
                    .fetch(url, &route, &root.secret, store, &key, known, follow)
            };
            let answer = match load(false).await {
                Fetched::Answer(answer) => answer,
                Fetched::Moved(next) => {
                    let moved = self.moved(session, url, &next, root, revalidate);
                    match tokio::time::timeout(MOVED, moved).await {
                        Ok(answer) => {
                            if let Answer::Found(entry) = &answer {
                                let _ = self.store.describe(&key, entry);
                            }
                            answer
                        }
                        Err(_) => match load(true).await {
                            Fetched::Answer(answer) => answer,
                            Fetched::Moved(_) => Answer::Pass("redirect"),
                        },
                    }
                }
            };
            if let Answer::Found(entry) = &answer {
                self.checked.lock().unwrap().insert(entry.file.clone());
            }
            answer
        };
        let is_urgent = !guess && !flight.answer.initialized();
        if is_urgent {
            self.urgent.fetch_add(1, Ordering::Relaxed);
        }
        let answer = flight.answer.get_or_init(|| load).await.clone();
        if is_urgent {
            self.urgent.fetch_sub(1, Ordering::Relaxed);
        }
        #[cfg(feature = "faults")]
        fault::note(guess, begun, url, &answer);
        answer
    }

    /// Файл по адресу, на который отослал репозиторий: портал плагинов и Maven Central отдают одно и то же, и качать это дважды незачем.
    /// Если адреса отсылают друг к другу, эти ожидания замкнулись бы, поэтому у вызывающего есть предел времени.
    fn moved<'a>(
        &'a self,
        session: &'a Session,
        url: &str,
        next: &'a str,
        root: &Root,
        revalidate: bool,
    ) -> Pin<Box<dyn Future<Output = Answer> + Send + 'a>> {
        let mut root = root.clone();
        let origin = |url: &str| url.split('/').take(3).collect::<Vec<_>>().join("/");
        // Пароль — только тому узлу, для которого он задан.
        if origin(url) != origin(next) {
            root.secret = Arc::default();
        }
        Box::pin(async move { self.get(session, next, &root, revalidate, true).await })
    }

    pub fn read(&self, entry: &Entry) -> Option<Vec<u8>> {
        // У ответа на HEAD файла нет.
        if entry.file.is_empty() {
            return None;
        }
        std::fs::read(self.store.file(entry)).ok()
    }

    /// Файл прошлого демона сверяется с именем один раз: после сбоя питания он мог остаться испорченным.
    fn is_whole(&self, entry: &Entry) -> bool {
        if self.checked.lock().unwrap().contains(&entry.file) {
            return true;
        }
        let hash = || -> io::Result<String> {
            let mut file = std::fs::File::open(self.store.file(entry))?;
            let mut hash = digest::Context::new(&digest::SHA256);
            let mut buffer = vec![0; 256 << 10];
            loop {
                match file.read(&mut buffer)? {
                    0 => return Ok(super::store::hex(hash.finish().as_ref())),
                    length => hash.update(&buffer[..length]),
                }
            }
        };
        let whole = hash().is_ok_and(|it| it == entry.file);
        if whole {
            self.checked.lock().unwrap().insert(entry.file.clone());
        }
        whole
    }

    pub fn spawn(&self, work: impl Future<Output = ()> + Send + 'static) {
        self.runtime.spawn(work);
    }

    /// Когда сборок не осталось, ответы в памяти не нужны: файлы лежат на диске, а «нет» устарело.
    fn forget(&self) {
        if fault::is("kept-missing") {
            return;
        }
        let mut sessions = self.sessions.lock().unwrap();
        sessions.retain(|_, it| it.strong_count() > 0);
        if sessions.is_empty() {
            self.flights
                .lock()
                .unwrap()
                .retain(|_, it| !it.answer.initialized());
        }
    }

    fn status(&self) -> serde_json::Value {
        let load = |it: &AtomicU64| it.load(Ordering::Relaxed);
        serde_json::json!({
            "asked": load(&self.counters.asked),
            "ready": load(&self.counters.ready),
            "guessed": load(&self.counters.guessed),
            "guessedUsed": load(&self.counters.guessed_used),
            "requests": load(&self.client.requests),
            "bytes": load(&self.client.bytes),
            "leftToGradle": *self.passes.lock().unwrap(),
        })
    }
}

/// Счётчики с другой стороны соединения.
pub fn status(stream: &mut (impl Read + Write)) -> io::Result<String> {
    write(stream, &["status".into()])?;
    let answer = read(stream)?.unwrap_or_default();
    Ok(String::from_utf8_lossy(&answer.concat()).into_owned())
}

fn read(stream: &mut impl Read) -> io::Result<Option<Vec<Vec<u8>>>> {
    let mut word = [0; 4];
    match stream.read_exact(&mut word) {
        Err(error) if error.kind() == io::ErrorKind::UnexpectedEof => return Ok(None),
        result => result?,
    }
    let large = || io::Error::new(io::ErrorKind::InvalidData, "the request is too large");
    let count = u32::from_le_bytes(word);
    if count == 0 || count > MAX_FIELDS {
        return Err(large());
    }
    let mut fields = Vec::new();
    for _ in 0..count {
        stream.read_exact(&mut word)?;
        let length = u32::from_le_bytes(word);
        if length > MAX_FIELD {
            return Err(large());
        }
        let mut field = vec![0; length as usize];
        stream.read_exact(&mut field)?;
        fields.push(field);
    }
    Ok(Some(fields))
}

fn write(stream: &mut impl Write, fields: &[String]) -> io::Result<()> {
    let word = |length: usize| u32::try_from(length).unwrap_or(u32::MAX).to_le_bytes();
    let mut frame = word(fields.len()).to_vec();
    for field in fields {
        frame.extend(word(field.len()));
        frame.extend(field.as_bytes());
    }
    stream.write_all(&frame)?;
    stream.flush()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_files_of_a_released_version_are_released() {
        for url in [
            "https://h/m2/g/a/1.0/a-1.0.jar",
            "https://h/m2/g/a/1.0/a-1.0-sources.jar.sha1",
        ] {
            assert!(is_released(url), "{url}");
        }
        for url in [
            "https://h/m2/g/a/maven-metadata.xml",
            "https://h/m2/g/a/1.0-SNAPSHOT/a-1.0-20260101.000000-1.jar",
            "https://h/m2/g/a/1.0/",
            "https://h/m2/g/a/1.0/a-1.0.jar?token=x",
            "https://h/latest/tool.zip",
        ] {
            assert!(!is_released(url), "{url}");
        }
    }

    #[test]
    fn frames_survive_the_round_trip() {
        let mut bytes = Vec::new();
        write(&mut bytes, &["found".into(), String::new(), "я".into()]).unwrap();
        let fields = read(&mut bytes.as_slice()).unwrap().unwrap();
        assert_eq!(fields, [b"found".to_vec(), vec![], "я".into()]);
        assert!(read(&mut [].as_slice()).unwrap().is_none());
        assert!(read(&mut [255; 4].as_slice()).is_err());
    }
}
