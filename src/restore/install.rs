//! Установка пакета в глобальную папку. Файлы сначала складываются рядом, папка пакета появляется сразу целой.

use super::http::Hashed;
use super::nuspec::Nuspec;
use super::sign::Trust;
use super::spec::base64;
use super::store::relative;
use super::text::{ends_with_ignore_case, eq_ignore_case, key};
use super::version::Version;
use aws_lc_rs::digest::{self, Digest};
use std::collections::HashSet;
use std::fs::{self, File};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, SystemTime};

const SIGNATURE: &str = ".signature.p7s";
/// Начало имени папки, где собирается пакет; дальше номер процесса.
const STAGING: &str = ".sfah-";

struct Entry {
    name: String,
    /// Место записи в оглавлении и её длина.
    record: usize,
    record_size: usize,
    /// Место файла в архиве и сколько он занимает вместе с заголовком.
    offset: usize,
    size: usize,
    method: u16,
    crc: u32,
    packed: usize,
    unpacked: usize,
    time: u16,
    date: u16,
}

pub struct Archive<'a> {
    bytes: &'a [u8],
    entries: Vec<Entry>,
    /// Конец оглавления.
    end: usize,
}

const BROKEN: &str = "cannot parse package archive";

fn short(bytes: &[u8], at: usize) -> Result<u16, String> {
    let part = bytes.get(at..at + 2).ok_or(BROKEN)?;
    Ok(u16::from_le_bytes([part[0], part[1]]))
}

fn long(bytes: &[u8], at: usize) -> Result<u32, String> {
    let part = bytes.get(at..at + 4).ok_or(BROKEN)?;
    Ok(u32::from_le_bytes([part[0], part[1], part[2], part[3]]))
}

/// `Uri.UnescapeDataString`: имена в пакетах записаны как в адресе.
fn unescape(name: &str) -> String {
    let bytes = name.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut at = 0;
    while at < bytes.len() {
        let code = (bytes[at] == b'%')
            .then(|| name.get(at + 1..at + 3))
            .flatten()
            .filter(|code| code.bytes().all(|it| it.is_ascii_hexdigit()))
            .and_then(|code| u8::from_str_radix(code, 16).ok());
        match code {
            Some(byte) => {
                out.push(byte);
                at += 3;
            }
            None => {
                out.push(bytes[at]);
                at += 1;
            }
        }
    }
    String::from_utf8(out).unwrap_or_else(|_| name.to_string())
}

impl<'a> Archive<'a> {
    pub fn read(bytes: &'a [u8]) -> Result<Self, String> {
        // Конец архива: 22 байта и, возможно, комментарий.
        let from = bytes.len().checked_sub(22).ok_or(BROKEN)?;
        let mut places = (from.saturating_sub(65_535)..=from).rev();
        let tail = places
            .find(|at| bytes[*at..].starts_with(b"PK\x05\x06"))
            .ok_or(BROKEN)?;
        let count = usize::from(short(bytes, tail + 10)?);
        let start = long(bytes, tail + 16)?;
        if count == 0xffff || start == u32::MAX {
            return Err("zip64 archive".to_string());
        }
        let mut entries = Vec::with_capacity(count);
        let mut at = start as usize;
        for _ in 0..count {
            if !bytes
                .get(at..)
                .is_some_and(|it| it.starts_with(b"PK\x01\x02"))
            {
                return Err(BROKEN.to_string());
            }
            let name_size = usize::from(short(bytes, at + 28)?);
            let extra = usize::from(short(bytes, at + 30)?);
            let comment = usize::from(short(bytes, at + 32)?);
            let name = bytes.get(at + 46..at + 46 + name_size).ok_or(BROKEN)?;
            let name = std::str::from_utf8(name).map_err(|_| "file name is not UTF-8")?;
            if short(bytes, at + 8)? & 1 != 0 {
                return Err("password-protected archive".to_string());
            }
            let record_size = 46 + name_size + extra + comment;
            entries.push(Entry {
                name: unescape(name),
                record: at,
                record_size,
                offset: long(bytes, at + 42)? as usize,
                size: 0,
                method: short(bytes, at + 10)?,
                crc: long(bytes, at + 16)?,
                packed: long(bytes, at + 20)? as usize,
                unpacked: long(bytes, at + 24)? as usize,
                time: short(bytes, at + 12)?,
                date: short(bytes, at + 14)?,
            });
            at += record_size;
        }
        if at > tail || entries.is_empty() {
            return Err(BROKEN.to_string());
        }
        let mut order: Vec<usize> = (0..entries.len()).collect();
        order.sort_by_key(|at| entries[*at].offset);
        let mut next = start as usize;
        for at in order.into_iter().rev() {
            let entry = &mut entries[at];
            entry.size = next.checked_sub(entry.offset).ok_or(BROKEN)?;
            next = entry.offset;
        }
        Ok(Self {
            bytes,
            entries,
            end: at,
        })
    }

