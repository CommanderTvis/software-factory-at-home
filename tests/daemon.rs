//! Проверки демона с поддельным воркером: без .NET, поэтому быстро. Запуск: `cargo test --test daemon`.
//! Воркером служит сама эта программа, а `dotnet` подменяет скрипт. Порядок событий задают файлы-ворота, а не паузы.
//! На Windows вместо скрипта копия этой программы с именем `dotnet.exe`.

#[path = "../src/channel.rs"]
mod channel;
mod common;

use std::env::consts::EXE_SUFFIX;
use std::fs::{self, File};
use std::io::{self, Read, Write};
#[cfg(unix)]
use std::os::unix::fs::PermissionsExt;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Output, Stdio};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use std::{env, thread};

use channel::{Listener, Stream};
use common::{alive, install, kill};
use serde_json::{Value, json};
use tempfile::TempDir;

const PATIENCE: Duration = Duration::from_secs(20);

fn wait_for<T>(what: &str, mut probe: impl FnMut() -> Option<T>) -> T {
    let started = Instant::now();
    loop {
        if let Some(value) = probe() {
            return value;
        }
        assert!(started.elapsed() < PATIENCE, "не дождались: {what}");
        thread::sleep(Duration::from_millis(5));
    }
}

fn until(what: &str, mut condition: impl FnMut() -> bool) {
    wait_for(what, || condition().then_some(()));
}

fn send(stream: &mut Stream, message: &Value) -> io::Result<()> {
    let body = message.to_string();
    let mut frame = u32::try_from(body.len()).unwrap().to_le_bytes().to_vec();
    frame.extend_from_slice(body.as_bytes());
    stream.write_all(&frame)
}

fn receive(stream: &mut Stream) -> io::Result<Value> {
    let mut header = [0; 4];
    stream.read_exact(&mut header)?;
    let mut body = vec![0; u32::from_le_bytes(header) as usize];
    stream.read_exact(&mut body)?;
    Ok(serde_json::from_slice(&body)?)
}

fn append(path: &Path, line: &str) {
    let mut file = File::options()
        .create(true)
        .append(true)
        .open(path)
        .unwrap();
    file.write_all(format!("{line}\n").as_bytes()).unwrap();
}

/// Поддельный воркер. Что делать с запросом, говорит первый аргумент компиляции или файл `directive` в worktree:
/// `ok`, `gate:имя` (ждать файл), `crash`, `crash-once:имя`, `unexplained`, `unexplained-once:имя` (ошибка без причины),
/// `spawn` (запустить долгий процесс и ждать ворот `never`).
#[cfg(unix)]
#[test]
#[ignore = "запускается демоном"]
fn fake_worker() {
    let Ok(arguments) = env::var("FAKE_ARGS") else {
        return;
    };
    let arguments: Vec<_> = arguments.split(' ').map(str::to_owned).collect();
    work(&PathBuf::from(env::var("FAKE_DIR").unwrap()), &arguments);
}

/// На Windows скрипт программой не запустить. Поэтому копия этого файла с именем `dotnet.exe` делает то же, что скрипт,
/// ещё до `main`: дальше обработчик тестов не понял бы её аргументов.
#[cfg(windows)]
#[used]
#[unsafe(link_section = ".CRT$XCU")]
static FAKE_DOTNET: extern "C" fn() = {
    extern "C" fn start() {
        let program = env::current_exe().unwrap();
        if program.file_name() != Some("dotnet.exe".as_ref()) {
            return;
        }
        let directory = program.parent().unwrap().parent().unwrap();
        let arguments: Vec<_> = env::args().skip(1).collect();
        match arguments.first().map(String::as_str) {
            Some("--version") => println!("9.9.9"),
            Some("--list-sdks") => println!("9.9.9 [{}]", directory.join("dotnet/sdk").display()),
            _ if arguments[1].ends_with("csc.dll") => {
                println!("stock {}", arguments[2..].join(" "))
            }
            _ => work(directory, &arguments),
        }
        std::process::exit(0);
    }
    start
};

fn work(directory: &Path, arguments: &[String]) {
    let pipe = arguments
        .iter()
        .skip_while(|argument| *argument != "--pipe")
        .nth(1)
        .unwrap();
    let events = directory.join("events");
    append(&events, &format!("worker {}", std::process::id()));
    if directory.join("bad-start").exists() {
        std::process::exit(1);
    }
    thread::spawn(|| {
        let _ = io::stdin().read_to_end(&mut Vec::new());
        std::process::exit(0);
    });
    while directory.join("slow-start").exists() {
        thread::sleep(Duration::from_millis(5));
    }
    let cancelled = Arc::new(Mutex::new(Vec::<String>::new()));
    let mut listener = Listener::bind(pipe).unwrap();
    loop {
        let mut stream = listener.accept().unwrap();
        let (directory, cancelled) = (directory.to_owned(), Arc::clone(&cancelled));
        thread::spawn(move || {
            if let Ok(request) = receive(&mut stream) {
                let response = fake_response(&directory, &cancelled, &request);
                let _ = send(&mut stream, &response);
            }
        });
    }
}

