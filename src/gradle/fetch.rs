//! Образ Gradle (`gradle/native/`) лежит отдельным файлом рядом с выпуском: он в разы больше всей остальной программы.
//! В выпуске есть только закладка с его суммой. Первая сборка этой версии Gradle запускает загрузку в фоне и идёт на JVM,
//! следующая после загрузки берёт образ. Без сети, curl или закладки всё остаётся на JVM.

use std::fs;
use std::io::{self, Read};
use std::os::unix::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::Duration;

use sha2::{Digest, Sha256};

use super::{install, variable};
use crate::paths;

/// После неудачи столько сборок подряд не просят сеть снова.
const RETRY: Duration = Duration::from_secs(3600);

/// Файл `native.pin` рядом с нашими jar: номер jar, номер образа, SHA-256 архива, его размер и адрес.
#[derive(Debug, PartialEq)]
struct Pin {
    jars: String,
    image: String,
    sum: String,
    bytes: u64,
    url: String,
}

impl Pin {
    fn parse(text: &str) -> Option<Self> {
        let mut words = text.split_whitespace();
        let mut word = || words.next().map(str::to_string);
        let pin = Self {
            jars: word()?,
            image: word()?,
            sum: word()?,
            bytes: word()?.parse().ok()?,
            url: word()?,
        };
        // Номер станет именем папки.
        let is_plain = pin.image.bytes().all(|byte| byte.is_ascii_alphanumeric());
        (is_plain && pin.sum.len() == 64).then_some(pin)
    }

    fn of(overlay: &Path) -> Option<Self> {
        // Образы есть только для одной системы: выпуск кладёт закладку в её архив.
        Self::parse(&fs::read_to_string(overlay.join("native.pin")).ok()?)
    }
}

fn folder() -> io::Result<PathBuf> {
    Ok(paths::home()?.join("gradle-native"))
}

/// Куда ляжет образ этой закладки.
fn place(version: &str, pin: &Pin) -> io::Result<PathBuf> {
    Ok(folder()?.join(format!("{version}-{}", pin.image)))
}

/// Временные файлы и метки лежат рядом с образом. `with_extension` не годится: в имени есть точки версии.
fn beside(target: &Path, suffix: &str) -> PathBuf {
    let mut name = target.as_os_str().to_os_string();
    name.push(".");
    name.push(suffix);
    name.into()
}

/// Скачанный образ для наших jar или None. Если его ещё нет, загрузка начинается в фоне.
pub fn ready(overlay: &Path, version: &str, offline: bool) -> Option<PathBuf> {
    let pin = Pin::of(overlay)?;
    if variable("SFAH_GRADLE_NATIVE").is_some_and(|v| v == "off") {
        return None;
    }
    let target = place(version, &pin).ok()?;
    if target.join("id").is_file() {
        return Some(target);
    }
    if !offline && !failed_lately(&target) {
        match start(version) {
            Ok(true) => eprintln!(
                "sfah: downloading native Gradle {version} ({} MB) in the background, this build runs on the JVM",
                pin.bytes >> 20
            ),
            Ok(false) => {}
            Err(error) => eprintln!("sfah: native Gradle {version} is not downloaded: {error}"),
        }
    }
    None
}

fn failed_lately(target: &Path) -> bool {
    fs::metadata(beside(target, "failed"))
        .and_then(|file| file.modified())
        .is_ok_and(|at| at.elapsed().is_ok_and(|passed| passed < RETRY))
}

/// Один загрузчик на все сборки. Блокировка живёт, пока жив он сам.
fn lock() -> io::Result<Option<fs::File>> {
    paths::private_dir(&folder()?)?;
    let file = fs::OpenOptions::new()
        .create(true)
        .append(true)
        .open(folder()?.join("lock"))?;
    match file.try_lock() {
        Ok(()) => Ok(Some(file)),
        Err(fs::TryLockError::WouldBlock) => Ok(None),
        Err(fs::TryLockError::Error(error)) => Err(error),
    }
}

/// false: загрузка уже идёт.
fn start(version: &str) -> io::Result<bool> {
    if lock()?.is_none() {
        return Ok(false);
    }
    let log = fs::File::create(folder()?.join("log"))?;
    // Переживает терминал и сборку, из которой запущен.
    Command::new(paths::program()?)
        .args(["gradle-native", version])
        .current_dir(folder()?)
        .stdin(Stdio::null())
        .stdout(log.try_clone()?)
        .stderr(log)
        .process_group(0)
        .spawn()?;
    Ok(true)
}

