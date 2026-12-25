//! Демон: запускает воркеры, передаёт им запросы и следит за общим бюджетом памяти.
//! О языках он не знает ничего: команду воркера присылает CLI.

use std::collections::HashMap;
use std::fs::{self, File};
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Condvar, Mutex, MutexGuard, PoisonError};
use std::thread;
use std::time::{Duration, Instant};

use interprocess::local_socket::traits::ListenerExt as _;
use interprocess::local_socket::{ListenerOptions, Stream};

use crate::protocol::{self, DaemonStatus, Request, Response, Stats, WorkerSpec, WorkerStatus};
use crate::{client, paths};

const WORKER_START: Duration = Duration::from_secs(20);
const WORKER_IDLE: Duration = Duration::from_secs(15 * 60);
const DAEMON_IDLE: Duration = Duration::from_secs(60 * 60);
const MONITOR_PERIOD: Duration = Duration::from_secs(3);

struct Worker {
    id: String,
    endpoint: String,
    child: Mutex<Child>,
    active: AtomicUsize,
    last_used: Mutex<Instant>,
}

struct Daemon {
    home: PathBuf,
    budget: u64,
    workers: Mutex<HashMap<String, Arc<Worker>>>,
    /// Память всех воркеров по последнему замеру.
    used: AtomicU64,
    active: Mutex<usize>,
    finished: Condvar,
    last_used: Mutex<Instant>,
}

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(PoisonError::into_inner)
}

/// Бюджет памяти всех воркеров: `SFAH_MEMORY_MB` или четверть памяти машины,
/// но не больше половины свободной сейчас.
fn memory_budget() -> u64 {
    if let Some(megabytes) = std::env::var("SFAH_MEMORY_MB")
        .ok()
        .and_then(|v| v.parse::<u64>().ok())
    {
        return megabytes * 1024 * 1024;
    }
    let mut system = sysinfo::System::new();
    system.refresh_memory();
    (system.total_memory() / 4)
        .min(system.available_memory() / 2)
        .max(1 << 30)
}

/// Одновременных компиляций: `SFAH_PARALLEL` или треть ядер. Каждая компиляция сама использует несколько потоков.
fn parallelism() -> usize {
    std::env::var("SFAH_PARALLEL")
        .ok()
        .and_then(|v| v.parse().ok())
        .unwrap_or_else(|| {
            let cores = thread::available_parallelism().map_or(4, std::num::NonZero::get);
            (cores / 3).max(2)
        })
}

pub fn run() -> io::Result<()> {
    let home = paths::home()?;
    paths::private_dir(&home)?;
    fs::create_dir_all(home.join("logs"))?;
    let endpoint = paths::daemon_endpoint(&home)?;

    // Блокировка живёт, пока жив процесс, поэтому сокет, оставшийся после сбоя, можно спокойно удалить.
    let name = Path::new(&endpoint)
        .file_name()
        .unwrap_or_default()
        .to_string_lossy()
        .into_owned();
    paths::private_dir(&home.join("run"))?;
    let guard = File::create(home.join("run").join(format!("{name}.lock")))?;
    if guard.try_lock().is_err() {
        return Ok(());
    }
    if cfg!(unix) {
        let _ = fs::remove_file(&endpoint);
    }
    let listener = ListenerOptions::new()
        .name(paths::socket_name(&endpoint)?)
        .create_sync()?;

    let daemon = Arc::new(Daemon {
        budget: memory_budget(),
        home,
        workers: Mutex::default(),
        used: AtomicU64::new(0),
        active: Mutex::new(0),
        finished: Condvar::new(),
        last_used: Mutex::new(Instant::now()),
    });
    daemon.log("запущен");

    let monitor = Arc::clone(&daemon);
    let monitored = endpoint.clone();
    thread::spawn(move || {
        loop {
            thread::sleep(MONITOR_PERIOD);
            monitor.balance();
            if *lock(&monitor.active) == 0 && lock(&monitor.last_used).elapsed() > DAEMON_IDLE {
                monitor.exit(&monitored);
            }
        }
    });

    for connection in listener.incoming() {
        match connection {
            Ok(stream) => {
                let daemon = Arc::clone(&daemon);
                let endpoint = endpoint.clone();
                thread::spawn(move || daemon.serve(stream, &endpoint));
            }
            Err(error) => daemon.log(&format!("соединение не принято: {error}")),
        }
    }
    Ok(())
}

