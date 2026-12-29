//! Что build.rs и макросы прочли, никому не сказав. Сборку это не ломает: замеченное лишь становится частью ключа, по которому
//! результат берут в другой worktree и из хранилища, а результат, который ходил в сеть, туда не попадает совсем.
//! Мысль взята у Corgi (https://github.com/zed-industries/corgi): там незаявленный файл в песочнице просто не найдётся.
//!
//! Замечает engine/trace, подключённая через LD_PRELOAD. Она не видит прямых системных вызовов и обхода всего окружения (env::vars).
//! Без неё (macOS, SFAH_RUST_OFF=observe) всё решают только заявленные входы, как у cargo.
use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::process::Command;

use crate::record::{self, HERE};

/// Папка записей в папке единицы cargo.
const TRACE: &str = "sfah.trace";
/// Итог рядом с выводом build.rs.
pub const OBSERVED: &str = "sfah.observed";
const PRELOAD: &str = "LD_PRELOAD";

/// Эти переменные cargo ставит сам и сам же следит за ними.
const CARGO: [&str; 16] = [
    "OUT_DIR", "TARGET", "HOST", "NUM_JOBS", "OPT_LEVEL", "PROFILE", "DEBUG", "RUSTC", "RUSTDOC", "RUSTC_WRAPPER", "RUSTC_WORKSPACE_WRAPPER", "RUSTC_LINKER", "RUSTFLAGS", "LD_LIBRARY_PATH", "MAKEFLAGS", "MFLAGS",
];
/// От этих зависит только вид сообщений и место временных файлов, а в терминалах двух агентов они разные.
const LOOKS: [&str; 15] = [
    "TMPDIR", "PWD", "OLDPWD", "SHLVL", "_",
    "TERM", "COLUMNS", "LINES", "NO_COLOR", "CLICOLOR", "CLICOLOR_FORCE", "GCC_COLORS", "GCC_URLS", "TERM_URLS", "LS_COLORS"];

fn library() -> Option<PathBuf> {
    let path = std::env::current_exe().ok()?.with_file_name("libsfah_trace.so");
    (cfg!(target_os = "linux") && !crate::off("observe") && path.exists()).then_some(path)
}

pub fn is_on() -> bool {
    library().is_some()
}

fn preload(command: &mut Command, library: &Path) {
    let mut all = library.as_os_str().to_owned();
    if let Some(own) = std::env::var_os(PRELOAD).filter(|own| !own.is_empty() && *own != all) {
        all.push(" ");
        all.push(own);
    }
    command.env(PRELOAD, all);
}

/// Для cargo: слежка включится в каждом build.rs, который он запустит.
pub fn scripts(command: &mut Command) {
    // Пробел и двоеточие разделяют библиотеки, и путь с ними загрузчик не поймёт.
    if let Some(library) = library().filter(|path| !path.to_string_lossy().contains([' ', ':'])) {
        preload(command, &library);
        command.env("SFAH_TRACE_SCRIPTS", "1");
    }
}

/// Для rustc, который раскроет макросы крейта. unit — папка единицы cargo. false — слежки нет.
pub fn compiler(command: &mut Command, unit: &Path) -> bool {
    let folder = unit.join(TRACE);
    let _ = fs::remove_dir_all(&folder);
    let Some(library) = library().filter(|_| fs::create_dir_all(&folder).is_ok()) else { return false };
    preload(command, &library);
    command.env("SFAH_TRACE_DIR", folder);
    true
}

/// Где идёт сборка: от этого зависит, какие пути считать своими.
pub struct Scene<'a> {
    pub place: &'a str,
    /// Не считаются: свой target, набор инструментов, распакованные пакеты.
    known: Vec<PathBuf>,
}

