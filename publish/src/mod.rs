//! `dotnet restore` и `dotnet publish` из хранилища готового. Программа стоит в PATH под именем dotnet: эти две команды она узнаёт,
//! остальные сразу передаёт настоящему dotnet. Если всё, от чего зависит результат, уже встречалось на этой машине, он берётся готовым.
//! Иначе работает настоящая команда, а её результат запоминается. Описание: docs/publish.md.

mod aside;
mod background;
mod command;
mod commit;
mod facts;
mod front;
mod hashes;
mod keep;
mod outside;
mod stamp;
mod store;
mod strongname;
mod tree;

use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode};
use std::time::{Instant, SystemTime, UNIX_EPOCH};
use std::{env, fs, io, thread};

use serde::{Deserialize, Serialize};

use crate::paths;
use crate::publish::aside::{Aside, folder_of};
use crate::publish::background::{capture, detach, each};
use crate::publish::front::Asked;
use command::{Order, Verb};
use facts::Facts;
use hashes::{Found, Hash, Hashes, hash_file, hex, now, sha256, text_hash, write_whole};
use outside::Needs;
use store::{Record, Stamp, Store, Stored};
use tree::{Commit, Tree, is_for_restore, name_from};

pub use keep::keep;

/// Под этим именем программа стоит в PATH.
pub const NAME: &str = "dotnet";

/// Выключатель: off передаёт всё настоящему dotnet.
const SWITCH: &str = "SFAH_PUBLISH";
/// Стоит у процессов настоящей команды: вложенные вызовы dotnet в них не запоминаются.
const INSIDE: &str = "SFAH_PUBLISH_INSIDE";
/// Куда писать, на что ушло время.
const TIMES: &str = "SFAH_PUBLISH_TIMES";

const PREFIX: &str = "Software Factory at Home:";

/// Что известно об одной рабочей копии: куда она публикует и после какой сборки её папки obj заведомо свежие.
#[derive(Serialize, Deserialize, Default)]
struct State {
    /// Папки результатов и что мы в них видели: имя и хеш.
    outputs: BTreeMap<PathBuf, BTreeMap<String, String>>,
    observed: Option<Observed>,
    /// Файлы, которые сборки положили среди исходников: имя, табуляция, содержимое.
    #[serde(default)]
    products: BTreeSet<String>,
    /// Состояние последнего успешного восстановления по ключу команды: при правке одного кода `dotnet publish` не гоняет restore зря.
    #[serde(default)]
    restored: BTreeMap<String, RestoredState>,
}

/// Последняя удачная сборка. MSBuild верит временам файлов, поэтому всё, что изменилось после неё с прежним временем, он бы пропустил.
#[derive(Serialize, Deserialize, PartialEq, Clone)]
struct Observed {
    ended: i64,
    /// Команда, окружение и всё внешнее: с другими старым obj верить нельзя.
    state: String,
}

/// Состояние, в котором `obj/project.assets.json` и соседние файлы восстановления заведомо соответствуют этой команде.
#[derive(Serialize, Deserialize, Clone)]
struct RestoredState {
    tree: String,
    ignored: BTreeMap<String, String>,
    state: String,
    built: u64,
    files: BTreeMap<String, String>,
    needs: Needs,
}

/// Для замеров: файл из `SFAH_PUBLISH_TIMES` получает по строке на команду — имя, начало и конец в миллисекундах от 1970 года, кто её
/// выполнил, и отметки внутри неё.
struct Times {
    began: SystemTime,
    clock: Instant,
    marks: Vec<(&'static str, f64)>,
}

impl Times {
    fn new() -> Self {
        Self {
            began: SystemTime::now(),
            clock: Instant::now(),
            marks: Vec::new(),
        }
    }

    fn mark(&mut self, name: &'static str) {
        self.marks
            .push((name, self.clock.elapsed().as_secs_f64() * 1000.0));
    }

    fn write(&self, verb: Verb, by: &str) {
        let Some(file) = env::var_os(TIMES) else {
            return;
        };
        let start = hashes::nanoseconds(self.began) as f64 / 1e6;
        let marks: Vec<String> = self
            .marks
            .iter()
            .map(|(name, time)| format!("{name}={time:.1}"))
            .collect();
        let line = format!(
            "{}\t{start:.1}\t{:.1}\t{by}\t{}\n",
            verb.name(),
            start + self.clock.elapsed().as_secs_f64() * 1000.0,
            marks.join(" ")
        );
        let _ = fs::OpenOptions::new()
            .append(true)
            .create(true)
            .open(file)
            .and_then(|mut file| io::Write::write_all(&mut file, line.as_bytes()));
    }
}

/// Включена ли известная ошибка: проверки обязаны её найти. Вне сборки с признаком `planted` ошибок нет.
pub fn planted(name: &str) -> bool {
    cfg!(feature = "planted") && env::var("SFAH_PUBLISH_BUG").is_ok_and(|value| value == name)
}

/// `sfah front`: папка, в которой мы зовёмся dotnet. Что с ней делать, решает PATH пользователя, поэтому печатается готовая строка для него.
pub fn switch(is_removed: bool) -> io::Result<ExitCode> {
    let folder = paths::home()?.join("front");
    let link = folder.join(if cfg!(windows) {
        "dotnet.exe"
    } else {
        "dotnet"
    });
    let gradle = ["gradle", "java"].map(|name| folder.join(name));
    for link in gradle.iter().chain([&link]) {
        match fs::remove_file(link) {
            Err(error) if error.kind() != io::ErrorKind::NotFound => return Err(error),
            _ => {}
        }
    }
    if is_removed {
        return Ok(ExitCode::SUCCESS);
    }
    if logger().is_none() {
        return Err(io::Error::other(
            "libexec/sfah/publish/Sfah.Publish.Logger.dll is missing beside the program",
        ));
    }
    paths::private_dir(&folder)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::symlink;
        let program = paths::program()?;
        symlink(&program, &link)?;
        // `./gradlew` запускает java из PATH, поэтому без ссылки с этим именем движок его не увидит.
        if !crate::gradle::covered().is_empty() {
            for link in &gradle {
                symlink(&program, link)?;
            }
            if env::var_os("JAVA_HOME").is_some_and(|home| !home.is_empty()) {
                eprintln!(
                    "sfah: JAVA_HOME is set, so ./gradlew does not look for java in PATH: call `sfah gradle` instead, or unset JAVA_HOME and put its bin folder into PATH"
                );
            }
        }
    }
    #[cfg(not(unix))]
    fs::copy(paths::program()?, &link)?;
    if cfg!(windows) {
        println!("$env:PATH = '{};' + $env:PATH", folder.display());
    } else {
        println!("export PATH=\"{}:$PATH\"", folder.display());
    }
    Ok(ExitCode::SUCCESS)
}

/// Вызов под именем dotnet.
pub fn front(args: Vec<OsString>) -> ExitCode {
    let Some(real) = real_dotnet() else {
        eprintln!("{PREFIX} there is no other dotnet in PATH");
        return ExitCode::from(127);
    };
    let is_off = env::var(SWITCH).is_ok_and(|value| value == "off" || value == "0")
        || env::var_os(INSIDE).is_some();
    let words: Option<Vec<String>> = args
        .iter()
        .map(|word| word.to_str().map(str::to_owned))
        .collect();
    let current = env::current_dir().unwrap_or_default();
    if let Some(order) = words
        .filter(|_| !is_off)
        .and_then(|words| Order::parse(&words, &current))
    {
        match Session::open(order, real.clone(), current) {
            Ok(Some(session)) => return session.run(&args),
            Ok(None) => {}
            Err(error) => eprintln!("{PREFIX} not used for this command: {error}"),
        }
    }
    pass(&real, &args)
}

/// Дальше работает настоящий dotnet, на месте этого процесса.
fn pass(real: &Path, args: &[OsString]) -> ExitCode {
    let verb = match args.first().and_then(|word| word.to_str()) {
        Some("restore") => Some(Verb::Restore),
        Some("publish") => Some(Verb::Publish),
        _ => None,
    };
    let mut command = Command::new(real);
    command.args(args);
    if env::var_os(INSIDE).is_none() {
        crate::cross::apply_env(&mut command, args);
    }
    if let Some(verb) = verb.filter(|_| env::var_os(TIMES).is_some()) {
        let times = Times::new();
        let status = wait_for(command.env_remove(TIMES));
        times.write(verb, "stock");
        return status.map_or(ExitCode::from(126), code);
    }
    #[cfg(unix)]
    {
        use std::os::unix::process::CommandExt;
        let error = command.exec();
        eprintln!("{PREFIX} {}: {error}", real.display());
        ExitCode::from(126)
    }
    #[cfg(not(unix))]
    match command.status() {
        Ok(status) => code(status),
        Err(error) => {
            eprintln!("{PREFIX} {}: {error}", real.display());
            ExitCode::from(126)
        }
    }
}

