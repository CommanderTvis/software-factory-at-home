//! Предел размера хранилища. Сначала уходит то, что осталось от удалённых worktree, затем то, чем дольше всех не пользовались.
//! Удаление ничего не ломает: чего в хранилище нет, то компилируется.
//!
//! Файлы хранилища — жёсткие ссылки: один и тот же лежит в результате крейта, в копии target и в самом target. Поэтому каждый считается
//! один раз, а место освобождается, когда из хранилища ушла последняя ссылка на него.
use std::collections::HashMap;
use std::fs::{self, File};
use std::io;
use std::os::fd::AsRawFd;
use std::os::unix::fs::MetadataExt;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime};

use crate::seed::{ORIGIN, Origin};
use crate::{log, store};

const GIB: u64 = 1 << 30;
/// Предел в гигабайтах. 0 — без предела.
const VARIABLE: &str = "SFAH_RUST_STORE_LIMIT";
/// Без SFAH_RUST_STORE_LIMIT: столько, но не больше пятой части диска.
const USUAL: u64 = 50 * GIB;
/// Обход хранилища стоит секунду на большом проекте, поэтому сам он идёт не чаще.
const PAUSE: Duration = Duration::from_secs(3600);
/// Брошенная заготовка: её процесс давно оборван.
const ABANDONED: Duration = Duration::from_secs(24 * 3600);

/// То, что удаляется целиком: результат крейта или копия target.
struct Entry {
    path: PathBuf,
    used: SystemTime,
    files: Vec<(u64, u64)>,
    snapshot: bool,
}

#[derive(Default)]
pub struct Outcome {
    pub before: u64,
    pub after: u64,
    pub removed: usize,
}

/// После сборки, не чаще раза в час и не больше одного процесса сразу.
pub fn now_and_then() {
    let Some(root) = store::root() else { return };
    let mark = root.join("cleaned");
    if fs::metadata(&mark).and_then(|data| data.modified()).is_ok_and(|time| time.elapsed().is_ok_and(|passed| passed < PAUSE)) {
        return;
    }
    match clean(&root) {
        Ok(Some(done)) => log(format_args!("хранилище\tбыло {} МБ, стало {} МБ, удалено {}", done.before >> 20, done.after >> 20, done.removed)),
        Ok(None) => {}
        Err(error) => log(format_args!("хранилище\tне почищено: {error}")),
    }
}

/// None — хранилища нет или его уже чистит другой процесс.
pub fn clean(root: &Path) -> io::Result<Option<Outcome>> {
    if !root.is_dir() {
        return Ok(None);
    }
    let guard = File::create(root.join("cleaning"))?;
    // SAFETY: дескриптор открыт, пока жив guard.
    if unsafe { libc::flock(guard.as_raw_fd(), libc::LOCK_EX | libc::LOCK_NB) } != 0 {
        return Ok(None);
    }
    let limit = limit(root)?;
    let mut done = Outcome::default();
    leftovers(root);
    let mut entries = entries(root)?;
    let mut links: HashMap<(u64, u64), (usize, u64)> = HashMap::new();
    for entry in &mut entries {
        for (file, size) in measure(&entry.path) {
            links.entry(file).or_insert((0, size)).0 += 1;
            entry.files.push(file);
        }
    }
    let mut size: u64 = links.values().map(|(_, size)| size).sum();
    done.before = size;
    let mut drop = |entry: &Entry, size: &mut u64| {
        if !remove(entry) {
            return;
        }
        done.removed += 1;
        for file in &entry.files {
            if let Some((count, bytes)) = links.get_mut(file) {
                *count -= 1;
                if *count == 0 {
                    *size -= *bytes;
                }
            }
        }
    };
    let gone = orphans(&entries);
    let (gone, mut rest): (Vec<_>, Vec<_>) = entries.into_iter().partition(|entry| gone.contains(&entry.path));
    for entry in &gone {
        drop(entry, &mut size);
    }
    // Чтобы следующая же сборка не упёрлась в предел снова, место освобождается с запасом.
    if limit > 0 && size > limit {
        rest.sort_by_key(|entry| entry.used);
        for entry in &rest {
            if size <= limit / 10 * 8 {
                break;
            }
            drop(entry, &mut size);
        }
    }
    done.after = size;
    File::create(root.join("cleaned"))?.set_modified(SystemTime::now())?;
    Ok(Some(done))
}

