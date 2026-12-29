//! Где лежит установка Gradle с патчами, какая Java нужна и запуск клиента на JVM, когда без него нельзя.

use std::ffi::OsString;
use std::os::unix::ffi::{OsStrExt, OsStringExt};
use std::os::unix::process::ExitStatusExt;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, ExitCode, ExitStatus};
use std::time::Duration;
use std::{env, fs, io, thread};

use super::install::{self, Called, Stock};
use super::variable;
use crate::advice::advise;
use crate::paths;

/// Что нашёл `Launch::resolve`: установка движка либо стоковый Gradle, версию которого движок не ведёт.
pub enum Resolved {
    Engine(Launch),
    Stock(Stock),
}

pub struct Launch {
    /// Установка Gradle с патчами.
    pub home: PathBuf,
    /// JAVA_HOME или Java из PATH, настоящая папка.
    pub java: Option<PathBuf>,
}

impl Launch {
    pub fn resolve(called: &Called, cwd: &Path, arguments: &[OsString]) -> io::Result<Resolved> {
        if let Some(home) = variable("SFAH_GRADLE_DIST") {
            return Ok(Resolved::Engine(Self::open(PathBuf::from(home))?));
        }
        let find = || Stock::of(called, cwd, arguments);
        let Some(mut stock) = find() else {
            return Err(advise(
                "this folder has no Gradle wrapper, and there is no gradle in PATH",
                "run it inside a Gradle project",
            ));
        };
        Ok(
            match install::engine(&mut stock, super::fetch::is_offline(arguments), find)? {
                Some(home) => Resolved::Engine(Self::open(home)?),
                None => Resolved::Stock(stock),
            },
        )
    }

    fn open(home: PathBuf) -> io::Result<Self> {
        if !is_patched(&home) {
            return Err(advise(
                format!("{} is not the patched Gradle", home.display()),
                "build it with `mise run gradle:build`, or run gradle itself",
            ));
        }
        Ok(Self {
            home: std::path::absolute(home)?,
            java: java(),
        })
    }

    /// Обновлённой установке нужен свой демон.
    pub fn stamp(&self) -> io::Result<String> {
        let mut stamp = String::new();
        let own = ["patched.jar", "patched-plugins.jar", "patched-workers.jar"]
            .map(|jar| self.home.join("lib/sfah").join(jar));
        for file in own.into_iter().chain(self.native()) {
            let metadata = fs::metadata(file)?;
            let modified = metadata
                .modified()?
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default();
            stamp += &format!("{} {} ", metadata.len(), modified.as_nanos());
        }
        Ok(stamp)
    }
}

impl Launch {
    /// Gradle, собранный в образ GraalVM: клиент и демон в одном файле. Чего он не умеет, делает та же установка на JVM.
    fn native(&self) -> Option<PathBuf> {
        let image = self.home.join("bin/gradle-native");
        (image.is_file() && variable("SFAH_GRADLE_NATIVE").is_none_or(|v| v != "off"))
            .then_some(image)
    }
}

fn is_patched(home: &Path) -> bool {
    home.join("lib/sfah/patched.jar").is_file()
}

/// Стоковый Gradle вместо движка.
pub fn run_stock(stock: &Stock, arguments: &[OsString]) -> io::Result<ExitCode> {
    let covered: Vec<_> = install::covered().into_iter().collect();
    eprintln!(
        "sfah: this project uses Gradle {}, the engine has {}: running {}",
        stock.version,
        if covered.is_empty() {
            "no versions installed".to_string()
        } else {
            covered.join(", ")
        },
        stock.program.display()
    );
    Ok(code(stock.command(arguments).status()?))
}

fn java_home_of(program: &Path) -> Option<PathBuf> {
    let program = fs::canonicalize(program).ok()?;
    let bin = program.parent().filter(|bin| bin.ends_with("bin"))?;
    let home = bin.parent()?;
    // У настоящей Java рядом лежит release, у скрипта или подмены — нет.
    home.join("release").is_file().then(|| home.to_path_buf())
}

fn java() -> Option<PathBuf> {
    match variable("JAVA_HOME") {
        Some(home) => java_home_of(&PathBuf::from(home).join("bin/java")),
        // Первая Java в PATH: если она спрятана за чужим скриптом, брать следующую нельзя, сток взял бы эту.
        None => java_home_of(&install::in_path("java")?),
    }
}

/// Свойства `-D` из `JAVA_OPTS` и `GRADLE_OPTS`: стоковый клиент передаёт их сборке. `None`: в них кавычки, и разбирать их
/// должен стоковый скрипт.
pub fn client_properties() -> Option<Vec<(OsString, OsString)>> {
    let mut found = Vec::new();
    for name in ["JAVA_OPTS", "GRADLE_OPTS"] {
        let text = env::var_os(name).unwrap_or_default();
        found.extend(properties(text.as_bytes())?);
    }
    Some(found)
}

/// Свойства из командной строки `java`, которую составил `gradlew`, без имени программы.
pub fn command_properties(java: &[OsString]) -> Vec<(OsString, OsString)> {
    java.iter()
        .filter_map(|word| property(word.as_bytes()))
        .filter(|(name, _)| name != "org.gradle.appname")
        .collect()
}

