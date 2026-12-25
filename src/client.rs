//! Соединение CLI с демоном. Демон запускается сам при первом обращении.

use std::io;
use std::process::{Command, Stdio};
use std::thread::sleep;
use std::time::{Duration, Instant};

use interprocess::local_socket::Stream;
use interprocess::local_socket::traits::Stream as _;

use crate::paths;
use crate::protocol::{self, Request, Response};

/// Отличает процесс демона от подмены csc: исполняемый файл у них один.
pub const DAEMON_MARK: &str = "SFAH_DAEMON";

const START_TIMEOUT: Duration = Duration::from_secs(10);

pub fn send(endpoint: &str, request: &Request) -> io::Result<Response> {
    let mut stream = Stream::connect(paths::socket_name(endpoint)?)?;
    protocol::write(&mut stream, request)?;
    protocol::read(&mut stream)
}

fn connect(endpoint: &str) -> io::Result<Stream> {
    Stream::connect(paths::socket_name(endpoint)?)
}

/// Отправляет запрос работающему демону или запускает его.
pub fn request(request: &Request) -> io::Result<Response> {
    let endpoint = paths::daemon_endpoint(&paths::home()?)?;
    let mut stream = match connect(&endpoint) {
        Ok(stream) => stream,
        Err(_) => start(&endpoint)?,
    };
    protocol::write(&mut stream, request)?;
    protocol::read(&mut stream)
}

/// Отправляет запрос, только если демон уже работает.
pub fn request_running(request: &Request) -> io::Result<Option<Response>> {
    let endpoint = paths::daemon_endpoint(&paths::home()?)?;
    match connect(&endpoint) {
        Ok(mut stream) => {
            protocol::write(&mut stream, request)?;
            protocol::read(&mut stream).map(Some)
        }
        Err(_) => Ok(None),
    }
}

fn start(endpoint: &str) -> io::Result<Stream> {
    let mut command = Command::new(std::env::current_exe()?);
    command
        .arg("daemon")
        .env(DAEMON_MARK, "1")
        .current_dir(paths::home()?);
    command
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null());
    detach(&mut command);
    // Лишний демон безвреден: второй экземпляр не получит блокировку и завершится.
    command.spawn()?;

    let started = Instant::now();
    loop {
        match connect(endpoint) {
            Ok(stream) => return Ok(stream),
            Err(error) if started.elapsed() > START_TIMEOUT => return Err(error),
            Err(_) => sleep(Duration::from_millis(10)),
        }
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