fn limit(root: &Path) -> io::Result<u64> {
    if let Ok(text) = std::env::var(VARIABLE) {
        return match text.trim().parse::<f64>() {
            Ok(number) if number >= 0.0 && number.is_finite() => Ok((number * GIB as f64) as u64),
            // Опечатка не должна стереть хранилище.
            _ => Err(io::Error::other(format!("{VARIABLE}={text}: нужно число гигабайт"))),
        };
    }
    let path = std::ffi::CString::new(root.as_os_str().as_encoded_bytes())?;
    // SAFETY: структура заполняется вызовом, путь оканчивается нулём.
    let mut disk: libc::statvfs = unsafe { std::mem::zeroed() };
    if unsafe { libc::statvfs(path.as_ptr(), &mut disk) } != 0 {
        return Ok(USUAL);
    }
    // Ширина полей у систем разная.
    #[allow(clippy::unnecessary_cast)]
    let whole = disk.f_blocks as u64 * disk.f_frsize as u64;
    Ok(USUAL.min(whole / 5))
}

fn entries(root: &Path) -> io::Result<Vec<Entry>> {
    let mut found = Vec::new();
    for package in folders(&root.join("units")) {
        for unit in folders(&package) {
            for path in folders(&unit).into_iter().filter(|path| !hidden(path)) {
                // Время папки ставит store::keep и каждое повторное использование.
                let used = fs::metadata(&path)?.modified()?;
                found.push(Entry { path, used, files: Vec::new(), snapshot: false });
            }
        }
    }
    for path in folders(&root.join("targets")).into_iter().filter(|path| !hidden(path)) {
        // Origin переписывается после каждой удачной сборки. Копии без него ещё нет или она оборвана.
        let used = fs::metadata(path.join(ORIGIN)).or_else(|_| fs::metadata(&path)).and_then(|data| data.modified())?;
        found.push(Entry { path, used, files: Vec::new(), snapshot: true });
    }
    Ok(found)
}

/// Копии target, чьего worktree больше нет. Последняя у репозитория остаётся, если живых копий у него нет: с неё начнёт новый worktree.
/// Когда нет и самого репозитория, не нужна ни одна.
fn orphans(entries: &[Entry]) -> Vec<PathBuf> {
    let mut repositories: HashMap<PathBuf, Vec<(&Entry, bool)>> = HashMap::new();
    for entry in entries.iter().filter(|entry| entry.snapshot) {
        // Копии проектов без git судятся только по давности.
        if let Some(origin) = Origin::load(&entry.path) {
            repositories.entry(origin.common).or_default().push((entry, origin.root.join("Cargo.toml").exists()));
        }
    }
    let mut gone = Vec::new();
    for (common, mut copies) in repositories {
        copies.sort_by_key(|(entry, _)| std::cmp::Reverse(entry.used));
        let mut spare = common.exists() && !copies.iter().any(|(_, alive)| *alive);
        for (entry, alive) in copies {
            if !alive && !std::mem::take(&mut spare) {
                gone.push(entry.path.clone());
            }
        }
    }
    gone
}

/// Папка сначала уходит под другое имя: кто читал её по именам, получит отказ, а не половину файлов.
fn remove(entry: &Entry) -> bool {
    let _guard = if entry.snapshot {
        // Копию, которую сейчас пишут или читают, трогать нельзя.
        let Ok(file) = File::create(entry.path.join("lock")) else { return false };
        // SAFETY: дескриптор открыт, пока жив file.
        if unsafe { libc::flock(file.as_raw_fd(), libc::LOCK_EX | libc::LOCK_NB) } != 0 {
            return false;
        }
        Some(file)
    } else {
        None
    };
    let name = entry.path.file_name().unwrap_or_default().to_string_lossy().into_owned();
    let away = entry.path.with_file_name(format!(".gone-{name}"));
    let _ = fs::remove_dir_all(&away);
    if fs::rename(&entry.path, &away).is_err() {
        return false;
    }
    let _ = fs::remove_dir_all(&away);
    // Пустые папки крейта и пакета.
    if let Some(unit) = entry.path.parent().filter(|_| !entry.snapshot)
        && fs::remove_dir(unit).is_ok()
        && let Some(package) = unit.parent()
    {
        let _ = fs::remove_dir(package);
    }
    true
}

/// Заготовки и недоудалённое от оборванных процессов.
fn leftovers(root: &Path) {
    let units = folders(&root.join("units")).iter().flat_map(|package| folders(package)).collect::<Vec<_>>();
    let places = units.iter().map(PathBuf::as_path).chain([root.join("targets")].iter().map(PathBuf::as_path)).flat_map(folders).collect::<Vec<_>>();
    for path in places.iter().filter(|path| hidden(path)) {
        if fs::metadata(path).and_then(|data| data.modified()).is_ok_and(|time| time.elapsed().is_ok_and(|passed| passed > ABANDONED)) {
            let _ = fs::remove_dir_all(path);
        }
    }
}

fn hidden(path: &Path) -> bool {
    path.file_name().is_some_and(|name| name.to_string_lossy().starts_with('.'))
}