fn code(status: std::process::ExitStatus) -> ExitCode {
    ExitCode::from(
        status
            .code()
            .and_then(|code| u8::try_from(code).ok())
            .unwrap_or(1),
    )
}

/// Запускает команду и дожидается её. Ctrl+C получают и dotnet, и мы: он завершается сам, а мы возвращаем папку результата в порядок.
/// SIGTERM приходит только нам, поэтому передаётся дальше.
fn wait_for(command: &mut Command) -> io::Result<std::process::ExitStatus> {
    #[cfg(unix)]
    {
        use std::sync::atomic::{AtomicI32, Ordering};
        static CHILD: AtomicI32 = AtomicI32::new(0);
        extern "C" fn pass_on(signal: libc::c_int) {
            let child = CHILD.load(Ordering::Relaxed);
            if signal == libc::SIGTERM && child > 0 {
                unsafe { libc::kill(child, signal) };
            }
        }
        let handler: extern "C" fn(libc::c_int) = pass_on;
        // Обработчик, а не SIG_IGN: пренебрежение сигналом досталось бы и самому dotnet.
        for signal in [libc::SIGINT, libc::SIGTERM, libc::SIGHUP] {
            unsafe { libc::signal(signal, handler as libc::sighandler_t) };
        }
        let mut child = command.spawn()?;
        CHILD.store(child.id() as i32, Ordering::Relaxed);
        let status = child.wait();
        CHILD.store(0, Ordering::Relaxed);
        status
    }
    #[cfg(not(unix))]
    command.status()
}

/// Следующий dotnet в PATH после нашего.
fn real_dotnet() -> Option<PathBuf> {
    let mine = env::current_exe().and_then(fs::canonicalize).ok();
    env::split_paths(&env::var_os("PATH")?)
        .map(|folder| {
            folder.join(if cfg!(windows) {
                "dotnet.exe"
            } else {
                "dotnet"
            })
        })
        .filter(|path| path.is_file())
        .find_map(|path| {
            fs::canonicalize(path)
                .ok()
                .filter(|real| Some(real) != mine.as_ref())
        })
}

/// Состояние всех входов в один момент.
struct Snapshot {
    tree: Tree,
    listing: String,
    packages: String,
    commit: Commit,
}

struct Session {
    order: Order,
    real: PathBuf,
    root: PathBuf,
    folder: PathBuf,
    store: Store,
    state_file: PathBuf,
    state: State,
    hashes: Hashes,
    environment: BTreeMap<String, String>,
    stamps: Vec<Stamp>,
    key: String,
    before: Snapshot,
    times: Times,
    /// Анализаторы, которых надо спросить о новых значениях после ответа.
    late: Option<Late>,
    lock: Option<fs::File>,
    /// Второй замок восстановления: публикация его не ждёт, хотя наполнение хранилища ещё идёт.
    _restore: Option<fs::File>,
}

struct Late {
    front: Asked,
    news: Vec<String>,
    root: PathBuf,
}

/// Снятое до ответа: после него скрипт волен менять и удалять что угодно.
struct Captured {
    facts: Facts,
    /// Входы, которых git не хранит, и плоды этой сборки.
    ignored: [BTreeMap<String, String>; 2],
    needs: Needs,
    base: PathBuf,
    names: Vec<String>,
    stats: Vec<hashes::Stat>,
    folder: PathBuf,
    questions: Result<Vec<commit::Question>, String>,
    heads: Vec<String>,
    keys: Vec<Vec<u8>>,
    front: front::Inputs,
    compiles: BTreeMap<PathBuf, Vec<String>>,
    /// Файлы восстановления в obj/ после публикации (для пропуска повторного restore при правке одного кода).
    restored_files: BTreeMap<String, String>,
    /// Всё, что изменится позже этого времени, для следующей сборки новое.
    ended: i64,
    took: f64,
}

impl Captured {
    /// Копия файла результата.
    fn copy(&self, at: usize) -> PathBuf {
        if planted("capture") {
            return self.base.join(&self.names[at]);
        }
        self.folder.join(at.to_string())
    }
}

impl Drop for Captured {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.folder);
    }
}

impl Session {
    /// `None`: здесь запоминать нечего, пусть работает dotnet.
    fn open(order: Order, real: PathBuf, current: PathBuf) -> io::Result<Option<Self>> {
        let mut times = Times::new();
        let Some(root) = current
            .ancestors()
            .find(|folder| folder.join(".git").exists())
            .map(Path::to_path_buf)
        else {
            return Ok(None);
        };
        let folder = paths::home()?.join("cache/publish");
        paths::private_dir(&folder)?;
        let place = &text_hash(root.as_os_str().as_encoded_bytes())[..24];
        let state_file = folder.join("roots").join(format!("{place}.json"));
        fs::create_dir_all(state_file.parent().unwrap())?;
        // Две команды в одной рабочей копии идут по очереди: вторая видит готовое первой.
        let lock = fs::File::create(state_file.with_extension("lock"))?;
        lock.lock()?;
        let restore = if order.verb == Verb::Restore {
            let lock = fs::File::create(state_file.with_extension("restore"))?;
            lock.lock()?;
            Some(lock)
        } else {
            None
        };
        let state: State = fs::read(&state_file)
            .ok()
            .and_then(|data| serde_json::from_slice(&data).ok())
            .unwrap_or_default();
        let mut hashes = Hashes::load(folder.join("hashes"));
        if let Some(output) = &order.output {
            Aside::recover(output)?;
        }
        times.mark("load");

        let before = Snapshot::take(&root, &order, &state, &mut hashes)?;
        times.mark("inputs");
        let environment = outside::environment(&real, &before.tree.text);
        let stamps = stamp::among(&order.properties, &before.commit.head);
        let key = key_of(&order, &root, &current, &stamps);
        Ok(Some(Self {
            order,
            real,
            root,
            store: Store {
                folder: folder.clone(),
            },
            folder,
            state_file,
            state,
            hashes,
            environment,
            stamps,
            key,
            before,
            times,
            late: None,
            lock: Some(lock),
            _restore: restore,
        }))
    }

    fn run(mut self, args: &[OsString]) -> ExitCode {
        let reason = match self.look_up() {
            Ok(None) => {
                if let Err(error) = self.hashes.save() {
                    eprintln!("{PREFIX} {error}");
                }
                self.times.mark("total");
                self.times.write(self.order.verb, "ours");
                if let Some(late) = self.late.take()
                    && let Some(lock) = late.front.try_lock()
                {
                    drop(self);
                    detach(move || {
                        let _ = late.front.analyzers(&late.news, &late.root);
                        drop(lock);
                    });
                }
                return ExitCode::SUCCESS;
            }
            Ok(Some(reason)) => reason,
            Err(error) => error.to_string(),
        };
        eprintln!(
            "{PREFIX} running dotnet {}: {reason}",
            self.order.verb.name()
        );
        if let Ok(note) = fs::read_to_string(self.note()) {
            eprintln!("{PREFIX} the result of the last run was not kept: {note}");
        }
        self.build(args)
    }

    /// Почему не запомнилась прошлая команда: это стало известно уже после её ответа.
    fn note(&self) -> PathBuf {
        self.state_file
            .with_extension(format!("{}.note", self.order.verb.name()))
    }