// Процесс намеренно остаётся без присмотра: завершить его должен демон.
#[allow(clippy::zombie_processes)]
fn fake_response(directory: &Path, cancelled: &Mutex<Vec<String>>, request: &Value) -> Value {
    let events = directory.join("events");
    let read = |name: &str| fs::read_to_string(directory.join(name)).ok();
    let stats = || {
        let megabytes: u64 = read("memory").map_or(1, |text| text.trim().parse().unwrap());
        json!({"stats": {"workingSetBytes": megabytes << 20, "resultHits": 7}})
    };
    let id = request["id"].as_str().unwrap_or_default().to_owned();
    match request["op"].as_str().unwrap() {
        "stats" => {
            while directory.join("mute").exists() {
                thread::sleep(Duration::from_millis(5));
            }
            return stats();
        }
        op @ ("trim" | "shed") => {
            append(&events, op);
            if let Some(memory) = read("memory-trimmed") {
                fs::write(directory.join("memory"), memory).unwrap();
            }
            return stats();
        }
        "collect" => {
            append(&events, "collect");
            return stats();
        }
        "cancel" => {
            cancelled.lock().unwrap().push(id);
            return json!({});
        }
        _ => {}
    }
    let root = Path::new(request["root"].as_str().unwrap());
    let directive = request["args"][0].as_str().map_or_else(
        || fs::read_to_string(root.join("directive")).unwrap_or("ok".into()),
        str::to_owned,
    );
    let name = root.file_name().unwrap().to_string_lossy().into_owned();
    append(&events, &format!("begin {name} {directive}"));
    let gate = |gate: &str| {
        until("ворота", || {
            directory.join(gate).exists() || cancelled.lock().unwrap().contains(&id)
        });
    };
    match directive.split_once(':').unwrap_or((&directive, "")) {
        ("gate", file) => gate(file),
        ("crash", _) => std::process::abort(),
        ("crash-once", file) if !directory.join(file).exists() => {
            fs::write(directory.join(file), "").unwrap();
            std::process::abort();
        }
        ("spawn", _) => {
            // На Windows демон завершает только сам воркер, поэтому потомком здесь считается он.
            let child = if cfg!(windows) {
                std::process::id()
            } else {
                Command::new("sleep").arg("600").spawn().unwrap().id()
            };
            append(&events, &format!("child {child}"));
            gate("never");
        }
        _ => {}
    }
    let end = if cancelled.lock().unwrap().contains(&id) {
        "cancelled"
    } else {
        "end"
    };
    append(&events, &format!("{end} {name} {directive}"));
    let unexplained = match directive.split_once(':').unwrap_or((&directive, "")) {
        ("unexplained", _) => true,
        ("unexplained-once", file) if !directory.join(file).exists() => {
            fs::write(directory.join(file), "").unwrap();
            true
        }
        _ => false,
    };
    if unexplained {
        return json!({"output": "error CS7038: Failed\n", "exitCode": 1, "unexplained": true, "projects": 3});
    }
    json!({"output": format!("compiled {directive}\n"), "fromCache": directive == "ok", "projects": 3, "cachedProjects": 2})
}

/// Отдельный SFAH_HOME со своим демоном, поддельным SDK и установленной подменой csc.
struct Bench {
    temp: TempDir,
    limits: &'static str,
    parallel: &'static str,
}

impl Drop for Bench {
    fn drop(&mut self) {
        let _ = self.sfah(&["stop"]).output();
    }
}

impl Bench {
    fn new() -> Self {
        Self::with("2", "")
    }

    fn with(parallel: &'static str, limits: &'static str) -> Self {
        let bench = Self {
            temp: tempfile::tempdir().unwrap(),
            limits,
            parallel,
        };
        for path in ["bin", "dotnet/sdk/9.9.9", "workers/roslyn-9.9.9"] {
            fs::create_dir_all(bench.path(path)).unwrap();
        }
        bench.tree("main");
        install(Path::new(env!("CARGO_BIN_EXE_sfah")), &bench.program());
        common::install_shim(&bench.program(), &bench.path("bin").join(common::shim()));
        bench.write("workers/roslyn-9.9.9/sfah-worker-roslyn.dll", "");
        if cfg!(windows) {
            install(
                &env::current_exe().unwrap(),
                &bench.path("dotnet/dotnet.exe"),
            );
            return bench;
        }
        let script = format!(
            r#"#!/bin/sh
case "$1 $2" in
  "--version ") echo 9.9.9 ;;
  "--list-sdks ") echo "9.9.9 [{root}/dotnet/sdk]" ;;
  *csc.dll) shift 2; echo "stock $*"; exit 0 ;;
  *) FAKE_DIR='{root}' FAKE_ARGS="$*" exec '{program}' --ignored --exact fake_worker --nocapture ;;