/// Нет папки — нет и содержимого: её мог только что удалить сосед.
fn folders(path: &Path) -> Vec<PathBuf> {
    fs::read_dir(path).into_iter().flatten().flatten().filter(|entry| entry.file_type().is_ok_and(|kind| kind.is_dir())).map(|entry| entry.path()).collect()
}

/// Номер каждого файла и место, которое он занимает.
fn measure(folder: &Path) -> Vec<((u64, u64), u64)> {
    let (mut found, mut rest) = (Vec::new(), vec![folder.to_path_buf()]);
    while let Some(next) = rest.pop() {
        for entry in fs::read_dir(&next).into_iter().flatten().flatten() {
            let Ok(data) = entry.metadata() else { continue };
            if data.is_dir() {
                rest.push(entry.path());
            } else {
                found.push(((data.dev(), data.ino()), data.blocks() * 512));
            }
        }
    }
    found
}

#[cfg(test)]
mod tests {
    use super::*;

    struct Store(PathBuf);

    impl Store {
        fn new(name: &str) -> Store {
            let root = std::env::temp_dir().join(format!("sfah-limit-{name}-{}", std::process::id()));
            let _ = fs::remove_dir_all(&root);
            fs::create_dir_all(root.join("projects/repo/.git")).unwrap();
            Store(root)
        }

        fn aged(&self, path: &Path, hours: u64) {
            File::open(path).unwrap().set_modified(SystemTime::now() - Duration::from_secs(hours * 3600)).unwrap();
        }

        fn unit(&self, name: &str, hours: u64) -> PathBuf {
            let path = self.0.join("store/units/pack").join(name).join("result");
            fs::create_dir_all(path.join("out")).unwrap();
            fs::write(path.join("out/lib.rlib"), vec![7; 1 << 20]).unwrap();
            self.aged(&path, hours);
            path
        }

        fn snapshot(&self, name: &str, alive: bool, hours: u64) -> PathBuf {
            let (path, project) = (self.0.join("store/targets").join(name), self.0.join("projects").join(name));
            fs::create_dir_all(&path).unwrap();
            if alive {
                fs::create_dir_all(&project).unwrap();
                fs::write(project.join("Cargo.toml"), "").unwrap();
            }
            Origin { root: project.clone(), top: project, common: self.0.join("projects/repo/.git") }.save(&path).unwrap();
            self.aged(&path.join(ORIGIN), hours);
            path
        }

        fn clean(&self) -> Outcome {
            clean(&self.0.join("store")).unwrap().unwrap()
        }
    }

    impl Drop for Store {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    #[test]
    fn removes_what_deleted_worktrees_left() {
        let store = Store::new("orphans");
        let (alive, gone) = (store.snapshot("alive", true, 9), store.snapshot("gone", false, 1));
        assert_eq!(store.clean().removed, 1);
        assert!(alive.exists() && !gone.exists());
    }

    #[test]
    fn keeps_the_last_copy_of_a_repository() {
        let store = Store::new("last");
        let (old, new) = (store.snapshot("old", false, 9), store.snapshot("new", false, 1));
        store.clean();
        assert!(!old.exists() && new.exists());
        fs::remove_dir_all(store.0.join("projects/repo")).unwrap();
        store.clean();
        assert!(!new.exists());
    }

    #[test]
    fn frees_the_oldest_first_and_counts_links_once() {
        let store = Store::new("oldest");
        let (old, middle, new) = (store.unit("a", 3), store.unit("b", 2), store.unit("c", 1));
        // Тот же файл, что у старого: удаление старого места не освободит.
        fs::remove_file(new.join("out/lib.rlib")).unwrap();
        fs::hard_link(old.join("out/lib.rlib"), new.join("out/lib.rlib")).unwrap();
        store.aged(&new, 1);
        // SAFETY: остальные тесты этой переменной не ждут: у них меньше любого предела.
        unsafe { std::env::set_var(VARIABLE, format!("{}", 1.5 / 1024.0)) };
        let done = store.clean();
        unsafe { std::env::remove_var(VARIABLE) };
        assert_eq!((done.before >> 20, done.after >> 20, done.removed), (2, 1, 2));
        assert!(!old.exists() && !middle.exists() && new.exists());
    }

    #[test]
    fn leaves_a_copy_in_use() {
        let store = Store::new("used");
        let (_alive, gone) = (store.snapshot("alive", true, 1), store.snapshot("gone", false, 1));
        let reader = File::create(gone.join("lock")).unwrap();
        assert_eq!(unsafe { libc::flock(reader.as_raw_fd(), libc::LOCK_SH) }, 0);
        assert_eq!(store.clean().removed, 0);
        assert!(gone.exists());
    }
}