    /// `None`: готово, результат на месте. Иначе причина, почему нужна настоящая команда.
    fn look_up(&mut self) -> io::Result<Option<String>> {
        let mut first: Option<(usize, String)> = None;
        // Чем дальше сравнение дошло, тем понятнее причина.
        let mut miss = |depth: usize, reason: String| {
            if first.as_ref().is_none_or(|(known, _)| *known < depth) {
                first = Some((depth, reason));
            }
        };
        let mut outside: Vec<(Needs, String)> = Vec::new();
        let (tree, packages) = (
            text_hash(self.before.listing.as_bytes()),
            text_hash(self.before.packages.as_bytes()),
        );
        let mut candidates = self.store.find(&self.key);
        if candidates.is_empty() {
            return Ok(Some(
                "no earlier run of this command on this machine".into(),
            ));
        }
        // Запись с тем же штампом отдаётся как есть, поэтому такие первыми.
        candidates.sort_by_key(|(_, record)| {
            (
                record.stamps != self.stamps,
                record
                    .commit
                    .as_ref()
                    .is_some_and(|commit| !self.is_commit(commit)),
            )
        });
        for (path, record) in candidates {
            if record.tree != tree {
                let old = fs::read_to_string(path.with_extension("tree")).unwrap_or_default();
                miss(
                    0,
                    named(
                        &tree::difference(&old, &self.before.listing),
                        "the sources differ",
                    ),
                );
                continue;
            }
            if let Some(reason) = self.stranger(&record) {
                miss(0, reason);
                continue;
            }
            if record.packages != packages {
                let old = fs::read_to_string(path.with_extension("packages")).unwrap_or_default();
                miss(
                    1,
                    named(
                        &tree::difference(&old, &self.before.packages),
                        "the restored packages differ",
                    ),
                );
                continue;
            }
            if record.environment != self.environment && !planted("environment") {
                let changed: BTreeSet<&String> = record
                    .environment
                    .iter()
                    .filter(|(name, value)| self.environment.get(*name) != Some(value))
                    .map(|(name, _)| name)
                    .chain(
                        self.environment
                            .keys()
                            .filter(|name| !record.environment.contains_key(*name)),
                    )
                    .collect();
                miss(
                    2,
                    format!(
                        "the environment differs: {}",
                        changed
                            .into_iter()
                            .take(3)
                            .cloned()
                            .collect::<Vec<_>>()
                            .join(", ")
                    ),
                );
                continue;
            }
            if !record.bound.is_empty() && record.root != self.root && !planted("bound") {
                miss(
                    4,
                    format!("built in {}, and {}", record.root.display(), record.bound),
                );
                continue;
            }
            let is_other_commit = record
                .commit
                .as_ref()
                .is_some_and(|commit| !self.is_commit(commit))
                && !planted("commit");
            if is_other_commit
                && (!record.is_renewable || record.servers != self.before.commit.servers)
            {
                miss(3, format!("another commit, and {}", record.commit_reason));
                continue;
            }
            let state = match outside.iter().find(|(needs, _)| *needs == record.needs) {
                Some((_, state)) => state.clone(),
                None => {
                    let state =
                        outside::listing(&self.root, &self.real, &record.needs, &mut self.hashes)?;
                    outside.push((record.needs.clone(), state.clone()));
                    state
                }
            };
            self.times.mark("outside");
            if record.outside != text_hash(state.as_bytes()) {
                let old = fs::read_to_string(path.with_extension("outside")).unwrap_or_default();
                miss(
                    5,
                    named(
                        &tree::difference(&old, &state),
                        "the tools or packages differ",
                    ),
                );
                continue;
            }
            let mut record = record;
            if record.stamps == self.stamps
                && !is_other_commit
                && let Some(key) = &record.front
            {
                let news = values(&record.stamps, &record.questions);
                let front = Asked::open(&self.folder, key, &self.real)?;
                match front.is_asked(&news) {
                    Ok(true) => {}
                    // Прошлый раз спросить не успели.
                    Ok(false) => {
                        self.late = Some(Late {
                            front,
                            news,
                            root: self.root.clone(),
                        });
                    }
                    Err(error) => {
                        miss(6, format!("the stamp or commit is new, and {error}"));
                        continue;
                    }
                }
            }
            if record.stamps != self.stamps || is_other_commit {
                if record.stamps != self.stamps && !record.stamp_refusal.is_empty() {
                    miss(
                        6,
                        format!(
                            "the property {} has a new value, and {}",
                            self.stamps.first().map_or("", |stamp| stamp.name.as_str()),
                            record.stamp_refusal
                        ),
                    );
                    continue;
                }
                match self.renew(&record, is_other_commit) {
                    Ok((stamped, late)) => {
                        record = stamped;
                        self.late = late;
                    }
                    Err(error) => {
                        miss(
                            6,
                            format!(
                                "the new stamp or commit cannot be written into the finished files: {error}"
                            ),
                        );
                        continue;
                    }
                }
                self.times.mark("stamp");
                self.store.remember(
                    &self.key,
                    &record,
                    &[
                        ("tree", &self.before.listing),
                        ("packages", &self.before.packages),
                        ("outside", &state),
                    ],
                )?;
            }
            // Восстановление с чистого места спросило бы сеть, а повторное на своём месте её не спрашивает, и наше тоже.
            if self.order.verb == Verb::Restore
                && let Some(reason) = self.asks_the_network(&record)
                && !self.is_in_place(&record)?
            {
                miss(8, reason);
                continue;
            }
            let count = match self.deliver(&record) {
                Ok(count) => count,
                Err(error) => {
                    miss(7, error.to_string());
                    continue;
                }
            };
            // Пока файлы раскладывались, исходники могли измениться: отвечать надо о том, что на диске сейчас.
            let after =
                Snapshot::take_files(&self.root, &self.order, &self.state, &mut self.hashes)?;
            if after.listing != self.before.listing
                || after.packages != self.before.packages
                || after.tree.ignored != self.before.tree.ignored
            {
                return Ok(Some("the sources changed during the command".into()));
            }
            // Время записи — время последнего использования.
            let _ = fs::File::options()
                .append(true)
                .open(&path)
                .and_then(|file| file.set_modified(SystemTime::now()));
            self.say(&record, count);
            return Ok(None);
        }
        Ok(first.map(|(_, reason)| reason))
    }

    /// Собрано ли для этого коммита.
    fn is_commit(&self, commit: &str) -> bool {
        commit == self.before.commit.tags || commit == self.before.commit.all
    }

    /// Те ли ещё исходники, что в начале команды.
    fn is_same(&self) -> bool {
        let mut hashes = Hashes::load(self.folder.join("hashes"));
        Snapshot::take_files(&self.root, &self.order, &self.state, &mut hashes)
            .is_ok_and(|now| now.listing == self.before.listing)
    }

    /// Та же запись с теперешними штампами и ответами git.
    fn renew(&self, record: &Record, is_other_commit: bool) -> io::Result<(Record, Option<Late>)> {
        if record.stamps.len() != self.stamps.len() {
            return Err(io::Error::other("there is another number of them"));
        }
        // Несменившиеся значения тоже участвуют: место внутри них не принадлежит другому, более короткому.
        let mut changes: Vec<(String, String)> = record
            .stamps
            .iter()
            .zip(&self.stamps)
            .map(|(old, new)| (old.value.clone(), new.value.clone()))
            .collect();
        let mut questions = record.questions.clone();
        let answers = if is_other_commit {
            commit::answers(&questions, &self.root)?
        } else {
            questions
                .iter()
                .map(|question| question.value.clone())
                .collect()
        };
        for (question, new) in questions.iter_mut().zip(answers) {
            let old = std::mem::replace(&mut question.value, new.clone());
            if question.is_unique {
                changes.push((old, new));
            }
        }
        let front = record
            .front
            .as_ref()
            .map(|key| Asked::open(&self.folder, key, &self.real))
            .transpose()?;
        let news = values(&self.stamps, &questions);
        let (result, answer) = thread::scope(|scope| {
            let asked = scope.spawn(|| {
                front.as_ref().map_or(Ok(()), |front| {
                    front.generators(&news, &self.root, &mut || self.is_same())
                })
            });
            let result = stamp::apply(
                &self.store,
                record,
                &changes,
                &self.root,
                &self.folder.join("tmp"),
            );
            (result, asked.join().unwrap())
        });
        answer?;
        let mut result = result?;
        result.stamps.clone_from(&self.stamps);
        result.questions = questions;
        if is_other_commit {
            result.commit = Some(self.before.commit.tags.clone());
        }
        let late = front.map(|front| Late {
            front,
            news,
            root: self.root.clone(),
        });
        Ok((result, late))
    }

    /// Ответ сети мог смениться: вышла новая версия под плавающий номер или у пакета нашли уязвимость. Сутки такой ответ считается прежним.
    fn asks_the_network(&self, record: &Record) -> Option<String> {
        self.asks_the_network_at(record.built)
    }

    fn asks_the_network_at(&self, built: u64) -> Option<String> {
        const DAY: u64 = 24 * 3600;
        let age = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map_or(0, |time| time.as_secs())
            .saturating_sub(built);
        if age < DAY || planted("yesterday") {
            return None;
        }
        let text = &self.before.tree.text;
        let has_audit = !text.contains("<nugetaudit>false</nugetaudit>");
        let is_floating = text.split("version=\"").skip(1).any(|rest| {
            rest.split('"')
                .next()
                .is_some_and(|version| version.contains('*'))
        });
        if is_floating {
            Some("a package has a floating version, and the answer is older than a day".into())
        } else {
            has_audit.then(|| {
                "the packages were last checked for vulnerabilities more than a day ago".into()
            })
        }
    }

