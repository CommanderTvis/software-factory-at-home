//! Догадки: что Gradle спросит дальше.
//!
//! Gradle узнаёт следующий POM, только прочитав предыдущий, и пустой кэш стоит ему сотен обменов подряд.
//! Здесь та же цепочка проходится сразу, как только Gradle назвал её начало.
//!
//! Имя модуля уходит только туда, куда его отправил бы сам Gradle. Репозитории конфигурации, их порядок и фильтры
//! присылает подмена в Gradle, когда Gradle их запер, и о каждом имени решают сами фильтры Gradle. Следующий репозиторий
//! узнаёт имя, только если предыдущие ответили «нет». Чего подмена не прислала, о том демон и не догадывается.

use super::fault;
use super::http::{Answer, Secret};
use super::metadata::{
    Component, Effective, Module, Next, Pom, Published, is_newer, last_snapshot,
};
use super::service::{Service, Session};
use super::store::Entry;
use std::collections::{HashMap, HashSet, VecDeque};
use std::path::Path;
use std::pin::Pin;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex, OnceLock};
use std::time::Duration;
use tokio::sync::{Notify, OnceCell, Semaphore, oneshot};

const DESCRIPTIONS: usize = 96;
const ARTIFACTS: usize = 8;
/// Предел догадок на одну сборку.
const MAX_GUESSES: usize = 20_000;
const MAX_PARENTS: usize = 16;
/// Сколько ждать решения фильтров. Без него имя никуда не уходит.
const VERDICT: Duration = Duration::from_secs(10);
/// Сколько подмена ждёт новых имён, прежде чем отпустить соединение.
const QUIET: Duration = Duration::from_secs(20);
/// Сколько имён спрашивать за раз.
const QUESTIONS: usize = 1000;
/// Сколько ждать, пока волна описаний выявит более новые версии, прежде чем качать сам файл.
const SETTLE: Duration = Duration::from_millis(250);
const SETTLE_STEP: Duration = Duration::from_millis(25);

type BomCache = OnceCell<Option<Arc<HashMap<Module, String>>>>;

struct InFlight<'a>(&'a AtomicUsize);

impl<'a> InFlight<'a> {
    fn new(counter: &'a AtomicUsize) -> Self {
        counter.fetch_add(1, Ordering::Relaxed);
        Self(counter)
    }
}

impl Drop for InFlight<'_> {
    fn drop(&mut self) {
        self.0.fetch_sub(1, Ordering::Relaxed);
    }
}

#[derive(Clone, PartialEq)]
pub struct Root {
    /// Адрес репозитория со слешем в конце.
    pub base: String,
    pub proxy: String,
    pub proxy_authorization: String,
    pub secret: Arc<Secret>,
}

/// Чем отвечает репозиторий.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Kind {
    Web,
    /// Папка на этой машине.
    Local,
    /// Спросить его демон не умеет, поэтому и дальше него имени не пускает: вдруг оно нашлось бы здесь.
    Wall,
}

#[derive(Clone, PartialEq)]
struct Source {
    kind: Kind,
    root: Root,
}

/// Репозитории конфигурации в том порядке, в котором их спрашивает Gradle.
#[derive(Clone)]
struct Set {
    sources: Vec<Source>,
    /// Есть ли среди них репозитории с фильтром.
    is_filtered: bool,
}

/// Номера наборов, к которым может относиться описание. Обычно он один. Если неизвестно, какой именно,
/// имя уходит только туда, куда его послал бы каждый из них.
type Group = Arc<[usize]>;

/// Вопрос к фильтрам Gradle: куда пускают это имя.
pub struct Question {
    set: usize,
    component: Component,
    answer: oneshot::Sender<Vec<bool>>,
}

impl Question {
    pub fn fields(&self) -> [String; 4] {
        let Component { module, version } = &self.component;
        let number = self.set.to_string();
        [
            number,
            module.group.clone(),
            module.name.clone(),
            version.clone(),
        ]
    }

    /// По знаку на репозиторий: `1` — пускают.
    pub fn answer(self, verdict: &str) {
        let _ = self
            .answer
            .send(verdict.bytes().map(|it| it == b'1').collect());
    }
}

/// Одно имя для одного набора репозиториев.
type Asked = (usize, Component);

pub struct Walk {
    state: Mutex<State>,
    verdicts: Mutex<HashMap<Asked, Vec<bool>>>,
    poms: Mutex<HashMap<String, Option<Arc<Pom>>>>,
    boms: Mutex<HashMap<(Group, Component), Arc<BomCache>>>,
    in_flight: AtomicUsize,
    questions: Mutex<VecDeque<Question>>,
    has_questions: Notify,
    descriptions: Semaphore,
    artifacts: Semaphore,
}