impl Daemon {
    fn log(&self, message: &str) {
        let path = self.home.join("logs/daemon.log");
        if let Ok(mut file) = File::options().create(true).append(true).open(path) {
            let seconds = std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_secs();
            let _ = writeln!(file, "{seconds} [{}] {message}", std::process::id());
        }
    }

    fn serve(&self, mut stream: Stream, endpoint: &str) {
        let Ok(request) = protocol::read::<Request>(&mut stream) else {
            return;
        };
        *lock(&self.last_used) = Instant::now();
        let response = match request.op.as_str() {
            "status" => Response {
                daemon: Some(self.status()),
                ..Response::default()
            },
            "stop" => {
                let _ = protocol::write(&mut stream, &Response::default());
                self.exit(endpoint);
            }
            _ => self.forward(&request),
        };
        if let Err(error) = protocol::write(&mut stream, &response) {
            self.log(&format!("ответ не доставлен: {error}"));
        }
        *lock(&self.last_used) = Instant::now();
    }

    fn exit(&self, endpoint: &str) -> ! {
        for worker in lock(&self.workers).values() {
            let _ = lock(&worker.child).kill();
        }
        if cfg!(unix) {
            let _ = fs::remove_file(endpoint);
        }
        self.log("остановлен");
        std::process::exit(0)
    }

    fn forward(&self, request: &Request) -> Response {
        let Some(spec) = &request.worker else {
            return Response::failure("запрос без воркера");
        };
        self.enter();
        // Воркер мог завершиться между запросами: одна новая попытка с новым процессом.
        let mut result = self.attempt(spec, request);
        if result.is_err() {
            result = self.attempt(spec, request);
        }
        self.leave();
        result.unwrap_or_else(|error| {
            self.log(&format!("{}: {error}", spec.id));
            Response::failure(format!("воркер {}: {error}", spec.id))
        })
    }

    /// Пока память выше бюджета, новый запрос ждёт завершения начатых. Последний запрос не ждёт никого.
    fn enter(&self) {
        let mut active = lock(&self.active);
        while *active > 0 && self.used.load(Ordering::Relaxed) > self.budget {
            active = self
                .finished
                .wait_timeout(active, MONITOR_PERIOD)
                .unwrap_or_else(PoisonError::into_inner)
                .0;
        }
        *active += 1;
    }

    fn leave(&self) {
        *lock(&self.active) -= 1;
        self.finished.notify_all();
    }

    fn attempt(&self, spec: &WorkerSpec, request: &Request) -> io::Result<Response> {
        let worker = self.worker(spec)?;
        worker.active.fetch_add(1, Ordering::SeqCst);
        let forwarded = Request {
            worker: None,
            ..request.clone()
        };
        let result = client::send(&worker.endpoint, &forwarded);
        worker.active.fetch_sub(1, Ordering::SeqCst);
        *lock(&worker.last_used) = Instant::now();
        if result.is_err() {
            self.discard(&worker);
        }
        result
    }