/// `sfah gradle-native <версия>`: загрузка, проверка и распаковка.
pub fn run(version: &str) -> io::Result<()> {
    let missing = || io::Error::other(format!("this sfah has no native Gradle {version}"));
    let overlay = install::overlay(version).ok_or_else(missing)?;
    let pin = Pin::of(&overlay).ok_or_else(missing)?;
    let target = place(version, &pin)?;
    let Some(_guard) = lock()? else {
        return Err(io::Error::other("another download is running"));
    };
    if target.join("id").is_file() {
        return Ok(());
    }
    let mark = beside(&target, "failed");
    let result = download(&pin, version, &target);
    match &result {
        Ok(()) => {
            let _ = fs::remove_file(mark);
            forget_others(version, &target);
        }
        Err(error) => fs::write(mark, error.to_string())?,
    }
    result
}

fn download(pin: &Pin, version: &str, target: &Path) -> io::Result<()> {
    let archive = beside(target, "part");
    // Прокси и сертификаты машины curl знает сам, и установщик sfah уже качал им же.
    let status = Command::new("curl")
        .args(["-fsSL", "--retry", "3", "--speed-limit", "1024"])
        .args(["--speed-time", "60", "--proto", "=https,file", "-o"])
        .arg(&archive)
        .arg(&pin.url)
        .status()?;
    if !status.success() {
        let _ = fs::remove_file(&archive);
        return Err(io::Error::other(format!("curl {}: {status}", pin.url)));
    }
    let result = unpack(pin, version, &archive, target);
    fs::remove_file(&archive)?;
    result
}

fn unpack(pin: &Pin, version: &str, archive: &Path, target: &Path) -> io::Result<()> {
    if sum(archive)? != pin.sum {
        return Err(io::Error::other(format!(
            "the checksum of {} does not match",
            pin.url
        )));
    }
    let draft = beside(target, "new");
    if draft.exists() {
        fs::remove_dir_all(&draft)?;
    }
    let stream =
        ruzstd::decoding::StreamingDecoder::new(io::BufReader::new(fs::File::open(archive)?))
            .map_err(io::Error::other)?;
    tar::Archive::new(io::BufReader::with_capacity(1 << 20, stream)).unpack(&draft)?;
    let native = draft.join(version).join("native");
    if fs::read_to_string(native.join("id"))?.trim() != format!("{} {}", pin.jars, pin.image) {
        return Err(io::Error::other("the archive holds another image"));
    }
    fs::rename(&native, target)?;
    fs::remove_dir_all(&draft)
}

fn sum(file: &Path) -> io::Result<String> {
    let mut hash = Sha256::new();
    let mut file = fs::File::open(file)?;
    let mut buffer = vec![0; 1 << 20];
    loop {
        match file.read(&mut buffer)? {
            0 => break,
            count => hash.update(&buffer[..count]),
        }
    }
    Ok(format!("{:x}", hash.finalize()))
}

/// Прежние образы этой версии. Работающий демон держит свой файл жёсткой ссылкой в папке установки.
fn forget_others(version: &str, target: &Path) {
    let Ok(entries) = folder().and_then(fs::read_dir) else {
        return;
    };
    for entry in entries.flatten() {
        let name = entry.file_name().to_string_lossy().into_owned();
        if entry.path() != target
            && name
                .strip_prefix(version)
                .is_some_and(|rest| rest.starts_with('-'))
        {
            let _ = fs::remove_dir_all(entry.path()).or_else(|_| fs::remove_file(entry.path()));
        }
    }
}

/// Сборка без сети: Gradle её не трогает, не трогаем и мы.
pub fn is_offline(arguments: &[std::ffi::OsString]) -> bool {
    arguments.iter().any(|word| word == "--offline")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_pin_names_the_image_and_its_sum() {
        let sum = "a".repeat(64);
        let pin = Pin::parse(&format!("j1 abc123 {sum} 325058560 https://x/y.tar.zst\n")).unwrap();
        assert_eq!((pin.image.as_str(), pin.bytes >> 20), ("abc123", 310));
        assert!(Pin::parse(&format!("j1 ../up {sum} 1 https://x")).is_none());
        assert!(Pin::parse("j1 abc123 beef 1 https://x").is_none());
        assert!(Pin::parse("").is_none());
    }

    #[test]
    fn versions_do_not_share_marks() {
        let mark = beside(Path::new("/h/9.9.4-abc"), "failed");
        assert_eq!(mark, Path::new("/h/9.9.4-abc.failed"));
    }
}