impl Default for Walk {
    fn default() -> Self {
        Self {
            state: Mutex::default(),
            verdicts: Mutex::default(),
            poms: Mutex::default(),
            boms: Mutex::default(),
            in_flight: AtomicUsize::new(0),
            questions: Mutex::default(),
            has_questions: Notify::new(),
            descriptions: Semaphore::new(DESCRIPTIONS),
            artifacts: Semaphore::new(ARTIFACTS),
        }
    }
}

#[derive(Default)]
struct State {
    sets: HashMap<usize, Set>,
    /// У плагинов и у проекта наборы разные, а версии одного модуля независимы.
    contexts: HashMap<Group, Context>,
}

/// Что пройдено в наборе репозиториев.
#[derive(Default)]
struct Context {
    /// Описания, которые спросил сам Gradle: эти компоненты точно есть в графе.
    asked: HashSet<Component>,
    /// Модули, прямо объявленные в конфигурациях сборки: их файлы качаются заранее.
    planned: HashSet<Module>,
    /// Разобранные описания и что в них дальше; пусто, пока разбор идёт.
    analyzed: HashMap<Component, Option<(Place, Vec<Next>)>>,
    visited: HashSet<Component>,
    /// Самая новая версия, которая встретилась.
    newest: HashMap<Module, String>,
    /// Платформы, которые назвала сама сборка.
    platforms: HashSet<Component>,
    /// Версии из платформ, которые спросил Gradle или назвала сборка.
    managed: HashMap<Module, String>,
    /// Родители и BOM: файлов у них нет, а их версии ничего не говорят о графе.
    helpers: HashSet<Component>,
    /// Особые концы имён у файлов, которых ждут от компонента, и репозиторий, где он нашёлся.
    wanted: HashMap<Component, HashSet<String>>,
    located: HashMap<Component, Root>,
    /// Файлы, за которыми Gradle ещё не пришёл. Второе в ключе — особый конец имени.
    artifacts: HashMap<(Component, String), (String, Root)>,
}

/// Откуда взято описание: набор репозиториев и тот из них, который ответил.
#[derive(Clone)]
struct Place {
    context: Group,
    root: Root,
}

type Task<'a, T> = Pin<Box<dyn Future<Output = T> + Send + 'a>>;

/// Выключатель для замеров: `SFAH_LIMITS=maven-walk=0`.
fn is_enabled() -> bool {
    static ENABLED: OnceLock<bool> = OnceLock::new();
    *ENABLED.get_or_init(|| crate::paths::limit("maven-walk", 1) != 0)
}

impl State {
    fn context(&mut self, group: &Group) -> &mut Context {
        self.contexts.entry(group.clone()).or_default()
    }

    /// Самая новая из встреченных версий в любом наборе.
    fn seen(&self, module: &Module) -> Option<String> {
        let found = self.contexts.values().filter_map(|it| {
            let version = it.managed.get(module).or_else(|| it.newest.get(module))?;
            Some(version.clone())
        });
        found.reduce(
            |left, right| {
                if is_newer(&right, &left) { right } else { left }
            },
        )
    }

    /// Наборы, к которым относится ответ на вопрос самого Gradle, и сам репозиторий.
    fn places(&self, url: &str, path: &str, own: &Component) -> Vec<Place> {
        let source = |set: &Set| {
            let found = set.sources.iter().find(|it| {
                it.kind == Kind::Web && url.strip_prefix(it.root.base.as_str()) == Some(path)
            });
            found.map(|it| it.root.clone())
        };
        let known = self.contexts.iter().filter(|it| it.1.visited.contains(own));
        let known = known.filter_map(|(group, _)| {
            let root = source(self.sets.get(group.first()?)?)?;
            let context = group.clone();
            Some(Place { context, root })
        });
        let known: Vec<_> = known.collect();
        if !known.is_empty() {
            return known;
        }
        let mut numbers: Vec<_> = self.sets.iter().map(|it| *it.0).collect();
        numbers.retain(|it| source(&self.sets[it]).is_some());
        numbers.sort_unstable();
        let Some(root) = numbers.first().and_then(|it| source(&self.sets[it])) else {
            return Vec::new();
        };
        let context = numbers.into();
        vec![Place { context, root }]
    }
}

impl Context {
    /// Какую версию модуля Gradle, скорее всего, возьмёт. `None` — за этой он не пойдёт.
    /// Зависимости компонента, который точно есть в графе, Gradle читает и в старой версии: другая конфигурация новой не видит.
    fn guess(&mut self, mut component: Component, is_sure: bool) -> Option<Component> {
        if let Some(version) = self.managed.get(&component.module)
            && (component.version.is_empty() || is_newer(version, &component.version))
        {
            component.version.clone_from(version);
        }
        if !component.is_named() || self.visited.len() >= MAX_GUESSES {
            return None;
        }
        if let Some(newest) = self.newest.get(&component.module)
            && is_newer(newest, &component.version)
        {
            if !is_sure {
                return None;
            }
        } else {
            let version = component.version.clone();
            self.newest.insert(component.module.clone(), version);
        }
        self.visited.insert(component.clone()).then_some(component)
    }

