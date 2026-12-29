//! `sfah gradle`: клиент Gradle без JVM. Команду исполняет демон из установки Gradle с патчами (`gradle/engine/`),
//! один на все worktree: сборки идут в нём по очереди. Чего он не умеет, делает обычный клиент той же установки.

mod fetch;
mod install;
mod start;
mod wire;

use std::collections::BTreeSet;
use std::ffi::{OsStr, OsString};
use std::io::{self, Read, Write};
use std::os::unix::ffi::OsStrExt;
use std::os::unix::net::UnixStream;
use std::path::{Path, PathBuf};
use std::process::ExitCode;
use std::time::{SystemTime, UNIX_EPOCH};
use std::{env, fs, thread};

use crate::paths;
pub use fetch::run as fetch_native;
use install::Called;
pub use install::covered;
use start::{Launch, Resolved, Starter};
use wire::{Frame, Message};

/// Чем кончился визит к одному демону.
enum Answer {
    Done(ExitCode),
    /// Сборка ему не подходит или он уходит.
    Refused,
    /// Это дело клиента на JVM.
    Java,
}

pub fn run(arguments: &[OsString]) -> io::Result<ExitCode> {
    match Launch::resolve(&Called::Sfah, &env::current_dir()?, arguments)? {
        Resolved::Engine(launch) => build(&launch, "gradle".as_ref(), arguments),
        Resolved::Stock(stock) => start::run_stock(&stock, arguments),
    }
}

/// `name` — имя программы в сообщениях Gradle.
fn build(launch: &Launch, name: &OsStr, arguments: &[OsString]) -> io::Result<ExitCode> {
    let start = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis();
    let place = Place::of(&paths::home()?, launch, arguments)?;
    let starter = Starter::new(launch, &place.registry);
    let Some(java) = launch.java.as_deref() else {
        // Java не найдена или спрятана за чужим скриптом: стоковый скрипт запустит её или объяснит, чего не хватает.
        return starter.run(arguments);
    };
    let Some(properties) = start::client_properties() else {
        return starter.run(arguments);
    };
    let request = request(name, start, java, arguments, &properties)?;

    let mut refused = BTreeSet::new();
    let mut direct_tried = false;
    loop {
        match ask(&place, &request, &mut refused)? {
            Answer::Done(code) => return Ok(code),
            Answer::Java => return starter.run(arguments),
            Answer::Refused => {}
        }
        // Нового демона заводит один клиент, остальные ждут его здесь и встают к нему в очередь.
        let guard = place.lock()?;
        if place.doors()?.iter().any(|door| !refused.contains(door)) {
            continue;
        }
        let known = place.doors()?;
        if !direct_tried
            && starter.start_direct(java, arguments, || {
                place
                    .doors()
                    .is_ok_and(|doors| doors.iter().any(|door| !known.contains(door)))
            })?
        {
            direct_tried = true;
            drop(guard);
            continue;
        }
        let code = starter.run_until(arguments, guard, || {
            place
                .doors()
                .is_ok_and(|doors| doors.iter().any(|door| !known.contains(door)))
        })?;
        // Эта сборка шла мимо входа. Чтобы её настройку взяли соседние worktree, демону нужен сам запрос.
        for door in place.doors()?.difference(&known) {
            if let Ok(mut stream) = UnixStream::connect(door) {
                let _ = wire::send(&mut stream, b'P', &request);
            }
        }
        return Ok(code);
    }
}

/// Реестр демонов одной установки и одной папки Gradle. Свой: со стоковыми демонами этот не смешивается.
struct Place {
    registry: PathBuf,
    /// Начало пути сокетов: дальше идёт номер процесса демона и `.sock`.
    prefix: String,
}