esac
"#,
            root = bench.temp.path().display(),
            program = env::current_exe().unwrap().display(),
        );
        bench.write("script", &script);
        install(&bench.path("script"), &bench.path("dotnet/dotnet"));
        bench
    }

    fn path(&self, name: &str) -> PathBuf {
        self.temp.path().join(name)
    }

    fn program(&self) -> PathBuf {
        self.path("bin").join(format!("sfah{EXE_SUFFIX}"))
    }

    fn write(&self, name: &str, text: &str) {
        // Замена целиком: воркер не должен прочитать наполовину записанный файл.
        fs::write(self.path("draft"), text).unwrap();
        fs::rename(self.path("draft"), self.path(name)).unwrap();
    }

    fn remove(&self, name: &str) {
        fs::remove_file(self.path(name)).unwrap();
    }

    fn tree(&self, name: &str) -> PathBuf {
        let root = self.path("trees").join(name);
        fs::create_dir_all(root.join(".git")).unwrap();
        // Без проекта CLI откажет сам и до демона не дойдёт.
        fs::write(root.join("App.csproj"), "<Project />").unwrap();
        root
    }

    fn command(&self, program: &str, args: &[&str]) -> Command {
        let program = self.path("bin").join(format!("{program}{EXE_SUFFIX}"));
        let mut command = Command::new(program);
        let inherited = env::var_os("PATH").unwrap();
        let path = std::iter::once(self.path("dotnet")).chain(env::split_paths(&inherited));
        let path = env::join_paths(path).unwrap();
        command
            .args(args)
            .current_dir(self.path("trees/main"))
            .env("PATH", path)
            .env("SFAH_HOME", self.path("home"))
            .env("SFAH_WORKERS", self.path("workers"))
            .env("SFAH_MEMORY_MB", "100")
            .env("SFAH_PARALLEL", self.parallel)
            .env("SFAH_LIMITS", format!("tick=20,{}", self.limits))
            .env_remove("SFAH_DAEMON")
            .stdout(Stdio::piped())
            .stderr(Stdio::piped());
        command
    }

    fn sfah(&self, args: &[&str]) -> Command {
        self.command("sfah", args)
    }

    /// Подмена csc, как её вызывает MSBuild.
    fn csc(&self, tree: &str, directive: &str) -> Command {
        let mut command = self.command("sfah-csc", &[directive]);
        command
            .current_dir(self.tree(tree))
            .env("SFAH_SDK_DIR", self.path("dotnet/sdk/9.9.9"));
        command
    }

    fn compile(&self, directive: &str) -> String {
        text(self.csc("main", directive).output().unwrap())
    }

    fn check(&self, tree: &str) -> Child {
        self.sfah(&["check"])
            .current_dir(self.tree(tree))
            .spawn()
            .unwrap()
    }

    fn events(&self) -> Vec<String> {
        fs::read_to_string(self.path("events"))
            .unwrap_or_default()
            .lines()
            .map(str::to_owned)
            .collect()
    }

    fn wait_event(&self, event: &str) {
        until(event, || self.events().iter().any(|line| line == event));
    }

    fn count(&self, prefix: &str) -> usize {
        self.events()
            .iter()
            .filter(|line| line.starts_with(prefix))
            .count()
    }

    fn pid_after(&self, prefix: &str) -> u32 {
        let events = self.events();
        let line = events.iter().rfind(|line| line.starts_with(prefix));
        line.unwrap()[prefix.len()..].trim().parse().unwrap()
    }

    fn log(&self) -> String {
        fs::read_to_string(self.path("home/logs/daemon.log")).unwrap_or_default()
    }

    fn daemons_started(&self) -> usize {
        self.log().matches("запущен, бюджет").count()
    }

    fn files(&self, extension: &str) -> Vec<PathBuf> {
        let mut files: Vec<_> = fs::read_dir(self.path("home/run"))
            .into_iter()
            .flatten()
            .map(|entry| entry.unwrap().path())
            .filter(|path| {
                path.extension() == Some(extension.as_ref())
                    && path
                        .file_name()
                        .unwrap()
                        .to_string_lossy()
                        .trim_start_matches("sfah-")
                        .starts_with('d')
            })
            .collect();
        files.sort();
        files
    }

    /// Адреса работающих демонов. Имя канала Windows повторяет имя файла блокировки, а сам канал исчезает с демоном.
    fn endpoints(&self) -> Vec<String> {
        if cfg!(windows) {
            return self
                .files("lock")
                .iter()
                .map(|path| format!("sfah-{}", path.file_stem().unwrap().to_str().unwrap()))
                .filter(|endpoint| channel::connect(endpoint, PATIENCE).is_ok())
                .collect();
        }
        self.files("sock")
            .iter()
            .map(|path| path.to_str().unwrap().to_owned())
            .collect()
    }

    fn connect(&self) -> Stream {
        // Файл сокета появляется чуть раньше, чем демон начинает слушать.
        let mut stream = wait_for("сокет демона", || {
            channel::connect(self.endpoints().first()?, PATIENCE).ok()
        });
        stream.limit_reads(PATIENCE);
        stream.limit_writes(PATIENCE);
        stream
    }

    fn status(&self) -> Value {
        let mut stream = self.connect();
        send(&mut stream, &json!({"op": "status"})).unwrap();
        receive(&mut stream).unwrap()["daemon"].clone()
    }

    fn daemon(&self) -> u32 {
        u32::try_from(self.status()["pid"].as_u64().unwrap()).unwrap()
    }
}

fn text(output: Output) -> String {
    String::from_utf8_lossy(&output.stdout).into_owned() + &String::from_utf8_lossy(&output.stderr)
}

fn finish(child: Child) -> String {
    text(child.wait_with_output().unwrap())
}

// Жизненный цикл

#[test]
fn thirty_clients_start_one_daemon_and_one_worker() {
    let bench = Bench::new();
    let clients: Vec<_> = (0..30)
        .map(|index| bench.csc(&format!("tree{index}"), "ok").spawn().unwrap())
        .collect();
    for client in clients {
        assert_eq!(finish(client), "compiled ok\n");
    }
    assert_eq!(bench.daemons_started(), 1);
    assert_eq!(bench.count("worker "), 1);
}

/// Когда-то демон, запущенный из подмены, принимал себя за csc и запускал следующего без конца.
#[test]
fn daemon_never_starts_itself_through_the_shim() {
    let bench = Bench::new();
    // Обычный путь: первый запрос приходит от подмены, и демон ровно один.
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    assert_eq!(bench.daemons_started(), 1);
    assert!(bench.sfah(&["stop"]).status().unwrap().success());

    // Процесс с именем подмены и отметкой демона становится демоном, а не клиентом.
    let mut daemon = bench
        .csc("main", "daemon")
        .env("SFAH_DAEMON", "1")
        .spawn()
        .unwrap();
    until("демон с именем подмены", || {
        !bench.endpoints().is_empty()
    });
    assert_eq!(bench.daemon(), daemon.id());
    assert_eq!(bench.daemons_started(), 2);
    assert!(bench.sfah(&["stop"]).status().unwrap().success());
    assert!(daemon.wait().unwrap().success());

    // С отметкой демона никакой вызов нового демона не запускает, под каким бы именем ни пришёл.
    let marked = [
        bench.csc("main", "ok"),
        bench.command("sfah-csc", &["csc", "ok"]),
        bench.sfah(&["csc", "ok"]),
        bench.sfah(&["check"]),
    ];
    for mut command in marked {
        command
            .env("SFAH_DAEMON", "1")
            .env("SFAH_SDK_DIR", bench.path("dotnet/sdk/9.9.9"));
        let output = text(command.output().unwrap());
        assert!(!output.contains("compiled"), "{output}");
    }
    assert_eq!(bench.daemons_started(), 2);
    assert!(bench.endpoints().is_empty());
}

#[test]
fn idle_daemon_and_worker_exit_and_come_back() {
    let bench = Bench::with("2", "worker-idle=50,daemon-idle=300");
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    let worker = bench.pid_after("worker ");
    until("остановка воркера", || !alive(worker));
    until("выход демона", || {
        bench.log().contains("завершение: простой")
    });
    until("сокет убран", || bench.endpoints().is_empty());
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    assert_eq!(bench.daemons_started(), 2);
}