fn property(option: &[u8]) -> Option<(OsString, OsString)> {
    let property = option.strip_prefix(b"-D")?;
    let end = property.iter().position(|b| *b == b'=');
    let (name, value) = end.map_or((property, &b""[..]), |at| {
        (&property[..at], &property[at + 1..])
    });
    Some((
        OsString::from_vec(name.to_vec()),
        OsString::from_vec(value.to_vec()),
    ))
}

fn properties(options: &[u8]) -> Option<Vec<(OsString, OsString)>> {
    if options.iter().any(|b| b"\"'\\@".contains(b)) {
        return None;
    }
    let mut found = Vec::new();
    for option in options.split(u8::is_ascii_whitespace) {
        if let Some(property) = property(option) {
            found.push(property);
        } else if option.starts_with(b"-javaagent") {
            return None;
        }
    }
    Some(found)
}

use std::io::Write;
use std::process::Stdio;
use std::time::Instant;

const LAUNCH_MAGIC: &[u8] = b"SFAHDAEMON1";
const LOCALE: [&str; 4] = ["LC_ALL", "LC_CTYPE", "LC_MESSAGES", "LANG"];

/// Клиент на JVM из установки с патчами. Он же заводит демона.
pub struct Starter<'a> {
    launch: &'a Launch,
    registry: &'a Path,
}

impl<'a> Starter<'a> {
    pub fn new(launch: &'a Launch, registry: &'a Path) -> Self {
        Self { launch, registry }
    }

    fn spawn(&self, arguments: &[OsString]) -> io::Result<Child> {
        if let Some(image) = self.launch.native() {
            // Реестр идёт первым параметром: образ забирает его себе, и сборка о нём не знает.
            let mut registry = OsString::from("-Dorg.gradle.daemon.registry.base=");
            registry.push(self.registry);
            return Command::new(image).arg(registry).args(arguments).spawn();
        }
        self.on_jvm("no native image");
        // Скрипт убирает переменную до запуска Java: в сборку она не попадает.
        Command::new(self.launch.home.join("bin/gradle"))
            .env("SFAH_GRADLE_REGISTRY", self.registry)
            .args(arguments)
            .spawn()
    }

    /// Каждый запуск JVM вместо образа записан с причиной. Другие причины пишет сам образ, `Launcher.onJvm`.
    fn on_jvm(&self, reason: &str) {
        let _ = fs::OpenOptions::new()
            .create(true)
            .append(true)
            .open(self.registry.join("jvm.log"))
            .and_then(|mut log| writeln!(log, "{reason}"));
    }

    pub fn run(&self, arguments: &[OsString]) -> io::Result<ExitCode> {
        Ok(code(self.spawn(arguments)?.wait()?))
    }

    /// Запускает демон напрямую по сохранённому рецепту (без промежуточной JVM клиента) и с AOT-кэшем, если он готов.
    pub fn start_direct(
        &self,
        java: &Path,
        arguments: &[OsString],
        ready: impl Fn() -> bool,
    ) -> io::Result<bool> {
        if for_jvm_client(arguments) {
            return Ok(false);
        }
        let Some(recipe) = Recipe::read(&self.registry.join("launch.bin")) else {
            return Ok(false);
        };
        if !recipe.matches(java) {
            return Ok(false);
        }
        let arg_refs: Vec<&str> = recipe.args.iter().map(String::as_str).collect();
        let aot = self
            .registry
            .join(format!("aot-{}.aot", paths::digest(&arg_refs)));
        let use_aot = aot.is_file();

        if !recipe.args[recipe.java_index].ends_with("/gradle-native") {
            self.on_jvm("daemon: started again as before");
        }
        let _ = fs::create_dir_all(&recipe.working_dir);
        let mut command = Command::new(&recipe.args[0]);
        command.args(&recipe.args[1..=recipe.java_index]);
        if use_aot {
            command.arg(format!("-XX:AOTCache={}", aot.display()));
        }
        command.args(&recipe.args[recipe.java_index + 1..]);
        command
            .current_dir(&recipe.working_dir)
            .stdin(Stdio::piped())
            .stdout(Stdio::null())
            .stderr(Stdio::null());

        let Ok(mut child) = command.spawn() else {
            return Ok(false);
        };
        if let Some(mut stdin) = child.stdin.take()
            && stdin.write_all(&recipe.payload).is_err()
        {
            return Ok(false);
        }

        let started = Instant::now();
        while !ready() {
            if let Some(status) = child.try_wait()? {
                if use_aot && !status.success() {
                    let _ = fs::remove_file(&aot);
                }
                return Ok(false);
            }
            if started.elapsed() > Duration::from_secs(30) {
                return Ok(false);
            }
            thread::sleep(Duration::from_millis(10));
        }
        Ok(true)
    }