    fn manage(&mut self, versions: &HashMap<Module, String>) {
        for (module, version) in versions {
            let known = self.managed.entry(module.clone()).or_default();
            if known.is_empty() || is_newer(version, known) {
                known.clone_from(version);
            }
        }
    }

    /// Компоненту нужен файл с особым концом имени. Имя уходит только туда, где нашёлся сам компонент.
    fn want(&mut self, own: &Component, file: &str) {
        let is_new = self
            .wanted
            .entry(own.clone())
            .or_default()
            .insert(file.into());
        if is_new && let Some(root) = self.located.get(own).cloned() {
            self.expect_wanted(own, file, &root);
        }
    }

    fn locate(&mut self, own: &Component, root: &Root) {
        self.located.insert(own.clone(), root.clone());
        // У снимка в описании нет даты.
        for name in HashSet::from([own.clone(), own.declared()]) {
            for file in self.wanted.get(&name).cloned().unwrap_or_default() {
                self.expect_wanted(own, &file, root);
            }
        }
    }

    fn expect_wanted(&mut self, own: &Component, file: &str, root: &Root) {
        let (name, version) = (&own.module.name, &own.version);
        let url = format!("{}{}/{name}-{version}{file}", root.base, own.folder());
        self.expect(own, file, url, root);
    }

    fn expect(&mut self, own: &Component, file: &str, url: String, root: &Root) {
        let key = (own.clone(), file.to_string());
        self.artifacts.insert(key, (url, root.clone()));
    }

    /// Файлы компонентов, которые точно есть в графе. Версия старше уже встреченной, скорее всего, вытеснена, и её файл ждёт вопроса.
    fn take_artifacts(&mut self) -> Vec<(String, Root)> {
        let (asked, newest) = (&self.asked, &self.newest);
        let ready = self.artifacts.extract_if(|key, _| {
            let last = newest.get(&key.0.module);
            asked.contains(&key.0) && last.is_none_or(|it| !is_newer(it, &key.0.version))
        });
        ready.map(|it| it.1).collect()
    }

    /// Забирает файл компонента для опережающей загрузки, только если его версия всё ещё новейшая и не вытеснена платформой.
    fn take_winning(&mut self, own: &Component, file: &str) -> Option<(String, Root)> {
        let key = (own.clone(), file.to_string());
        if !self.artifacts.contains_key(&key) {
            return None;
        }
        let superseded = self
            .newest
            .get(&own.module)
            .is_some_and(|it| is_newer(it, &own.version))
            || self
                .managed
                .get(&own.module)
                .is_some_and(|it| is_newer(it, &own.version));
        if superseded {
            return None;
        }
        self.artifacts.remove(&key)
    }

    /// Какие особые файлы уже ждут загрузки у этого компонента.
    fn expected_files(&self, own: &Component) -> Vec<String> {
        self.artifacts
            .keys()
            .filter(|(component, _)| component == own)
            .map(|(_, file)| file.clone())
            .collect()
    }
}

impl Service {
    /// Качает заранее, не дожидаясь вопроса.
    pub fn guess(self: &Arc<Self>, session: &Arc<Session>, url: String, root: &Root) {
        let (service, session, root) = (self.clone(), session.clone(), root.clone());
        self.spawn(async move {
            let _permit = session.walk.artifacts.acquire().await;
            let mut yielded = Duration::ZERO;
            while yielded < Duration::from_millis(80) && service.urgent.load(Ordering::Relaxed) > 0
            {
                tokio::time::sleep(Duration::from_millis(10)).await;
                yielded += Duration::from_millis(10);
            }
            service.get(&session, &url, &root, false, true).await;
        });
    }

    /// То же для файла, который меняется: спрашивает репозиторий, даже если файл есть.
    pub fn guess_again(self: &Arc<Self>, session: &Arc<Session>, url: String, root: &Root) {
        let (service, session, root) = (self.clone(), session.clone(), root.clone());
        self.spawn(async move {
            let _permit = session.walk.descriptions.acquire().await;
            service.get(&session, &url, &root, true, true).await;
        });
    }

    /// Разбирает POM с кэшем по SHA-256 файла: общие родители и BOM читаются один раз.
    fn read_pom(&self, session: &Session, entry: &Entry) -> Option<Arc<Pom>> {
        if let Some(known) = session.walk.poms.lock().unwrap().get(&entry.file) {
            return known.clone();
        }
        let parsed = self.read(entry).and_then(|it| Pom::read(&it)).map(Arc::new);
        session
            .walk
            .poms
            .lock()
            .unwrap()
            .insert(entry.file.clone(), parsed.clone());
        parsed
    }

