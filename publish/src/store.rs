//! Хранилище готового: файлы по хешу содержимого и записи о командах. В рабочую копию файлы попадают клонами, а где система их не умеет,
//! копиями: по жёсткой ссылке следующая обычная сборка испортила бы и хранилище.

use std::collections::{BTreeMap, HashSet};
use std::fs::{self, File};
use std::io;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::thread;
use std::time::{Duration, SystemTime};

use serde::{Deserialize, Serialize};

use crate::publish::commit::Question;
use crate::publish::front;
use crate::publish::hashes::{Hashes, hash_file, hex, temporary, threads, write_whole};
use crate::publish::outside::Needs;
use crate::publish::planted;

/// Меняется вместе со смыслом записи: старые записи тогда не читаются.
pub const VERSION: u32 = 5;

/// Чем не пользовались столько дней, удаляется.
const KEPT: Duration = Duration::from_secs(14 * 24 * 3600);
/// Предел хранилища в мегабайтах, `SFAH_LIMITS=publish-disk-mb=N`.
const LIMIT_MB: u64 = 20 * 1024;
/// Сколько последних записей одной команды сравнивать.
pub const CANDIDATES: usize = 64;

#[derive(Serialize, Deserialize, Clone, Debug, PartialEq)]
pub struct Stored {
    /// Путь от папки результата, у восстановления — от корня рабочей копии.
    pub name: String,
    pub hash: String,
    pub mode: u32,
    /// Время файла, наносекунды.
    pub modified: i64,
}

/// Значение свойства, в котором дата или коммит: сборка вписывает его в программу, но на код оно не влияет.
#[derive(Serialize, Deserialize, Clone, Debug, PartialEq)]
pub struct Stamp {
    pub name: String,
    pub value: String,
}

#[derive(Serialize, Deserialize, Clone, Debug)]
pub struct Record {
    pub version: u32,
    pub root: PathBuf,
    /// Когда собрано, секунды от 1970 года.
    pub built: u64,
    /// Сколько секунд шла настоящая команда.
    pub took: f64,
    pub tree: String,
    pub packages: String,
    /// Входы, которых git не хранит, и их содержимое.
    pub ignored: BTreeMap<String, String>,
    /// Что сборка сама положила среди исходников, например библиотеку на C. В чистой копии этого нет, и готовому результату оно не мешает.
    pub products: BTreeMap<String, String>,
    pub outside: String,
    pub environment: BTreeMap<String, String>,
    pub needs: Needs,
    /// Коммит дошёл до результата или его могла прочитать программа. Тогда запись годится только для него.
    pub commit: Option<String>,
    pub commit_reason: String,
    /// Годится ли запись для нового коммита, если вписать в готовые файлы новые ответы git.
    pub is_renewable: bool,
    /// Вопросы к git, ответы на которые лежат в готовых файлах.
    pub questions: Vec<Question>,
    pub servers: String,
    pub stamps: Vec<Stamp>,
    /// Почему штамп нельзя вписать в готовые файлы. Пусто: можно.
    pub stamp_refusal: String,
    /// Файлы результата, в которых лежит штамп или коммит.
    pub stamped: Vec<String>,
    /// Ключи, которыми подписаны управляемые сборки среди них.
    pub keys: Vec<String>,
    /// Проекты, генераторы и анализаторы которых видят штамп или коммит, см. front.rs.
    pub front: Option<String>,
    /// Почему результат годится только в той рабочей копии, где собран. Пусто: в любой.
    pub bound: String,
    /// Проект берёт время сборки с часов.
    pub reads_clock: bool,
    pub files: Vec<Stored>,
    pub warnings: Vec<String>,
}

pub struct Store {
    pub folder: PathBuf,
}

impl Store {
    pub fn blob(&self, hash: &str) -> PathBuf {
        self.folder.join("files").join(&hash[..2]).join(hash)
    }

    fn records(&self, key: &str) -> PathBuf {
        self.folder.join("records").join(key)
    }

    /// Записи этой команды, сначала последние.
    pub fn find(&self, key: &str) -> Vec<(PathBuf, Record)> {
        let Ok(entries) = fs::read_dir(self.records(key)) else {
            return Vec::new();
        };
        let mut files: Vec<_> = entries
            .flatten()
            .map(|entry| entry.path())
            .filter(|path| path.extension().is_some_and(|name| name == "json"))
            .filter_map(|path| Some((fs::metadata(&path).ok()?.modified().ok()?, path)))
            .collect();
        files.sort_by(|left, right| right.cmp(left));
        files
            .into_iter()
            .take(CANDIDATES)
            .filter_map(|(_, path)| {
                let record: Record = serde_json::from_slice(&fs::read(&path).ok()?).ok()?;
                (record.version == VERSION).then_some((path, record))
            })
            .collect()
    }