impl<'a> Scene<'a> {
    pub fn new(place: &'a str) -> Scene<'a> {
        let home = std::env::var_os("CARGO_HOME").map(PathBuf::from).or_else(|| Some(PathBuf::from(std::env::var_os("HOME")?).join(".cargo")));
        let mut known = vec![Path::new(place).join("target")];
        known.extend(home.iter().flat_map(|home| ["registry", "git"].map(|name| home.join(name))));
        known.extend(std::env::var_os("SFAH_RUST_SYSROOT").map(PathBuf::from));
        known.extend(crate::own_folder());
        Scene { place, known }
    }

    fn is_known(&self, path: &Path) -> bool {
        self.known.iter().any(|folder| path.starts_with(folder))
    }
}

#[derive(Default)]
struct Trace {
    read: BTreeSet<String>,
    listed: BTreeSet<String>,
    asked: BTreeSet<String>,
    own: BTreeSet<String>,
    never: BTreeSet<String>,
    any: bool,
}

/// Записи нескольких запусков складываются: лишний вход стоит лишней работы, но не ошибки.
fn read(folder: &Path) -> io::Result<Trace> {
    let mut trace = Trace::default();
    for entry in fs::read_dir(folder)? {
        trace.any = true;
        for line in fs::read(entry?.path())?.split(|byte| *byte == 0).filter(|line| line.len() > 1) {
            let text = String::from_utf8_lossy(&line[1..]).into_owned();
            match line[0] {
                b'r' | b's' | b'x' => _ = trace.read.insert(text),
                b'd' => _ = trace.listed.insert(text),
                b'e' => _ = trace.asked.insert(text),
                // Что процесс сам записал или удалил, то не вход.
                b'w' | b'u' => _ = trace.own.insert(text),
                b'n' => _ = trace.never.insert("network".into()),
                b'!' => _ = trace.never.insert(format!("untraceable program {text}")),
                _ => {}
            }
        }
    }
    Ok(trace)
}

/// Строки «вид, табуляция, имя, табуляция, состояние». environment — значения, которые видел процесс.
fn describe(trace: &Trace, scene: &Scene, skip: &dyn Fn(&str) -> bool, environment: &dyn Fn(&str) -> Option<String>) -> Vec<String> {
    let mut lines: BTreeMap<String, String> = BTreeMap::new();
    for (kind, paths) in [("file", &trace.read), ("list", &trace.listed)] {
        for path in paths.iter().filter(|path| !trace.own.contains(*path) && !scene.is_known(Path::new(path)) && !skip(path)) {
            let name = record::here(path, scene.place);
            // Ветка, коммит и настройки git у каждого worktree свои, даже если путь к ним общий.
            if Path::new(path).components().any(|part| part.as_os_str() == ".git") {
                lines.insert("git\t.git".into(), "here".into());
                continue;
            }
            lines.insert(format!("{kind}\t{name}"), state(kind, &name, scene.place));
        }
    }
    for name in trace.asked.iter().filter(|name| !CARGO.contains(&name.as_str()) && !LOOKS.contains(&name.as_str()) && !["CARGO", "DEP_", "SFAH_", "LD_PRELOAD"].iter().any(|start| name.starts_with(start))) {
        lines.insert(format!("variable\t{name}"), value(environment(name), scene.place));
    }
    lines.extend(trace.never.iter().map(|reason| (format!("never\t{}", reason.replace(['\t', '\n'], " ")), "never".into())));
    // Имя с табуляцией или переводом строки не записать, и о нём остаётся сказать, что оно не сверяется.
    lines.into_iter().map(|(name, state)| if name.matches('\t').count() == 1 && !name.contains('\n') { format!("{name}\t{state}") } else { "never\todd name\tnever".into() }).collect()
}

fn value(value: Option<String>, place: &str) -> String {
    value.map_or("unset".into(), |value| format!("={}", record::hash(record::here(&value, place).as_bytes())))
}

/// Содержимое своего файла; время и размер чужого, а их у системных заголовков тысячи.
fn state(kind: &str, name: &str, place: &str) -> String {
    let path = record::there(name, place);
    let Ok(data) = fs::metadata(&path) else { return "missing".into() };
    if kind == "list" {
        let mut names: Vec<String> = fs::read_dir(&path).into_iter().flatten().flatten().map(|entry| entry.file_name().to_string_lossy().into_owned()).filter(|name| name != "target" && name != ".git").collect();
        names.sort();
        return record::hash(names.join("\n").as_bytes());
    }
    if data.is_dir() {
        "folder".into()
    } else if name.starts_with(HERE) {
        record::hash_file(&path).unwrap_or_else(|_| "unreadable".into())
    } else {
        record::stamp(&path).unwrap_or_else(|| "unreadable".into())
    }
}

/// Причина, по которой замеченное здесь не то же самое. elsewhere — результат из другой папки.
pub fn differs<'a>(lines: impl IntoIterator<Item = &'a str>, place: &str, elsewhere: bool) -> Option<String> {
    lines.into_iter().find_map(|line| {
        let fields: Vec<&str> = line.split('\t').collect();
        let [kind, name, was] = fields[..] else { return Some("запись повреждена".into()) };
        let same = match kind {
            "never" => false,
            "git" => !elsewhere,
            "variable" => value(std::env::var(name).ok(), place) == was,
            _ => state(kind, name, place) == was,
        };
        (!same).then(|| format!("{kind} {}", name.replace(HERE, "$ROOT")))
    })
}