    fn unpack(
        &self,
        entry: &Entry,
        unpacker: &mut libdeflater::Decompressor,
    ) -> Result<Vec<u8>, String> {
        let fail = || format!("{}: archive entry is corrupted", entry.name);
        let header = entry.offset;
        if !self
            .bytes
            .get(header..)
            .is_some_and(|it| it.starts_with(b"PK\x03\x04"))
        {
            return Err(fail());
        }
        let names = usize::from(short(self.bytes, header + 26)?);
        let extra = usize::from(short(self.bytes, header + 28)?);
        let from = header + 30 + names + extra;
        let packed = self.bytes.get(from..from + entry.packed).ok_or_else(fail)?;
        let content = match entry.method {
            0 => packed.to_vec(),
            // Обещанному размеру верить нельзя: deflate сжимает не больше чем в 1032 раза.
            8 if entry.unpacked / 1032 <= entry.packed => {
                let mut out = vec![0; entry.unpacked];
                let size = unpacker
                    .deflate_decompress(packed, &mut out)
                    .map_err(|_| fail())?;
                out.truncate(size);
                out
            }
            _ => return Err(fail()),
        };
        if content.len() != entry.unpacked || libdeflater::crc32(&content) != entry.crc {
            return Err(fail());
        }
        Ok(content)
    }

    fn signature(&self) -> Result<Option<&Entry>, String> {
        let mut found = self.entries.iter().filter(|entry| entry.name == SIGNATURE);
        let first = found.next();
        if found.next().is_some() {
            return Err("two signatures in package".to_string());
        }
        if let Some(entry) = first {
            let is_plain = entry.method == 0
                && short(self.bytes, entry.record + 8)? == 0
                && long(self.bytes, entry.record + 38)? == 0
                && short(self.bytes, entry.offset + 6)? == 0;
            if !is_plain {
                return Err("malformed signature".to_string());
            }
        }
        Ok(first)
    }

    fn by_offset(&self) -> Vec<&Entry> {
        let mut files: Vec<&Entry> = self.entries.iter().collect();
        files.sort_by_key(|entry| entry.offset);
        files
    }

    /// Где начинается подпись, если всё до неё записано подряд: тогда начало подписанного и неподписанного файлов общее.
    fn unsigned_start(&self, signature: &Entry) -> Option<usize> {
        let files = self.by_offset();
        let at = files.iter().position(|it| it.record == signature.record)?;
        let is_solid = |pair: &[&Entry]| pair[0].offset + pair[0].size == pair[1].offset;
        (at > 0 && files[..=at].windows(2).all(is_solid)).then_some(signature.offset)
    }

