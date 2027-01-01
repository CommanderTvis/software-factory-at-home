//! Хеши содержимого файлов. Файл читается снова, только если изменились его размер, номер, права или одно из времён: время изменения
//! записи (ctime) программа не подделывает, поэтому и правка с прежним временем файла видна. Память о хешах лежит на диске и нужна
//! только для скорости: без неё всё будет прочитано ещё раз.

use std::collections::HashMap;
use std::fs::{self, File, Metadata};
use std::io::{self, Read, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::thread;
use std::time::{SystemTime, UNIX_EPOCH};

use crate::publish::planted;
use aws_lc_rs::digest::{self, Context, SHA256};

pub type Hash = [u8; 32];

const MAGIC: &[u8; 8] = b"sfahash1";

/// Файл, изменённый так недавно, может измениться ещё раз, не сменив времени. Его хеш верен сейчас, но не запоминается.
const FRESH: i64 = 2_000_000_000;

/// Больше записей не хранить: старые, которых в этот раз не спрашивали, уходят.
const LIMIT: usize = 400_000;

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub struct Stat {
    pub size: u64,
    pub modified: i64,
    pub changed: i64,
    pub inode: u64,
    pub mode: u32,
}

impl Stat {
    pub fn of(data: &Metadata) -> Self {
        #[cfg(unix)]
        {
            use std::os::unix::fs::MetadataExt;
            Self {
                size: data.len(),
                modified: data.mtime() * 1_000_000_000 + data.mtime_nsec(),
                changed: data.ctime() * 1_000_000_000 + data.ctime_nsec(),
                inode: data.ino(),
                mode: data.mode(),
            }
        }
        #[cfg(not(unix))]
        {
            let modified = data.modified().map_or(0, nanoseconds);
            Self {
                size: data.len(),
                modified,
                changed: modified,
                inode: 0,
                mode: 0,
            }
        }
    }

    pub fn is_executable(&self) -> bool {
        self.mode & 0o111 != 0
    }
}

pub fn nanoseconds(time: SystemTime) -> i64 {
    time.duration_since(UNIX_EPOCH)
        .map_or(0, |since| since.as_nanos() as i64)
}

pub fn now() -> i64 {
    nanoseconds(SystemTime::now())
}

#[derive(Clone, Copy, Debug)]
pub struct Found {
    pub stat: Stat,
    pub hash: Hash,
}

pub struct Hashes {
    file: PathBuf,
    known: HashMap<PathBuf, Found>,
    asked: std::collections::HashSet<PathBuf>,
    is_changed: bool,
    pub read: usize,
}

impl Hashes {
    pub fn load(file: PathBuf) -> Self {
        let known = fs::read(&file)
            .ok()
            .and_then(|data| parse(&data))
            .unwrap_or_default();
        Self {
            file,
            known,
            asked: Default::default(),
            is_changed: false,
            read: 0,
        }
    }

    /// Содержимое каждого файла, `None` — файла нет. Ошибка чтения — ошибка всего ответа: молчать о ней нельзя.
    pub fn of(&mut self, paths: &[PathBuf]) -> io::Result<Vec<Option<Found>>> {
        if paths.is_empty() {
            return Ok(Vec::new());
        }
        let known = &self.known;
        let workers = thread::available_parallelism()
            .map_or(4, usize::from)
            .min(8)
            .min(paths.len())
            .max(1);
        // Мелкий шаг для небольших списков: один крупный файл вроде zig не держит остальные ядра.
        let chunk = (paths.len() / (workers * 8)).clamp(1, 16);
        let next = AtomicUsize::new(0);
        let answers = thread::scope(|scope| {
            let handles: Vec<_> = (0..workers)
                .map(|_| {
                    scope.spawn(|| {
                        let mut mine = Vec::new();
                        loop {
                            let start = next.fetch_add(chunk, Ordering::Relaxed);
                            if start >= paths.len() {
                                return Ok::<_, io::Error>(mine);
                            }
                            let end = (start + chunk).min(paths.len());
                            for (at, path) in paths[start..end].iter().enumerate() {
                                mine.push((start + at, look(path, known.get(path))?));
                            }
                        }
                    })
                })
                .collect();
            handles
                .into_iter()
                .map(|worker| worker.join().unwrap())
                .collect::<Vec<_>>()
        });
        let track_asked = self.known.len() + paths.len() > LIMIT;
        let cutoff = now() - FRESH;
        let mut result = vec![None; paths.len()];
        for answer in answers {
            for (at, look) in answer? {
                let Look { found, is_read } = look;
                if is_read {
                    self.read += 1;
                }
                if let Some(found) = found {
                    if is_read && found.stat.changed.max(found.stat.modified) < cutoff {
                        self.known.insert(paths[at].clone(), found);
                        self.is_changed = true;
                    }
                    if track_asked {
                        self.asked.insert(paths[at].clone());
                    }
                }
                result[at] = found;
            }
        }
        Ok(result)
    }

    /// Запоминает уже известный хеш неизменяемого файла в хранилище, чтобы deliver не читал его заново.
    pub fn record(&mut self, path: PathBuf, found: Found) {
        self.known.insert(path, found);
        self.is_changed = true;
    }

    /// Берёт то, что с тех пор посчитали другие команды.
    pub fn refresh(&mut self) {
        for (path, found) in Self::load(self.file.clone()).known {
            self.known.entry(path).or_insert(found);
        }
    }

    pub fn one(&mut self, path: &Path) -> io::Result<Option<Found>> {
        Ok(self.of(&[path.to_path_buf()])?[0])
    }

    pub fn save(&mut self) -> io::Result<()> {
        if !self.is_changed {
            return Ok(());
        }
        if self.known.len() > LIMIT {
            let asked = &self.asked;
            self.known.retain(|path, _| asked.contains(path));
        }
        let mut data = Vec::with_capacity(self.known.len() * 160);
        data.extend_from_slice(MAGIC);
        for (path, found) in &self.known {
            let Some(path) = path.to_str() else { continue };
            data.extend_from_slice(&(path.len() as u32).to_le_bytes());
            data.extend_from_slice(path.as_bytes());
            data.extend_from_slice(&found.stat.size.to_le_bytes());
            data.extend_from_slice(&found.stat.modified.to_le_bytes());
            data.extend_from_slice(&found.stat.changed.to_le_bytes());
            data.extend_from_slice(&found.stat.inode.to_le_bytes());
            data.extend_from_slice(&found.stat.mode.to_le_bytes());
            data.extend_from_slice(&found.hash);
        }
        let sum = sha256(&data);
        data.extend_from_slice(&sum);
        write_whole(&self.file, &data)?;
        self.is_changed = false;
        Ok(())
    }
}

struct Look {
    found: Option<Found>,
    is_read: bool,
}

fn look(path: &Path, known: Option<&Found>) -> io::Result<Look> {
    let data = match fs::metadata(path) {
        Ok(data) if data.is_file() => data,
        Ok(_) => {
            return Err(io::Error::other(format!(
                "{} is not a file",
                path.display()
            )));
        }
        Err(error) if error.kind() == io::ErrorKind::NotFound => {
            return Ok(Look {
                found: None,
                is_read: false,
            });
        }
        Err(error) => {
            return Err(io::Error::new(
                error.kind(),
                format!("{}: {error}", path.display()),
            ));
        }
    };
    let stat = Stat::of(&data);
    if let Some(known) = known
        && (known.stat == stat
            || planted("time")
                && known.stat.modified == stat.modified
                && known.stat.size == stat.size)
    {
        return Ok(Look {
            found: Some(*known),
            is_read: false,
        });
    }
    let hash = hash_file(path)?;
    // Состояние снято до чтения и сверено после: содержимое не могло смениться посередине.
    let stat = match fs::metadata(path) {
        Ok(after) if Stat::of(&after) == stat => stat,
        _ => {
            return Err(io::Error::other(format!(
                "{} changes right now",
                path.display()
            )));
        }
    };
    Ok(Look {
        found: Some(Found { stat, hash }),
        is_read: true,
    })
}

pub fn sha256(bytes: &[u8]) -> Hash {
    digest::digest(&SHA256, bytes).as_ref().try_into().unwrap()
}

pub fn hash_file(path: &Path) -> io::Result<Hash> {
    let mut file = File::open(path)
        .map_err(|error| io::Error::new(error.kind(), format!("{}: {error}", path.display())))?;
    let mut hash = Context::new(&SHA256);
    let mut buffer = vec![0; 1 << 18];
    loop {
        let read = file.read(&mut buffer)?;
        if read == 0 {
            return Ok(hash.finish().as_ref().try_into().unwrap());
        }
        hash.update(&buffer[..read]);
    }
}

pub fn threads(work: usize) -> usize {
    thread::available_parallelism()
        .map_or(4, usize::from)
        .min(8)
        .min(work.div_ceil(16))
        .max(1)
}

pub fn hex(hash: &[u8]) -> String {
    const DIGITS: &[u8; 16] = b"0123456789abcdef";
    let mut out = String::with_capacity(hash.len() * 2);
    for &byte in hash {
        out.push(DIGITS[(byte >> 4) as usize] as char);
        out.push(DIGITS[(byte & 0x0f) as usize] as char);
    }
    out
}

pub fn text_hash(text: &[u8]) -> String {
    hex(&sha256(text))
}

/// Пишет файл целиком или не меняет его вовсе.
pub fn write_whole(path: &Path, data: &[u8]) -> io::Result<()> {
    let directory = path.parent().unwrap_or(Path::new("."));
    fs::create_dir_all(directory)?;
    let temporary = temporary(path);
    let mut file = File::create(&temporary)?;
    file.write_all(data)?;
    drop(file);
    fs::rename(&temporary, path)
}

/// Имя рядом с файлом: переименование возможно только в пределах одного тома.
pub fn temporary(path: &Path) -> PathBuf {
    static NUMBER: AtomicUsize = AtomicUsize::new(0);
    let name = path.file_name().unwrap_or_default().to_string_lossy();
    path.with_file_name(format!(
        ".{name}.sfah-{}-{}",
        std::process::id(),
        NUMBER.fetch_add(1, Ordering::Relaxed)
    ))
}

fn parse(data: &[u8]) -> Option<HashMap<PathBuf, Found>> {
    let (body, sum) = data.split_at_checked(data.len().checked_sub(32)?)?;
    if sha256(body).as_slice() != sum {
        return None;
    }
    let mut rest = body.strip_prefix(MAGIC)?;
    let mut known = HashMap::with_capacity(rest.len() / 160);
    fn take<'a>(rest: &mut &'a [u8], count: usize) -> Option<&'a [u8]> {
        let (head, tail) = rest.split_at_checked(count)?;
        *rest = tail;
        Some(head)
    }
    while !rest.is_empty() {
        let length = u32::from_le_bytes(take(&mut rest, 4)?.try_into().ok()?) as usize;
        let path = std::str::from_utf8(take(&mut rest, length)?).ok()?;
        let mut number = || Some(u64::from_le_bytes(take(&mut rest, 8)?.try_into().ok()?));
        let (size, modified, changed, inode) =
            (number()?, number()? as i64, number()? as i64, number()?);
        let mode = u32::from_le_bytes(take(&mut rest, 4)?.try_into().ok()?);
        let hash = take(&mut rest, 32)?.try_into().ok()?;
        known.insert(
            path.into(),
            Found {
                stat: Stat {
                    size,
                    modified,
                    changed,
                    inode,
                    mode,
                },
                hash,
            },
        );
    }
    Some(known)
}