    fn worker(&self, spec: &WorkerSpec) -> io::Result<Arc<Worker>> {
        // Запуск под блокировкой: одновременные запросы не должны поднять два одинаковых воркера.
        let mut workers = lock(&self.workers);
        if let Some(worker) = workers.get(&spec.id) {
            if lock(&worker.child).try_wait()?.is_none() {
                return Ok(Arc::clone(worker));
            }
            workers.remove(&spec.id);
        }

        let name = paths::digest(&[
            &spec.id,
            &std::process::id().to_string(),
            &format!("{:?}", Instant::now()),
        ]);
        let endpoint = paths::endpoint(&self.home, &name)?;
        let log = File::options()
            .create(true)
            .append(true)
            .open(self.home.join("logs").join(format!("{}.log", spec.id)))?;
        let mut child = Command::new(&spec.program)
            .args(&spec.args)
            .args([
                "--pipe",
                &endpoint,
                "--memory",
                &self.budget.to_string(),
                "--parallel",
                &parallelism().to_string(),
            ])
            .arg("--cache")
            .arg(self.home.join("cache"))
            .current_dir(&self.home)
            // Настоящий потолок кучи: замеры раз в несколько секунд за всплеском не успевают.
            .env_remove(client::DAEMON_MARK)
            .env("DOTNET_GCHeapHardLimit", format!("{:x}", self.budget))
            // Воркер завершается, когда этот канал закрыт, поэтому не переживает и убитого демона.
            .stdin(Stdio::piped())
            .stdout(log.try_clone()?)
            .stderr(log)
            .spawn()?;

        let started = Instant::now();
        let probe = Request {
            op: "stats".into(),
            ..Request::default()
        };
        while client::send(&endpoint, &probe).is_err() {
            if let Some(status) = child.try_wait()? {
                return Err(io::Error::other(format!(
                    "завершился при запуске ({status}), журнал: logs/{}.log",
                    spec.id
                )));
            }
            if started.elapsed() > WORKER_START {
                let _ = child.kill();
                return Err(io::Error::new(
                    io::ErrorKind::TimedOut,
                    "не ответил после запуска",
                ));
            }
            thread::sleep(Duration::from_millis(10));
        }
        self.log(&format!("воркер {} запущен, pid {}", spec.id, child.id()));

        let worker = Arc::new(Worker {
            id: spec.id.clone(),
            endpoint,
            child: Mutex::new(child),
            active: AtomicUsize::new(0),
            last_used: Mutex::new(Instant::now()),
        });
        workers.insert(spec.id.clone(), Arc::clone(&worker));
        Ok(worker)
    }

    fn discard(&self, worker: &Arc<Worker>) {
        let mut workers = lock(&self.workers);
        if workers
            .get(&worker.id)
            .is_some_and(|current| Arc::ptr_eq(current, worker))
        {
            workers.remove(&worker.id);
        }
        drop(workers);
        let mut child = lock(&worker.child);
        let _ = child.kill();
        let _ = child.wait();
        if cfg!(unix) {
            let _ = fs::remove_file(&worker.endpoint);
        }
        self.log(&format!("воркер {} остановлен", worker.id));
    }

    fn stats(worker: &Worker) -> Stats {
        let request = Request {
            op: "stats".into(),
            ..Request::default()
        };
        client::send(&worker.endpoint, &request)
            .ok()
            .and_then(|r| r.stats)
            .unwrap_or_default()
    }

    fn snapshot(&self) -> Vec<Arc<Worker>> {
        let mut workers: Vec<_> = lock(&self.workers).values().cloned().collect();
        workers.sort_by_key(|worker| *lock(&worker.last_used));
        workers
    }

    /// Останавливает простаивающие воркеры. Если память выше бюджета, вытесняет кэши, начиная с давно не нужных.
    fn balance(&self) {
        let mut sizes = Vec::new();
        for worker in self.snapshot() {
            let idle = worker.active.load(Ordering::SeqCst) == 0;
            if idle && lock(&worker.last_used).elapsed() > WORKER_IDLE {
                self.discard(&worker);
            } else {
                let size = Self::stats(&worker).working_set_bytes;
                sizes.push((worker, size));
            }
        }

        let mut total: u64 = sizes.iter().map(|(_, size)| size).sum();
        for (worker, size) in &sizes {
            if total <= self.budget {
                break;
            }
            let request = Request {
                op: "trim".into(),
                ..Request::default()
            };
            let trimmed = client::send(&worker.endpoint, &request)
                .ok()
                .and_then(|r| r.stats)
                .map_or(*size, |s| s.working_set_bytes);
            self.log(&format!(
                "воркер {}: кэш вытеснен, {} → {} МБ",
                worker.id,
                size >> 20,
                trimmed >> 20
            ));
            total = total - size + trimmed;
        }
        self.used.store(total, Ordering::Relaxed);
        self.finished.notify_all();
    }

    fn status(&self) -> DaemonStatus {
        DaemonStatus {
            pid: std::process::id(),
            memory_budget: self.budget,
            workers: self
                .snapshot()
                .iter()
                .map(|worker| WorkerStatus {
                    id: worker.id.clone(),
                    pid: lock(&worker.child).id(),
                    active: worker.active.load(Ordering::SeqCst),
                    stats: Self::stats(worker),
                })
                .collect(),
        }
    }
}