    /// Файлы восстановления уже такие, какие положили бы мы.
    fn is_in_place(&mut self, record: &Record) -> io::Result<bool> {
        if record.root != self.root {
            return Ok(false);
        }
        let paths: Vec<PathBuf> = record
            .files
            .iter()
            .map(|file| self.root.join(&file.name))
            .collect();
        Ok(self
            .hashes
            .of(&paths)?
            .iter()
            .zip(&record.files)
            .all(|(found, file)| found.is_some_and(|found| hex(&found.hash) == file.hash)))
    }

    /// Файл, которого git не хранит и который для этой записи не тот. Плоды прошлых сборок не в счёт.
    fn stranger(&self, record: &Record) -> Option<String> {
        if planted("products") {
            return None;
        }
        let now = &self.before.tree.ignored;
        let is_seen = |name: &String| self.order.verb == Verb::Publish || is_for_restore(name);
        let changed = record
            .ignored
            .iter()
            .filter(|(name, _)| is_seen(name))
            .find(|(name, value)| now.get(*name) != Some(value))
            .map(|(name, _)| format!("the sources differ: {name} changed"));
        changed.or_else(|| {
            now.iter()
                .filter(|(name, _)| is_seen(name) && !record.ignored.contains_key(*name))
                .find(|(name, value)| {
                    record.products.get(*name) != Some(value)
                        && !self.state.products.contains(&format!("{name}\t{value}"))
                })
                .map(|(name, _)| format!("the sources differ: {name} is new"))
        })
    }

    /// Делит файлы, которых git не хранит, на входы и плоды этой сборки.
    fn sort_ignored(&self, after: &Tree) -> io::Result<[BTreeMap<String, String>; 2]> {
        let before = &self.before.tree.ignored;
        if let Some(name) = before
            .keys()
            .find(|name| !after.ignored.contains_key(*name))
        {
            return Err(io::Error::other(format!(
                "{name} disappeared during the build"
            )));
        }
        let (mut inputs, mut products) = (BTreeMap::new(), BTreeMap::new());
        for (name, value) in &after.ignored {
            let is_product = match before.get(name) {
                Some(old) if old == value => {
                    self.state.products.contains(&format!("{name}\t{value}"))
                }
                // Исходник, который был и сменился во время сборки, мог сменить и пользователь.
                Some(_) if tree::is_source(name) => {
                    return Err(io::Error::other(format!("{name} changed during the build")));
                }
                _ => true,
            };
            if is_product {
                products.insert(name.clone(), value.clone());
            } else {
                inputs.insert(name.clone(), value.clone());
            }
        }
        Ok([inputs, products])
    }

    fn say(&self, record: &Record, count: usize) {
        let (from, to) = (record.root.to_string_lossy(), self.root.to_string_lossy());
        for warning in record.warnings.iter().filter(|_| !planted("warnings")) {
            println!("{}", warning.replace(from.as_ref(), &to));
        }
        let place = if count == 0 {
            "everything is in place".into()
        } else {
            format!("{count} files put in place")
        };
        let clock = if record.reads_clock {
            ", and so is any build time that the project writes into the program"
        } else {
            ""
        };
        match self.order.verb {
            Verb::Restore => println!("{PREFIX} packages are restored, {place}"),
            Verb::Publish => println!(
                "{PREFIX} published to {}, {place}; built {} ago in {:.0} s, by the same command from the same inputs{clock}",
                self.output(record).display(),
                ago(record.built),
                record.took
            ),
        }
    }

    fn output(&self, record: &Record) -> PathBuf {
        let _ = record;
        self.order
            .output
            .clone()
            .unwrap_or_else(|| self.root.clone())
    }

    /// Раскладывает результат. Файлы прошлого результата, которых в этом нет, уходят, а чужие остаются.
    fn deliver(&mut self, record: &Record) -> io::Result<usize> {
        if self.order.verb == Verb::Restore {
            return self.deliver_restore(record);
        }
        let output = self.output(record);
        let files: Vec<(PathBuf, Stored)> = record
            .files
            .iter()
            .map(|file| (output.join(&file.name), file.clone()))
            .collect();
        let count = self.store.deliver(&files, &mut self.hashes)?;
        let names: BTreeMap<String, String> = record
            .files
            .iter()
            .map(|file| (file.name.clone(), file.hash.clone()))
            .collect();
        let mut removed = 0;
        for (name, hash) in self
            .state
            .outputs
            .get(&output)
            .into_iter()
            .flatten()
            .filter(|(name, _)| !names.contains_key(*name))
        {
            let path = output.join(name);
            if path.is_file() && hex(&hash_file(&path)?) == *hash && !planted("leftover") {
                fs::remove_file(&path)?;
                removed += 1;
            }
        }
        if self.state.outputs.get(&output) != Some(&names) {
            self.state.outputs.insert(output, names);
            self.save_state()?;
        }
        Ok(count + removed)
    }

    /// Файлы восстановления называют полные пути. В другой рабочей копии корень в них заменяется, а отпечаток NuGet остаётся соседским:
    /// он не совпадёт, и настоящее восстановление, если до него дойдёт, проверит всё заново.
    fn deliver_restore(&mut self, record: &Record) -> io::Result<usize> {
        if record.root == self.root || planted("root") {
            let files: Vec<(PathBuf, Stored)> = record
                .files
                .iter()
                .map(|file| (self.root.join(&file.name), file.clone()))
                .collect();
            return self.store.deliver(&files, &mut self.hashes);
        }
        let (from, to) = (json_path(&record.root), json_path(&self.root));
        let mut count = 0;
        for file in &record.files {
            let data = fs::read(self.store.blob(&file.hash))?;
            if text_hash(&data) != file.hash {
                return Err(io::Error::other(format!(
                    "the stored copy of {} is damaged",
                    file.name
                )));
            }
            let text = replace_root(
                &String::from_utf8(data).map_err(io::Error::other)?,
                &from,
                &to,
            );
            let path = self.root.join(&file.name);
            if fs::read(&path).is_ok_and(|now| now == text.as_bytes()) {
                continue;
            }
            write_whole(&path, text.as_bytes())?;
            count += 1;
        }
        Ok(count)
    }

    fn save_state(&self) -> io::Result<()> {
        write_whole(
            &self.state_file,
            serde_json::to_string(&self.state)?.as_bytes(),
        )
    }

    // Настоящая команда

    fn build(mut self, args: &[OsString]) -> ExitCode {
        let log = self
            .folder
            .join("tmp")
            .join(format!("{}.log", std::process::id()));
        let logger = logger();
        let mut words = args.to_vec();
        let cached_outside = match self.refresh() {
            Ok(outside) => outside,
            Err(error) => {
                eprintln!("{PREFIX} {error}");
                None
            }
        };
        if self.can_skip_restore(cached_outside.as_ref()) {
            words.push("--no-restore".into());
        }
        if let Some(logger) = &logger {
            let _ = fs::create_dir_all(log.parent().unwrap());
            words.push(
                format!(
                    "-logger:Sfah.Publish.PublishLogger,{};{}",
                    logger.display(),
                    log.display()
                )
                .into(),
            );
        }
        let output =
            self.order.output.clone().filter(|output| {
                self.order.verb == Verb::Publish && !self.root.starts_with(output)
            });
        let ours = output
            .as_ref()
            .and_then(|output| self.state.outputs.get(output))
            .cloned()
            .unwrap_or_default();
        let aside = match output
            .map(|output| Aside::take(&output, (!ours.is_empty()).then_some(&ours)))
            .transpose()
        {
            Ok(aside) => aside,
            Err(error) => {
                eprintln!("{PREFIX} {error}");
                return ExitCode::from(1);
            }
        };
        self.times.mark("ready");
        let (began, clock) = (now(), Instant::now());
        let mut command = Command::new(&self.real);
        command.args(&words).env(INSIDE, "1").env_remove(TIMES);
        crate::cross::apply_env(&mut command, args);
        let status = match wait_for(&mut command) {
            Ok(status) => status,
            Err(error) => {
                eprintln!("{PREFIX} {}: {error}", self.real.display());
                if let Some(Err(error)) = aside.map(|aside| aside.put_back(&BTreeMap::new())) {
                    eprintln!("{PREFIX} {error}");
                }
                return ExitCode::from(126);
            }
        };
        let took = clock.elapsed().as_secs_f64();
        self.times.mark("command");
        let captured = status.success().then(|| match logger {
            Some(_) => self.capture(&log, began, took),
            None => Err(io::Error::other("the logger is missing beside the program")),
        });
        // После снимка: возвращённый файл выглядел бы новым.
        let stale = if status.success() {
            ours
        } else {
            BTreeMap::new()
        };
        if let Some(Err(error)) = aside.map(|aside| aside.put_back(&stale)) {
            eprintln!("{PREFIX} {error}");
        }
        let _ = fs::remove_file(&log);
        let _ = fs::remove_file(self.note());
        self.times.mark("captured");
        self.times.write(self.order.verb, "stock, kept");
        match captured {
            Some(Ok(captured)) => detach(move || self.keep(captured)),
            Some(Err(error)) => {
                eprintln!("{PREFIX} the result is not kept: {error}");
                let _ = self.hashes.save();
            }
            None => _ = self.hashes.save(),
        }
        code(status)
    }