impl Place {
    fn of(home: &Path, launch: &Launch, arguments: &[OsString]) -> io::Result<Self> {
        // Папку Gradle задают переменная и параметры. Достаточно, чтобы разным настройкам достались разные реестры.
        let mut parts = vec![
            launch.home.to_string_lossy().into_owned(),
            launch.stamp()?,
            env::var_os("GRADLE_USER_HOME")
                .unwrap_or_default()
                .to_string_lossy()
                .into_owned(),
        ];
        let mut follows = false;
        for argument in arguments.iter().map(|a| a.to_string_lossy()) {
            if follows
                || argument.starts_with("-g")
                || argument.starts_with("--gradle-user-home")
                || argument.starts_with("-Dgradle.user.home")
            {
                parts.push(argument.clone().into_owned());
            }
            follows = !follows && (argument == "-g" || argument == "--gradle-user-home");
        }
        let name = paths::digest(&parts.iter().map(String::as_str).collect::<Vec<_>>());
        let registry = home.join("gradle").join(&name).join("daemon");
        paths::private_dir(&home.join("gradle"))?;
        paths::private_dir(&registry)?;
        let endpoint = paths::endpoint(home, &format!("g{name}-"))?;
        let prefix = endpoint.trim_end_matches(".sock").to_string();
        let place = Self { registry, prefix };
        place.tell("door", &place.prefix)?;
        // Программа и подмена, через которые движок берёт зависимости у демона sfah: `Loader.java`.
        match (crate::maven::link::hook(), paths::program()) {
            (Some(hook), Ok(program)) => {
                let hook = std::path::absolute(hook)?;
                let text = format!("{}\n{}\n", program.display(), hook.display());
                place.tell("loader", &text)?;
            }
            _ => {
                let _ = fs::remove_file(place.registry.join("loader"));
            }
        }
        Ok(place)
    }

    /// Файл для демона целиком: рядом могут стартовать другие.
    fn tell(&self, name: &str, text: &str) -> io::Result<()> {
        let file = self.registry.join(name);
        if fs::read_to_string(&file).is_ok_and(|known| known == text) {
            return Ok(());
        }
        let draft = self.registry.join(format!("{name}.{}", std::process::id()));
        fs::write(&draft, text)?;
        fs::rename(draft, file)
    }

    fn doors(&self) -> io::Result<BTreeSet<PathBuf>> {
        let prefix = Path::new(&self.prefix);
        let name = prefix.file_name().unwrap_or_default().as_bytes();
        let folder = prefix.parent().unwrap_or(Path::new("/"));
        Ok(fs::read_dir(folder)?
            .flatten()
            .filter(|entry| {
                let file = entry.file_name();
                file.as_bytes().starts_with(name) && file.as_bytes().ends_with(b".sock")
            })
            .map(|entry| entry.path())
            .collect())
    }

    fn lock(&self) -> io::Result<fs::File> {
        let file = fs::OpenOptions::new()
            .create(true)
            .append(true)
            .open(self.registry.join("start.lock"))?;
        file.lock()?;
        Ok(file)
    }
}

/// Демоны, внутри чьей сборки запущен этот клиент. Они заняты именно ею и ответили бы лишь после неё.
fn busy_with_us(doors: &BTreeSet<PathBuf>) -> io::Result<BTreeSet<PathBuf>> {
    let pid = |door: &Path| {
        let name = door.file_stem()?.to_str()?;
        name.rsplit('-').next()?.parse::<u32>().ok()
    };
    if doors.is_empty() {
        return Ok(BTreeSet::new());
    }
    let ancestors = ancestors()?;
    Ok(doors
        .iter()
        .filter(|door| pid(door).is_some_and(|pid| ancestors.contains(&pid)))
        .cloned()
        .collect())
}

#[cfg(target_os = "linux")]
fn ancestors() -> io::Result<Vec<u32>> {
    let mut found = Vec::new();
    let mut pid = std::os::unix::process::parent_id();
    while pid > 1 && !found.contains(&pid) {
        found.push(pid);
        // В имени программы бывают скобки и пробелы, поэтому поля считаются от последней скобки.
        let Ok(stat) = fs::read_to_string(format!("/proc/{pid}/stat")) else {
            break;
        };
        let parent = stat
            .rsplit(')')
            .next()
            .and_then(|rest| rest.split_whitespace().nth(1)?.parse().ok());
        pid = parent.unwrap_or(0);
    }
    Ok(found)
}

#[cfg(not(target_os = "linux"))]
fn ancestors() -> io::Result<Vec<u32>> {
    let output = std::process::Command::new("ps")
        .args(["-axo", "pid=,ppid="])
        .output()?;
    let parents: std::collections::BTreeMap<u32, u32> = String::from_utf8_lossy(&output.stdout)
        .lines()
        .filter_map(|line| {
            let mut fields = line.split_whitespace();
            Some((fields.next()?.parse().ok()?, fields.next()?.parse().ok()?))
        })
        .collect();
    let mut found = Vec::new();
    let mut pid = std::os::unix::process::parent_id();
    while pid > 1 && !found.contains(&pid) {
        found.push(pid);
        pid = parents.get(&pid).copied().unwrap_or(0);
    }
    Ok(found)
}