    /// Хэш пакета, каким он был до подписи: без файла подписи и с поправленным оглавлением.
    /// В `hash` уже есть всё до `from`; это ноль или то, что ответил `unsigned_start`.
    fn content_hash(&self, signature: &Entry, mut hash: digest::Context, from: usize) -> Digest {
        let bytes = self.bytes;
        let files = self.by_offset();
        if from == 0 {
            hash.update(&bytes[..files[0].offset]);
        }
        for entry in files
            .iter()
            .filter(|entry| entry.record != signature.record && entry.offset >= from)
        {
            hash.update(&bytes[entry.offset..entry.offset + entry.size]);
        }
        for entry in self
            .entries
            .iter()
            .filter(|entry| entry.record != signature.record)
        {
            let shift = if entry.offset > signature.offset {
                signature.size
            } else {
                0
            };
            hash.update(&bytes[entry.record..entry.record + 42]);
            hash.update(&((entry.offset - shift) as u32).to_le_bytes());
            hash.update(&bytes[entry.record + 46..entry.record + entry.record_size]);
        }
        let end = self.end;
        let count = |at: usize| short(bytes, at).unwrap_or(1).wrapping_sub(1).to_le_bytes();
        let size = |at: usize, less: usize| {
            long(bytes, at)
                .unwrap_or(0)
                .wrapping_sub(less as u32)
                .to_le_bytes()
        };
        hash.update(&bytes[end..end + 8]);
        hash.update(&count(end + 8));
        hash.update(&count(end + 10));
        hash.update(&size(end + 12, signature.record_size));
        hash.update(&size(end + 16, signature.size));
        hash.update(&bytes[end + 20..]);
        hash.finish()
    }
}

/// Nuspec из пакета, который ещё не распакован.
pub fn nuspec(bytes: &[u8]) -> Result<Vec<u8>, String> {
    let archive = Archive::read(bytes)?;
    let is_spec =
        |entry: &&Entry| !entry.name.contains('/') && ends_with_ignore_case(&entry.name, ".nuspec");
    let entry = archive
        .entries
        .iter()
        .find(is_spec)
        .ok_or("package has no nuspec")?;
    archive.unpack(entry, &mut libdeflater::Decompressor::new())
}

/// Время файла в архиве — местное, как его понимает и .NET.
fn time(entry: &Entry) -> Option<SystemTime> {
    let (date, time) = (i32::from(entry.date), i32::from(entry.time));
    let (month, day) = (date >> 5 & 15, date & 31);
    if !(1..=12).contains(&month) || day == 0 {
        return None;
    }
    #[cfg(unix)]
    let seconds = {
        // SAFETY: структура из целых чисел и указателя, ноль для неё допустим; mktime её только читает и правит.
        let mut parts: libc::tm = unsafe { std::mem::zeroed() };
        parts.tm_year = (date >> 9) + 80;
        parts.tm_mon = month - 1;
        parts.tm_mday = day;
        parts.tm_hour = time >> 11;
        parts.tm_min = time >> 5 & 63;
        parts.tm_sec = (time & 31) * 2;
        parts.tm_isdst = -1;
        // SAFETY: указатель на живую структуру этой функции.
        unsafe { libc::mktime(&mut parts) }
    };
    #[cfg(not(unix))]
    let seconds = {
        let _ = time;
        -1_i64
    };
    let time = SystemTime::UNIX_EPOCH + Duration::from_secs(u64::try_from(seconds).ok()?);
    (time <= SystemTime::now()).then_some(time)
}

fn create(path: &Path) -> std::io::Result<File> {
    let mut options = File::options();
    options.write(true).create_new(true);
    #[cfg(unix)]
    std::os::unix::fs::OpenOptionsExt::mode(&mut options, 0o766);
    options.open(path)
}