    /// Можно ли добавить `--no-restore` к `dotnet publish`: изменился только код, все файлы проектов, среда и `obj/` прежние.
    fn can_skip_restore(&mut self, cached_outside: Option<&(Needs, String)>) -> bool {
        if self.order.verb != Verb::Publish || self.order.no_restore || planted("restore") {
            return false;
        }
        if self
            .order
            .properties
            .iter()
            .any(|(name, _)| name.to_ascii_lowercase().starts_with("restore"))
        {
            return false;
        }
        let Some(saved) = self.state.restored.get(&self.key).cloned() else {
            return false;
        };
        if saved.files.is_empty() || saved.needs.is_opaque {
            return false;
        }
        if self.asks_the_network_at(saved.built).is_some() {
            return false;
        }
        let restore_tree = text_hash(self.before.tree.listing_for_restore().as_bytes());
        if restore_tree != saved.tree {
            return false;
        }
        let restore_ignored: BTreeMap<String, String> = self
            .before
            .tree
            .ignored
            .iter()
            .filter(|(name, _)| is_for_restore(name))
            .map(|(k, v)| (k.clone(), v.clone()))
            .collect();
        if restore_ignored != saved.ignored {
            return false;
        }
        let paths: Vec<PathBuf> = saved
            .files
            .keys()
            .map(|name| self.root.join(name))
            .collect();
        let Ok(found) = self.hashes.of(&paths) else {
            return false;
        };
        let files_match = found
            .iter()
            .zip(saved.files.values())
            .all(|(found, expected)| found.is_some_and(|f| hex(&f.hash) == *expected));
        if !files_match {
            return false;
        }
        let outside = match cached_outside {
            Some((needs, state)) if *needs == saved.needs => state.clone(),
            _ => match outside::listing(&self.root, &self.real, &saved.needs, &mut self.hashes) {
                Ok(state) => state,
                Err(_) => return false,
            },
        };
        self.observed_hash(&outside) == saved.state
    }

    /// Обновляет время файлам, правку которых MSBuild по времени не заметил бы: иначе в хранилище попал бы устаревший результат.
    fn refresh(&mut self) -> io::Result<Option<(Needs, String)>> {
        if self.order.verb == Verb::Restore
            || !self
                .before
                .tree
                .projects
                .iter()
                .any(|project| has_results(&project.join("obj")))
        {
            return Ok(None);
        }
        let (observed, cached_outside) = match self.state.observed.clone() {
            Some(observed) => {
                let (needs, outside, state) = self.observed_state(None)?;
                let matched = (observed.state == state).then_some(observed);
                (matched, Some((needs, outside)))
            }
            None => (None, None),
        };
        let mut count = 0;
        // Сначала то, чего git не хранит: плод прошлой сборки не должен стать новее своих исходников.
        let tree = &self.before.tree;
        for name in tree
            .ignored
            .keys()
            .chain(tree.entries.iter().map(|entry| &entry.name))
            .filter(|_| !planted("refresh"))
        {
            let path = self.root.join(name);
            let Ok(data) = fs::metadata(&path) else {
                continue;
            };
            let stat = hashes::Stat::of(&data);
            if data.is_file()
                && observed.as_ref().is_none_or(|observed| {
                    stat.changed > observed.ended && stat.modified <= observed.ended
                })
            {
                store::set_modified(&path, now())?;
                count += 1;
            }
        }
        if count > 0 && observed.is_none() {
            eprintln!(
                "{PREFIX} it is not known what the present obj folders were built from, so everything is compiled once"
            );
        }
        Ok(cached_outside)
    }

    fn observed_hash(&self, outside: &str) -> String {
        text_hash(format!("{}\n{:?}\n{outside}", self.key, self.environment).as_bytes())
    }

    /// Команда без штампов, окружение и внешнее. Внешнее берётся с нуждами последней записи: до сборки свои ещё неизвестны.
    fn observed_state(&mut self, needs: Option<&Needs>) -> io::Result<(Needs, String, String)> {
        let last = needs
            .cloned()
            .or_else(|| {
                self.store
                    .find(&self.key)
                    .into_iter()
                    .next()
                    .map(|(_, record)| record.needs)
            })
            .unwrap_or_default();
        let outside = outside::listing(&self.root, &self.real, &last, &mut self.hashes)?;
        let hash = self.observed_hash(&outside);
        Ok((last, outside, hash))
    }

    /// Часть работы до ответа: проверить, что запоминать можно, и снять всё, что может смениться.
    fn capture(&mut self, log: &Path, began: i64, took: f64) -> io::Result<Captured> {
        let refuse = |reason: String| Err(io::Error::other(reason));
        let facts = Facts::read(log)?;
        if !facts.is_finished {
            return refuse("the record of the build is incomplete".into());
        }
        let is_restore = self.order.verb == Verb::Restore;
        let output = self.order.output.clone();
        if !is_restore {
            let Some(output) = &output else {
                return refuse("the output folder is not named with -o".into());
            };
            if output == &self.root || self.root.starts_with(output) {
                return refuse("the output folder contains the sources".into());
            }
            self.state.outputs.entry(output.clone()).or_default();
        }
        let ended = now();
        let after = Snapshot::take(&self.root, &self.order, &self.state, &mut self.hashes)?;
        if after.listing != self.before.listing && !planted("race") {
            return refuse(named(
                &tree::difference(&self.before.listing, &after.listing),
                "the sources changed during the build",
            ));
        }
        if !is_restore && after.packages != self.before.packages {
            return refuse("packages were restored during the build".into());
        }
        if after.commit.all != self.before.commit.all {
            return refuse("the commit changed during the build".into());
        }
        let ignored = self.sort_ignored(&after.tree)?;
        let involved: Vec<PathBuf> = facts
            .projects
            .iter()
            .filter_map(|project| project.parent())
            .filter(|folder| folder.starts_with(&self.root))
            .map(Path::to_path_buf)
            .collect::<BTreeSet<_>>()
            .into_iter()
            .collect();
        if let Some(stranger) = facts.projects.iter().find(|project| {
            !project.starts_with(&self.root)
                && project
                    .extension()
                    .is_some_and(|name| name.to_string_lossy().ends_with("proj"))
                && !project.starts_with(self.real.parent().unwrap())
        }) {
            return refuse(format!(
                "{} lies outside of the repository",
                stranger.display()
            ));
        }
        self.times.mark("sources");
        let needs = facts.needs(&self.root, &self.real, &involved, &self.before.tree.text)?;

        let (base, names) = match &output {
            Some(output) if !is_restore => (output.clone(), self.published(output, &facts, began)?),
            _ => (self.root.clone(), restored(&self.root, &involved)?),
        };
        if names.is_empty() {
            return refuse("it wrote nothing that is known".into());
        }
        self.times.mark("needs");
        let folder = self
            .folder
            .join("tmp")
            .join(format!("{}-captured", std::process::id()));
        let restored_files = if !is_restore && !self.order.no_restore && !needs.is_opaque {
            let names = restored(&self.root, &involved)?;
            let paths: Vec<PathBuf> = names.iter().map(|name| self.root.join(name)).collect();
            let found = self.hashes.of(&paths)?;
            names
                .into_iter()
                .zip(found)
                .filter_map(|(name, found)| found.map(|f| (name, hex(&f.hash))))
                .collect()
        } else {
            BTreeMap::new()
        };
        let mut captured = Captured {
            facts,
            ignored,
            needs,
            base,
            names,
            stats: Vec::new(),
            folder,
            questions: Ok(Vec::new()),
            heads: Vec::new(),
            keys: Vec::new(),
            front: front::Inputs::default(),
            compiles: BTreeMap::new(),
            restored_files,
            ended,
            took,
        };
        fs::create_dir_all(&captured.folder)?;
        let pairs: Vec<(PathBuf, PathBuf)> = captured
            .names
            .iter()
            .enumerate()
            .map(|(at, name)| (captured.base.join(name), captured.copy(at)))
            .collect();
        captured.stats = each(&pairs, |(file, copy)| {
            if file == copy {
                return Ok(hashes::Stat::of(&fs::metadata(file)?));
            }
            capture(file, copy)
        })?;
        self.times.mark("copies");
        if is_restore {
            return Ok(captured);
        }
        let dotnet = self.real.parent().unwrap();
        captured.compiles = self.compiles(&captured.facts);
        let sources: BTreeSet<PathBuf> = self
            .before
            .tree
            .entries
            .iter()
            .map(|entry| &entry.name)
            .chain(captured.ignored[0].keys())
            .map(|name| self.root.join(name))
            .collect();
        captured.front = front::inputs(
            &captured.facts,
            &captured.compiles,
            &self.root,
            dotnet,
            |path| sources.contains(path),
            &captured.folder.join("front"),
        )?;
        self.times.mark("front");
        captured.questions =
            commit::questions(&captured.facts, &self.before.tree, &self.root, dotnet)?;
        captured.heads = tree::trees(&self.root)?
            .iter()
            .map(|tree| Ok(Commit::read_head(tree)?[..7].to_owned()))
            .collect::<io::Result<_>>()?;
        captured.keys = commit::keys(&captured.facts, &self.root)
            .iter()
            .map(|name| fs::read(self.root.join(name)))
            .collect::<io::Result<_>>()?;
        Ok(captured)
    }