fn ask(place: &Place, request: &[u8], refused: &mut BTreeSet<PathBuf>) -> io::Result<Answer> {
    let doors = place.doors()?;
    refused.extend(busy_with_us(&doors)?);
    for door in doors {
        if refused.contains(&door) {
            continue;
        }
        let Ok(stream) = UnixStream::connect(&door) else {
            // Сокет без демона: демон убит.
            let _ = fs::remove_file(&door);
            continue;
        };
        match visit(stream, request)? {
            Answer::Refused => {
                refused.insert(door);
            }
            answer => return Ok(answer),
        }
    }
    Ok(Answer::Refused)
}

/// Порядок полей тот же, что в `FrontDoor.Visit`.
fn request(
    name: &OsStr,
    start: u128,
    java: &Path,
    arguments: &[OsString],
    properties: &[(OsString, OsString)],
) -> io::Result<Vec<u8>> {
    let mut message = Message::default();
    let cwd = env::current_dir()?;
    message.text(name);
    message.text(&cwd);
    message.text(java);
    message.text(start.to_string());
    message.count(arguments.len());
    for argument in arguments {
        message.text(argument);
    }
    let mut variables: Vec<_> = env::vars_os().collect();
    // Скрипт bin/gradle запускается через sh и сам ставит PWD. Без него первая и вторая сборки расходятся по окружению.
    if !variables.iter().any(|(name, _)| name == "PWD") {
        variables.push((OsString::from("PWD"), cwd.into_os_string()));
    }
    message.count(variables.len());
    for (name, value) in &variables {
        message.text(name);
        message.text(value);
    }
    message.count(properties.len());
    for (name, value) in properties {
        message.text(name);
        message.text(value);
    }
    Ok(message.0)
}

fn visit(mut stream: UnixStream, request: &[u8]) -> io::Result<Answer> {
    if wire::send(&mut stream, b'R', request).is_err() {
        return Ok(Answer::Refused);
    }
    let input = stream.try_clone()?;
    let mut input = Some(input);
    let mut wanted = None;
    let mut reader = io::BufReader::with_capacity(1 << 16, stream);
    let mut started = false;
    while let Some(Frame { kind, body }) = wire::read(&mut reader)? {
        match kind {
            b'O' => write(&mut io::stdout().lock(), &body)?,
            b'E' => write(&mut io::stderr().lock(), &body)?,
            b'B' => started = true,
            b'S' => {
                // Ввод читается по просьбе сборки, как у стокового клиента.
                let sender = wanted.get_or_insert_with(|| {
                    let (sender, receiver) = std::sync::mpsc::channel::<()>();
                    let mut stream = input.take().expect("поток ввода один");
                    thread::spawn(move || {
                        let mut buffer = vec![0; 1 << 14];
                        while receiver.recv().is_ok() {
                            let count = io::stdin().read(&mut buffer).unwrap_or(0);
                            if wire::send(&mut stream, b'I', &buffer[..count]).is_err() {
                                return;
                            }
                        }
                    });
                    sender
                });
                let _ = sender.send(());
            }
            b'X' => {
                let code = std::str::from_utf8(&body)
                    .ok()
                    .and_then(|text| text.parse().ok());
                return Ok(Answer::Done(ExitCode::from(code.unwrap_or(1))));
            }
            b'J' => return Ok(Answer::Java),
            _ => return Ok(Answer::Refused),
        }
    }
    if started {
        eprintln!(
            "\nThe Gradle daemon disappeared during the build (it may have been killed or may have crashed). Its log is in the daemon folder of SFAH_HOME/gradle."
        );
        return Ok(Answer::Done(ExitCode::from(1)));
    }
    Ok(Answer::Refused)
}

/// Читателя вывода уже может не быть (`| head`): сборку это не останавливает, как и у стока.
fn write(target: &mut impl Write, bytes: &[u8]) -> io::Result<()> {
    match target.write_all(bytes).and_then(|()| target.flush()) {
        Err(error) if error.kind() != io::ErrorKind::BrokenPipe => Err(error),
        _ => Ok(()),
    }
}

/// Вызов под именем `gradle` из PATH. При `SFAH_GRADLE=off` или без подходящего движка работает настоящий `gradle`.
pub fn front(arguments: &[OsString]) -> ExitCode {
    if disabled() {
        return exec_real("gradle", arguments);
    }
    let resolved =
        env::current_dir().and_then(|cwd| Launch::resolve(&Called::Gradle, &cwd, arguments));
    match resolved {
        Ok(Resolved::Engine(launch)) => {
            finish(build(&launch, "gradle".as_ref(), arguments), "gradle")
        }
        Ok(Resolved::Stock(stock)) => finish(start::run_stock(&stock, arguments), "gradle"),
        Err(error) => {
            eprintln!("sfah: {error}");
            exec_real("gradle", arguments)
        }
    }
}

