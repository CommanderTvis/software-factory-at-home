//! Хранилище вне target: прошлые результаты каждого крейта workspace и копия target каждого worktree. Благодаря ему удалённый target
//! и возврат к прежней ветке не означают сборку с нуля. Решает не хранилище, а запись: файлы отсюда берутся, только если она подошла.
use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::time::SystemTime;

use crate::record::{self, Record};
use crate::seed::{SHARED, duplicate};

/// Сколько прошлых результатов одного крейта хранится.
const KEPT: usize = 4;

/// Место задаёт SFAH_RUST_STORE. Лучше на том же диске, что и проекты: тогда большие файлы не копируются, а ссылаются.
pub fn root() -> Option<PathBuf> {
    if crate::off("store") {
        return None;
    }
    let set = |name: &str| std::env::var_os(name).map(PathBuf::from).filter(|path| path.is_absolute());
    set("SFAH_RUST_STORE").or_else(|| Some(set("XDG_CACHE_HOME").or_else(|| Some(set("HOME")?.join(".cache")))?.join("sfah-rust-store")))
}

/// Папка крейта в хранилище. out — <target>/debug/build/<пакет>/<хеш>/out; в хеше cargo учёл версию rustc, профиль и возможности.
fn unit(out: &Path) -> Option<PathBuf> {
    let unit = out.parent()?;
    Some(root()?.join("units").join(unit.parent()?.file_name()?).join(unit.file_name()?))
}

/// Прошлые результаты, новые первыми.
pub fn kept(out: &Path) -> Vec<PathBuf> {
    let Some(entries) = unit(out).and_then(|unit| fs::read_dir(unit).ok()) else { return Vec::new() };
    let mut found: Vec<(SystemTime, PathBuf)> = entries
        .flatten()
        .filter(|entry| !entry.file_name().to_string_lossy().starts_with('.'))
        .filter_map(|entry| Some((entry.metadata().ok()?.modified().ok()?, entry.path())))
        .collect();
    found.sort();
    found.into_iter().rev().map(|(_, path)| path).collect()
}

/// Сохраняет готовый результат. На программы — сотни мегабайт после каждой правки — ведёт ссылка. Если программу в target изменят на
/// месте, например strip, её время разойдётся с записанным и результат не возьмут. Обратно она только копируется, поэтому сборка в одном
/// worktree не меняет программ в другом.
pub fn keep(out: &Path) -> io::Result<()> {
    let Some(unit) = unit(out) else { return Ok(()) };
    let text = fs::read(Record::path(out))?;
    let ready = unit.join(record::hash(&text));
    if ready.exists() {
        return fs::File::open(&ready)?.set_modified(SystemTime::now());
    }
    let part = unit.join(format!(".{}", std::process::id()));
    let _ = fs::remove_dir_all(&part);
    fs::create_dir_all(part.join("out"))?;
    let result = (|| {
        for (name, ..) in record::outputs(out).ok_or(io::Error::other("файлы изменились"))? {
            let (from, to) = (out.join(&name), part.join("out").join(&name));
            // В rmeta rustc обновляет время, dep-info драйвер переписывает.
            let own = Path::new(&name).extension().is_some_and(|kind| kind == "rmeta" || kind == "d");
            if own || fs::hard_link(&from, &to).is_err() {
                duplicate(&from, &to)?;
            }
        }
        for name in [Record::path(out), record::list(out)] {
            duplicate(&name, &part.join(name.file_name().unwrap()))?;
        }
        fs::rename(&part, &ready)
    })();
    if result.is_err() {
        let _ = fs::remove_dir_all(&part);
    }
    for old in kept(out).into_iter().skip(KEPT) {
        let _ = fs::remove_dir_all(old);
    }
    result
}

/// Ссылка для файлов, в которые никто не пишет, иначе копия. Время файла сохраняется.
pub fn place(from: &Path, to: &Path) -> io::Result<()> {
    let shared = from.extension().is_some_and(|kind| kind == SHARED);
    if shared && fs::hard_link(from, to).is_ok() { Ok(()) } else { duplicate(from, to) }
}

/// Программе в target дали новое время, а с ним и сохранённой: файл у них один. kept — её папка в хранилище.
pub fn restamp(kept: &Path, out: &Path) -> io::Result<()> {
    use std::os::unix::fs::MetadataExt;
    let mut text = String::new();
    for (name, was, hash) in record::read_list(kept) {
        let (here, there) = (fs::metadata(out.join(&name))?, fs::metadata(kept.join(&name))?);
        let now = if (here.dev(), here.ino()) == (there.dev(), there.ino()) { record::stamp(&kept.join(&name)).unwrap_or(was) } else { was };
        text += &format!("{name}\t{now}\t{hash}\n");
    }
    record::write_new(&record::list(kept), text.as_bytes())
}

/// Сохранённый результат, который сейчас лежит в out.
pub fn current(out: &Path) -> Option<PathBuf> {
    Some(unit(out)?.join(record::hash(&fs::read(Record::path(out)).ok()?)).join("out"))
}

/// Копии target всех worktree.
pub fn snapshots() -> Option<PathBuf> {
    Some(root()?.join("targets"))
}

/// Копия target этого worktree: внешние крейты, build.rs, состояние компилятора и результаты своих крейтов.
pub fn snapshot(root: &Path) -> Option<PathBuf> {
    Some(snapshots()?.join(&record::hash(root.to_str()?.as_bytes())[..16]))
}