    fn compiles_file(&self) -> PathBuf {
        self.state_file.with_extension("compiles")
    }

    /// Команды компилятора всех проектов: теперешние, а для пропущенных те, с которыми он работал в прошлый раз.
    fn compiles(&self, facts: &Facts) -> BTreeMap<PathBuf, Vec<String>> {
        let mut known: BTreeMap<PathBuf, Vec<String>> = fs::read(self.compiles_file())
            .ok()
            .and_then(|data| serde_json::from_slice(&data).ok())
            .unwrap_or_default();
        known.retain(|project, _| facts.skipped.contains(project) && !planted("front-skipped"));
        for (project, lines) in &facts.compiles {
            let all = known.entry(project.clone()).or_default();
            for line in lines {
                if !all.contains(line) {
                    all.push(line.clone());
                }
            }
        }
        known
    }

    /// Часть работы после ответа.
    fn keep(mut self, mut captured: Captured) {
        if planted("capture") {
            thread::sleep(std::time::Duration::from_secs(1));
        }
        if self.order.verb == Verb::Restore {
            // Следующая команда — публикация, и ждать ей нечего.
            self.lock = None;
        } else {
            // Восстановление перед нами уже посчитало пакеты.
            self.hashes.refresh();
        }
        let result = self.store_all(&mut captured);
        let _ = self.hashes.save();
        let _ = match &result {
            Ok(_) => fs::remove_file(self.note()),
            Err(error) => fs::write(self.note(), error.to_string()),
        };
        drop(captured);
        // Запись и хеши уже на диске: следующая команда может идти, пока идут уборка и первый прогон генераторов.
        self.lock = None;
        if result.is_ok() {
            let _ = self.store.clean();
        }
        if let Ok(Some(key)) = result {
            let _ = Asked::open(&self.folder, &key, &self.real)
                .and_then(|front| front.first(&self.root, &mut || self.is_same()));
        }
    }

    /// Отдаёт имя набора проектов, генераторы которых видят штамп или коммит.
    fn store_all(&mut self, captured: &mut Captured) -> io::Result<Option<String>> {
        let is_restore = self.order.verb == Verb::Restore;
        let outside = outside::listing(&self.root, &self.real, &captured.needs, &mut self.hashes)?;
        self.times.mark("outside");
        let places: Vec<usize> = (0..captured.names.len()).collect();
        let (raw_hashes, files, file_traces): (Vec<Hash>, Vec<Stored>, Vec<FileTrace>) =
            if is_restore {
                let hashed: Vec<(Hash, Stored)> = each(&places, |at| {
                    let hash = hash_file(&captured.copy(*at))?;
                    Ok((
                        hash,
                        Stored {
                            name: captured.names[*at].clone(),
                            hash: hex(&hash),
                            mode: captured.stats[*at].mode & 0o777,
                            modified: captured.stats[*at].modified,
                        },
                    ))
                })?;
                let mut raw = Vec::with_capacity(hashed.len());
                let mut stored = Vec::with_capacity(hashed.len());
                for (h, s) in hashed {
                    raw.push(h);
                    stored.push(s);
                }
                (raw, stored, Vec::new())
            } else {
                // Читаем каждый файл результата один раз в нескольких потоках: одновременно считаем SHA-256 и ищем следы.
                let root = self.root.to_string_lossy();
                let stamps: Vec<&str> = self
                    .stamps
                    .iter()
                    .map(|stamp| stamp.value.as_str())
                    .collect();
                let q_values: Option<Vec<&str>> = captured.questions.as_ref().ok().map(|qs| {
                    qs.iter()
                        .filter(|q| q.is_unique)
                        .map(|q| q.value.as_str())
                        .collect()
                });
                let stamps_and_q: Option<Vec<&str>> = q_values
                    .as_ref()
                    .map(|vals| [stamps.as_slice(), vals.as_slice()].concat());
                let scanned: Vec<(Hash, Stored, FileTrace)> = each(&places, |at| {
                    let name = &captured.names[*at];
                    let data = fs::read(captured.copy(*at))?;
                    let hash = sha256(&data);
                    let trace = trace_file(
                        name,
                        &data,
                        &root,
                        &stamps,
                        q_values.as_deref(),
                        stamps_and_q.as_deref(),
                        &captured.heads,
                        &captured.keys,
                    );
                    Ok((
                        hash,
                        Stored {
                            name: name.clone(),
                            hash: hex(&hash),
                            mode: captured.stats[*at].mode & 0o777,
                            modified: captured.stats[*at].modified,
                        },
                        trace,
                    ))
                })?;
                let mut raw = Vec::with_capacity(scanned.len());
                let mut stored = Vec::with_capacity(scanned.len());
                let mut traces = Vec::with_capacity(scanned.len());
                for (h, s, t) in scanned {
                    raw.push(h);
                    stored.push(s);
                    traces.push(t);
                }
                (raw, stored, traces)
            };
        let mut record = Record {
            version: store::VERSION,
            root: self.root.clone(),
            built: SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map_or(0, |time| time.as_secs()),
            took: captured.took,
            tree: text_hash(self.before.listing.as_bytes()),
            packages: text_hash(self.before.packages.as_bytes()),
            ignored: std::mem::take(&mut captured.ignored[0]),
            products: std::mem::take(&mut captured.ignored[1]),
            outside: text_hash(outside.as_bytes()),
            environment: self.environment.clone(),
            needs: captured.needs.clone(),
            commit: None,
            commit_reason: String::new(),
            is_renewable: false,
            questions: Vec::new(),
            servers: self.before.commit.servers.clone(),
            stamps: self.stamps.clone(),
            stamp_refusal: String::new(),
            stamped: Vec::new(),
            keys: commit::keys(&captured.facts, &self.root),
            front: None,
            bound: String::new(),
            reads_clock: [
                "datetime]::",
                "datetimeoffset]::",
                "guid]::newguid",
                "[system.random]",
            ]
            .iter()
            .any(|clock| self.before.tree.text.contains(clock)),
            files,
            warnings: captured.facts.warnings.clone(),
        };
        if !is_restore {
            self.trace(&mut record, captured, file_traces)?;
            if record.stamp_refusal.is_empty() {
                record.stamp_refusal = stamp::refusal(
                    &self.stamps,
                    &self.before.tree.text,
                    &captured.facts.imports,
                    &self.root,
                    self.real.parent().unwrap(),
                )?;
            }
        }
        self.times.mark("trace");
        let adopted = each(&places, |at| {
            if planted("capture") {
                self.store.put(&captured.copy(*at), &record.files[*at].hash)
            } else {
                self.store
                    .adopt(&captured.copy(*at), &record.files[*at].hash)
            }
        })?;
        for ((blob, stat), hash) in adopted.into_iter().zip(raw_hashes) {
            self.hashes.record(blob, Found { stat, hash });
        }
        self.times.mark("store");
        self.store.remember(
            &self.key,
            &record,
            &[
                ("tree", &self.before.listing),
                ("packages", &self.before.packages),
                ("outside", &outside),
            ],
        )?;
        if !is_restore {
            let state = self.observed_hash(&outside);
            // Предел на случай сборки, которая каждый раз пишет новое.
            if self.state.products.len() > 20_000 {
                self.state.products.clear();
            }
            self.state.products.extend(
                record
                    .products
                    .iter()
                    .map(|(name, value)| format!("{name}\t{value}")),
            );
            self.state.observed = Some(Observed {
                ended: captured.ended,
                state: state.clone(),
            });
            if !captured.restored_files.is_empty() && !record.needs.is_opaque {
                let restore_ignored: BTreeMap<String, String> = self
                    .before
                    .tree
                    .ignored
                    .iter()
                    .filter(|(name, _)| is_for_restore(name))
                    .map(|(k, v)| (k.clone(), v.clone()))
                    .collect();
                self.state.restored.insert(
                    self.key.clone(),
                    RestoredState {
                        tree: text_hash(self.before.tree.listing_for_restore().as_bytes()),
                        ignored: restore_ignored,
                        state,
                        built: record.built,
                        files: std::mem::take(&mut captured.restored_files),
                        needs: record.needs.clone(),
                    },
                );
            }
            write_whole(
                &self.compiles_file(),
                &serde_json::to_vec(&captured.compiles)?,
            )?;
            self.state.outputs.insert(
                captured.base.clone(),
                record
                    .files
                    .iter()
                    .map(|file| (file.name.clone(), file.hash.clone()))
                    .collect(),
            );
            self.save_state()?;
        }
        Ok(record.front)
    }