#[test]
fn upgraded_binary_gets_a_new_daemon_and_the_old_one_finishes_its_work() {
    let bench = Bench::new();
    let client = bench.csc("main", "gate:open").spawn().unwrap();
    bench.wait_event("begin main gate:open");
    let (old, old_socket) = (bench.daemon(), bench.endpoints().remove(0));

    // Подмену csc никто не обновлял: на Windows это по-прежнему копия старой программы.
    common::upgrade(Path::new(env!("CARGO_BIN_EXE_sfah")), &bench.program());
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    assert_eq!(bench.daemons_started(), 2);
    assert!(alive(old), "старый демон бросил начатый запрос");

    bench.write("open", "");
    assert_eq!(finish(client), "compiled gate:open\n");
    until("выход старого демона", || !alive(old));
    assert!(!bench.endpoints().contains(&old_socket));
}

#[test]
fn killed_daemon_leaves_no_orphans_and_its_socket_does_not_matter() {
    let bench = Bench::new();
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    let worker = bench.pid_after("worker ");
    kill(bench.daemon());
    until("выход воркера", || !alive(worker));
    if cfg!(unix) {
        assert_eq!(bench.files("sock").len(), 1, "сокет должен был остаться");
    }
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    assert_eq!(bench.daemons_started(), 2);
}

#[cfg(unix)]
#[test]
fn deleted_socket_makes_the_daemon_exit() {
    let bench = Bench::new();
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    let daemon = bench.daemon();
    fs::remove_file(bench.files("sock").remove(0)).unwrap();
    until("выход демона", || !alive(daemon));
    assert_eq!(bench.compile("ok"), "compiled ok\n");
}

#[test]
fn crash_of_the_daemon_in_the_middle_of_a_request() {
    let bench = Bench::new();
    let build = bench.csc("main", "gate:open").spawn().unwrap();
    bench.write("trees/main/directive", "gate:open");
    let check = bench.check("main");
    until("оба запроса в воркере", || {
        bench.count("begin main gate:open") == 2
    });
    kill(bench.daemon());
    assert_eq!(finish(build), "stock gate:open\n");
    bench.write("open", "");
    let output = finish(check);
    assert!(output.contains("no errors"), "{output}");
    assert_eq!(bench.daemons_started(), 2);
}

#[test]
fn crash_of_the_worker_in_the_middle_of_a_request() {
    let bench = Bench::new();
    assert_eq!(
        bench.compile("crash-once:crashed"),
        "compiled crash-once:crashed\n"
    );
    assert_eq!(bench.count("worker "), 2);
    // Запрос, который роняет воркер каждый раз, повторяется один раз и уходит стоковому компилятору.
    assert_eq!(bench.compile("crash"), "stock crash\n");
    assert_eq!(bench.count("begin main crash"), 2 + 2);
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    assert_eq!(bench.daemons_started(), 1);
}

#[test]
fn killed_client_frees_its_slot() {
    let bench = Bench::with("1", "");
    let mut client = bench.csc("main", "gate:never").spawn().unwrap();
    bench.wait_event("begin main gate:never");
    let waiting = bench.csc("other", "gate:never").spawn().unwrap();
    until("очередь", || bench.status()["queued"] == 1);
    kill(waiting.id());
    until("отмена ждущего", || {
        bench.status()["queued"] == 0
    });
    finish(waiting);

    let next = bench.csc("next", "ok").spawn().unwrap();
    client.kill().unwrap();
    client.wait().unwrap();
    assert_eq!(finish(next), "compiled ok\n");
    bench.wait_event("cancelled main gate:never");
    assert_eq!(bench.count("begin other"), 0);
    assert_eq!(bench.count("worker "), 1);
    until("место свободно", || {
        bench.status()["running"] == 0
    });
}

/// Воркер, который не умеет отменять, не должен навсегда терять место под брошенный запрос.
/// Только Unix: остановить чужой процесс на время в Windows нечем.
#[cfg(unix)]
#[test]
fn worker_that_ignores_cancellation_is_replaced() {
    let bench = Bench::with("2", "abandoned=50");
    let mut client = bench.csc("main", "spawn").spawn().unwrap();
    until("дочерний процесс", || {
        bench.count("child ") == 1
    });
    let (worker, child) = (bench.pid_after("worker "), bench.pid_after("child "));
    // Остановленный воркер не прочитает и просьбу об отмене.
    let stopped = Command::new("kill")
        .args(["-STOP", &worker.to_string()])
        .status()
        .unwrap();
    assert!(stopped.success());
    client.kill().unwrap();
    client.wait().unwrap();
    until("замена воркера", || !alive(worker));
    until("процессы воркера", || !alive(child));
    assert_eq!(bench.compile("ok"), "compiled ok\n");
}

#[test]
fn silent_worker_is_replaced_and_its_requests_are_repeated() {
    let bench = Bench::with("2", "worker-silence=300");
    let client = bench.csc("main", "gate:open").spawn().unwrap();
    bench.wait_event("begin main gate:open");
    let worker = bench.pid_after("worker ");
    bench.write("mute", "");
    until("замена воркера", || !alive(worker));
    bench.remove("mute");
    bench.write("open", "");
    assert_eq!(finish(client), "compiled gate:open\n");
    assert!(bench.count("worker ") >= 2);
}

#[test]
fn stop_while_busy_answers_everyone_and_leaves_no_processes() {
    let bench = Bench::with("1", "");
    let running = bench.csc("main", "spawn").spawn().unwrap();
    until("дочерний процесс", || {
        bench.count("child ") == 1
    });
    let queued = bench.csc("other", "ok").spawn().unwrap();
    bench.write("trees/main/directive", "gate:never");
    let check = bench.check("main");
    bench.wait_event("begin main gate:never");
    until("очередь", || bench.status()["queued"] == 1);
    let pids = [
        bench.daemon(),
        bench.pid_after("worker "),
        bench.pid_after("child "),
    ];
    let output = text(bench.sfah(&["stop"]).output().unwrap());
    assert!(output.contains("the daemon is stopped"), "{output}");
    for pid in pids {
        until("завершение процессов", || !alive(pid));
    }
    assert_eq!(finish(running), "stock spawn\n");
    assert_eq!(finish(queued), "stock ok\n");
    let output = finish(check);
    assert!(output.contains("the daemon is stopped"), "{output}");
    assert_eq!(
        bench.daemons_started(),
        1,
        "запрос не должен оживлять демона"
    );
}