    /// Забирает в хранилище готовую копию. Её хеш посчитан по ней самой, и больше её никто не видел.
    pub fn adopt(
        &self,
        copy: &Path,
        hash: &str,
    ) -> io::Result<(PathBuf, crate::publish::hashes::Stat)> {
        let blob = self.blob(hash);
        if blob.is_file() && hash_file(&blob).is_ok_and(|known| hex(&known) == hash) {
            let stat = crate::publish::hashes::Stat::of(&fs::metadata(&blob)?);
            return Ok((blob, stat));
        }
        fs::create_dir_all(blob.parent().unwrap())?;
        self.finish(copy, &blob)?;
        let stat = crate::publish::hashes::Stat::of(&fs::metadata(&blob)?);
        Ok((blob, stat))
    }

    /// Кладёт файл в хранилище. Его хеш уже посчитан, а содержимое в хранилище сверяется ещё раз по копии.
    pub fn put(
        &self,
        file: &Path,
        hash: &str,
    ) -> io::Result<(PathBuf, crate::publish::hashes::Stat)> {
        let blob = self.blob(hash);
        if blob.is_file() && hash_file(&blob).is_ok_and(|known| hex(&known) == hash) {
            let stat = crate::publish::hashes::Stat::of(&fs::metadata(&blob)?);
            return Ok((blob, stat));
        }
        fs::create_dir_all(blob.parent().unwrap())?;
        let copy = temporary(&blob);
        fs::copy(file, &copy)?;
        if hex(&hash_file(&copy)?) != hash {
            fs::remove_file(&copy)?;
            return Err(io::Error::other(format!(
                "{} changed while it was copied",
                file.display()
            )));
        }
        self.finish(&copy, &blob)?;
        let stat = crate::publish::hashes::Stat::of(&fs::metadata(&blob)?);
        Ok((blob, stat))
    }

    fn finish(&self, copy: &Path, blob: &Path) -> io::Result<()> {
        set_mode(copy, 0o600)?;
        // Клон на Mac сохраняет время исходного файла, а уборка судит по нему о возрасте.
        set_modified(copy, crate::publish::hashes::now())?;
        // После сбоя питания в файле под верным именем могли бы оказаться нули.
        File::open(copy)?.sync_all()?;
        fs::rename(copy, blob)
    }

    pub fn remember(
        &self,
        key: &str,
        record: &Record,
        listings: &[(&str, &str)],
    ) -> io::Result<()> {
        let name =
            &crate::publish::hashes::text_hash(serde_json::to_string(record)?.as_bytes())[..24];
        let path = self.records(key).join(format!("{name}.json"));
        for (kind, listing) in listings {
            write_whole(&path.with_extension(kind), listing.as_bytes())?;
        }
        write_whole(&path, serde_json::to_string(record)?.as_bytes())
    }

    /// Удаляет давно не нужное и лишнее сверх предела. Вызывается после записи нового, а не на быстром пути.
    pub fn clean(&self) -> io::Result<()> {
        let mut records = Vec::new();
        for key in fs::read_dir(self.folder.join("records"))?.flatten() {
            for entry in fs::read_dir(key.path())?.flatten() {
                let path = entry.path();
                if path.extension().is_some_and(|name| name == "json") {
                    let Some(record) = fs::read(&path)
                        .ok()
                        .and_then(|data| serde_json::from_slice::<Record>(&data).ok())
                    else {
                        remove_record(&path);
                        continue;
                    };
                    records.push((entry.metadata()?.modified()?, path, record));
                }
            }
        }
        records.sort_by_key(|(time, _, _)| std::cmp::Reverse(*time));
        let limit = crate::paths::limit("publish-disk-mb", LIMIT_MB) << 20;
        let mut size = 0;
        let (mut live, mut fronts) = (HashSet::new(), HashSet::new());
        let oldest = SystemTime::now() - KEPT;
        for (at, (time, path, record)) in records.iter().enumerate() {
            let fresh: Vec<_> = record
                .files
                .iter()
                .map(|file| file.hash.clone())
                .filter(|hash| !live.contains(hash))
                .collect();
            size += fresh
                .iter()
                .filter_map(|hash| fs::metadata(self.blob(hash)).ok())
                .map(|data| data.len())
                .sum::<u64>();
            if at > 0 && (*time < oldest || size > limit) {
                remove_record(path);
            } else {
                live.extend(fresh);
                fronts.extend(record.front.clone());
            }
        }
        // Файл моложе часа мог положить сосед, который ещё не дописал свою запись.
        let recent = SystemTime::now() - Duration::from_secs(3600);
        for folder in fs::read_dir(self.folder.join("files"))?.flatten() {
            for entry in fs::read_dir(folder.path())?.flatten() {
                if !live.contains(entry.file_name().to_string_lossy().as_ref())
                    && entry.metadata()?.modified()? < recent
                {
                    let _ = fs::remove_file(entry.path());
                }
            }
        }
        // Папка из tmp старше суток осталась от прерванной работы.
        let old = SystemTime::now() - Duration::from_secs(24 * 3600);
        for (name, before) in [(front::FOLDER, recent), ("tmp", old)] {
            let Ok(entries) = fs::read_dir(self.folder.join(name)) else {
                continue;
            };
            for entry in entries.flatten() {
                if !fronts.contains(entry.file_name().to_string_lossy().as_ref())
                    && entry.metadata()?.modified()? < before
                    && entry.path().is_dir()
                {
                    let _ = fs::remove_dir_all(entry.path());
                }
            }
        }
        Ok(())
    }

