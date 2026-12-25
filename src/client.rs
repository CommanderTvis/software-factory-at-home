//! Соединение CLI с демоном. Демон запускается сам при первом обращении.

use std::fs::{self, File};
use std::io;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::thread::sleep;
use std::time::{Duration, Instant};

use interprocess::ConnectWaitMode;
use interprocess::local_socket::traits::Stream as _;
use interprocess::local_socket::{ConnectOptions, Stream};

use crate::paths;
use crate::protocol::{self, Request, Response, Stage};

/// Отличает процесс демона от подмены csc: исполняемый файл у них один.
pub const DAEMON_MARK: &str = "SFAH_DAEMON";

const CONNECT: Duration = Duration::from_secs(2);
/// Сколько демон может молчать, начав работу над запросом. Обычно он подаёт признаки жизни несколько раз в секунду.
const SILENCE: Duration = Duration::from_secs(60);
/// Сколько подмена csc не обращается к демону после неудачи, чтобы задержку не платил каждый проект сборки.
const COOL_DOWN: Duration = Duration::from_secs(30);
const RESPAWN: Duration = Duration::from_millis(100);

/// Сколько клиент готов ждать, пока не началась сама работа. Очередь сюда не входит.
struct Patience {
    /// Запуск демона.
    daemon: Duration,
    /// Первый признак жизни от демона.
    answer: Duration,
    /// Запуск воркера.
    worker: Duration,
}

fn open(endpoint: &str) -> io::Result<Stream> {
    ConnectOptions::new()
        .name(paths::socket_name(endpoint)?)
        .wait_mode(ConnectWaitMode::Timeout(CONNECT))
        .connect_sync()
}

/// Именованные каналы Windows таймаутов не поддерживают, там ожидание остаётся без предела.
fn limit_reads(stream: &Stream, timeout: Duration) {
    let _ = stream.set_recv_timeout(Some(timeout));
}

fn silent(error: io::Error, who: &str) -> io::Error {
    match error.kind() {
        io::ErrorKind::WouldBlock | io::ErrorKind::TimedOut => {
            io::Error::new(io::ErrorKind::TimedOut, format!("{who} не отвечает"))
        }
        _ => error,
    }
}

/// Отправляет запрос воркеру и ждёт ответа столько, сколько он работает.
pub fn send(endpoint: &str, request: &Request) -> io::Result<Response> {
    let mut stream = open(endpoint)?;
    protocol::write(&mut stream, request)?;
    protocol::read(&mut stream)
}

/// Короткий служебный запрос с ограниченным ожиданием.
pub fn ask(endpoint: &str, op: &str, id: &str, timeout: Duration) -> io::Result<Response> {
    let mut stream = open(endpoint)?;
    limit_reads(&stream, timeout);
    let _ = stream.set_send_timeout(Some(timeout));
    let request = Request {
        op: op.into(),
        id: id.into(),
        ..Request::default()
    };
    protocol::write(&mut stream, &request)?;
    protocol::read(&mut stream).map_err(|error| silent(error, "собеседник"))
}

/// Передаёт запрос и ждёт ответа. В `heard` остаётся, успел ли демон начать работу над запросом.
fn converse(
    mut stream: Stream,
    request: &Request,
    patience: &Patience,
    heard: &mut bool,
) -> io::Result<Response> {
    let _ = stream.set_send_timeout(Some(patience.answer));
    limit_reads(&stream, patience.answer);
    protocol::write(&mut stream, request).map_err(|error| silent(error, "демон"))?;
    let mut starting: Option<Instant> = None;
    loop {
        let response: Response =
            protocol::read(&mut stream).map_err(|error| silent(error, "демон"))?;
        let Some(stage) = response.stage else {
            return Ok(response);
        };
        if !*heard {
            *heard = true;
            limit_reads(&stream, paths::time_limit("silence", SILENCE));
        }
        if stage != Stage::Starting {
            starting = None;
        } else if starting.get_or_insert_with(Instant::now).elapsed() > patience.worker {
            // Соединение закрывается здесь же, и демон снимает запрос: две компиляции не пишут в одни файлы.
            return Err(io::Error::new(
                io::ErrorKind::TimedOut,
                "воркер запускается слишком долго",
            ));
        }
    }
}

/// Отправляет запрос работающему демону или запускает его.
pub fn request(request: &Request) -> io::Result<Response> {
    let patience = Patience {
        daemon: Duration::from_secs(10),
        answer: Duration::from_secs(30),
        worker: Duration::MAX,
    };
    let endpoint = paths::daemon_endpoint(&paths::home()?)?;
    let started = Instant::now();
    let mut repeated = false;
    loop {
        let mut heard = false;
        let stream = open(&endpoint).or_else(|_| start(&endpoint, patience.daemon))?;
        match converse(stream, request, &patience, &mut heard) {
            // Демон упал посреди работы. Запрос повторяем, и новый демон начинает его сначала, но только один раз.
            Err(error) if is_lost(&error) && heard && !repeated => repeated = true,
            // Демон завершался и запроса не видел: пока процесс закрывается, система ещё принимает соединения.
            Err(error) if is_lost(&error) && !heard && started.elapsed() < patience.daemon => {
                sleep(Duration::from_millis(10));
            }
            result => return result,
        }
    }
}