/// Блокировка установки: та же, что у NuGet, поэтому рядом может работать и `dotnet restore`.
pub struct Lock(#[allow(dead_code)] File);

impl Lock {
    pub fn take(target: &Path) -> Result<Self, String> {
        let folder = match std::env::var_os("NUGET_SCRATCH").filter(|it| !it.is_empty()) {
            Some(folder) => PathBuf::from(folder),
            None => std::env::temp_dir().join(scratch_name()?),
        };
        let fail = |error: std::io::Error| format!("{}: {error}", folder.display());
        crate::paths::private_dir(&folder).map_err(fail)?;
        let folder = folder.join("lock");
        fs::create_dir_all(&folder).map_err(fail)?;
        let mut hash = digest::Context::new(&digest::SHA256);
        for letter in target.to_string_lossy().chars().map(super::text::upper) {
            hash.update(&u32::from(letter).to_le_bytes());
        }
        let name = hash.finish().as_ref()[..20]
            .iter()
            .map(|it| format!("{it:02x}"))
            .collect::<String>();
        let file = File::options()
            .read(true)
            .write(true)
            .create(true)
            .truncate(false)
            .open(folder.join(name))
            .map_err(fail)?;
        file.lock().map_err(fail)?;
        Ok(Self(file))
    }
}

fn scratch_name() -> Result<String, String> {
    if !cfg!(target_os = "linux") {
        return Ok("NuGetScratch".to_string());
    }
    #[cfg(unix)]
    {
        // SAFETY: getpwuid возвращает указатель на статическую память или null; строка сразу копируется.
        // Имя узнаётся один раз на процесс: функция не рассчитана на несколько потоков.
        static NAME: std::sync::OnceLock<Option<String>> = std::sync::OnceLock::new();
        let name = NAME.get_or_init(|| unsafe {
            let entry = libc::getpwuid(libc::geteuid());
            let name = (!entry.is_null()).then(|| std::ffi::CStr::from_ptr((*entry).pw_name));
            name.map(|name| name.to_string_lossy().into_owned())
        });
        let name = name.as_ref().ok_or("unknown user name")?;
        Ok(format!("NuGetScratch{name}"))
    }
    #[cfg(not(unix))]
    Err("unknown user name".to_string())
}

pub struct Package<'a> {
    pub id: &'a str,
    pub version: &'a Version,
    pub bytes: &'a [u8],
    pub hash: Hashed,
    /// Адрес источника для `.nupkg.metadata`.
    pub source: &'a str,
    /// Nuspec, по которому пакет разрешали: в пакете должен лежать такой же.
    pub nuspec: Option<&'a Nuspec>,
}

/// Файлы, которые NuGet из пакета не распаковывает.
fn is_skipped(name: &str, lower: &str, version: &str) -> bool {
    let file = name.rsplit('/').next().unwrap_or(name);
    let is_root = !name.contains(['/', '\\']);
    file == ".rels"
        || file == "[Content_Types].xml"
        || file.ends_with(".psmdcp")
        || eq_ignore_case(name, &format!("{lower}.{version}.nupkg.sha512"))
        || eq_ignore_case(name, ".nupkg.metadata")
        || (is_root
            && (ends_with_ignore_case(name, ".nuspec") || ends_with_ignore_case(name, ".nupkg")))
}

/// Документация к сборкам, которую просят не распаковывать (`NUGET_XMLDOC_MODE=skip`, так в образах Docker).
fn skipped_docs(names: &[&str]) -> Result<HashSet<String>, String> {
    let mode = std::env::var("NUGET_XMLDOC_MODE").unwrap_or_default();
    if eq_ignore_case(&mode, "compress") {
        return Err("NUGET_XMLDOC_MODE=compress".to_string());
    }
    if !eq_ignore_case(&mode, "skip") {
        return Ok(HashSet::new());
    }
    let in_lib = |name: &&&str| {
        let name = key(name);
        name.starts_with(&key("lib/")) || name.starts_with(&key("ref/"))
    };
    let known: HashSet<String> = names.iter().filter(in_lib).map(|name| key(name)).collect();
    let is_doc = |name: &&&str| {
        let Some(stem) = name.strip_suffix(".xml") else {
            return false;
        };
        let parent = stem.rsplit_once('/').and_then(|(folder, file)| {
            let (above, _) = folder.rsplit_once('/')?;
            Some(format!("{above}/{file}.dll"))
        });
        known.contains(&key(&format!("{stem}.dll")))
            || known.contains(&key(&format!("{stem}.resources.dll")))
            || parent.is_some_and(|parent| known.contains(&key(&parent)))
    };
    Ok(names
        .iter()
        .filter(in_lib)
        .filter(is_doc)
        .map(|it| it.to_string())
        .collect())
}

static NUMBER: AtomicU64 = AtomicU64::new(0);