/// После сборки: итог по последнему запуску build.rs, если он ещё не подведён.
pub fn finish_script(unit: &Path, scene: &Scene) -> io::Result<()> {
    let time = |path: PathBuf| fs::metadata(path).and_then(|data| data.modified());
    let Ok(ran) = time(unit.join("run/invoked.timestamp")) else { return Ok(()) };
    if !is_on() || time(unit.join(OBSERVED)).is_ok_and(|done| done > ran) {
        return Ok(());
    }
    let folder = unit.join(TRACE);
    let lines = match read(&folder) {
        Ok(trace) if trace.any => describe(&trace, scene, &|_| false, &|name| std::env::var(name).ok()),
        // build.rs шёл без слежки. Что он прочёл, неизвестно.
        _ => vec!["never\tnot observed\tnever".into()],
    };
    // Прочитанное изменилось уже после запуска: записалось бы не то, что видел build.rs.
    let late = lines.iter().filter_map(|line| line.split('\t').nth(1)).any(|name| name.starts_with(HERE) && fs::metadata(record::there(name, scene.place)).is_ok_and(|data| data.is_file() && data.modified().is_ok_and(|time| time >= ran)));
    let text = if late { "never\tchanged while it ran\tnever\n".to_string() } else { lines.iter().map(|line| format!("{line}\n")).collect() };
    record::write_new(&unit.join(OBSERVED), text.as_bytes())?;
    fs::remove_dir_all(folder).or_else(|error| if error.kind() == io::ErrorKind::NotFound { Ok(()) } else { Err(error) })
}

/// Верен ли вывод build.rs из unit здесь. None — верен.
pub fn script_differs(unit: &Path, place: &str, elsewhere: bool) -> Option<String> {
    if !is_on() {
        return None;
    }
    match fs::read_to_string(unit.join(OBSERVED)) {
        Ok(text) => differs(text.lines(), place, elsewhere),
        Err(_) => Some("нет записи".into()),
    }
}

/// После rustc: что прочли макросы кроме названного компилятору. Err — результат не для повторного использования.
pub fn finish_compiler(unit: &Path, place: &str, declared: &dyn Fn(&str) -> bool) -> Result<Vec<String>, String> {
    let folder = unit.join(TRACE);
    let trace = read(&folder).map_err(|error| error.to_string())?;
    let _ = fs::remove_dir_all(folder);
    if !trace.any {
        return Err("слежка не подключилась".into());
    }
    if let Some(reason) = trace.never.first() {
        return Err(format!("макрос: {reason}"));
    }
    Ok(describe(&trace, &Scene::new(place), declared, &|name| std::env::var(name).ok()))
}