    /// Gradle получил ответ на свой запрос. Если это описание модуля, дальше идём сами.
    pub fn walk_asked(self: &Arc<Self>, session: &Arc<Session>, url: &str, answer: &Answer) {
        let is_pom = url.ends_with(".pom");
        if !is_enabled() || !(is_pom || url.ends_with(".module")) || url.contains('?') {
            return;
        }
        let entry = match answer {
            Answer::Found(entry) => entry.clone(),
            Answer::Missing { .. } | Answer::Pass(_) => return,
        };
        let (service, session, url) = (self.clone(), session.clone(), url.to_string());
        self.spawn(async move {
            let extension = if is_pom { "pom" } else { "module" };
            let (pom, published) = if is_pom {
                (service.read_pom(&session, &entry), None)
            } else {
                (
                    None,
                    service.read(&entry).and_then(|it| Published::read(&it)),
                )
            };
            let own = pom.as_ref().map(|it| &it.own);
            let Some(mut own) = own.or(published.as_ref().map(|it| &it.own)).cloned() else {
                return;
            };
            // У снимка в имени файла стоит дата, а описание её не знает.
            let file = url.rsplit('/').next().unwrap_or_default();
            let version = file.strip_prefix(own.module.name.as_str()).and_then(|it| {
                it.strip_prefix('-')?
                    .strip_suffix(extension)?
                    .strip_suffix('.')
            });
            let Some(version) = version else { return };
            own.version = version.to_string();
            // Адрес обязан сойтись с тем, что описание говорит о себе.
            let path = own.file(extension);
            let places = {
                let mut state = session.walk.state.lock().unwrap();
                let places = state.places(&url, &path, &own);
                for place in &places {
                    let known = state.context(&place.context);
                    known.visited.insert(own.clone());
                    known.asked.insert(own.clone());
                    let newest = known.newest.entry(own.module.clone()).or_default();
                    if newest.is_empty() || is_newer(&own.version, newest) {
                        newest.clone_from(&own.version);
                    }
                }
                places
            };
            for place in places {
                if let Some(pom) = pom.clone() {
                    let work = service.analyze(session.clone(), place, own.clone(), pom);
                    service.spawn(work);
                } else if let Some(published) = published.clone() {
                    service.published(&session, &place, &own, published);
                }
            }
        });
    }

    /// Сборка назвала репозитории конфигурации и её зависимости.
    pub fn plan(self: &Arc<Self>, session: &Arc<Session>, fields: &[String]) -> Option<()> {
        if !is_enabled() {
            return None;
        }
        let mut fields = fields.iter();
        let number: usize = fields.next()?.parse().ok()?;
        let mut sources = Vec::new();
        let mut is_filtered = false;
        for _ in 0..fields.next()?.parse().ok()? {
            let kind = match fields.next()?.as_str() {
                "web" => Kind::Web,
                "local" => Kind::Local,
                _ => Kind::Wall,
            };
            let root = Root {
                base: fields.next()?.clone(),
                proxy: fields.next()?.clone(),
                proxy_authorization: fields.next()?.clone(),
                secret: Arc::new(Secret {
                    header: fields.next()?.clone(),
                    value: fields.next()?.clone(),
                    preemptive: fields.next()? == "1",
                }),
            };
            is_filtered |= fields.next()? == "1";
            sources.push(Source { kind, root });
        }
        let root = sources.first()?.root.clone();
        let mut platforms = Vec::new();
        let mut items = Vec::new();
        for _ in 0..fields.next()?.parse().ok()? {
            let component = Component::new(fields.next()?, fields.next()?, fields.next()?);
            let is_platform = fields.next()? == "1";
            let file = fields.next()?.clone();
            if is_platform {
                platforms.push(component);
            } else {
                items.push(Next { component, file });
            }
        }
        let context: Group = [number].into();
        let mut constraints = HashMap::new();
        while let (Some(group), Some(name), Some(version)) =
            (fields.next(), fields.next(), fields.next())
        {
            let one = Component::new(group, name, version);
            if !one.version.is_empty() {
                constraints.insert(one.module, one.version);
            }
        }
        {
            let mut state = session.walk.state.lock().unwrap();
            let set = Set {
                sources,
                is_filtered,
            };
            state.sets.insert(number, set);
            let known = state.context(&context);
            known.manage(&constraints);
            for item in &items {
                known.planned.insert(item.component.module.clone());
            }
            platforms.retain(|it| known.platforms.insert(it.clone()));
        }
        let place = Place { context, root };
        let (service, session) = (self.clone(), session.clone());
        self.spawn(async move {
            let _guard = InFlight::new(&session.walk.in_flight);
            // Версии остальных бывают написаны в платформах: загружаем все платформы параллельно.
            let platforms = platforms.into_iter().map(Next::from).collect();
            let handles: Vec<_> = service
                .visits(&session, &place, platforms, true)
                .into_iter()
                .map(tokio::spawn)
                .collect();
            for handle in handles {
                let _ = handle.await;
            }
            service.visit(&session, &place, items, true);
        });
        Some(())
    }