/// Проверяет пакет и ставит его в `root`. Вызывающий держит `Lock` на файл пакета.
pub fn install(
    package: &Package,
    root: &Path,
    trust: Option<&Trust>,
    allowed: Option<&[String]>,
) -> Result<(), String> {
    let archive = Archive::read(package.bytes)?;
    let mut hash = package.hash.clone();
    let signature = archive.signature()?;
    let content_hash = match signature {
        Some(signature) => {
            let start = archive.unsigned_start(signature);
            let (hash, from) = match start {
                Some(end) if hash.at() <= end => {
                    hash.advance(package.bytes, end);
                    (hash.clone().into_context(), end)
                }
                _ => (digest::Context::new(&digest::SHA512), 0),
            };
            base64(archive.content_hash(signature, hash, from).as_ref())
        }
        None => String::new(),
    };
    let own_hash = base64(hash.finish(package.bytes).as_ref());
    let content_hash = signature.map_or(own_hash.clone(), |_| content_hash);
    let mut unpacker = libdeflater::Decompressor::new();
    if let Some(trust) = trust {
        match signature {
            Some(entry) => {
                let bytes = archive.unpack(entry, &mut unpacker)?;
                trust.verify(&bytes, allowed, |algorithm| {
                    let hash = digest::Context::new(algorithm);
                    archive.content_hash(entry, hash, 0).as_ref().to_vec()
                })?;
            }
            None if allowed.is_some() || !trust.accepts_unsigned() => {
                return Err("unsigned package".to_string());
            }
            None => {}
        }
    }
    let lower = package.id.to_lowercase();
    let version = package.version.folder();
    let mut specs = archive
        .entries
        .iter()
        .filter(|entry| !entry.name.contains('/') && ends_with_ignore_case(&entry.name, ".nuspec"));
    let spec = specs.next().ok_or("package has no nuspec")?;
    if specs.next().is_some() {
        return Err("package has two nuspec files".to_string());
    }
    let spec_bytes = archive.unpack(spec, &mut unpacker)?;
    let nuspec = Nuspec::parse(&spec_bytes)?;
    if !eq_ignore_case(&nuspec.id, package.id) || nuspec.version.as_ref() != Some(package.version) {
        return Err(format!("archive contains another package, {}", nuspec.id));
    }
    if package.nuspec.is_some_and(|known| *known != nuspec) {
        return Err("source nuspec and package nuspec differ".to_string());
    }

    let relative = relative(package.id, package.version);
    let target = root.join(&relative);
    let number = NUMBER.fetch_add(1, Ordering::Relaxed);
    let staging = root.join(format!("{STAGING}{}-{number}", std::process::id()));
    let result = (|| {
        let fail = |path: &Path| {
            let path = path.display().to_string();
            move |error: std::io::Error| format!("{path}: {error}")
        };
        fs::create_dir_all(&staging).map_err(fail(&staging))?;
        let names: Vec<&str> = archive
            .entries
            .iter()
            .map(|entry| entry.name.as_str())
            .collect();
        let docs = skipped_docs(&names)?;
        let mut folders: HashSet<PathBuf> = HashSet::from([staging.clone()]);
        let mut written: HashSet<&str> = HashSet::new();
        let mut files = Vec::with_capacity(archive.entries.len());
        let spec_name = format!("{lower}.nuspec");
        for entry in &archive.entries {
            let is_spec = entry.record == spec.record;
            let name = if is_spec {
                spec_name.as_str()
            } else {
                entry.name.as_str()
            };
            if !is_spec && (is_skipped(name, &lower, &version) || docs.contains(name)) {
                continue;
            }
            let is_safe = !name.starts_with('/')
                && !name.contains(['\\', '\0', ':'])
                && name.split('/').all(|part| part != "..");
            if !is_safe {
                return Err(format!("unsafe file name {name:?}"));
            }
            let path = staging.join(name);
            if name.ends_with('/') {
                fs::create_dir_all(&path).map_err(fail(&path))?;
                continue;
            }
            // Второй файл с тем же именем NuGet пропускает.
            if !written.insert(name) {
                continue;
            }
            let folder = path.parent().unwrap_or(&staging).to_path_buf();
            if !folders.contains(&folder) {
                fs::create_dir_all(&folder).map_err(fail(&folder))?;
                folders.insert(folder);
            }
            files.push((entry, path));
        }
        // Пакеты и так распаковываются параллельно; но большие приходят последними, и ждать их одному ядру незачем.
        const BIG: usize = 4 << 20;
        let threads = if package.bytes.len() > BIG { 4 } else { 1 };
        super::engine::parallel(files.len(), threads, |at| {
            thread_local!(static UNPACKER: std::cell::RefCell<libdeflater::Decompressor> = std::cell::RefCell::new(libdeflater::Decompressor::new()));
            let (entry, path) = &files[at];
            let content = UNPACKER.with_borrow_mut(|it| archive.unpack(entry, it))?;
            let mut file = create(path).map_err(fail(path))?;
            file.write_all(&content).map_err(fail(path))?;
            if let Some(time) = time(entry) {
                file.set_modified(time).map_err(fail(path))?;
            }
            Ok(())
        })?;
        let put = |name: String, bytes: &[u8]| {
            let path = staging.join(name);
            fs::write(&path, bytes).map_err(fail(&path))
        };
        put(format!("{lower}.{version}.nupkg"), package.bytes)?;
        put(
            format!("{lower}.{version}.nupkg.sha512"),
            own_hash.as_bytes(),
        )?;
        put(
            ".nupkg.metadata".to_string(),
            metadata(&content_hash, package.source).as_bytes(),
        )?;
        if let Some(parent) = target.parent() {
            fs::create_dir_all(parent).map_err(fail(parent))?;
        }
        // Недоделанная папка бывает от прерванного `dotnet restore`; под блокировкой её уже никто не пишет.
        if target.exists() {
            fs::remove_dir_all(&target).map_err(fail(&target))?;
        }
        fs::rename(&staging, &target).map_err(fail(&target))
    })();
    if result.is_err() {
        let _ = fs::remove_dir_all(&staging);
    }
    result
}