    /// Файлы результата. То, что лежало в папке раньше и чего эта сборка не касалась, может быть остатком прошлой.
    fn published(&self, output: &Path, facts: &Facts, began: i64) -> io::Result<Vec<String>> {
        let mut files = Vec::new();
        list(output, &mut files)?;
        files.sort();
        let mut names = Vec::new();
        for path in files {
            if fs::symlink_metadata(&path)?.is_symlink() {
                return Err(io::Error::other(format!("{} is a link", path.display())));
            }
            let name = name_from(output, &path);
            if hashes::Stat::of(&fs::metadata(&path)?).changed >= began
                || facts.copies.contains(&path)
            {
                names.push(name);
            }
        }
        Ok(names)
    }

    /// Сводит следы пути рабочей копии, штампов и коммита, найденные в готовых файлах.
    fn trace(
        &self,
        record: &mut Record,
        captured: &mut Captured,
        file_traces: Vec<FileTrace>,
    ) -> io::Result<()> {
        let mut questions = std::mem::replace(&mut captured.questions, Ok(Vec::new()));
        let inputs = std::mem::take(&mut captured.front);
        let (facts, heads) = (&captured.facts, &captured.heads);
        let stamps: Vec<&str> = self
            .stamps
            .iter()
            .map(|stamp| stamp.value.as_str())
            .collect();
        let mut has_commit = None;
        let (mut refusal, mut found) = (None, BTreeSet::new());
        for (file, ft) in record.files.iter().zip(file_traces) {
            if record.bound.is_empty()
                && let Some(bound) = ft.bound
            {
                record.bound = bound;
            }
            if let Some(reason) = ft.stamp_refusal {
                record.stamp_refusal = reason;
            }
            if has_commit.is_none()
                && let Some(name) = ft.has_commit
            {
                has_commit = Some(name);
            }
            found.extend(ft.found);
            if let Some(reason) = ft.refusal {
                refusal = Some(reason);
            }
            if ft.is_stamped {
                record.stamped.push(file.name.clone());
            }
        }
        // Генератор мог взять коммит оттуда, откуда до программы он не дошёл: из атрибута сборки, который потом выброшен.
        let mut values = stamps.clone();
        values.extend(
            questions
                .iter()
                .flatten()
                .filter(|question| question.is_unique)
                .map(|question| question.value.as_str()),
        );
        let traces = inputs.trace(&stamps, &values, heads)?;
        found.extend(traces.found.iter().cloned());
        if let Some(name) = &traces.other {
            refusal = Some(format!("{name} contains it in another form"));
        }
        if has_commit.is_none() {
            has_commit.clone_from(&traces.commit);
        }
        if let Ok(all) = &mut questions {
            // Коммит, который SDK никуда не вписал, спрашивать незачем. А потерянный ответ значит, что мы посчитали его иначе, чем MSBuild.
            all.retain(|question| {
                question.arguments != ["rev-parse", "HEAD"]
                    || !question.steps.is_empty()
                    || found.contains(&question.value)
            });
            if let Some(lost) = all
                .iter()
                .find(|question| question.is_unique && !found.contains(&question.value))
            {
                refusal = Some(format!("{} is in none of the files", lost.value));
            }
        }
        let commit = &self.before.commit;
        let (value, reason, is_answered) = if record.needs.is_opaque {
            (
                Some(&commit.all),
                "a program or task of the build may have read it".to_owned(),
                false,
            )
        } else if facts.reads_branch(&self.root, &self.real, &self.before.tree.text)?
            && !planted("branch")
        {
            (
                Some(&commit.all),
                "the build uses the name of the branch".to_owned(),
                false,
            )
        } else if facts.git() == Some(false) {
            (Some(&commit.all), "the build runs git".to_owned(), false)
        } else if facts.git().is_some() {
            (Some(&commit.tags), "the build runs git".to_owned(), true)
        } else if let Some(name) = has_commit {
            (
                Some(&commit.tags),
                format!("{name} contains the commit id"),
                true,
            )
        } else if facts.links_sources() {
            (
                Some(&commit.tags),
                "SourceLink may have written the commit id".to_owned(),
                true,
            )
        } else {
            (None, String::new(), false)
        };
        record.commit = value.cloned();
        record.commit_reason = reason;
        if is_answered {
            match (questions, refusal) {
                (Ok(questions), None) => {
                    record.is_renewable = true;
                    record.questions = questions;
                }
                (Err(refusal), _) | (_, Some(refusal)) => {
                    record.commit_reason += ", and ";
                    record.commit_reason += &refusal;
                }
            }
        }
        let values = self
            .stamps
            .iter()
            .map(|stamp| (stamp.value.clone(), true))
            .chain(
                record
                    .questions
                    .iter()
                    .map(|question| (question.value.clone(), question.is_unique)),
            )
            .collect();
        match inputs.keep(&traces, values, &self.root, &self.folder)? {
            Ok(front) => record.front = front,
            Err(reason) => {
                record.is_renewable = false;
                if record.commit.is_none() {
                    record.commit = Some(commit.tags.clone());
                    "a source generator may have read it".clone_into(&mut record.commit_reason);
                }
                record.commit_reason += ", and ";
                record.commit_reason += &reason;
                record.stamp_refusal = reason;
            }
        }
        // Задача, меняющая сборки после компилятора, прочтёт в них и штамп.
        if record.needs.is_opaque && !planted("weaver") {
            record.stamp_refusal =
                "a program or task of the build may compute something from it".into();
        }
        Ok(())
    }
}

/// Следы пути, штампа и коммита в одном файле результата.
struct FileTrace {
    bound: Option<String>,
    stamp_refusal: Option<String>,
    has_commit: Option<String>,
    found: BTreeSet<String>,
    refusal: Option<String>,
    is_stamped: bool,
}

#[allow(clippy::too_many_arguments)]
fn trace_file(
    name: &str,
    data: &[u8],
    root: &str,
    stamps: &[&str],
    q_values: Option<&[&str]>,
    stamps_and_q: Option<&[&str]>,
    heads: &[String],
    keys: &[Vec<u8>],
) -> FileTrace {
    let mut ft = FileTrace {
        bound: None,
        stamp_refusal: None,
        has_commit: None,
        found: BTreeSet::new(),
        refusal: None,
        is_stamped: false,
    };
    let is_symbols = facts::is_symbols(name);
    if !is_symbols {
        let debug = facts::debug_paths(data);
        if facts::places(data, root)
            .iter()
            .any(|place| !debug.iter().any(|range| range.contains(place)))
        {
            ft.bound = Some(format!("{name} contains the path of its worktree"));
        }
    }
    match stamp::stamped(stamps, name, data, keys) {
        Ok(is_found) => ft.is_stamped = is_found,
        Err(reason) => ft.stamp_refusal = Some(reason),
    }
    let has_head = |values: &[&str]| {
        heads
            .iter()
            .any(|head| stamp::outside_of_stamps(data, head, values))
    };
    if has_head(stamps) {
        ft.has_commit = Some(name.to_owned());
    }
    // Отладочные сведения остаются от сборки, которая дала код: их коммит называет те же исходники.
    if let (Some(values), Some(both), false) = (q_values, stamps_and_q, is_symbols) {
        for place in stamp::find(data, values) {
            ft.found.insert(values[place.value].to_owned());
        }
        match stamp::stamped(values, name, data, keys) {
            Ok(is_found) => ft.is_stamped |= is_found,
            Err(reason) => ft.refusal = Some(reason),
        }
        if has_head(both) {
            ft.refusal = Some(format!("{name} contains it in another form"));
        }
    }
    ft
}