    /// Пускают ли фильтры Gradle это имя в каждый из репозиториев набора.
    async fn verdict(
        &self,
        session: &Session,
        set: usize,
        component: &Component,
    ) -> Option<Vec<bool>> {
        // Для фильтра у снимка нет даты.
        let key = (set, component.declared());
        if let Some(known) = session.walk.verdicts.lock().unwrap().get(&key) {
            return Some(known.clone());
        }
        let (answer, wait) = oneshot::channel();
        session.walk.questions.lock().unwrap().push_back(Question {
            set,
            component: key.1.clone(),
            answer,
        });
        session.walk.has_questions.notify_one();
        let verdict = tokio::time::timeout(VERDICT, wait).await.ok()?.ok()?;
        let mut verdicts = session.walk.verdicts.lock().unwrap();
        verdicts.insert(key, verdict.clone());
        Some(verdict)
    }

    /// Спросит ли эта сборка адрес, который спрашивала прошлая, если судить по репозиториям и фильтрам, известным сейчас.
    /// Репозитории перед ним должны были получить тот же вопрос и в прошлый раз. Возвращает, как туда ходить.
    pub async fn allowed(
        &self,
        session: &Session,
        url: &str,
        asked: &HashSet<String>,
    ) -> Option<Root> {
        let sets: Vec<_> = {
            let state = session.walk.state.lock().unwrap();
            let sets = state.sets.iter();
            sets.map(|(number, set)| (*number, set.clone())).collect()
        };
        let mut result = None;
        for (number, set) in sets {
            let own = set
                .sources
                .iter()
                .position(|it| it.kind == Kind::Web && url.starts_with(it.root.base.as_str()));
            let Some(own) = own else { continue };
            let root = &set.sources[own].root;
            let path = &url[root.base.len()..];
            let component = Component::of_changing(path)?;
            let mut allowed = vec![true; set.sources.len()];
            if set.is_filtered {
                allowed = self.verdict(session, number, &component).await?;
            }
            if !fault::is("trail") && !*allowed.get(own)? {
                return None;
            }
            let mut before = set.sources[..own].iter().zip(allowed).filter(|it| it.1);
            let is_known = before.all(|(it, _)| {
                it.kind == Kind::Web && asked.contains(&format!("{}{path}", it.root.base))
            });
            if !is_known {
                return None;
            }
            result = Some(root.clone());
        }
        result
    }

    /// Отдаёт подмене имена, о которых пора спросить фильтры. Пусто, если их давно не было.
    pub async fn questions(&self, session: &Session) -> Vec<Question> {
        let wait = async {
            loop {
                {
                    let mut questions = session.walk.questions.lock().unwrap();
                    // Кто не дождался, тому ответ уже не нужен.
                    questions.retain(|it| !it.answer.is_closed());
                    if !questions.is_empty() {
                        let count = questions.len().min(QUESTIONS);
                        return questions.drain(..count).collect();
                    }
                }
                session.walk.has_questions.notified().await;
            }
        };
        tokio::time::timeout(QUIET, wait).await.unwrap_or_default()
    }

    /// Качает файлы компонентов, которые Gradle уже взял в граф, не дожидаясь, пока граф будет готов.
    fn walk_artifacts(self: &Arc<Self>, session: &Arc<Session>, place: &Place) {
        let artifacts = {
            let mut state = session.walk.state.lock().unwrap();
            state.context(&place.context).take_artifacts()
        };
        for (address, root) in artifacts {
            self.guess(session, address, &root);
        }
    }

    /// Выбирает файл снимка, как это сделал бы Gradle: по списку в первом репозитории, где он есть.
    async fn settle(
        self: &Arc<Self>,
        session: &Arc<Session>,
        place: &Place,
        component: Component,
    ) -> Option<(Place, Component)> {
        if !component.is_snapshot() {
            return Some((place.clone(), component));
        }
        let path = format!("{}/maven-metadata.xml", component.folder());
        let (place, entry) = self.find(session, place, &component, &path).await?;
        let version = last_snapshot(&component.version, &self.read(&entry)?)?;
        let component = Component {
            version,
            ..component
        };
        let mut state = session.walk.state.lock().unwrap();
        let is_new = state
            .context(&place.context)
            .visited
            .insert(component.clone());
        is_new.then_some((place.clone(), component))
    }

    /// Описание из первого репозитория, где оно есть, как искал бы Gradle.
    async fn describe(
        &self,
        session: &Session,
        place: &Place,
        component: &Component,
        extension: &str,
    ) -> Option<(Place, Arc<Entry>)> {
        let path = component.file(extension);
        self.find(session, place, component, &path).await
    }