fn metadata(hash: &str, source: &str) -> String {
    let mut writer = super::json::Writer::pretty(super::json::Dialect::SystemText);
    writer.open('{');
    writer.number("version", 2);
    writer.property("contentHash", hash);
    writer.property("source", source);
    writer.close('}');
    writer.out
}

/// Убирает папки, которые остались от убитых процессов.
pub fn clean(root: &Path) {
    for entry in fs::read_dir(root).into_iter().flatten().flatten() {
        let name = entry.file_name();
        let owner = name.to_str().and_then(|it| it.strip_prefix(STAGING));
        let owner = owner.and_then(|it| it.split_once('-')?.0.parse::<u32>().ok());
        if owner.is_some_and(|owner| owner != std::process::id() && !is_alive(owner)) {
            let _ = fs::remove_dir_all(entry.path());
        }
    }
}

#[cfg(unix)]
fn is_alive(process: u32) -> bool {
    let process = libc::pid_t::try_from(process).unwrap_or(0);
    // SAFETY: сигнал 0 ничего не посылает, а только проверяет, есть ли процесс.
    process <= 0
        || unsafe { libc::kill(process, 0) } == 0
        || std::io::Error::last_os_error().raw_os_error() == Some(libc::EPERM)
}

#[cfg(not(unix))]
fn is_alive(_: u32) -> bool {
    true
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_are_unescaped() {
        assert_eq!(unescape("lib/a%20b%2B.dll"), "lib/a b+.dll");
        assert_eq!(unescape("100%.txt"), "100%.txt");
    }

    #[test]
    fn service_files_are_skipped() {
        assert!(is_skipped("_rels/.rels", "a", "1.0.0") && is_skipped("A.nuspec", "a", "1.0.0"));
        assert!(!is_skipped("lib/a.nuspec", "a", "1.0.0") && !is_skipped(SIGNATURE, "a", "1.0.0"));
    }

    #[test]
    fn broken_archives_do_not_panic() {
        assert!(Archive::read(b"").is_err());
        let mut tail = b"PK\x05\x06".to_vec();
        tail.extend([0, 0, 0, 0, 1, 0, 1, 0, 9, 0, 0, 0, 200, 0, 0, 0, 0, 0]);
        assert!(Archive::read(&tail).is_err());
    }
}
