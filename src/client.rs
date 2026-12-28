//! Соединение CLI с демоном. Демон запускается сам при первом обращении.

use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::thread::sleep;
use std::time::{Duration, Instant};

use crate::channel::{self, Stream};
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
    channel::connect(endpoint, CONNECT)
}

/// Соединяется с демоном, а если его нет, запускает.
fn reach(endpoint: &str, timeout: Duration) -> io::Result<Stream> {
    match open(endpoint) {
        // Канал есть, но он чужой или закрыт для нас. Новый демон под тем же именем не появится, ждать его незачем.
        Err(error) if cfg!(windows) && error.kind() == io::ErrorKind::PermissionDenied => {
            Err(error)
        }
        result => result.or_else(|_| start(endpoint, timeout)),
    }
}

fn silent(error: io::Error, who: &str) -> io::Error {
    match error.kind() {
        io::ErrorKind::WouldBlock | io::ErrorKind::TimedOut => {
            io::Error::new(io::ErrorKind::TimedOut, format!("{who} does not answer"))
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
    stream.limit_reads(timeout);
    stream.limit_writes(timeout);
    let request = Request {
        op: op.into(),
        id: id.into(),
        ..Request::default()
    };
    protocol::write(&mut stream, &request)?;
    protocol::read(&mut stream).map_err(|error| silent(error, "the other side"))
}

/// Передаёт запрос и ждёт ответа. В `heard` остаётся, успел ли демон начать работу над запросом.
fn converse(
    mut stream: Stream,
    request: &Request,
    patience: &Patience,
    heard: &mut bool,
) -> io::Result<Response> {
    stream.limit_writes(patience.answer);
    stream.limit_reads(patience.answer);
    protocol::write(&mut stream, request).map_err(|error| silent(error, "the daemon"))?;
    let mut starting: Option<Instant> = None;
    loop {
        let response: Response =
            protocol::read(&mut stream).map_err(|error| silent(error, "the daemon"))?;
        let Some(stage) = response.stage else {
            return Ok(response);
        };
        if !*heard {
            *heard = true;
            stream.limit_reads(paths::time_limit("silence", SILENCE));
        }
        if stage != Stage::Starting {
            starting = None;
        } else if starting.get_or_insert_with(Instant::now).elapsed() > patience.worker {
            // Соединение закрывается здесь же, и демон снимает запрос: две компиляции не пишут в одни файлы.
            return Err(io::Error::new(
                io::ErrorKind::TimedOut,
                "the worker takes too long to start",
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
        let stream = reach(&endpoint, patience.daemon)?;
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
        return Err(io::Error::other("the daemon was unavailable a moment ago"));
    }
    let result = reach(&endpoint, patience.daemon)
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

/// Адрес демона, который точно работает.
pub fn running() -> io::Result<String> {
    let endpoint = paths::daemon_endpoint(&paths::home()?)?;
    drop(reach(&endpoint, Duration::from_secs(10))?);
    Ok(endpoint)
}

/// Счётчики загрузчика зависимостей.
pub fn maven_status() -> io::Result<String> {
    let mut stream = open(&running()?)?;
    stream.limit_reads(Duration::from_secs(10));
    let request = Request {
        op: "maven".into(),
        ..Request::default()
    };
    protocol::write(&mut stream, &request)?;
    protocol::read::<Response>(&mut stream)?;
    crate::maven::status(&mut stream)
}

/// Отправляет служебный запрос, только если демон уже работает.
pub fn request_running(request: &Request) -> io::Result<Option<Response>> {
    let endpoint = paths::daemon_endpoint(&paths::home()?)?;
    let Ok(mut stream) = open(&endpoint) else {
        return Ok(None);
    };
    stream.limit_reads(Duration::from_secs(10));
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
        Err(error) => Err(silent(error, "the daemon")),
    }
}

/// Журнал для того, что демон не успел или не смог записать в свой: паники и ошибки запуска.
pub fn stderr_log(home: &Path) -> io::Result<fs::File> {
    let logs = home.join("logs");
    paths::private_dir(&logs)?;
    fs::File::options()
        .create(true)
        .append(true)
        .open(logs.join("daemon-stderr.log"))
}

fn spawn() -> io::Result<Child> {
    let home = paths::home()?;
    // Настоящий путь вместо имени подмены: демон не должен даже выглядеть как csc.
    let mut command = Command::new(paths::program()?);
    command
        .arg("daemon")
        .env(DAEMON_MARK, "1")
        .current_dir(&home)
        .stdin(Stdio::null())
        .stdout(Stdio::null());
    // Демон переживает терминал, из которого запущен, и не получает его сигналов.
    #[cfg(unix)]
    {
        use std::os::unix::process::CommandExt;
        command.stderr(stderr_log(&home)?).process_group(0);
    }
    // Обычный запуск передал бы демону все наследуемые дескрипторы, в том числе чужие каналы, полученные от MSBuild
    // или терминала. Читающий такой канал не дождался бы его конца. Поэтому не передаётся ни один, а журнал демон
    // открывает сам. Консоль у него скрытая, а не отсутствует: иначе каждый запущенный им dotnet открыл бы своё окно.
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        use windows_sys::Win32::System::Threading::{CREATE_NEW_PROCESS_GROUP, CREATE_NO_WINDOW};
        command
            .stderr(Stdio::null())
            .inherit_handles(false)
            .creation_flags(CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP);
    }
    command.spawn()
}

fn start(endpoint: &str, timeout: Duration) -> io::Result<Stream> {
    // Процесс демона не бывает его клиентом. Иначе ошибка в разборе аргументов запускала бы демонов без конца.
    if std::env::var_os(DAEMON_MARK).is_some() {
        return Err(io::Error::other("the daemon cannot start itself"));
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
                    "the daemon did not start ({status}), log: ~/.sfah/logs/daemon-stderr.log"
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