    /// Файл из первого репозитория, где он есть.
    async fn find(
        &self,
        session: &Session,
        place: &Place,
        component: &Component,
        path: &str,
    ) -> Option<(Place, Arc<Entry>)> {
        let sets: Vec<_> = {
            let state = session.walk.state.lock().unwrap();
            let sets = place.context.iter();
            sets.filter_map(|it| Some((*it, state.sets.get(it)?.clone())))
                .collect()
        };
        // Куда послал бы имя каждый из наборов. Общее начало этих списков годится, какой бы из них ни был настоящим.
        let mut common: Option<Vec<Source>> = None;
        for (number, set) in sets {
            let mut allowed = vec![true; set.sources.len()];
            if set.is_filtered {
                allowed = self.verdict(session, number, component).await?;
            }
            if fault::is("filter") {
                allowed.fill(true);
            }
            let sources = set.sources.into_iter().zip(allowed);
            let sources: Vec<_> = sources.filter(|it| it.1).map(|it| it.0).collect();
            common = Some(match common {
                None => sources,
                Some(known) => {
                    let same = known.into_iter().zip(sources).take_while(|it| it.0 == it.1);
                    same.map(|it| it.0).collect()
                }
            });
        }
        let sources = common.unwrap_or_default();
        let folder = component.folder();
        // `Err` — здесь поиск кончается: файл найден или дальше имя не пускают.
        let ask = |source: Source| {
            let folder = &folder;
            async move {
                match source.kind {
                    Kind::Wall => return Err(None),
                    Kind::Local => {
                        let is_here = Path::new(&source.root.base).join(folder).exists();
                        return if is_here { Err(None) } else { Ok(()) };
                    }
                    Kind::Web => {}
                }
                let _permit = session.walk.descriptions.acquire().await;
                let url = format!("{}{path}", source.root.base);
                match self.get(session, &url, &source.root, false, true).await {
                    Answer::Found(entry) => Err(Some((source.root, entry))),
                    Answer::Missing { .. } => Ok(()),
                    Answer::Pass(_) => Err(None),
                }
            }
        };
        if fault::is("eager") {
            for source in &sources {
                let _ = ask(source.clone()).await;
            }
        }
        // Строго по порядку: следующий узнаёт имя, только если предыдущие ответили «нет».
        let mut found = None;
        for source in sources {
            if let Err(end) = ask(source).await {
                found = end;
                break;
            }
        }
        let (root, entry) = found?;
        let context = place.context.clone();
        Some((Place { context, root }, entry))
    }

    fn visit(
        self: &Arc<Self>,
        session: &Arc<Session>,
        place: &Place,
        items: Vec<Next>,
        is_sure: bool,
    ) {
        for work in self.visits(session, place, items, is_sure) {
            self.spawn(work);
        }
    }

    /// Ставит файл компонента в опережающую загрузку после короткого ожидания волны описаний.
    fn schedule_artifact(
        self: &Arc<Self>,
        session: &Arc<Session>,
        context: Group,
        own: Component,
        file: String,
    ) {
        let (service, session) = (self.clone(), session.clone());
        self.spawn(async move {
            let mut waited = Duration::ZERO;
            while waited < SETTLE && session.walk.in_flight.load(Ordering::Relaxed) > 0 {
                tokio::time::sleep(SETTLE_STEP).await;
                waited += SETTLE_STEP;
            }
            let ready = {
                let mut state = session.walk.state.lock().unwrap();
                state.context(&context).take_winning(&own, &file)
            };
            if let Some((address, root)) = ready {
                service.guess(&session, address, &root);
            }
        });
    }