    /// Приводит файлы в папке к записанным. Верные не трогает. Возвращает, сколько пришлось положить заново.
    pub fn deliver(&self, files: &[(PathBuf, Stored)], hashes: &mut Hashes) -> io::Result<usize> {
        let targets: Vec<PathBuf> = files.iter().map(|(path, _)| path.clone()).collect();
        for path in &targets {
            // На месте файла могла оказаться папка: удалять её вслепую нельзя.
            if path.is_dir() {
                return Err(io::Error::other(format!(
                    "{} is a folder now",
                    path.display()
                )));
            }
        }
        let missing: Vec<&(PathBuf, Stored)> = files
            .iter()
            .zip(hashes.of(&targets)?)
            .filter(|((path, stored), found)| {
                fs::symlink_metadata(path).is_ok_and(|data| data.is_symlink())
                    || !found.is_some_and(|found| {
                        (hex(&found.hash) == stored.hash || planted("present"))
                            && (cfg!(windows) || found.stat.mode & 0o777 == stored.mode & 0o777)
                    })
            })
            .map(|(file, _)| file)
            .collect();
        if missing.is_empty() {
            return Ok(0);
        }
        let blobs: Vec<PathBuf> = missing
            .iter()
            .map(|(_, stored)| self.blob(&stored.hash))
            .collect();
        for (found, (_, stored)) in hashes.of(&blobs)?.iter().zip(&missing) {
            if !found.is_some_and(|found| hex(&found.hash) == stored.hash) && !planted("damaged") {
                return Err(io::Error::other(format!(
                    "the stored copy of {} is damaged",
                    stored.name
                )));
            }
        }
        for folder in missing
            .iter()
            .filter_map(|(path, _)| path.parent())
            .collect::<HashSet<_>>()
        {
            fs::create_dir_all(folder)?;
        }
        let next = AtomicUsize::new(0);
        thread::scope(|scope| {
            let workers: Vec<_> = (0..threads(missing.len() * 16))
                .map(|_| {
                    scope.spawn(|| {
                        while let Some((path, stored)) =
                            missing.get(next.fetch_add(1, Ordering::Relaxed))
                        {
                            place(&self.blob(&stored.hash), path, stored)?;
                        }
                        Ok::<_, io::Error>(())
                    })
                })
                .collect();
            workers
                .into_iter()
                .map(|worker| worker.join().unwrap())
                .collect::<io::Result<Vec<()>>>()
        })?;
        Ok(missing.len())
    }
}

/// Запущенная программа держит свой файл, поэтому новый встаёт на его место переименованием.
fn place(blob: &Path, path: &Path, stored: &Stored) -> io::Result<()> {
    let copy = temporary(path);
    let result = fs::copy(blob, &copy)
        .and_then(|_| set_mode(&copy, if planted("mode") { 0o644 } else { stored.mode }))
        .and_then(|()| set_modified(&copy, stored.modified))
        .and_then(|()| fs::rename(&copy, path));
    if result.is_err() {
        let _ = fs::remove_file(&copy);
    }
    result.map_err(|error| io::Error::new(error.kind(), format!("{}: {error}", path.display())))
}

fn remove_record(path: &Path) {
    let _ = fs::remove_file(path);
    for kind in ["tree", "packages", "outside"] {
        let _ = fs::remove_file(path.with_extension(kind));
    }
}

pub fn set_mode(path: &Path, mode: u32) -> io::Result<()> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fs::set_permissions(path, fs::Permissions::from_mode(mode & 0o777))
    }
    #[cfg(not(unix))]
    {
        let _ = (path, mode);
        Ok(())
    }
}

pub fn set_modified(path: &Path, modified: i64) -> io::Result<()> {
    let time = SystemTime::UNIX_EPOCH + Duration::from_nanos(modified.max(0) as u64);
    let file = File::options().write(true).open(path);
    match file {
        Ok(file) => file.set_modified(time),
        // Файл только для чтения: время ему ставится через чтение, владельцу это разрешено.
        Err(error) if error.kind() == io::ErrorKind::PermissionDenied => {
            File::open(path)?.set_modified(time)
        }
        Err(error) => Err(error),
    }
}
