//! Демон: запускает воркеры, передаёт им запросы и следит за общим бюджетом памяти.
//! О языках он не знает ничего: команду воркера присылает CLI.

use std::collections::HashMap;
use std::fs::{self, File};
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdin, Command, Stdio};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::mpsc::{self, RecvTimeoutError};
use std::sync::{Arc, Condvar, Mutex, MutexGuard, OnceLock, PoisonError};
use std::thread;
use std::time::{Duration, Instant, SystemTime};

use crate::channel::{Listener, Stream};
use crate::machine::{self, Pressure};
use crate::protocol::{
    self, DaemonStatus, Request, Response, Stage, Stats, WorkerSpec, WorkerStatus, WorktreeStatus,
};
use crate::queue::{Kind, Queue, shares};
use crate::relief::{self, Relief};
use crate::{client, maven, paths, tiering};

/// Как часто клиент слышит, что демон жив, а демон проверяет, что жив клиент.
const BEAT: Duration = Duration::from_millis(250);
const READ_REQUEST: Duration = Duration::from_secs(10);
/// Gradle сам закрывает соединения, которыми не пользуется.
const READ_MAVEN: Duration = Duration::from_secs(60 * 60);
const WRITE_RESPONSE: Duration = Duration::from_secs(30);
const PROBE: Duration = Duration::from_secs(1);
const TRIM: Duration = Duration::from_secs(10);
/// Вытеснение кэша останавливает воркер на сборку мусора, поэтому повторяется не чаще этого.
const TRIM_PAUSE: Duration = Duration::from_secs(10);
/// После неудачного запуска воркера компиляции сразу уходят стоковому csc.
const START_PAUSE: Duration = Duration::from_secs(30);
/// Воркер, его MSBuild и csc уступают ядра редактору. Свободные ядра при этом не простаивают, как было бы с запасным ядром.
#[cfg(unix)]
const NICENESS: libc::c_int = 5;
const MAX_CONNECTIONS: usize = 1024;
const MAX_WORKTREES: usize = 256;
/// Сколько раз один запрос может потерять воркер из-за проектов, на которых тот падает.
const MAX_CRASHES: usize = 8;
const LOG_AGE: Duration = Duration::from_secs(14 * 24 * 60 * 60);
const TEMP_AGE: Duration = Duration::from_secs(24 * 60 * 60);

struct Limits {
    tick: Duration,
    /// Как часто демон просыпается, когда работы нет: каждое пробуждение стоит батареи.
    idle_tick: Duration,
    daemon_idle: Duration,
    worker_idle: Duration,
    worker_start: Duration,
    /// Воркер, который столько не отвечает на служебные запросы, завис.
    worker_silence: Duration,
    /// Столько отменённый запрос может доделываться, потом воркер заменяется новым.
    abandoned: Duration,
    /// Если столько времени ничего не завершалось, очередь не движется, и ждать её бесполезно.
    stall: Duration,
    log_bytes: u64,
}