// Память и очередь

#[test]
fn cache_is_dropped_before_requests_queue() {
    let bench = Bench::with("4", "");
    let first = bench.csc("main", "gate:open").spawn().unwrap();
    bench.wait_event("begin main gate:open");
    // Вытеснения кэша достаточно: очереди нет.
    bench.write("memory-trimmed", "50");
    bench.write("memory", "150");
    bench.wait_event("trim");
    until("память в бюджете", || {
        let status = bench.status();
        status["memoryUsed"] == 50 << 20 && status["overBudget"] == false
    });
    assert_eq!(
        text(bench.csc("other", "ok").output().unwrap()),
        "compiled ok\n"
    );

    // Кэш уже вытеснен, а памяти всё равно мало: новый запрос ждёт завершения начатого.
    bench.write("memory", "150");
    until("память выше бюджета", || {
        bench.status()["overBudget"] == true
    });
    let second = bench.csc("other", "gate:open").spawn().unwrap();
    until("очередь", || bench.status()["queued"] == 1);
    assert_eq!(bench.count("begin other gate:open"), 0);
    bench.write("memory", "20");
    bench.wait_event("begin other gate:open");
    bench.write("open", "");
    assert_eq!(finish(first), "compiled gate:open\n");
    assert_eq!(finish(second), "compiled gate:open\n");
}

/// Свободный воркер отдаёт память сам, но по одному разу после каждой работы, а не всё время простоя.
#[test]
fn idle_worker_returns_free_memory_once() {
    let bench = Bench::with("2", "relief-quiet=50");
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    bench.wait_event("collect");
    thread::sleep(Duration::from_millis(300));
    assert_eq!(bench.count("collect"), 1);
    assert_eq!(
        bench.count("trim") + bench.count("shed"),
        0,
        "без давления кэши остаются"
    );
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    until("вторая сборка мусора", || {
        bench.count("collect") == 2
    });
    assert_eq!(bench.count("worker "), 1);
}

#[test]
fn memory_pressure_empties_the_idle_worker_but_not_the_busy_one() {
    let bench = Bench::with("2", "pressure=2,relief-short=50");
    let busy = bench.csc("main", "gate:open").spawn().unwrap();
    bench.wait_event("begin main gate:open");
    assert_eq!(bench.status()["memoryPressure"], "warning");
    thread::sleep(Duration::from_millis(300));
    assert_eq!(bench.count("shed"), 0, "занятый воркер не трогают");
    bench.write("open", "");
    assert_eq!(finish(busy), "compiled gate:open\n");
    bench.wait_event("shed");
    thread::sleep(Duration::from_millis(300));
    assert_eq!(bench.count("shed"), 1);
}

#[test]
fn critical_pressure_stops_the_idle_worker_and_serves_one_by_one() {
    let bench = Bench::with("4", "pressure=4,relief-short=50");
    let first = bench.csc("main", "gate:open").spawn().unwrap();
    bench.wait_event("begin main gate:open");
    until("очередь закрыта", || {
        bench.status()["overBudget"] == true
    });
    let second = bench.csc("other", "ok").spawn().unwrap();
    until("очередь", || bench.status()["queued"] == 1);
    bench.write("open", "");
    assert_eq!(finish(first), "compiled gate:open\n");
    assert_eq!(finish(second), "compiled ok\n");
    let worker = bench.pid_after("worker ");
    until("остановка воркера", || !alive(worker));
    assert_eq!(bench.compile("ok"), "compiled ok\n");
}

/// Без работы надзор просыпается редко, а запрос будит его сразу.
#[test]
fn idle_daemon_sleeps_and_a_request_wakes_it() {
    let bench = Bench::with("2", "idle-tick=600000,worker-idle=50");
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    let worker = bench.pid_after("worker ");
    until("остановка воркера", || !alive(worker));
    // Дольше четырёх обычных шагов: надзор уснул на десять минут.
    thread::sleep(Duration::from_millis(400));
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    let worker = bench.pid_after("worker ");
    until("остановка второго воркера", || {
        !alive(worker)
    });
}

/// Сборка ждёт конца вывода. Дескриптор с большим номером, унаследованный демоном, держал бы её канал открытым.
#[cfg(unix)]
#[test]
fn daemon_closes_inherited_descriptors_with_big_numbers() {
    let bench = Bench::new();
    let (mut reader, writer) = io::pipe().unwrap();
    let mut command = bench.csc("main", "ok");
    {
        use std::os::fd::AsRawFd;
        use std::os::unix::process::CommandExt;
        let descriptor = writer.as_raw_fd();
        // SAFETY: между fork и exec только системные вызовы.
        unsafe {
            command.pre_exec(move || {
                let mut limit = libc::rlimit {
                    rlim_cur: 0,
                    rlim_max: 0,
                };
                libc::getrlimit(libc::RLIMIT_NOFILE, &raw mut limit);
                limit.rlim_cur = limit.rlim_max.min(4096);
                libc::setrlimit(libc::RLIMIT_NOFILE, &raw const limit);
                if libc::dup2(descriptor, 3000) < 0 {
                    return Err(io::Error::last_os_error());
                }
                Ok(())
            });
        }
    }
    assert_eq!(text(command.output().unwrap()), "compiled ok\n");
    drop((command, writer));
    let ended = thread::spawn(move || reader.read_to_end(&mut Vec::new()).unwrap());
    until("конец канала", || ended.is_finished());
    assert!(alive(bench.daemon()));
}