    /// По одной работе на каждое описание, за которым стоит идти.
    fn visits(
        self: &Arc<Self>,
        session: &Arc<Session>,
        place: &Place,
        items: Vec<Next>,
        is_sure: bool,
    ) -> Vec<Task<'static, ()>> {
        let mut result = Vec::new();
        for Next {
            mut component,
            file,
        } in items
        {
            let guessed = {
                let mut state = session.walk.state.lock().unwrap();
                // Версию задаёт платформа, которую собирает сама сборка: годится та, что уже встречалась.
                if component.version.is_empty()
                    && let Some(version) = state.seen(&component.module)
                {
                    component.version = version;
                }
                state
                    .context(&place.context)
                    .guess(component.clone(), is_sure)
            };
            if !file.is_empty() {
                let own = guessed.as_ref().unwrap_or(&component);
                let mut state = session.walk.state.lock().unwrap();
                state.context(&place.context).want(own, &file);
            }
            let Some(component) = guessed else { continue };
            let (service, session, place) = (self.clone(), session.clone(), place.clone());
            let work: Task<'static, ()> = Box::pin(async move {
                let _guard = InFlight::new(&session.walk.in_flight);
                let settled = service.settle(&session, &place, component).await;
                let Some((place, component)) = settled else {
                    return;
                };
                let found = service.describe(&session, &place, &component, "pom").await;
                let Some((place, entry)) = found else { return };
                if let Some(pom) = service.read_pom(&session, &entry) {
                    service
                        .analyze(session.clone(), place, component, pom)
                        .await;
                }
            });
            result.push(work);
        }
        result
    }

    fn published(
        self: &Arc<Self>,
        session: &Arc<Session>,
        place: &Place,
        own: &Component,
        published: Published,
    ) {
        {
            let mut state = session.walk.state.lock().unwrap();
            let context = state.context(&place.context);
            let is_platform = context.platforms.contains(&own.declared());
            if is_platform || context.asked.contains(own) && published.files.is_empty() {
                context.manage(&published.managed);
            }
            let jars: Vec<_> = published
                .files
                .iter()
                .map(|it| own.dated_file(it))
                .filter(|it| it.ends_with(".jar") && !it.contains(['/', ':']))
                .collect();
            let usual = format!("{}-{}.jar", own.module.name, own.version);
            let file = jars.iter().find(|it| **it == usual);
            if let Some(file) = file.or(if jars.len() == 1 { jars.first() } else { None }) {
                let url = format!("{}{}/{file}", place.root.base, own.folder());
                context.expect(own, "", url, &place.root);
            }
        }
        let next = published.next.into_iter().map(Next::from).collect();
        self.proceed(session, place, own, next);
    }

    /// Описание разобрано: дальше его зависимости и опережающая загрузка файлов.
    fn proceed(
        self: &Arc<Self>,
        session: &Arc<Session>,
        place: &Place,
        own: &Component,
        next: Vec<Next>,
    ) {
        let (is_sure, files) = {
            let mut state = session.walk.state.lock().unwrap();
            let context = state.context(&place.context);
            let done = Some((place.clone(), next.clone()));
            context.analyzed.insert(own.clone(), done);
            context.locate(own, &place.root);
            let is_sure = context.asked.contains(own);
            let files = if !is_sure && context.planned.contains(&own.module) {
                context.expected_files(own)
            } else {
                Vec::new()
            };
            (is_sure, files)
        };
        if is_sure {
            self.walk_artifacts(session, place);
        } else {
            for file in files {
                self.schedule_artifact(session, place.context.clone(), own.clone(), file);
            }
        }
        self.visit(session, place, next, is_sure);
    }

    /// Читает описание, как прочёл бы Gradle, и идёт к зависимостям.
    fn analyze(
        self: &Arc<Self>,
        session: Arc<Session>,
        place: Place,
        own: Component,
        pom: Arc<Pom>,
    ) -> Task<'static, ()> {
        let service = self.clone();
        Box::pin(async move {
            let known = {
                let mut state = session.walk.state.lock().unwrap();
                let context = state.context(&place.context);
                if context.helpers.contains(&own) {
                    return;
                }
                let known = context.analyzed.get(&own).cloned();
                if known.is_none() {
                    context.analyzed.insert(own.clone(), None);
                }
                known
            };
            if let Some(known) = known {
                // Догадка подтвердилась: теперь нужны и те версии, которые при догадке были отброшены.
                if let Some((place, next)) = known {
                    service.walk_artifacts(&session, &place);
                    service.visit(&session, &place, next, true);
                }
                return;
            }
            let is_pom = pom.packaging == "pom";
            let has_module = pom.has_module;
            if has_module {
                // Родителей и BOM Gradle читает и тогда, когда описание возьмёт из `.module`,
                // но сам обход `.module` не должен ждать всю цепочку родителей.
                let (bg_service, bg_session, bg_place, bg_pom) =
                    (service.clone(), session.clone(), place.clone(), pom.clone());
                service.spawn(async move {
                    let _ = bg_service
                        .effective(&bg_session, &bg_place, (*bg_pom).clone(), 0)
                        .await;
                });
                if let Some((mod_place, entry)) =
                    service.describe(&session, &place, &own, "module").await
                    && let Some(published) =
                        service.read(&entry).and_then(|it| Published::read(&it))
                {
                    service.published(&session, &mod_place, &own, published);
                    return;
                }
            }
            let effective = service.effective(&session, &place, (*pom).clone(), 0).await;
            let jar = format!("{}{}", place.root.base, own.file("jar"));
            if own.module.name.ends_with(".gradle.plugin") {
                // У метки плагина файла нет, но Gradle спрашивает о нём сразу после описания.
                service.guess(&session, jar, &place.root);
            } else {
                let mut state = session.walk.state.lock().unwrap();
                let context = state.context(&place.context);
                if !is_pom {
                    context.expect(&own, "", jar, &place.root);
                } else if context.asked.contains(&own)
                    || context.platforms.contains(&own.declared())
                {
                    context.manage(effective.managed());
                }
            }
            let mut next = effective.next();
            next.extend(effective.relocation().map(Next::from));
            service.proceed(&session, &place, &own, next);
        })
    }

    /// Родитель или BOM. Если рядом есть `.module`, Gradle спросит и его.
    fn helper<'a>(
        self: &'a Arc<Self>,
        session: &'a Arc<Session>,
        place: &'a Place,
        component: &'a Component,
        is_import: bool,
    ) -> Task<'a, Option<(Place, Arc<Pom>)>> {
        Box::pin(async move {
            if !component.is_exact() {
                return None;
            }
            {
                let mut state = session.walk.state.lock().unwrap();
                let context = state.context(&place.context);
                context.helpers.insert(component.clone());
            }
            let (place, entry) = self.describe(session, place, component, "pom").await?;
            let pom = self.read_pom(session, &entry)?;
            if is_import && pom.has_module {
                let url = format!("{}{}", place.root.base, component.file("module"));
                self.guess(session, url, &place.root);
            }
            Some((place, pom))
        })
    }

    /// Добирает родителей и импортированные BOM (с общим кэшем на сессию для BOM).
    fn effective<'a>(
        self: &'a Arc<Self>,
        session: &'a Arc<Session>,
        place: &'a Place,
        pom: Pom,
        depth: usize,
    ) -> Task<'a, Effective> {
        Box::pin(async move {
            let mut parent = pom.parent.clone();
            let mut chain = vec![pom];
            let mut place = place.clone();
            while let Some(component) = parent.take().filter(|_| chain.len() < MAX_PARENTS) {
                let found = self.helper(session, &place, &component, false).await;
                let Some((next, pom)) = found else { break };
                place = next;
                parent.clone_from(&pom.parent);
                chain.push((*pom).clone());
            }
            let mut result = Effective::new(chain);
            if depth < MAX_PARENTS {
                let loads: Vec<_> = result
                    .imports()
                    .into_iter()
                    .map(|bom| {
                        let service = self.clone();
                        let (session, place) = (session.clone(), place.clone());
                        tokio::spawn(async move {
                            let cell = {
                                let mut boms = session.walk.boms.lock().unwrap();
                                boms.entry((place.context.clone(), bom.clone()))
                                    .or_insert_with(|| Arc::new(OnceCell::new()))
                                    .clone()
                            };
                            cell.get_or_init(|| async {
                                let found = service.helper(&session, &place, &bom, true).await;
                                let (place, pom) = found?;
                                let bom = service
                                    .effective(&session, &place, (*pom).clone(), depth + 1)
                                    .await;
                                Some(Arc::new(bom.managed().clone()))
                            })
                            .await
                            .clone()
                        })
                    })
                    .collect();
                for load in loads {
                    if let Ok(Some(managed)) = load.await {
                        result.import(&managed);
                    }
                }
            }
            result
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn root(base: &str) -> Root {
        Root {
            base: base.into(),
            proxy: String::new(),
            proxy_authorization: String::new(),
            secret: Arc::default(),
        }
    }

    /// Описание, спросить которое мог любой из двух наборов, относится к обоим, пока его не встретил один из них.
    #[test]
    fn unknown_set_means_every_set() {
        let own = Component::new("g", "a", "1.0");
        let (url, path) = ("https://central/g/a/1.0/a-1.0.pom", own.file("pom"));
        let mut state = State::default();
        for (number, base) in ["https://central/", "https://central/", "https://other/"]
            .into_iter()
            .enumerate()
        {
            let source = Source {
                kind: Kind::Web,
                root: root(base),
            };
            let set = Set {
                sources: vec![source],
                is_filtered: false,
            };
            state.sets.insert(number, set);
        }
        let groups = |state: &State| -> Vec<Vec<usize>> {
            let places = state.places(url, &path, &own).into_iter();
            places.map(|it| it.context.to_vec()).collect()
        };
        assert_eq!(groups(&state), [[0, 1]]);
        let second: Group = [1].into();
        state.context(&second).visited.insert(own.clone());
        assert_eq!(groups(&state), [[1]]);
    }

    #[test]
    fn older_version_than_seen_is_not_followed() {
        let mut state = Context::default();
        let component = |version: &str| Component::new("g", "a", version);
        assert!(state.guess(component("2.0"), false).is_some());
        assert!(state.guess(component("1.0"), false).is_none());
        assert!(state.guess(component("1.0"), true).is_some());
        assert!(state.guess(component("2.0"), false).is_none());
        state.manage(&HashMap::from([(component("").module, "3.0".into())]));
        assert_eq!(state.guess(component("2.5"), false), Some(component("3.0")));
    }

    #[test]
    fn files_are_taken_only_for_what_gradle_asked() {
        let mut state = Context::default();
        let root = root("https://central/");
        for version in ["1.0", "2.0", "3.0"] {
            let own = Component::new("g", "a", version);
            state.expect(&own, "", format!("{version}.jar"), &root);
            state.newest.insert(own.module.clone(), "2.0".into());
            if version != "3.0" {
                state.asked.insert(own);
            }
        }
        let taken: Vec<_> = state.take_artifacts().into_iter().map(|it| it.0).collect();
        // Первую версию вытеснила вторая, а о третьей Gradle не спрашивал.
        assert_eq!(taken, ["2.0.jar"]);
        assert!(state.take_artifacts().is_empty());
    }
}