    /// Держит `guard`, пока новый демон не начал принимать сборки: до этого другим клиентам идти некуда.
    pub fn run_until(
        &self,
        arguments: &[OsString],
        guard: fs::File,
        ready: impl Fn() -> bool,
    ) -> io::Result<ExitCode> {
        let mut child = self.spawn(arguments)?;
        while !ready() {
            if let Some(status) = child.try_wait()? {
                return Ok(code(status));
            }
            thread::sleep(Duration::from_millis(20));
        }
        drop(guard);
        Ok(code(child.wait()?))
    }
}

struct Recipe {
    working_dir: String,
    locale: [Option<String>; 4],
    launcher_jvm: bool,
    java_index: usize,
    args: Vec<String>,
    payload: Vec<u8>,
}

impl Recipe {
    fn read(path: &Path) -> Option<Self> {
        let data = fs::read(path).ok()?;
        let mut rest = data.strip_prefix(LAUNCH_MAGIC)?;
        let working_dir = take_string(&mut rest)?;
        let mut locale = [None, None, None, None];
        for slot in &mut locale {
            let present = take_u8(&mut rest)?;
            if present != 0 {
                *slot = Some(take_string(&mut rest)?);
            }
        }
        let launcher_jvm = take_u8(&mut rest)? != 0;
        let java_index = usize::try_from(take_u32(&mut rest)?).ok()?;
        let count = usize::try_from(take_u32(&mut rest)?).ok()?;
        if count == 0 || java_index >= count {
            return None;
        }
        let mut args = Vec::with_capacity(count);
        for _ in 0..count {
            args.push(take_string(&mut rest)?);
        }
        let payload_len = usize::try_from(take_u32(&mut rest)?).ok()?;
        let payload = take_bytes(&mut rest, payload_len)?.to_vec();
        Some(Self {
            working_dir,
            locale,
            launcher_jvm,
            java_index,
            args,
            payload,
        })
    }

    fn matches(&self, java: &Path) -> bool {
        for (name, expected) in LOCALE.iter().zip(self.locale.iter()) {
            let current = env::var_os(name).map(|v| v.to_string_lossy().into_owned());
            if current.as_deref() != expected.as_deref() {
                return false;
            }
        }
        if self.launcher_jvm {
            let wanted = fs::canonicalize(java.join("bin/java")).ok();
            // Демон-образ запускается без java, его JDK назван свойством.
            let saved = match self
                .args
                .iter()
                .find_map(|a| a.strip_prefix("-Djava.home="))
            {
                Some(home) => fs::canonicalize(Path::new(home).join("bin/java")).ok(),
                None => fs::canonicalize(&self.args[self.java_index]).ok(),
            };
            if wanted.is_none() || wanted != saved {
                return false;
            }
        }
        true
    }
}

fn take_u8(rest: &mut &[u8]) -> Option<u8> {
    let (&first, tail) = rest.split_first()?;
    *rest = tail;
    Some(first)
}

fn take_u32(rest: &mut &[u8]) -> Option<u32> {
    let bytes = take_bytes(rest, 4)?;
    Some(u32::from_be_bytes(bytes.try_into().ok()?))
}

fn take_bytes<'a>(rest: &mut &'a [u8], len: usize) -> Option<&'a [u8]> {
    if rest.len() < len {
        return None;
    }
    let (head, tail) = rest.split_at(len);
    *rest = tail;
    Some(head)
}

fn take_string(rest: &mut &[u8]) -> Option<String> {
    let len = usize::try_from(take_u32(rest)?).ok()?;
    String::from_utf8(take_bytes(rest, len)?.to_vec()).ok()
}

/// Аргументы, которые обрабатывает только клиент на JVM: ради них демон запускать не нужно.
fn for_jvm_client(arguments: &[OsString]) -> bool {
    let mut console_next = false;
    for argument in arguments {
        let text = argument.to_string_lossy();
        if console_next {
            console_next = false;
            if matches!(text.as_ref(), "rich" | "verbose" | "colored") {
                return true;
            }
            continue;
        }
        if matches!(
            text.as_ref(),
            "--stop"
                | "--status"
                | "--no-daemon"
                | "--foreground"
                | "--continuous"
                | "-t"
                | "--help"
                | "-h"
                | "-?"
                | "--version"
                | "-v"
                | "--show-version"
                | "-V"
                | "--debug"
                | "-d"
                | "--console=rich"
                | "--console=verbose"
                | "--console=colored"
                | "-Dorg.gradle.daemon=false"
        ) {
            return true;
        }
        if text == "--console" {
            console_next = true;
        }
    }
    false
}

fn code(status: ExitStatus) -> ExitCode {
    let code = status
        .code()
        .or_else(|| status.signal().map(|signal| 128 + signal))
        .and_then(|code| u8::try_from(code).ok());
    ExitCode::from(code.unwrap_or(1))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn options_give_properties_or_go_to_the_script() {
        let pair = |a: &str, b: &str| (OsString::from(a), OsString::from(b));
        assert_eq!(
            properties(b"-Xmx1g -Da=b=c  -Dflag"),
            Some(vec![pair("a", "b=c"), pair("flag", "")])
        );
        assert_eq!(properties(b"-Da='b c'"), None);
        assert_eq!(properties(b"-javaagent:x.jar"), None);
    }
}