#[cfg(unix)]
#[test]
fn long_home_works_through_short_sockets() {
    let bench = Bench::new();
    let home = bench.path(&"очень-длинная-папка".repeat(4));
    fs::create_dir(&home).unwrap();
    let short = || -> Vec<PathBuf> {
        let entries = fs::read_dir("/tmp").unwrap().map(|e| e.unwrap().path());
        entries
            .filter(|path| path.to_string_lossy().starts_with("/tmp/sfah-"))
            .collect()
    };
    let before = short();
    let run = |args: &[&str]| text(bench.sfah(args).env("SFAH_HOME", &home).output().unwrap());
    let compiled = bench.csc("main", "ok").env("SFAH_HOME", &home).output();
    assert_eq!(text(compiled.unwrap()), "compiled ok\n");
    let status = run(&["status"]);
    assert!(status.contains("the daemon is running"), "{status}");
    assert!(
        !home
            .join("run")
            .read_dir()
            .unwrap()
            .any(|entry| { entry.unwrap().path().extension() == Some("sock".as_ref()) })
    );
    let added: Vec<_> = short()
        .into_iter()
        .filter(|p| !before.contains(p))
        .collect();
    assert!(run(&["stop"]).contains("the daemon is stopped"));
    // Удаляется только пустая папка: сокетов после остановки не остаётся.
    for path in added {
        fs::remove_dir(path).unwrap();
    }
}

/// Бюджет общий: каждый воркер в него укладывается, а вместе они выше. Свободный воркер отдаёт память занятому.
#[test]
fn budget_covers_all_workers_together() {
    let bench = Bench::new();
    fs::create_dir_all(bench.path("dotnet/sdk/8.8.8")).unwrap();
    fs::create_dir_all(bench.path("workers/roslyn-8.8.8")).unwrap();
    bench.write("workers/roslyn-8.8.8/sfah-worker-roslyn.dll", "");
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    let idle = bench.pid_after("worker ");
    let busy = bench
        .csc("main", "gate:open")
        .env("SFAH_SDK_DIR", bench.path("dotnet/sdk/8.8.8"))
        .spawn()
        .unwrap();
    bench.wait_event("begin main gate:open");
    assert_eq!(bench.count("worker "), 2);
    bench.write("memory", "60");
    until("остановка свободного воркера", || !alive(idle));
    assert!(bench.count("trim") >= 1, "сначала вытесняется кэш");
    until("память в бюджете", || {
        let status = bench.status();
        status["memoryUsed"] == 60 << 20 && status["overBudget"] == false
    });
    bench.write("open", "");
    assert_eq!(finish(busy), "compiled gate:open\n");
}

#[test]
fn big_build_starves_neither_a_check_nor_another_build() {
    let bench = Bench::with("1", "");
    let mut clients = vec![bench.csc("big", "gate:first").spawn().unwrap()];
    bench.wait_event("begin big gate:first");
    for _ in 0..8 {
        clients.push(bench.csc("big", "ok").spawn().unwrap());
    }
    until("очередь сборки", || {
        bench.status()["queued"] == 8
    });
    let small = bench.csc("small", "ok").spawn().unwrap();
    until("очередь", || bench.status()["queued"] == 9);
    // Единственное место для сборок занято, а проверка проходит сразу.
    let output = finish(bench.check("quick"));
    assert!(output.contains("no errors"), "{output}");

    bench.write("first", "");
    assert_eq!(finish(small), "compiled ok\n");
    for client in clients {
        finish(client);
    }
    let begins: Vec<_> = bench
        .events()
        .into_iter()
        .filter(|line| line.starts_with("begin "))
        .collect();
    assert_eq!(
        begins[..3],
        ["begin big gate:first", "begin quick ok", "begin small ok"]
    );
    assert_eq!(begins.len(), 11);
}

/// `sfah doctor` спрашивает `stats` через демон. Он ничего не компилирует и не ждёт ни мест, ни памяти.
#[test]
fn doctor_request_does_not_wait_for_the_queue() {
    let bench = Bench::with("1", "");
    let running = bench.csc("main", "gate:open").spawn().unwrap();
    bench.wait_event("begin main gate:open");
    bench.write("memory", "150");
    until("память выше бюджета", || {
        bench.status()["overBudget"] == true
    });
    let queued = bench.csc("other", "ok").spawn().unwrap();
    until("очередь", || bench.status()["queued"] == 1);
    let worker = bench.status()["workers"][0]["id"].clone();
    let mut stream = bench.connect();
    let request = json!({"op": "stats", "worker": {"id": worker, "program": "", "args": []}});
    send(&mut stream, &request).unwrap();
    let answer = wait_for("ответ на stats", || {
        receive(&mut stream)
            .ok()
            .filter(|frame| frame["stage"].is_null())
    });
    assert_eq!(answer["stats"]["resultHits"], 7, "{answer}");
    assert_eq!(bench.status()["queued"], 1);
    bench.write("memory", "1");
    bench.write("open", "");
    assert_eq!(finish(running), "compiled gate:open\n");
    assert_eq!(finish(queued), "compiled ok\n");
}

// Безопасность

/// На Windows за то же отвечают права канала, их проверяет `src/channel/windows.rs`.
#[cfg(unix)]
#[test]
fn state_is_accessible_only_to_the_user() {
    let bench = Bench::new();
    fs::create_dir(bench.path("home")).unwrap();
    fs::set_permissions(bench.path("home"), fs::Permissions::from_mode(0o755)).unwrap();
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    let mode = |path: &Path| fs::metadata(path).unwrap().permissions().mode() & 0o777;
    for directory in ["home", "home/run", "home/cache", "home/logs", "home/tmp"] {
        assert_eq!(mode(&bench.path(directory)), 0o700, "{directory}");
    }
    assert_eq!(mode(&bench.files("sock")[0]), 0o600);
}