/// Значения записи в том порядке, в каком их знают генераторы.
fn values(stamps: &[Stamp], questions: &[commit::Question]) -> Vec<String> {
    stamps
        .iter()
        .map(|stamp| stamp.value.clone())
        .chain(questions.iter().map(|question| question.value.clone()))
        .collect()
}

impl Snapshot {
    fn take(root: &Path, order: &Order, state: &State, hashes: &mut Hashes) -> io::Result<Self> {
        Self::take_inner(root, order, state, hashes, true)
    }

    /// Снимок одних файлов рабочей копии без запросов к git о коммите, ветке и метках.
    fn take_files(
        root: &Path,
        order: &Order,
        state: &State,
        hashes: &mut Hashes,
    ) -> io::Result<Self> {
        Self::take_inner(root, order, state, hashes, false)
    }

    fn take_inner(
        root: &Path,
        order: &Order,
        state: &State,
        hashes: &mut Hashes,
        with_commit: bool,
    ) -> io::Result<Self> {
        let mut skipped: Vec<PathBuf> = state.outputs.keys().cloned().collect();
        skipped.extend(order.output.clone());
        let asides: Vec<PathBuf> = skipped.iter().map(|output| folder_of(output)).collect();
        skipped.extend(asides);
        let (tree, commit) = if with_commit {
            thread::scope(|scope| {
                let commit = scope.spawn(|| Commit::read(root));
                (Tree::scan(root, &skipped, hashes), commit.join().unwrap())
            })
        } else {
            (
                Tree::scan(root, &skipped, hashes),
                Ok(Commit {
                    head: String::new(),
                    tags: String::new(),
                    all: String::new(),
                    servers: String::new(),
                }),
            )
        };
        let tree = tree?;
        let listing = match order.verb {
            Verb::Restore => tree.listing_for_restore(),
            Verb::Publish => tree.listing(),
        };
        // С --no-restore сборка верит тому, что восстановление оставило в obj, какими бы ни были его ключи.
        let packages = if order.verb == Verb::Publish && order.no_restore {
            restored_listing(root, &tree.projects, hashes)?
        } else {
            String::new()
        };
        Ok(Self {
            listing,
            packages,
            commit: commit?,
            tree,
        })
    }
}

/// Команда, её место в рабочей копии и свойства, без корня и без значений штампов.
fn key_of(order: &Order, root: &Path, current: &Path, stamps: &[Stamp]) -> String {
    let root_text = root.to_string_lossy();
    let mut text = format!(
        "{:?}\n{}\n{}\n",
        order.verb,
        store::VERSION,
        name_from(root, current)
    );
    for word in &order.args {
        if planted("options") && word.starts_with("-p:") {
            continue;
        }
        let mut word = word.replace(root_text.as_ref(), "{root}");
        for stamp in stamps {
            word = word.replace(
                &format!("{}={}", stamp.name, stamp.value),
                &format!("{}={{stamp {}}}", stamp.name, stamp.value.len()),
            );
        }
        text.push_str(&word);
        text.push('\n');
    }
    text_hash(text.as_bytes())[..24].to_owned()
}

const RESTORED: &[&str] = &["project.assets.json", "project.nuget.cache"];

fn restore_files(project: &Path) -> io::Result<Vec<PathBuf>> {
    let mut result = Vec::new();
    let Ok(entries) = fs::read_dir(project.join("obj")) else {
        return Ok(result);
    };
    for entry in entries {
        let path = entry?.path();
        let name = path
            .file_name()
            .unwrap_or_default()
            .to_string_lossy()
            .into_owned();
        if RESTORED.contains(&name.as_str()) || name.contains(".nuget.") && !name.starts_with('.') {
            result.push(path);
        }
    }
    result.sort();
    Ok(result)
}

fn restored(root: &Path, projects: &[PathBuf]) -> io::Result<Vec<String>> {
    let mut names = Vec::new();
    for project in projects {
        names.extend(
            restore_files(project)?
                .iter()
                .map(|path| name_from(root, path)),
        );
    }
    Ok(names)
}

/// Что из файлов восстановления читает сборка. Отпечатки для самого NuGet сюда не входят: в них хеш от полных путей.
fn restored_listing(root: &Path, projects: &[PathBuf], hashes: &mut Hashes) -> io::Result<String> {
    let mut paths = Vec::new();
    for project in projects {
        paths.extend(restore_files(project)?.into_iter().filter(|path| {
            !path.to_string_lossy().ends_with(".nuget.dgspec.json")
                && !path.ends_with("project.nuget.cache")
        }));
    }
    let found = hashes.of(&paths)?;
    // Хеш текста без корня помнится по хешу самого файла: читать десятки мегабайт при каждом вызове незачем.
    let memory = paths::home()?
        .join("cache/publish/restored")
        .join(&text_hash(root.as_os_str().as_encoded_bytes())[..24]);
    let known: HashMap<String, String> = fs::read_to_string(&memory)
        .unwrap_or_default()
        .lines()
        .filter_map(|line| line.split_once(' '))
        .map(|(from, to)| (from.to_owned(), to.to_owned()))
        .collect();
    let mut fresh = HashMap::new();
    let mut listing = String::new();
    for (path, found) in paths.iter().zip(found) {
        let found = found
            .ok_or_else(|| io::Error::other(format!("{} disappeared just now", path.display())))?;
        let own = hex(&found.hash);
        let general = match known.get(&own) {
            Some(general) => general.clone(),
            None => {
                let text = replace_root(&fs::read_to_string(path)?, &json_path(root), "{root}");
                text_hash(text.as_bytes())
            }
        };
        listing.push_str(&format!("{}\t{general}\n", name_from(root, path)));
        fresh.insert(own, general);
    }
    if fresh != known {
        let mut lines: Vec<String> = fresh
            .iter()
            .map(|(from, to)| format!("{from} {to}\n"))
            .collect();
        lines.sort();
        write_whole(&memory, lines.concat().as_bytes())?;
    }
    Ok(listing)
}

fn json_path(path: &Path) -> String {
    path.to_string_lossy().replace('\\', "\\\\")
}

/// Заменяет корень только там, где он кончается: `/w/app` не должен найтись внутри `/w/app2`.
fn replace_root(text: &str, from: &str, to: &str) -> String {
    let mut result = String::with_capacity(text.len());
    let mut rest = text;
    while let Some(at) = rest.find(from) {
        let end = at + from.len();
        let ends = rest[end..]
            .chars()
            .next()
            .is_none_or(|next| !next.is_alphanumeric() && !matches!(next, '-' | '_' | '.'));
        result.push_str(&rest[..at]);
        result.push_str(if ends { to } else { from });
        rest = &rest[end..];
    }
    result.push_str(rest);
    result
}

fn list(folder: &Path, files: &mut Vec<PathBuf>) -> io::Result<()> {
    if !folder.is_dir() {
        return Ok(());
    }
    for entry in fs::read_dir(folder)? {
        let entry = entry?;
        if entry.file_type()?.is_dir() {
            list(&entry.path(), files)?;
        } else {
            files.push(entry.path());
        }
    }
    Ok(())
}

/// В obj есть что-то кроме файлов восстановления.
fn has_results(folder: &Path) -> bool {
    fs::read_dir(folder).is_ok_and(|entries| {
        entries
            .flatten()
            .any(|entry| entry.file_type().is_ok_and(|kind| kind.is_dir()))
    })
}

/// Приёмник событий лежит рядом с воркерами.
fn logger() -> Option<PathBuf> {
    if let Some(path) = env::var_os("SFAH_PUBLISH_LOGGER") {
        return Some(path.into());
    }
    let program = paths::program().ok()?;
    let path = program
        .parent()?
        .parent()?
        .join("libexec/sfah/publish/Sfah.Publish.Logger.dll");
    path.is_file().then_some(path)
}

fn named(names: &[String], what: &str) -> String {
    match names.len() {
        0 => what.to_owned(),
        count if count > 3 => format!("{what}: {} and {} more", names[..3].join(", "), count - 3),
        _ => format!("{what}: {}", names.join(", ")),
    }
}

fn ago(built: u64) -> String {
    let seconds = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_or(0, |time| time.as_secs())
        .saturating_sub(built);
    match seconds {
        0..120 => format!("{seconds} s"),
        120..7200 => format!("{} min", seconds / 60),
        7200..172_800 => format!("{} h", seconds / 3600),
        _ => format!("{} days", seconds / 86400),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_root_is_not_found_inside_of_a_longer_name() {
        assert_eq!(
            replace_root("/w/app/x /w/app2/x \"/w/app\"", "/w/app", "/n"),
            "/n/x /w/app2/x \"/n\""
        );
    }
}