/// Сборка могла уже начаться, поэтому после ошибки её никто не повторяет.
fn finish(result: io::Result<ExitCode>, name: &str) -> ExitCode {
    result.unwrap_or_else(|error| {
        eprintln!("sfah {name}: {error}");
        ExitCode::from(1)
    })
}

/// Вызов под именем `java` из PATH. Запуск `gradle-wrapper.jar`, который делает `./gradlew`, исполняет движок без этой JVM.
/// Любой другой вызов сразу передаётся настоящей `java`.
pub fn java_front(java: &[OsString]) -> ExitCode {
    if !disabled()
        && let Some((jar, rest)) = wrapper_call(java)
        // Свойство, которое добавил сам скрипт, движок бы потерял.
        && start::client_properties().is_some_and(|own| own == start::command_properties(&java[..rest]))
        && let Ok(cwd) = env::current_dir()
    {
        let called = Called::Wrapper { java, jar, rest };
        match Launch::resolve(&called, &cwd, &java[rest..]) {
            Ok(Resolved::Engine(launch)) => {
                return finish(build(&launch, &called.name(), &java[rest..]), "gradle");
            }
            Ok(Resolved::Stock(_)) => {}
            Err(error) => eprintln!("sfah: {error}"),
        }
    }
    exec_real("java", java)
}

fn disabled() -> bool {
    env::var_os("SFAH_GRADLE").is_some_and(|v| v == "off")
        || env::var_os("SFAH_GRADLE_INSIDE").is_some()
}

/// Где в командной строке `java` стоит `gradle-wrapper.jar` и откуда начинаются аргументы Gradle.
fn wrapper_call(java: &[OsString]) -> Option<(usize, usize)> {
    let is_wrapper = |at: usize| {
        java.get(at)
            .is_some_and(|path| Path::new(path).file_name() == Some("gradle-wrapper.jar".as_ref()))
    };
    let mut classpath = None;
    let mut at = 0;
    while at < java.len() {
        match java[at].to_str()? {
            "-jar" => return is_wrapper(at + 1).then_some((at + 1, at + 2)),
            "-cp" | "-classpath" => {
                classpath = Some(at + 1).filter(|path| is_wrapper(*path));
                at += 1;
            }
            "org.gradle.wrapper.GradleWrapperMain" => return classpath.map(|jar| (jar, at + 1)),
            // Отладчик и агенты следят за JVM обёртки: без неё им нечего делать.
            option
                if option.starts_with("-javaagent:")
                    || option.starts_with("-agent")
                    || option.starts_with("-Xrun") =>
            {
                return None;
            }
            option if option.starts_with('-') => {}
            _ => return None,
        }
        at += 1;
    }
    None
}

fn exec_real(program: &str, arguments: &[OsString]) -> ExitCode {
    use std::os::unix::process::CommandExt;
    let Some(real) = install::in_path(program) else {
        eprintln!("sfah: there is no other {program} in PATH");
        return ExitCode::from(127);
    };
    let error = std::process::Command::new(&real).args(arguments).exec();
    eprintln!("sfah: cannot exec {}: {error}", real.display());
    ExitCode::from(126)
}

/// Значение переменной, если оно не пустое.
fn variable(name: &str) -> Option<OsString> {
    env::var_os(name).filter(|value| value != OsStr::new(""))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn os(items: &[&str]) -> Vec<OsString> {
        items.iter().map(OsString::from).collect()
    }

    #[test]
    fn parses_gradlew_jar_invocation() {
        let args = os(&[
            "-Dfile.encoding=UTF-8",
            "-Xmx64m",
            "-Dorg.gradle.appname=gradlew",
            "-jar",
            "/repo/gradle/wrapper/gradle-wrapper.jar",
            "test",
            "--tests",
            "*FooTest",
        ]);
        assert_eq!(wrapper_call(&args), Some((4, 5)));
    }

    #[test]
    fn parses_gradlew_classpath_invocation() {
        let args = os(&[
            "-classpath",
            "/repo/gradle/wrapper/gradle-wrapper.jar",
            "org.gradle.wrapper.GradleWrapperMain",
            "assemble",
        ]);
        assert_eq!(wrapper_call(&args), Some((1, 3)));
    }

    #[test]
    fn ignores_non_wrapper_or_agent_java() {
        assert_eq!(wrapper_call(&os(&["-jar", "app.jar", "run"])), None);
        assert_eq!(
            wrapper_call(&os(&[
                "-javaagent:x.jar",
                "-jar",
                "/repo/gradle/wrapper/gradle-wrapper.jar",
                "test",
            ])),
            None
        );
    }
}