#[test]
fn malformed_and_oversized_messages_do_not_kill_the_daemon() {
    let bench = Bench::new();
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    let daemon = bench.daemon();
    let frame = |body: &[u8]| {
        let mut frame = u32::try_from(body.len()).unwrap().to_le_bytes().to_vec();
        frame.extend_from_slice(body);
        frame
    };
    let deep = "[".repeat(100_000);
    for message in [
        u32::MAX.to_le_bytes().to_vec(),
        (17_u32 << 20).to_le_bytes().to_vec(),
        frame(b""),
        frame(b"\xff\xfe"),
        frame(b"[]"),
        frame(b"{}"),
        frame(br#"{"op":1}"#),
        frame(br#"{"op":"check"}"#),
        frame(br#"{"op":"trim"}"#),
        frame(br#"{"op":"check","worker":{"id":"../../x","program":"true","args":[]}}"#),
        frame(br#"{"op":"check","worker":{"id":"x","program":"/nonexistent","args":[]}}"#),
        frame(format!(r#"{{"op":{deep}"#).as_bytes()),
    ] {
        let mut stream = bench.connect();
        stream.write_all(&message).unwrap();
        let answer = loop {
            let answer = receive(&mut stream).unwrap();
            if answer.get("stage").is_none() {
                break answer;
            }
        };
        assert!(answer["error"].is_string(), "{answer}");
    }
    // Оборванные сообщения: ответа нет, соединение просто закрывается.
    bench.connect().write_all(&[1, 2]).unwrap();
    bench.connect().write_all(&[5, 0, 0, 0, b'{']).unwrap();
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    assert_eq!(bench.daemon(), daemon);
}

// Запасной путь

#[test]
fn build_passes_when_the_daemon_cannot_start() {
    let bench = Bench::new();
    // Блокировка лежит в папке run, а вместо папки здесь файл.
    fs::create_dir(bench.path("home")).unwrap();
    bench.write("home/sfah-home", "");
    bench.write("home/run", "");
    assert_eq!(bench.compile("ok"), "stock ok\n");
    // На Unix до запуска демона дело не доходит, а на Windows причину он записывает сам.
    if cfg!(windows) {
        let log = fs::read_to_string(bench.path("home/logs/daemon-stderr.log")).unwrap();
        assert!(log.contains("sfah: "), "{log}");
    }
}

/// Папку с чужими файлами sfah не занимает, но сборке это не мешает.
#[test]
fn build_passes_when_the_state_folder_holds_other_files() {
    let bench = Bench::new();
    fs::create_dir(bench.path("home")).unwrap();
    bench.write("home/notes", "foreign");
    assert_eq!(bench.compile("ok"), "stock ok\n");
    assert_eq!(fs::read_dir(bench.path("home")).unwrap().count(), 1);
}

#[test]
fn hung_daemon_delays_only_the_first_compilation() {
    let bench = Bench::with("2", "shim-answer=1000");
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    let socket = bench.endpoints().remove(0);
    assert!(bench.sfah(&["stop"]).status().unwrap().success());
    // Соединения принимает система, но на них никто не отвечает.
    let _listener = Listener::bind(&socket).unwrap();
    let started = Instant::now();
    assert_eq!(bench.compile("first"), "stock first\n");
    let first = started.elapsed();
    assert!(first >= Duration::from_secs(1), "{first:?}");
    assert_eq!(bench.files("failed").len(), 1);
    let started = Instant::now();
    assert_eq!(bench.compile("second"), "stock second\n");
    let second = started.elapsed();
    assert!(second < Duration::from_secs(1), "{second:?}");
}

#[test]
fn daemon_that_is_slow_to_start_is_not_waited_for() {
    let bench = Bench::with("2", "shim-daemon=100");
    finish(bench.check("main"));
    let lock = bench.files("lock").remove(0);
    assert!(bench.sfah(&["stop"]).status().unwrap().success());
    // Чужая блокировка: демоны запускаются и сразу выходят, сокет не появляется.
    let guard = File::options().write(true).open(lock).unwrap();
    guard.lock().unwrap();
    assert_eq!(bench.compile("ok"), "stock ok\n");
    assert_eq!(bench.daemons_started(), 1);
    // Когда демон снова может запуститься, `sfah check` снимает отметку, и подмена опять идёт через него.
    drop(guard);
    let output = finish(bench.check("main"));
    assert!(output.contains("no errors"), "{output}");
    assert_eq!(bench.compile("ok"), "compiled ok\n");
}

#[test]
fn slow_worker_is_not_waited_for_but_serves_the_next_build() {
    let bench = Bench::with("2", "shim-worker=100");
    bench.write("slow-start", "");
    assert_eq!(bench.compile("ok"), "stock ok\n");
    bench.remove("slow-start");
    until("запуск воркера", || {
        bench.log().contains("запущен за")
    });
    // Отметка о неудаче действует ещё полминуты, поэтому здесь она снимается вручную.
    fs::remove_file(bench.files("failed").remove(0)).unwrap();
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    assert_eq!(bench.count("worker "), 1);
}

#[test]
fn broken_worker_is_started_once_per_build() {
    let bench = Bench::new();
    bench.write("bad-start", "");
    let clients: Vec<_> = (0..10)
        .map(|_| bench.csc("main", "ok").spawn().unwrap())
        .collect();
    for client in clients {
        assert_eq!(finish(client), "stock ok\n");
    }
    assert_eq!(bench.compile("ok"), "stock ok\n");
    assert_eq!(bench.count("worker "), 1);
    // Проверка пробует снова: воркер могли починить.
    bench.remove("bad-start");
    let output = finish(bench.check("main"));
    assert!(output.contains("no errors"), "{output}");
}

/// Процесс с испорченным состоянием отвечает ошибкой, которой в коде нет. Новый процесс такую ошибку снимает или подтверждает.
#[test]
fn error_without_a_reason_is_repeated_in_a_new_worker() {
    let bench = Bench::new();
    let root = bench.tree("main");
    let directive = |text: &str| fs::write(root.join("directive"), text).unwrap();
    assert_eq!(bench.compile("ok"), "compiled ok\n");

    directive("unexplained-once:poisoned");
    let output = finish(bench.check("main"));
    assert!(output.contains("no errors"), "{output}");
    assert_eq!(bench.count("worker "), 2);

    // Подтверждённая ошибка верна, и ради неё воркер больше не заменяется.
    directive("unexplained");
    let output = finish(bench.check("main"));
    assert!(output.contains("CS7038"), "{output}");
    assert_eq!(bench.count("worker "), 3);
    let output = finish(bench.check("main"));
    assert!(output.contains("CS7038"), "{output}");
    assert_eq!(bench.count("worker "), 3);
}

// Наблюдаемость

#[test]
fn status_reports_workers_queue_and_worktrees() {
    let bench = Bench::with("1", "");
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    assert!(finish(bench.check("main")).contains("no errors"));
    let running = bench.csc("busy", "gate:open").spawn().unwrap();
    bench.wait_event("begin busy gate:open");
    let queued = bench.csc("busy", "ok").spawn().unwrap();
    let status = wait_for("очередь", || {
        let status = bench.status();
        (status["queued"] == 1).then_some(status)
    });
    assert_eq!(status["running"], 1);
    assert_eq!(status["slots"], 1);
    assert_eq!(status["memoryBudget"], 100 << 20);
    assert_eq!(status["workers"][0]["active"], 1);
    assert_eq!(status["workers"][0]["stats"]["resultHits"], 7);
    let trees = status["worktrees"].as_array().unwrap();
    let tree = |name: &str| {
        trees
            .iter()
            .find(|tree| tree["root"].as_str().unwrap().ends_with(name))
            .unwrap()
    };
    assert_eq!(tree("busy")["running"], 1);
    assert_eq!(tree("busy")["queued"], 1);
    assert_eq!(tree("main")["requests"], 2);
    // Одна компиляция из кэша и проверка трёх проектов, из них два из кэша.
    assert_eq!(tree("main")["projects"], 4);
    assert_eq!(tree("main")["cachedProjects"], 3);

    let output = text(bench.sfah(&["status"]).output().unwrap());
    assert!(output.contains("1 running, 1 waiting"), "{output}");
    assert!(output.contains("projects from cache 3 of 4"), "{output}");
    bench.write("open", "");
    finish(running);
    finish(queued);
}

#[test]
fn logs_are_rotated() {
    let bench = Bench::with("2", "log-bytes=2000");
    for _ in 0..30 {
        assert_eq!(bench.compile("ok"), "compiled ok\n");
    }
    let size = |name: &str| {
        fs::metadata(bench.path("home/logs").join(name))
            .unwrap()
            .len()
    };
    assert!(size("daemon.log") < 3000 && size("daemon.log.1") < 3000);
}

/// Посреди работы кэш вытесняется хуже. Воркер, у которого работа кончилась, сначала просят ещё раз.
#[test]
fn worker_over_budget_is_asked_again_before_it_is_stopped() {
    let bench = Bench::new();
    let busy = bench.csc("main", "gate:open").spawn().unwrap();
    bench.wait_event("begin main gate:open");
    bench.write("memory-trimmed", "120");
    bench.write("memory", "150");
    bench.wait_event("trim");
    until("память после вытеснения", || {
        bench.status()["memoryUsed"] == 120 << 20
    });
    bench.write("memory-trimmed", "50");
    bench.write("open", "");
    assert_eq!(finish(busy), "compiled gate:open\n");
    until("память в бюджете", || {
        bench.status()["memoryUsed"] == 50 << 20
    });
    assert_eq!(bench.compile("ok"), "compiled ok\n");
    assert_eq!(bench.count("worker "), 1);
}

/// Воркер Kotlin запускается только ради сборки с Kotlin, с кучей из бюджета, и живёт рядом с воркером Roslyn.
/// На macOS настоящая Java 25 из общей папки оказалась бы раньше поддельной, поэтому только Linux.
#[cfg(target_os = "linux")]
#[test]
fn kotlin_worker_starts_beside_the_other_with_a_share_of_the_budget() {
    let bench = Bench::new();
    for path in ["jdk/bin", "jdk/lib", "workers/kotlin", "trees/server/.git"] {
        fs::create_dir_all(bench.path(path)).unwrap();
    }
    bench.write("jdk/release", "JAVA_VERSION=\"25.0.1\"\n");
    bench.write("jdk/lib/modules", "");
    bench.write("workers/kotlin/worker.jar", "");
    bench.write("trees/server/settings.gradle.kts", "");
    bench.write("trees/server/Main.kt", "");
    let script = format!(
        "#!/bin/sh\necho \"java $*\" >> '{root}/events'\nFAKE_DIR='{root}' FAKE_ARGS=\"$*\" exec '{program}' --ignored --exact fake_worker --nocapture\n",
        root = bench.temp.path().display(),
        program = env::current_exe().unwrap().display(),
    );
    bench.write("script", &script);
    install(&bench.path("script"), &bench.path("jdk/bin/java"));
    let check = |tree: &str| {
        let output = bench
            .sfah(&["check"])
            .current_dir(bench.path("trees").join(tree))
            .env("JAVA_HOME", bench.path("jdk"))
            .env("HOME", bench.temp.path())
            .env_remove("MISE_DATA_DIR")
            .output()
            .unwrap();
        assert!(output.status.success(), "{}", text(output));
    };
    check("main");
    assert_eq!(bench.count("java "), 0);
    check("server");
    check("server");
    assert_eq!(bench.count("worker "), 2);
    let events = bench.events();
    let started: Vec<_> = events.iter().filter(|e| e.starts_with("java ")).collect();
    assert_eq!(started.len(), 1);
    // 5/8 от 100 МБ.
    assert!(started[0].contains(" -Xmx62m ") || started[0].starts_with("java -Xmx62m "));
    assert!(started[0].contains("--disk "));
    // Воркер отказал: Gradle здесь нет, поэтому ответа нет, а не «ошибок нет».
    bench.write("trees/server/directive", "crash");
    let output = bench
        .sfah(&["check"])
        .current_dir(bench.path("trees/server"))
        .env("JAVA_HOME", bench.path("jdk"))
        .env("HOME", bench.temp.path())
        .env_remove("MISE_DATA_DIR")
        .env("PATH", "/usr/bin:/bin")
        .output()
        .unwrap();
    assert_eq!(output.status.code(), Some(2), "{}", text(output));
}