fn is_lost(error: &io::Error) -> bool {
    matches!(
        error.kind(),
        io::ErrorKind::UnexpectedEof | io::ErrorKind::ConnectionReset | io::ErrorKind::BrokenPipe
    )
}

/// Запрос подменённого csc. Когда демон недоступен, быстро возвращает ошибку: сборка продолжит со стоковым компилятором.
pub fn compile(request: &Request) -> io::Result<Response> {
    let patience = Patience {
        daemon: paths::time_limit("shim-daemon", Duration::from_secs(3)),
        answer: paths::time_limit("shim-answer", Duration::from_secs(5)),
        worker: paths::time_limit("shim-worker", Duration::from_secs(10)),
    };
    let home = paths::home()?;
    let endpoint = paths::daemon_endpoint(&home)?;
    let mark = failure_mark(&endpoint);
    if failed_recently(&mark) {
        return Err(io::Error::other("демон недавно был недоступен"));
    }
    let result = open(&endpoint)
        .or_else(|_| start(&endpoint, patience.daemon))
        .map_err(|error| io::Error::new(io::ErrorKind::TimedOut, error))
        .and_then(|stream| converse(stream, request, &patience, &mut false));
    if let Err(error) = &result
        && error.kind() == io::ErrorKind::TimedOut
    {
        let _ = fs::write(&mark, error.to_string());
    }
    result
}

/// Отметка о том, что демон недоступен. Запустившись, демон её снимает.
pub fn failure_mark(endpoint: &str) -> PathBuf {
    // На Windows адрес — имя канала, поэтому папка берётся не из него.
    let name = Path::new(endpoint).file_stem().unwrap_or_default();
    paths::home()
        .unwrap_or_default()
        .join("run")
        .join(name)
        .with_extension("failed")
}

fn failed_recently(mark: &Path) -> bool {
    fs::metadata(mark)
        .and_then(|metadata| metadata.modified())
        .ok()
        .and_then(|modified| modified.elapsed().ok())
        .is_some_and(|age| age < COOL_DOWN)
}

/// Отправляет служебный запрос, только если демон уже работает.
pub fn request_running(request: &Request) -> io::Result<Option<Response>> {
    let endpoint = paths::daemon_endpoint(&paths::home()?)?;
    let Ok(mut stream) = open(&endpoint) else {
        return Ok(None);
    };
    limit_reads(&stream, Duration::from_secs(10));
    let stopping = request.op == "stop";
    let answer = protocol::write(&mut stream, request).and_then(|()| protocol::read(&mut stream));
    match answer {
        Ok(response) => {
            if stopping {
                // Соединение закрывается вместе с процессом: после `sfah stop` демона действительно нет.
                let _ = protocol::read::<Response>(&mut stream);
            }
            Ok(Some(response))
        }
        // Демон уже завершался, например его остановили одновременно из другого терминала.
        Err(error) if stopping && is_lost(&error) => Ok(Some(Response::default())),
        Err(error) => Err(silent(error, "демон")),
    }
}

fn spawn() -> io::Result<Child> {
    // Настоящий путь вместо имени подмены: демон не должен даже выглядеть как csc.
    let exe = fs::canonicalize(std::env::current_exe()?)?;
    let mut command = Command::new(exe);
    command
        .arg("daemon")
        .env(DAEMON_MARK, "1")
        .current_dir(paths::home()?)
        .stdin(Stdio::null())
        .stdout(Stdio::null());
    let log = paths::home()?.join("logs");
    paths::private_dir(&log)?;
    command.stderr(
        File::options()
            .create(true)
            .append(true)
            .open(log.join("daemon-stderr.log"))?,
    );
    detach(&mut command);
    command.spawn()
}

fn start(endpoint: &str, timeout: Duration) -> io::Result<Stream> {
    // Процесс демона не бывает его клиентом. Иначе ошибка в разборе аргументов запускала бы демонов без конца.
    if std::env::var_os(DAEMON_MARK).is_some() {
        return Err(io::Error::other("демон не может запустить сам себя"));
    }
    let started = Instant::now();
    // Лишний демон безвреден: второй экземпляр не получит блокировку и завершится.
    let mut child = Some(spawn()?);
    let mut spawned = Instant::now();
    loop {
        let error = match open(endpoint) {
            Ok(stream) => return Ok(stream),
            Err(error) => error,
        };
        if let Some(running) = &mut child
            && let Some(status) = running.try_wait()?
        {
            if !status.success() {
                return Err(io::Error::other(format!(
                    "демон не запустился ({status}), журнал: logs/daemon-stderr.log"
                )));
            }
            child = None;
        }
        if started.elapsed() > timeout {
            return Err(error);
        }
        // Блокировку мог держать демон, который как раз завершался. Тогда нужен новый.
        if child.is_none() && spawned.elapsed() > RESPAWN {
            child = Some(spawn()?);
            spawned = Instant::now();
        }
        sleep(Duration::from_millis(10));
    }
}

/// Демон переживает терминал, из которого запущен, и не получает его сигналов.
fn detach(command: &mut Command) {
    #[cfg(unix)]
    {
        use std::os::unix::process::CommandExt;
        command.process_group(0);
    }
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const DETACHED_PROCESS: u32 = 0x8;
        const CREATE_NEW_PROCESS_GROUP: u32 = 0x200;
        command.creation_flags(DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP);
    }
}