impl Limits {
    fn read() -> Self {
        let time = paths::time_limit;
        let tick = time("tick", Duration::from_millis(500));
        Self {
            tick,
            idle_tick: time("idle-tick", tick * 20),
            daemon_idle: time("daemon-idle", Duration::from_secs(60 * 60)),
            worker_idle: time("worker-idle", Duration::from_secs(15 * 60)),
            worker_start: time("worker-start", Duration::from_secs(20)),
            worker_silence: time("worker-silence", Duration::from_secs(120)),
            abandoned: time("abandoned", Duration::from_secs(120)),
            stall: time("stall", Duration::from_secs(5 * 60)),
            log_bytes: paths::limit("log-bytes", 5 * 1024 * 1024),
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Phase {
    Starting,
    Ready,
    /// Новых запросов не получает и завершается, когда ответит на начатые.
    Retired,
}

struct WorkerState {
    phase: Phase,
    /// Запросы в воркере. Для отменённых указано время отмены.
    requests: HashMap<u64, Option<Instant>>,
    last_used: Instant,
    /// Последний ответ на служебный запрос.
    answered: Instant,
    trimmed: Option<Instant>,
    /// Что свободный воркер уже отдал после последнего запроса.
    relieved: Relief,
    stats: Stats,
}

impl WorkerState {
    /// Запросы, ответа на которые кто-то ждёт.
    fn live(&self) -> usize {
        self.requests.values().filter(|at| at.is_none()).count()
    }
}

struct Worker {
    id: String,
    pid: u32,
    endpoint: String,
    log: PathBuf,
    child: Mutex<Child>,
    state: Mutex<WorkerState>,
    /// Через этот канал воркер узнаёт свою долю ядер. Закрытый канал его завершает.
    share: Mutex<(ChildStdin, u8)>,
}

impl Worker {
    fn exited(&self) -> bool {
        !matches!(lock(&self.child).try_wait(), Ok(None))
    }

    /// Воркер завершился сам и с ошибкой: переполнил стек или был прерван изнутри. Остановка извне сюда не относится.
    fn crashed(&self) -> bool {
        let Ok(Some(status)) = lock(&self.child).try_wait() else {
            return false;
        };
        #[cfg(unix)]
        {
            use std::os::unix::process::ExitStatusExt;
            if let Some(signal) = status.signal() {
                return ![libc::SIGKILL, libc::SIGTERM, libc::SIGINT, libc::SIGHUP]
                    .contains(&signal);
            }
        }
        !status.success()
    }

    /// Завершает воркер вместе с процессами, которые он запустил.
    fn kill(&self) {
        let mut child = lock(&self.child);
        #[cfg(unix)]
        if let Ok(group) = libc::pid_t::try_from(self.pid) {
            // SAFETY: обычный системный вызов. Воркер запущен в собственной группе с этим номером.
            unsafe { libc::killpg(group, libc::SIGKILL) };
        }
        let _ = child.kill();
        let _ = child.wait();
        if cfg!(unix) {
            let _ = fs::remove_file(&self.endpoint);
        }
    }
}

struct Life {
    /// Запросы на компиляцию и проверку, на которые ещё нет ответа.
    serving: usize,
    connections: usize,
    last_used: Instant,
    stopping: bool,
}

#[derive(Default)]
struct Tree {
    requests: u64,
    projects: u64,
    cached: u64,
    last_used: u64,
    /// Ошибку без причины подтвердил и новый воркер: дальше ради неё воркеры не заменяются.
    unexplained: bool,
}

struct Daemon {
    home: PathBuf,
    endpoint: String,
    /// Номер файла сокета: по этому адресу уже мог появиться сокет другого демона.
    socket: Option<u64>,
    /// Заблокирован, пока демон работает.
    guard: File,
    build: paths::Build,
    /// Пересчитывается, когда запускается первый воркер: свободной памяти к этому времени могло стать больше или меньше.
    budget: AtomicU64,
    /// Ядра машины. Их делят воркеры, у которых есть работа.
    cores: usize,
    /// Предел одновременных компиляций, если его задали.
    parallel: Option<usize>,
    slots: usize,
    limits: Limits,
    started: Instant,
    log: Mutex<()>,
    numbers: AtomicU64,
    /// Сколько проектов отдано стоковому csc после падений воркеров.
    deadly: AtomicU64,
    /// Память всех воркеров по последнему замеру.
    used: AtomicU64,
    queue: Queue,
    life: Mutex<Life>,
    /// Новый воркер появляется и исчезает только под этой блокировкой.
    workers: Mutex<Vec<Arc<Worker>>>,
    workers_changed: Condvar,
    failures: Mutex<HashMap<String, (Instant, String)>>,
    trees: Mutex<HashMap<String, Tree>>,
    /// Загрузчик зависимостей Gradle. Появляется при первом обращении.
    maven: Mutex<Option<Arc<maven::Service>>>,
    /// Поток надзора. Запрос будит его, если он уснул надолго.
    monitor: OnceLock<thread::Thread>,
}

/// Почему запрос остался без ответа воркера.
enum Failure {
    /// Клиент ушёл, отвечать некому.
    Cancelled,
    /// Воркер завершился, не ответив. Запрос можно повторить на новом.
    Lost(io::Error),
    Refused(String),
}

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(PoisonError::into_inner)
}

fn byte(cores: usize) -> u8 {
    u8::try_from(cores).unwrap_or(u8::MAX)
}

fn positive(name: &str) -> Option<u64> {
    std::env::var(name)
        .ok()
        .and_then(|value| value.parse().ok())
        .filter(|value| *value > 0)
}

/// Бюджет памяти всех воркеров: `SFAH_MEMORY_MB` или четверть памяти машины,
/// но не больше половины свободной сейчас.
fn memory_budget() -> u64 {
    if let Some(megabytes) = positive("SFAH_MEMORY_MB") {
        return megabytes.saturating_mul(1024 * 1024);
    }
    (machine::total_memory() / 4)
        .min(machine::available_memory() / 2)
        .max(1 << 30)
}

/// Предел одновременных компиляций из `SFAH_PARALLEL`. Без него их число выбирает воркер по свободным ядрам и памяти.
fn parallelism() -> Option<usize> {
    positive("SFAH_PARALLEL").and_then(|value| usize::try_from(value).ok())
}

/// Демона запускает чей-то терминал или сборка. Унаследованные дескрипторы держали бы открытыми их каналы,
/// и сборка ждала бы конца вывода, пока жив демон.
fn close_inherited() {
    #[cfg(unix)]
    {
        // Номера бывают и большими: предел у родителя мог быть поднят до десяти тысяч и выше.
        // Список собирается целиком до первого закрытия, потому что и сам читается через дескриптор.
        let open: Vec<libc::c_int> = match fs::read_dir("/dev/fd") {
            Ok(entries) => entries
                .flatten()
                .filter_map(|entry| entry.file_name().to_str()?.parse().ok())
                .filter(|descriptor| *descriptor > 2)
                .collect(),
            Err(_) => (3..1024).collect(),
        };
        for descriptor in open {
            // SAFETY: вызывается первым, когда в процессе ещё нет ни своих файлов, ни других потоков.
            unsafe { libc::close(descriptor) };
        }
    }
}

/// На Windows демон не наследует ничего, а в стандартных потоках у него номера дескрипторов родителя:
/// под таким номером позже оказался бы его собственный файл.
#[cfg(windows)]
fn open_streams(home: &Path) -> io::Result<()> {
    use std::os::windows::io::IntoRawHandle;
    use std::ptr::null_mut;
    use windows_sys::Win32::System::Console::{
        STD_ERROR_HANDLE, STD_INPUT_HANDLE, STD_OUTPUT_HANDLE, SetStdHandle,
    };

    let log = client::stderr_log(home)?.into_raw_handle();
    // SAFETY: журнал остаётся открытым до конца процесса, пустой дескриптор означает, что потока нет.
    unsafe {
        SetStdHandle(STD_INPUT_HANDLE, null_mut());
        SetStdHandle(STD_OUTPUT_HANDLE, null_mut());
        SetStdHandle(STD_ERROR_HANDLE, log);
    }
    Ok(())
}

/// На macOS по умолчанию доступно 256 дескрипторов, а тридцати сборкам нужно больше.
fn raise_descriptor_limit() {
    #[cfg(unix)]
    {
        const WANTED: libc::rlim_t = 8192;
        let mut limit = libc::rlimit {
            rlim_cur: 0,
            rlim_max: 0,
        };
        // SAFETY: обе функции получают указатель на живую структуру.
        unsafe {
            if libc::getrlimit(libc::RLIMIT_NOFILE, &raw mut limit) == 0 && limit.rlim_cur < WANTED
            {
                limit.rlim_cur = WANTED.min(limit.rlim_max);
                libc::setrlimit(libc::RLIMIT_NOFILE, &raw const limit);
            }
        }
    }
}

#[cfg(unix)]
fn socket_number(endpoint: &str) -> Option<u64> {
    use std::os::unix::fs::MetadataExt;
    fs::metadata(endpoint).ok().map(|metadata| metadata.ino())
}

#[cfg(not(unix))]
fn socket_number(_: &str) -> Option<u64> {
    None
}

/// Удаляет из папки всё, что подходит под условие и не менялось дольше `age`.
fn remove_old(directory: &Path, age: Duration, matches: impl Fn(&Path) -> bool) {
    for entry in fs::read_dir(directory).into_iter().flatten().flatten() {
        let old = entry
            .metadata()
            .and_then(|metadata| metadata.modified())
            .ok()
            .and_then(|modified| modified.elapsed().ok())
            .is_some_and(|elapsed| elapsed > age);
        let path = entry.path();
        if old && matches(&path) {
            let _ = if path.is_dir() {
                fs::remove_dir_all(path)
            } else {
                fs::remove_file(path)
            };
        }
    }
}

fn is_dead_socket(path: &Path) -> bool {
    #[cfg(unix)]
    return path.extension() == Some("sock".as_ref())
        && std::os::unix::net::UnixStream::connect(path)
            .is_err_and(|error| error.kind() == io::ErrorKind::ConnectionRefused);
    #[cfg(not(unix))]
    {
        let _ = path;
        false
    }
}

pub fn run() -> io::Result<()> {
    close_inherited();
    raise_descriptor_limit();
    machine::leave_background();
    let home = paths::home()?;
    #[cfg(windows)]
    open_streams(&home)?;
    let build = paths::Build::current()?;
    for name in ["run", "logs", "cache", "tmp"] {
        paths::private_dir(&home.join(name))?;
    }
    let name = build.daemon_name(&home);
    let endpoint = paths::endpoint(&home, &name)?;

    // Блокировка живёт, пока жив процесс, поэтому сокет, оставшийся после сбоя, можно спокойно удалить.
    let mut guard = File::options()
        .write(true)
        .create(true)
        .truncate(false)
        .open(home.join("run").join(format!("{name}.lock")))?;
    if guard.try_lock().is_err() {
        return Ok(());
    }
    let _ = guard.set_len(0);
    let _ = write!(guard, "{}", std::process::id());
    if cfg!(unix) {
        let _ = fs::remove_file(&endpoint);
    }
    let mut listener = Listener::bind(&endpoint)?;
    let _ = fs::remove_file(client::failure_mark(&endpoint));

    // `SFAH_LIMITS=cores=12` показывает на маленькой машине, сколько памяти воркер займёт на большой.
    let cores = thread::available_parallelism().map_or(4, std::num::NonZero::get);
    let cores = usize::try_from(paths::limit("cores", cores as u64)).unwrap_or(cores);
    let parallel = parallelism();
    // Без предела очередь пропускает столько сборок, чтобы воркеру было из чего занять все ядра.
    let slots = parallel.unwrap_or(cores.max(2));
    let daemon = Arc::new(Daemon {
        socket: socket_number(&endpoint),
        endpoint,
        guard,
        build,
        budget: AtomicU64::new(memory_budget()),
        home,
        cores,
        parallel,
        slots,
        limits: Limits::read(),
        started: Instant::now(),
        log: Mutex::default(),
        numbers: AtomicU64::new(0),
        deadly: AtomicU64::new(0),
        used: AtomicU64::new(0),
        queue: Queue::new(slots),
        life: Mutex::new(Life {
            serving: 0,
            connections: 0,
            last_used: Instant::now(),
            stopping: false,
        }),
        workers: Mutex::default(),
        workers_changed: Condvar::new(),
        failures: Mutex::default(),
        trees: Mutex::default(),
        maven: Mutex::default(),
        monitor: OnceLock::new(),
    });
    let cores = machine::cores();
    daemon.log(&format!(
        "запущен, бюджет {} МБ, мест {slots}, ядер быстрых {} и экономичных {}, свободно {} из {} МБ",
        daemon.budget() >> 20,
        cores.performance,
        cores.efficiency,
        machine::available_memory() >> 20,
        machine::total_memory() >> 20
    ));

    let monitor = Arc::clone(&daemon);
    let watching = thread::Builder::new()
        .name("monitor".into())
        .spawn(move || monitor.watch())?;
    let _ = daemon.monitor.set(watching.thread().clone());

    loop {
        match listener.accept() {
            Ok(stream) => daemon.accept(stream),
            Err(error) => {
                daemon.log(&format!("соединение не принято: {error}"));
                // Обычная причина — кончились дескрипторы. Без паузы цикл занял бы ядро и заполнил журнал.
                thread::sleep(Duration::from_millis(100));
            }
        }
    }
}

impl Daemon {
    fn budget(&self) -> u64 {
        self.budget.load(Ordering::Relaxed)
    }

    fn log(&self, message: &str) {
        let _guard = lock(&self.log);
        let path = self.home.join("logs/daemon.log");
        if fs::metadata(&path).is_ok_and(|metadata| metadata.len() > self.limits.log_bytes) {
            let _ = fs::rename(&path, self.home.join("logs/daemon.log.1"));
        }
        if let Ok(mut file) = File::options().create(true).append(true).open(path) {
            let seconds = SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_secs();
            // Одна строка на событие, что бы ни пришло в сообщении.
            let message = message.replace('\n', " ");
            let _ = writeln!(file, "{seconds} [{}] {message}", std::process::id());
        }
    }

    /// Журнал воркера открыт самим воркером, поэтому он копируется и обрезается на месте.
    fn rotate(&self, path: &Path) {
        if fs::metadata(path).is_ok_and(|metadata| metadata.len() > self.limits.log_bytes) {
            let mut old = path.as_os_str().to_owned();
            old.push(".1");
            let _ = fs::copy(path, old);
            if let Ok(file) = File::options().write(true).open(path) {
                let _ = file.set_len(0);
            }
        }
    }

    // Соединения

    fn accept(self: &Arc<Self>, stream: Stream) {
        {
            let mut life = lock(&self.life);
            if life.stopping || life.connections >= MAX_CONNECTIONS {
                return;
            }
            life.connections += 1;
        }
        let daemon = Arc::clone(self);
        let spawned = thread::Builder::new()
            .name("request".into())
            .spawn(move || {
                daemon.serve(stream);
                lock(&daemon.life).connections -= 1;
            });
        if let Err(error) = spawned {
            lock(&self.life).connections -= 1;
            self.log(&format!("нет потока для соединения: {error}"));
        }
    }

    fn serve(self: &Arc<Self>, mut stream: Stream) {
        stream.limit_reads(READ_REQUEST);
        stream.limit_writes(WRITE_RESPONSE);
        let request = match protocol::read_limited::<Request>(&mut stream, protocol::MAX_REQUEST) {
            Ok(request) => request,
            // Клиент закрыл соединение, ничего не отправив: так проверяют, что демон запущен.
            Err(error) if error.kind() == io::ErrorKind::UnexpectedEof => return,
            Err(error) => {
                self.log(&format!("запрос не прочитан: {error}"));
                let failure = Response::failure(format!("the request was not read: {error}"));
                let _ = protocol::write(&mut stream, &failure);
                return;
            }
        };
        let response = match request.op.as_str() {
            "status" => Response {
                daemon: Some(self.status()),
                ..Response::default()
            },
            "stop" => {
                self.log("получена команда остановки");
                self.shut_down();
                let _ = protocol::write(&mut stream, &Response::default());
                self.exit()
            }
            "check" | "compile" | "verify" | "build" | "stats" | "prepare" | "record" => {
                {
                    let mut life = lock(&self.life);
                    life.serving += 1;
                    life.last_used = Instant::now();
                }
                if let Some(monitor) = self.monitor.get() {
                    monitor.unpark();
                }
                let response = self.perform(&request, &mut stream);
                let delivered = response
                    .as_ref()
                    .map(|response| protocol::write(&mut stream, response));
                if let Some(Err(error)) = delivered {
                    self.log(&format!("ответ не доставлен: {error}"));
                }
                let mut life = lock(&self.life);
                life.serving -= 1;
                life.last_used = Instant::now();
                return;
            }
            "maven" => return self.serve_maven(&mut stream),
            op => Response::failure(format!("unknown operation {op}")),
        };
        if let Err(error) = protocol::write(&mut stream, &response) {
            self.log(&format!("ответ не доставлен: {error}"));
        }
    }

    /// Дальше на соединении говорят кадрами загрузчика, пока Gradle его не закроет.
    fn serve_maven(&self, stream: &mut Stream) {
        lock(&self.life).last_used = Instant::now();
        let service = {
            let mut maven = lock(&self.maven);
            match &*maven {
                Some(service) => Ok(Arc::clone(service)),
                None => maven::Service::new(self.home.join("maven")).map(|service| {
                    let service = Arc::new(service);
                    let sweeper = Arc::clone(&service);
                    thread::spawn(move || sweeper.sweep());
                    Arc::clone(maven.insert(service))
                }),
            }
        };
        let result = service.and_then(|service| {
            protocol::write(stream, &Response::default())?;
            stream.limit_reads(READ_MAVEN);
            service.serve(stream)
        });
        if let Err(error) = result {
            self.log(&format!("загрузчик зависимостей: {error}"));
        }
        lock(&self.life).last_used = Instant::now();
    }

    // Запросы

    /// Проводит запрос через очередь и воркер. None: клиент ушёл, не дождавшись.
    fn perform(self: &Arc<Self>, request: &Request, stream: &mut Stream) -> Option<Response> {
        let Some(spec) = &request.worker else {
            return Some(Response::failure("a request without a worker"));
        };
        // Идентификатор становится именем файла журнала.
        let plain = |c: char| c.is_ascii_alphanumeric() || "-_.".contains(c);
        if spec.id.is_empty() || spec.id.len() > 128 || !spec.id.chars().all(plain) {
            return Some(Response::failure("a bad worker id"));
        }
        let began = Instant::now();
        let mut waited = Duration::ZERO;
        let result = self.run(request, spec, stream, began, &mut waited);
        let outcome = match &result {
            Ok(response) => {
                self.remember(request, response);
                match &response.error {
                    Some(error) => format!("ошибка: {error}"),
                    None => format!("код {}", response.exit_code),
                }
            }
            Err(Failure::Cancelled) => "отменён клиентом".into(),
            Err(Failure::Lost(error)) => format!("воркер не ответил: {error}"),
            Err(Failure::Refused(error)) => format!("отказ: {error}"),
        };
        self.log(&format!(
            "{} {}: {outcome}, {} мс, из них в очереди {}",
            request.op,
            request.root,
            began.elapsed().as_millis(),
            waited.as_millis()
        ));
        match result {
            Ok(response) => Some(response),
            Err(Failure::Cancelled) => None,
            Err(Failure::Lost(error)) => Some(Response::failure(if self.is_stopping() {
                "the daemon is stopped".into()
            } else {
                format!("worker {}: {error}", spec.id)
            })),
            Err(Failure::Refused(error)) => Some(Response::failure(error)),
        }
    }

    fn run(
        self: &Arc<Self>,
        request: &Request,
        spec: &WorkerSpec,
        stream: &mut Stream,
        began: Instant,
        waited: &mut Duration,
    ) -> Result<Response, Failure> {
        let kind = if matches!(request.op.as_str(), "check" | "prepare" | "record") {
            Kind::Check
        } else {
            Kind::Background
        };
        // Первый кадр уходит сразу: клиент узнаёт, что демон принял запрос.
        self.beat(stream, Stage::Queued)?;
        // `stats` ничего не компилирует: `sfah doctor` отвечает и тогда, когда все места заняты или память выше бюджета.
        // `build` места не занимает: его занимают компиляции, которые он вызовет, и ждать собственную сборку они не должны.
        let ticket = (!matches!(request.op.as_str(), "stats" | "build"))
            .then(|| self.queue.enter(&request.root, kind));
        while ticket.as_ref().is_some_and(|ticket| !ticket.wait(BEAT)) {
            self.beat(stream, Stage::Queued)?;
            let stall = self.limits.stall;
            if began.elapsed() > stall && self.queue.stalled() > stall {
                return Err(Failure::Refused("the queue does not move".into()));
            }
        }
        *waited = began.elapsed();

        // Воркер мог завершиться между запросами или во время этого: одна новая попытка с новым процессом. Если его уронил проект,
        // тот уже отдан стоковому csc, и попытка не последняя: таких проектов в решении может быть несколько.
        let mut known = self.deadly.load(Ordering::Relaxed);
        let mut result = self.attempt(request, spec, stream, began);
        for number in 0..MAX_CRASHES {
            let Err(Failure::Lost(error)) = &result else {
                break;
            };
            let deadly = self.deadly.load(Ordering::Relaxed);
            if self.is_stopping() || number > 0 && deadly == known {
                break;
            }
            known = deadly;
            self.log(&format!("{}: {error}, повтор на новом воркере", spec.id));
            result = self.attempt(request, spec, stream, began);
        }
        match result {
            // В одном процессе Roslyn и генераторы обслуживают тысячи компиляций, а csc каждый раз запускается заново.
            Ok((response, worker))
                if response.unexplained && !self.knows_unexplained(&request.root) =>
            {
                self.log(&format!(
                    "{}: ошибка без причины, повтор на новом воркере",
                    spec.id
                ));
                // Прежний воркер доработает чужие запросы и завершится.
                self.retire(&worker);
                Ok(self.attempt(request, spec, stream, began)?.0)
            }
            result => Ok(result?.0),
        }
    }

    fn knows_unexplained(&self, root: &str) -> bool {
        lock(&self.trees)
            .get(root)
            .is_some_and(|tree| tree.unexplained)
    }

    /// Говорит клиенту, что запрос ещё в работе. Неудачная запись означает, что клиента больше нет.
    fn beat(&self, stream: &mut Stream, stage: Stage) -> Result<(), Failure> {
        if self.is_stopping() {
            return Err(Failure::Refused("the daemon is stopped".into()));
        }
        let frame = Response {
            stage: Some(stage),
            ..Response::default()
        };
        protocol::write(stream, &frame).map_err(|_| Failure::Cancelled)
    }

    fn attempt(
        self: &Arc<Self>,
        request: &Request,
        spec: &WorkerSpec,
        stream: &mut Stream,
        began: Instant,
    ) -> Result<(Response, Arc<Worker>), Failure> {
        let number = self.numbers.fetch_add(1, Ordering::Relaxed);
        // Проверку повторяют после исправления, а сборка из ста проектов не должна ждать неисправный воркер сто раз.
        let patience = if request.op == "compile" {
            START_PAUSE
        } else {
            Duration::ZERO
        };
        let worker = loop {
            match self.acquire(spec, number, began, patience)? {
                Some(worker) => break worker,
                None => self.beat(stream, Stage::Starting)?,
            }
        };
        // Клиент мог уйти, пока запрос ждал: тогда компиляция не должна даже начаться.
        if let Err(failure) = self.beat(stream, Stage::Running) {
            self.release(&worker, number);
            return Err(failure);
        }

        let forwarded = Request {
            worker: None,
            id: number.to_string(),
            ..request.clone()
        };
        let (sender, receiver) = mpsc::channel();
        let (daemon, target) = (Arc::clone(self), Arc::clone(&worker));
        let spawned = thread::Builder::new().name("worker".into()).spawn(move || {
            let result = client::send(&target.endpoint, &forwarded);
            daemon.release(&target, number);
            let _ = sender.send(result);
        });
        if let Err(error) = spawned {
            self.release(&worker, number);
            return Err(Failure::Refused(format!("no thread: {error}")));
        }
        loop {
            match receiver.recv_timeout(BEAT) {
                Ok(Ok(response)) => {
                    for project in &response.lost {
                        self.log(&format!(
                            "помощник воркера {} упал: проект {project} уходит к стоковому csc",
                            worker.id
                        ));
                    }
                    return Ok((response, worker));
                }
                Ok(Err(error)) => {
                    self.lost(&worker);
                    return Err(Failure::Lost(error));
                }
                Err(RecvTimeoutError::Disconnected) => {
                    return Err(Failure::Refused("the thread of the request ended".into()));
                }
                Err(RecvTimeoutError::Timeout) => {
                    if let Err(failure) = self.beat(stream, Stage::Running) {
                        self.abandon(&worker, number);
                        return Err(failure);
                    }
                }
            }
        }
    }

    fn remember(&self, request: &Request, response: &Response) {
        if request.root.is_empty() {
            return;
        }
        let mut trees = lock(&self.trees);
        if trees.len() >= MAX_WORKTREES
            && !trees.contains_key(&request.root)
            && let Some(oldest) = trees
                .iter()
                .min_by_key(|(_, tree)| tree.last_used)
                .map(|(root, _)| root.clone())
        {
            trees.remove(&oldest);
        }
        let tree = trees.entry(request.root.clone()).or_default();
        tree.last_used = self.numbers.fetch_add(1, Ordering::Relaxed);
        tree.requests += 1;
        if response.unexplained || response.exit_code == 0 {
            tree.unexplained = response.unexplained;
        }
        if request.op == "compile" {
            tree.projects += 1;
            tree.cached += u64::from(response.from_cache);
        } else {
            tree.projects += u64::from(response.projects);
            tree.cached += u64::from(response.cached_projects);
        }
    }

    // Воркеры

    /// Воркер, готовый принять запрос. None: он запускается, спросить надо ещё раз.
    fn acquire(
        self: &Arc<Self>,
        spec: &WorkerSpec,
        number: u64,
        began: Instant,
        patience: Duration,
    ) -> Result<Option<Arc<Worker>>, Failure> {
        let mut workers = lock(&self.workers);
        // Проверяется под блокировкой: после остановки новый воркер запустить уже некому.
        if self.is_stopping() {
            return Err(Failure::Refused("the daemon is stopped".into()));
        }
        let current = workers
            .iter()
            .find(|worker| worker.id == spec.id && lock(&worker.state).phase != Phase::Retired)
            .cloned();
        if let Some(worker) = current {
            let mut state = lock(&worker.state);
            if state.phase == Phase::Starting {
                drop(state);
                drop(
                    self.workers_changed
                        .wait_timeout(workers, BEAT)
                        .unwrap_or_else(PoisonError::into_inner),
                );
                return Ok(None);
            }
            if !worker.exited() {
                state.requests.insert(number, None);
                state.last_used = Instant::now();
                state.relieved = Relief::None;
                drop(state);
                self.divide(&workers);
                return Ok(Some(worker));
            }
            state.phase = Phase::Retired;
            drop(state);
            self.sweep(&mut workers);
        }
        if let Some((at, error)) = lock(&self.failures).get(&spec.id)
            && (*at >= began || at.elapsed() < patience)
        {
            return Err(Failure::Refused(error.clone()));
        }

        if workers.is_empty() {
            self.budget.store(memory_budget(), Ordering::Relaxed);
        }
        // Запуск под блокировкой: одновременные запросы не должны поднять два одинаковых воркера.
        let worker = self
            .spawn(spec)
            .map_err(|error| Failure::Refused(format!("worker {}: {error}", spec.id)))?;
        workers.push(Arc::clone(&worker));
        drop(workers);
        let daemon = Arc::clone(self);
        let starting = Arc::clone(&worker);
        let spawned = thread::Builder::new()
            .name("start".into())
            .spawn(move || daemon.await_start(&starting));
        if let Err(error) = spawned {
            self.retire(&worker);
            return Err(Failure::Refused(format!("no thread: {error}")));
        }
        Ok(None)
    }

    fn spawn(&self, spec: &WorkerSpec) -> io::Result<Arc<Worker>> {
        let number = self.numbers.fetch_add(1, Ordering::Relaxed);
        let name = paths::digest(&[
            &spec.id,
            &std::process::id().to_string(),
            &number.to_string(),
            &format!("{:?}", SystemTime::now()),
        ]);
        let endpoint = paths::endpoint(&self.home, &format!("w{name}"))?;
        let log_path = self.home.join("logs").join(format!("{}.log", spec.id));
        self.rotate(&log_path);
        let log = File::options().create(true).append(true).open(&log_path)?;
        // Воркеру на Java нужен предел кучи числом. Остаток бюджета уходит на код, метаданные классов и стеки.
        let heap = (self.budget() >> 20) * 5 / 8;
        let args = spec
            .args
            .iter()
            .map(|arg| arg.replace("{heap}", &heap.to_string()));
        let mut command = Command::new(&spec.program);
        command
            .args(args)
            .args([
                "--pipe",
                &endpoint,
                "--memory",
                &self.budget().to_string(),
                "--cores",
                &self.cores.to_string(),
                "--parallel",
                &self.parallel.unwrap_or(0).to_string(),
            ])
            .arg("--cache")
            .arg(self.home.join("cache"))
            .current_dir(&self.home);
        // Демона могла запустить сборка. Её переменные не должны влиять на MSBuild, который запускает воркер.
        for (name, _) in std::env::vars_os() {
            let upper = name.to_string_lossy().to_uppercase();
            if upper.starts_with("MSBUILD")
                || upper == "SFAH_SDK_DIR"
                || upper == "DOTNET_HOST_PATH"
            {
                command.env_remove(&name);
            }
        }
        command
            .envs(tiering::variables(&self.home.join("cache")).iter().copied())
            .env_remove(client::DAEMON_MARK)
            // Настоящий потолок кучи: замеры раз в полсекунды за всплеском не успевают.
            .env("DOTNET_GCHeapHardLimit", format!("{:x}", self.budget()))
            // Воркер завершается, когда этот канал закрыт, поэтому не переживает и убитого демона.
            .stdin(Stdio::piped())
            .stdout(log.try_clone()?)
            .stderr(log);
        // glibc заводит арену почти на каждый поток и не возвращает её память, а потоков у компиляторов много.
        // Заданный порог к тому же не растёт сам: большие куски берутся у системы и возвращаются ей сразу.
        #[cfg(target_os = "linux")]
        command
            .env("MALLOC_ARENA_MAX", "2")
            .env("MALLOC_MMAP_THRESHOLD_", "131072");
        #[cfg(unix)]
        {
            use std::os::unix::process::CommandExt;
            // Временная папка первого клиента может исчезнуть раньше воркера.
            command
                .env("TMPDIR", self.home.join("tmp"))
                .process_group(0);
            // SAFETY: между fork и exec выполняется один системный вызов. Отказ не мешает работе.
            unsafe {
                command.pre_exec(|| {
                    libc::setpriority(libc::PRIO_PROCESS, 0, NICENESS);
                    Ok(())
                });
            }
        }
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            command
                .creation_flags(windows_sys::Win32::System::Threading::BELOW_NORMAL_PRIORITY_CLASS);
        }
        let mut child = command.spawn()?;
        let input = child.stdin.take().ok_or(io::ErrorKind::BrokenPipe)?;
        let now = Instant::now();
        Ok(Arc::new(Worker {
            id: spec.id.clone(),
            pid: child.id(),
            endpoint,
            log: log_path,
            child: Mutex::new(child),
            state: Mutex::new(WorkerState {
                phase: Phase::Starting,
                requests: HashMap::new(),
                last_used: now,
                answered: now,
                trimmed: None,
                relieved: Relief::None,
                stats: Stats::default(),
            }),
            // Воркер запущен с этой долей.
            share: Mutex::new((input, byte(self.cores))),
        }))
    }

    fn await_start(&self, worker: &Arc<Worker>) {
        let started = Instant::now();
        let error = loop {
            if client::ask(&worker.endpoint, "stats", "", PROBE).is_ok() {
                break None;
            }
            if lock(&worker.state).phase == Phase::Retired {
                return;
            }
            if worker.exited() {
                break Some("exited while starting");
            }
            if started.elapsed() > self.limits.worker_start {
                break Some("did not answer after starting");
            }
            thread::sleep(Duration::from_millis(10));
        };
        if let Some(error) = error {
            let message = format!("worker {} {error}, its log: logs/{0}.log", worker.id);
            self.log(&message);
            lock(&self.failures).insert(worker.id.clone(), (Instant::now(), message));
            self.retire(worker);
            return;
        }
        {
            let _workers = lock(&self.workers);
            let mut state = lock(&worker.state);
            if state.phase == Phase::Starting {
                state.phase = Phase::Ready;
                state.answered = Instant::now();
                state.last_used = Instant::now();
            }
        }
        lock(&self.failures).remove(&worker.id);
        self.workers_changed.notify_all();
        self.log(&format!(
            "воркер {} запущен за {} мс, pid {}",
            worker.id,
            started.elapsed().as_millis(),
            worker.pid
        ));
    }

    fn release(&self, worker: &Worker, number: u64) {
        let mut state = lock(&worker.state);
        state.requests.remove(&number);
        state.last_used = Instant::now();
    }

    /// Клиент ушёл. Место в очереди свободно сразу, а воркер получает просьбу прекратить работу.
    fn abandon(&self, worker: &Arc<Worker>, number: u64) {
        if let Some(cancelled) = lock(&worker.state).requests.get_mut(&number) {
            *cancelled = Some(Instant::now());
        }
        let endpoint = worker.endpoint.clone();
        let _ = thread::Builder::new()
            .name("cancel".into())
            .spawn(move || client::ask(&endpoint, "cancel", &number.to_string(), PROBE));
    }

    /// Воркер оборвал соединение. Обычно он упал, но мог и остаться: тогда он дорабатывает начатое и заменяется.
    fn lost(&self, worker: &Arc<Worker>) {
        let started = Instant::now();
        while !worker.exited() && started.elapsed() < Duration::from_millis(500) {
            thread::sleep(Duration::from_millis(5));
        }
        self.retire(worker);
    }

    fn retire(&self, worker: &Worker) {
        let mut workers = lock(&self.workers);
        lock(&worker.state).phase = Phase::Retired;
        self.sweep(&mut workers);
        drop(workers);
        self.workers_changed.notify_all();
    }

    /// Воркер отмечает на диске идущие компиляции. Если он упал, следующий отдаст эти проекты стоковому csc.
    /// Вызывается раньше, чем запустится замена.
    fn settle(&self, worker: &Worker) {
        let cache = self.home.join("cache");
        let running = cache.join("running").join(worker.pid.to_string());
        if worker.crashed() {
            let crashed = cache.join("crashed");
            let _ = fs::create_dir_all(&crashed);
            for entry in fs::read_dir(&running).into_iter().flatten().flatten() {
                // Имя: проект, точка, номер компиляции.
                if let Some(project) = entry.path().file_stem()
                    && fs::rename(entry.path(), crashed.join(project)).is_ok()
                {
                    self.deadly.fetch_add(1, Ordering::Relaxed);
                    self.log(&format!(
                        "воркер {} упал, pid {}: проект {} уходит к стоковому csc",
                        worker.id,
                        worker.pid,
                        project.display()
                    ));
                }
            }
        }
        let _ = fs::remove_dir_all(running);
    }

    /// Завершает снятые воркеры, ответа которых больше никто не ждёт.
    fn sweep(&self, workers: &mut Vec<Arc<Worker>>) {
        workers.retain(|worker| {
            let done = {
                let state = lock(&worker.state);
                state.phase == Phase::Retired && (state.live() == 0 || worker.exited())
            };
            if done {
                self.settle(worker);
                worker.kill();
                self.log(&format!(
                    "воркер {} остановлен, pid {}",
                    worker.id, worker.pid
                ));
            }
            !done
        });
    }

    /// Делит ядра между воркерами, у которых есть работа. Кто не ждёт ядер, отдаёт лишние остальным.
    fn divide(&self, workers: &[Arc<Worker>]) {
        let busy: Vec<_> = workers
            .iter()
            .filter_map(|worker| {
                let state = lock(&worker.state);
                (state.phase != Phase::Starting && !state.requests.is_empty()).then(|| {
                    // Показатели обновляет надзор. Пока их нет, воркер считается голодным.
                    let sated = state.stats.waiting_projects == 0 && state.stats.busy_cores > 0.0;
                    (worker, sated.then_some(state.stats.busy_cores))
                })
            })
            .collect();
        let demands: Vec<_> = busy.iter().map(|(_, demand)| *demand).collect();
        for ((worker, _), share) in busy.iter().zip(shares(self.cores, &demands)) {
            let mut pipe = lock(&worker.share);
            if pipe.1 != byte(share) {
                // Неудачная запись означает, что воркер завершился, это заметит надзор.
                let _ = pipe.0.write_all(&[byte(share)]);
                pipe.1 = byte(share);
            }
        }
    }

    // Надзор

    fn watch(self: &Arc<Self>) {
        let mut cleaned: Option<Instant> = None;
        loop {
            // Запрос прерывает долгий сон. Лишнее пробуждение безвредно.
            thread::park_timeout(self.pause());
            if cleaned.is_none_or(|at| at.elapsed() > TEMP_AGE) {
                self.clean();
                cleaned = Some(Instant::now());
            }
            self.replace_unhealthy();
            self.divide(&lock(&self.workers));
            self.balance();
            if self.should_exit() {
                self.shut_down();
                self.exit();
            }
        }
    }

    /// Сколько спать надзору. Свободные воркеры сами ничего не делают, и следить за ними каждые полсекунды незачем.
    fn pause(&self) -> Duration {
        let life = lock(&self.life);
        if life.serving == 0 && life.last_used.elapsed() > self.limits.tick * 4 {
            self.limits.idle_tick
        } else {
            self.limits.tick
        }
    }

    /// Убирает то, что осталось после сбоев и старых версий.
    fn clean(&self) {
        // Свежий сокет может принадлежать воркеру, который ещё не начал слушать.
        let mut sockets = vec![self.home.join("run")];
        // У длинного SFAH_HOME сокеты лежат в другой папке.
        sockets.extend(Path::new(&self.endpoint).parent().map(Path::to_path_buf));
        for directory in sockets {
            remove_old(&directory, Duration::from_secs(60), is_dead_socket);
        }
        remove_old(&self.home.join("logs"), LOG_AGE, |_| true);
        remove_old(&self.home.join("tmp"), TEMP_AGE, |_| true);
        remove_old(&self.home.join("cache/running"), TEMP_AGE, |_| true);
        remove_old(&self.home.join("cache/crashed"), LOG_AGE, |_| true);
    }

    fn should_exit(&self) -> bool {
        let gone = self.socket.is_some() && socket_number(&self.endpoint) != self.socket;
        let mut life = lock(&self.life);
        if life.stopping || life.connections > 0 {
            return false;
        }
        let reason = if gone {
            "сокет удалён"
        } else if self.build.is_replaced() {
            "программа обновлена"
        } else if life.last_used.elapsed() > self.limits.daemon_idle {
            "простой"
        } else {
            return false;
        };
        // Под той же блокировкой: новое соединение уже не примется, и клиент обратится к новому демону.
        life.stopping = true;
        drop(life);
        self.log(&format!("завершение: {reason}"));
        true
    }

    fn is_stopping(&self) -> bool {
        lock(&self.life).stopping
    }

    /// Отвечает всем, кто ждёт, и завершает воркеры.
    fn shut_down(&self) {
        lock(&self.life).stopping = true;
        if cfg!(unix) && socket_number(&self.endpoint) == self.socket {
            let _ = fs::remove_file(&self.endpoint);
        }
        for worker in lock(&self.workers).drain(..) {
            lock(&worker.state).phase = Phase::Retired;
            worker.kill();
        }
        self.workers_changed.notify_all();
        let started = Instant::now();
        while lock(&self.life).serving > 0 && started.elapsed() < Duration::from_secs(2) {
            thread::sleep(Duration::from_millis(5));
        }
        // Явно, а не вместе с процессом: система закрывает его файлы в произвольном порядке, и новый демон,
        // запущенный сразу после `sfah stop`, мог бы застать блокировку.
        let _ = self.guard.unlock();
    }

    fn exit(&self) -> ! {
        self.log("остановлен");
        std::process::exit(0)
    }

    fn snapshot(&self) -> Vec<Arc<Worker>> {
        let mut workers = lock(&self.workers).clone();
        workers.sort_by_key(|worker| lock(&worker.state).last_used);
        workers
    }

    /// JVM не знает, сколько памяти занимает её процесс. За такой воркер это узнаёт демон.
    fn sized(worker: &Worker, mut stats: Stats) -> Stats {
        if stats.working_set_bytes == 0
            && let Some(usage) = machine::usage(worker.pid)
        {
            stats.working_set_bytes = usage.footprint;
        }
        stats
    }

    /// Обновляет показатели воркера. Если он не ответил, остаются прежние.
    fn measure(worker: &Worker) {
        let ready = lock(&worker.state).phase == Phase::Ready;
        if ready && let Ok(response) = client::ask(&worker.endpoint, "stats", "", PROBE) {
            let mut state = lock(&worker.state);
            state.answered = Instant::now();
            state.stats = Self::sized(worker, response.stats.unwrap_or_default());
        }
    }

    /// Снимает с работы воркеры, которые простаивают, зависли или не отдают отменённые запросы.
    fn replace_unhealthy(&self) {
        for worker in self.snapshot() {
            self.rotate(&worker.log);
            Self::measure(&worker);
        }

        let mut workers = lock(&self.workers);
        for worker in workers.iter() {
            let mut state = lock(&worker.state);
            if state.phase != Phase::Ready {
                continue;
            }
            let hung = state.answered.elapsed() > self.limits.worker_silence;
            let stuck = state
                .requests
                .values()
                .flatten()
                .any(|cancelled| cancelled.elapsed() > self.limits.abandoned);
            let idle =
                state.requests.is_empty() && state.last_used.elapsed() > self.limits.worker_idle;
            let reason = if worker.exited() {
                "завершился сам"
            } else if hung {
                "не отвечает"
            } else if stuck {
                "не прекращает отменённый запрос"
            } else if idle {
                "простаивает"
            } else {
                continue;
            };
            state.phase = Phase::Retired;
            drop(state);
            self.log(&format!("воркер {} {reason}", worker.id));
            if hung {
                worker.kill();
            }
        }
        self.sweep(&mut workers);
    }

    /// Держит память всех воркеров в бюджете: сначала вытесняет кэши, начиная с давно не нужных,
    /// затем останавливает свободные воркеры, а если не помогло и это, новые запросы ждут.
    fn balance(&self) {
        let workers = self.snapshot();
        let size = |worker: &Worker| lock(&worker.state).stats.working_set_bytes;
        let total = || workers.iter().map(|worker| size(worker)).sum::<u64>();
        let budget = self.budget();
        let pressure = machine::pressure();

        if total() > budget {
            // Пока кэш вытесняется, новая работа не начинается.
            self.queue.set_over_budget(true);
        }
        for worker in &workers {
            if total() <= budget {
                break;
            }
            {
                let mut state = lock(&worker.state);
                if state.phase != Phase::Ready
                    || state.trimmed.is_some_and(|at| at.elapsed() < TRIM_PAUSE)
                {
                    continue;
                }
                state.trimmed = Some(Instant::now());
            }
            self.shrink(worker, "trim", "кэш вытеснен");
        }
        for worker in &workers {
            self.relieve(worker, pressure);
        }

        for worker in &workers {
            if total() <= budget {
                break;
            }
            // Размер мог быть измерен посреди работы. Свободный воркер отдаёт больше, и терять его незачем.
            let is_idle = {
                let mut state = lock(&worker.state);
                let is_idle = state.phase == Phase::Ready
                    && state.requests.is_empty()
                    && state.relieved < Relief::Caches;
                if is_idle {
                    state.relieved = Relief::Caches;
                }
                is_idle
            };
            if is_idle {
                self.shrink(worker, "shed", "работа кончилась, кэш вытеснен");
                if total() <= budget {
                    break;
                }
            }
            let mut all = lock(&self.workers);
            let mut state = lock(&worker.state);
            if state.phase == Phase::Ready && state.requests.is_empty() {
                state.phase = Phase::Retired;
                state.stats = Stats::default();
                drop(state);
                self.log(&format!("воркер {} освобождает память", worker.id));
                self.sweep(&mut all);
            }
        }

        let total = total();
        self.used.store(total, Ordering::Relaxed);
        // Под критическим давлением система уходит в своп, и запросы по одному закончатся раньше, чем все сразу.
        self.queue
            .set_over_budget(total > budget || pressure == Pressure::Critical);
    }

    /// Просит воркер отдать память и пишет в журнал, сколько он отдал.
    fn shrink(&self, worker: &Worker, op: &str, done: &str) {
        let size = || lock(&worker.state).stats.working_set_bytes;
        let before = size();
        if let Ok(Response {
            stats: Some(stats), ..
        }) = client::ask(&worker.endpoint, op, "", TRIM)
        {
            lock(&worker.state).stats = Self::sized(worker, stats);
        }
        self.log(&format!(
            "воркер {}: {done}, {} → {} МБ",
            worker.id,
            before >> 20,
            size() >> 20
        ));
    }

    /// Свободный воркер отдаёт память, не дожидаясь бюджета: рядом IDE, браузер и агенты.
    fn relieve(&self, worker: &Arc<Worker>, pressure: Pressure) {
        let wanted = {
            let mut state = lock(&worker.state);
            if state.phase != Phase::Ready || !state.requests.is_empty() {
                return;
            }
            let wanted = relief::wanted(pressure, state.last_used.elapsed());
            if wanted <= state.relieved {
                return;
            }
            state.relieved = wanted;
            wanted
        };
        match wanted {
            Relief::None => {}
            Relief::Garbage => self.shrink(worker, "collect", "мусор собран"),
            Relief::Caches => self.shrink(worker, "shed", "система просит память, кэш вытеснен"),
            Relief::Process => {
                let mut workers = lock(&self.workers);
                let mut state = lock(&worker.state);
                // Пока решение принималось, мог прийти запрос.
                if state.phase == Phase::Ready && state.requests.is_empty() {
                    state.phase = Phase::Retired;
                    state.stats = Stats::default();
                    drop(state);
                    self.log(&format!(
                        "воркер {}: памяти в системе почти нет, воркер остановлен",
                        worker.id
                    ));
                    self.sweep(&mut workers);
                }
            }
        }
    }

    fn status(&self) -> DaemonStatus {
        let load = self.queue.load();
        let mut worktrees: Vec<_> = lock(&self.trees)
            .iter()
            .map(|(root, tree)| WorktreeStatus {
                root: root.clone(),
                requests: tree.requests,
                projects: tree.projects,
                cached_projects: tree.cached,
                ..WorktreeStatus::default()
            })
            .collect();
        for (root, (running, queued)) in load.roots {
            let index = worktrees
                .iter()
                .position(|tree| tree.root == root)
                .unwrap_or_else(|| {
                    worktrees.push(WorktreeStatus {
                        root,
                        ..WorktreeStatus::default()
                    });
                    worktrees.len() - 1
                });
            worktrees[index].running = running;
            worktrees[index].queued = queued;
        }
        worktrees.sort_by(|a, b| a.root.cmp(&b.root));
        DaemonStatus {
            pid: std::process::id(),
            uptime_seconds: self.started.elapsed().as_secs(),
            memory_budget: self.budget(),
            memory_pressure: machine::pressure().name().into(),
            memory_used: self.used.load(Ordering::Relaxed),
            over_budget: load.over_budget,
            slots: self.slots,
            running: load.running,
            queued: load.queued,
            queued_checks: load.queued_checks,
            workers: self
                .snapshot()
                .iter()
                .map(|worker| {
                    Self::measure(worker);
                    let state = lock(&worker.state);
                    WorkerStatus {
                        id: worker.id.clone(),
                        pid: worker.pid,
                        active: state.requests.len(),
                        stats: state.stats.clone(),
                    }
                })
                .collect(),
            worktrees,
        }
    }
}
