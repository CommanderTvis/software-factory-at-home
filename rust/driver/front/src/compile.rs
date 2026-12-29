//! Роль RUSTC_WORKSPACE_WRAPPER: один вызов rustc для крейта workspace. Либо прошлый ответ ещё верен и rustc не запускается, либо
//! работает обычный rustc, чьё инкрементальное состояние годится и в другой папке.
use std::fs;
use std::io::{BufRead, BufReader, Write};
use std::os::unix::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode, Stdio};
use std::time::SystemTime;

use crate::record::{self, Record};
use crate::seed::{NIGHTLY, SHARED};
use crate::{log, observe, store};

/// Папка запуска не попадает ни в результат, ни в инкрементальное состояние. Флаг нестабильный; RUSTC_BOOTSTRAP в таком виде
/// разрешает только его, а #![feature] остаётся запрещён, как у стабильного компилятора.
const REMAP: &str = "-Zremap-cwd-prefix=.";
const ALLOW: &str = "-allow-unstable-compiler-flags=remap-cwd-prefix";
/// Только для замера: другой генератор кода для крейтов workspace — путь к нему или имя.
const BACKEND: &str = "SFAH_RUST_BACKEND";
/// Вместо имени генератора: проверить крейты до конца, но кода не делать и ничего не компоновать. Меньше не сможет никакой генератор.
const NONE: &str = "none";
/// Только для замера: время проходов rustc в журнал.
const PASSES: &str = "SFAH_RUST_PASSES";
/// Код выхода rustc после внутренней ошибки компилятора.
const ICE: i32 = 101;
/// Сообщение компилятора о себе: сам сбой и испорченное инкрементальное состояние.
fn about_itself(line: &str) -> bool {
    line.contains(r#""level":"error: internal compiler error""#) || line.contains(r#""message":"internal compiler error"#)
}

struct Call<'a> {
    rustc: &'a str,
    args: &'a [String],
    name: String,
    /// Папка, из которой запущен rustc. Для крейтов workspace это его корень.
    place: String,
    out: PathBuf,
    /// Имя файлов крейта: имя и -C extra-filename.
    stem: String,
    incremental: Option<PathBuf>,
    /// cargo check: нужны только метаданные, генерации кода нет.
    check: bool,
    /// Программа или тест, а не библиотека.
    program: bool,
    /// Вызов зовёт компоновщик, и тот читает готовый код зависимостей, а не только их метаданные.
    links: bool,
    /// rustc с хешем интерфейса, если он есть и подходит к этой версии.
    fine: Option<PathBuf>,
}

fn value<'a>(args: &'a [String], name: &str) -> Option<&'a str> {
    args.iter().enumerate().find_map(|(i, arg)| {
        if arg == name { args.get(i + 1).map(String::as_str) } else { arg.strip_prefix(name)?.strip_prefix('=') }
    })
}

/// Значение -C имя=значение.
fn codegen<'a>(args: &'a [String], name: &str) -> Option<&'a str> {
    args.iter().enumerate().find_map(|(i, arg)| {
        let option = if arg == "-C" { args.get(i + 1)? } else { arg.strip_prefix("-C")? };
        option.strip_prefix(name)?.strip_prefix('=')
    })
}

impl<'a> Call<'a> {
    /// None — вызов не похож на сборку крейта: такой уходит rustc как есть.
    fn parse(rustc: &'a str, args: &'a [String]) -> Option<Call<'a>> {
        if std::env::var_os("RUSTC_BOOTSTRAP").is_some() || args.iter().any(|arg| arg == "-vV" || arg.starts_with('@') || arg == "-") {
            return None;
        }
        let name = value(args, "--crate-name")?.to_string();
        let place = std::env::current_dir().ok()?.to_str()?.to_string();
        let emit = value(args, "--emit")?;
        let check = !emit.split(',').any(|kind| kind == "link") && emit.contains("metadata") && emit.contains("dep-info");
        let kinds = args.iter().enumerate().filter_map(|(i, arg)| if arg == "--crate-type" { args.get(i + 1).map(String::as_str) } else { arg.strip_prefix("--crate-type=") });
        // Интерфейс крейта с макросами никому не нужен: его зависимые запускают готовую библиотеку. А rustc на его хеше падает,
        // если в описании макроса встретился чужой макрос, как в #[doc = concat!(…)].
        let provider = value(args, "--crate-type") == Some("proc-macro");
        let program = value(args, "--crate-type") == Some("bin") || args.iter().any(|arg| arg == "--test");
        Some(Call {
            links: !check && (program || kinds.flat_map(|kinds| kinds.split(',')).any(|kind| !["lib", "rlib"].contains(&kind))),
            rustc,
            args,
            stem: format!("{name}{}", codegen(args, "extra-filename").unwrap_or("")),
            program,
            name,
            out: Path::new(&place).join(value(args, "--out-dir")?),
            incremental: codegen(args, "incremental").map(PathBuf::from),
            fine: std::env::var_os("SFAH_RUST_DRIVER").filter(|_| check && !provider).map(PathBuf::from),
            place,
            check,
        })
    }

    fn inputs(&self) -> Record {
        // Ширина терминала и вид сообщений ничего не меняют в ответе без сообщений, а другой не повторяется.
        let arguments: Vec<String> = self.args.iter().filter(|arg| !arg.starts_with("--diagnostic-width")).map(|arg| record::here(arg, &self.place)).collect();
        let mut environment: Vec<String> = std::env::vars()
            .filter(|(name, _)| {
                ["CARGO_PKG_", "CARGO_MANIFEST_", "CARGO_BIN_", "CARGO_CFG_"].iter().any(|start| name.starts_with(start))
                    || ["CARGO_CRATE_NAME", "OUT_DIR", "RUSTFLAGS", "RUSTC_LOG", "SOURCE_DATE_EPOCH", "LIBRARY_PATH", "COMPILER_PATH", "LD_RUN_PATH"].contains(&name.as_str())
            })
            .map(|(name, value)| format!("{name}={}", record::here(&value, &self.place)))
            .collect();
        environment.sort();
        // Переменные, которые задал build.rs: процедурный макрос мог прочесть их, не сказав компилятору. Прочее из его вывода
        // cargo передаёт параметрами rustc.
        if let Some(out) = std::env::var_os("OUT_DIR") {
            let printed = Path::new(&out).with_file_name("run").join("stdout");
            let printed = fs::read_to_string(printed).unwrap_or_default();
            environment.extend(printed.lines().filter(|line| line.contains("rustc-env")).map(|line| record::here(line, &self.place)));
        }
        Record {
            compiler: identity(self.fine.as_deref()),
            arguments: record::hash(arguments.join("\0").as_bytes()),
            environment: record::hash(environment.join("\0").as_bytes()),
            place: self.place.clone(),
            package: self.package().unwrap_or_default(),
            manifest: std::env::var("CARGO_MANIFEST_DIR").map(|folder| record::here(&folder, &self.place)).unwrap_or_default(),
            macros: self.macros(),
            width: value(self.args, "--diagnostic-width").unwrap_or_default().into(),
            crates: if self.fine.is_none() { self.loaded().unwrap_or_else(|| vec![("не прочитано".into(), format!("{:?}", SystemTime::now()), String::new())]) } else { Vec::new() },
            ..Record::default()
        }
    }

    /// Всё, что rustc и компоновщик могли бы прочесть кроме исходников: зависимости, их папки, библиотеки build.rs, файлы из параметров.
    /// Для компиляции без нашего rustc: она сама не говорит, что загрузила.
    fn loaded(&self) -> Option<Vec<(String, String, String)>> {
        let mut found = std::collections::BTreeMap::new();
        let mut add = |file: &Path, identity: String| found.insert(record::here(file.to_str().unwrap_or_default(), &self.place), identity);
        for (i, arg) in self.args.iter().enumerate() {
            let next = || self.args.get(i + 1).map(String::as_str);
            if let Some(folder) = if arg == "-L" { next() } else { arg.strip_prefix("-L") } {
                let (kind, folder) = folder.split_once('=').unwrap_or(("all", folder));
                let folder = Path::new(&self.place).join(folder);
                let Ok(entries) = fs::read_dir(&folder) else { continue };
                let files: Vec<PathBuf> = entries.map(|entry| Some(entry.ok()?.path())).collect::<Option<_>>()?;
                for file in files.iter().filter(|file| file.is_file()) {
                    let end = file.extension().unwrap_or_default();
                    // Крейт из библиотек начинает, когда у зависимости готовы метаданные, а код ещё нет, и потому его не читает.
                    let read = match end.to_str() {
                        Some("rlib") => self.links || !files.contains(&file.with_extension("rmeta")),
                        Some("rmeta") => true,
                        Some("d") => false,
                        _ => kind != "dependency" || end == std::env::consts::DLL_EXTENSION,
                    };
                    if read {
                        add(file, record::content(file)?);
                    }
                }
            } else if let Some(path) = if arg == "--extern" { next() } else { arg.strip_prefix("--extern=") }.and_then(|value| Some(value.split_once('=')?.1)) {
                let file = Path::new(&self.place).join(path);
                add(&file, record::content(&file)?);
            } else if !arg.ends_with(".rs") {
                // Сценарий компоновщика, профиль и подобное. rustc и cargo об изменениях в них молчат.
                for piece in arg.split(['=', ',']).filter(|piece| piece.contains(['/', '.'])) {
                    let file = Path::new(&self.place).join(piece);
                    if file.is_file() && !file.starts_with(&self.out) {
                        add(&file, format!("={}", record::hash_file(&file).ok()?));
                    }
                }
            }
        }
        if self.links {
            let linker = codegen(self.args, "linker").unwrap_or("cc");
            let paths = std::env::var_os("PATH").unwrap_or_default();
            let linker = std::env::split_paths(&paths).map(|folder| folder.join(linker)).find(|path| path.is_file())?;
            add(&linker, record::stamp(&linker)?);
        }
        Some(found.into_iter().map(|(path, identity)| (path, identity, String::new())).collect())
    }

    fn package(&self) -> Option<String> {
        let folder = std::env::var_os("CARGO_MANIFEST_DIR")?;
        record::package(Path::new(&folder), self.macros()).ok()
    }

    fn macros(&self) -> bool {
        self.args.iter().any(|arg| arg.ends_with(std::env::consts::DLL_SUFFIX))
    }

    /// Папка единицы cargo: в ней out, метки cargo и наши записи.
    fn unit(&self) -> &Path {
        self.out.parent().unwrap_or(&self.out)
    }

    fn rmeta(&self) -> PathBuf {
        self.out.join(format!("lib{}.rmeta", self.stem))
    }

    fn dep_info(&self) -> PathBuf {
        self.out.join(format!("{}.d", self.stem))
    }

    /// Папка результата относительно папки workspace. С отладочной информацией rustc считает эту папку входом каждого куска кода,
    /// и с полным путём он в другом worktree заново делал бы весь машинный код, хотя получился бы тот же. None — путь остаётся
    /// полным: при проверке кода нет, а отдельным файлам отладочной информации (split-debuginfo, macOS) нужен он.
    fn nearby(&self) -> Option<&str> {
        let plain = |byte: u8| byte.is_ascii_graphic() && !b"\"\\".contains(&byte);
        let whole = self.check || !cfg!(target_os = "linux") || codegen(self.args, "split-debuginfo").is_some_and(|kind| kind != "off") || !self.out.to_str()?.bytes().all(plain);
        let out = self.out.strip_prefix(&self.place).ok()?.to_str()?;
        (!whole && !out.is_empty()).then_some(out)
    }

    /// Возвращает сообщению полный путь папки результата, как его написал бы rustc с обычными параметрами.
    fn restore(&self, line: String) -> String {
        let line = unmapped(&line, &self.place);
        let Some(out) = self.nearby() else { return line };
        let mut text = String::with_capacity(line.len() + 2 * self.place.len());
        let mut done = 0;
        for at in memchr::memmem::find_iter(line.as_bytes(), out.as_bytes()) {
            text += &line[done..at];
            // Перед полным путём уже стоит папка.
            if !line[..at].ends_with('/') {
                text += &self.place;
                text.push('/');
            }
            text += out;
            done = at + out.len();
        }
        text + &line[done..]
    }

    /// Замер без машинного кода. Макросы проекта запускает сам rustc, а build.rs — cargo, поэтому им код нужен.
    fn empty(&self) -> bool {
        !self.check && value(self.args, "--crate-type") != Some("proc-macro") && self.name != "build_script_build" && std::env::var(BACKEND).is_ok_and(|backend| backend == NONE)
    }

    /// Без кода rustc умеет только библиотеки. На место программ, которых ждёт cargo, ставятся пустые файлы.
    fn stand_in(&self, lines: &mut Lines) -> std::io::Result<()> {
        let kinds = self.args.iter().zip(self.args.iter().skip(1)).filter(|(arg, _)| *arg == "--crate-type").map(|(_, kind)| kind.as_str());
        for name in kinds.filter_map(|kind| match kind {
            "bin" => Some(self.stem.clone()),
            "cdylib" | "dylib" => Some(format!("lib{}.{}", self.stem, std::env::consts::DLL_EXTENSION)),
            "staticlib" => Some(format!("lib{}.a", self.stem)),
            _ => None,
        }) {
            fs::write(self.out.join(&name), "")?;
            lines.notices.push(format!(r#"{{"$message_type":"artifact","artifact":"{}","emit":"link"}}"#, self.out.join(name).display()));
        }
        Ok(())
    }

    fn command(&self, incremental: bool) -> Command {
        // Повтор делает обычный rustc: сбой мог быть и в нашем.
        let mut command = Command::new(self.fine.as_deref().filter(|_| incremental).unwrap_or(Path::new(self.rustc)));
        let mut args = self.args.iter().peekable();
        while let Some(arg) = args.next() {
            let state = arg == "-C" && args.peek().is_some_and(|next| next.starts_with("incremental="));
            if state && !incremental {
                args.next();
            } else if arg == "--out-dir" && let Some(out) = self.nearby() {
                args.next();
                command.arg(arg).arg(out);
            } else if arg == "--crate-type" && self.empty() && args.peek().is_some_and(|kind| *kind != "lib" && *kind != "rlib") {
                args.next();
                command.args([arg, "lib"]);
            } else {
                command.arg(arg);
            }
        }
        // RUSTC_ICE=0: с разрешённым нестабильным флагом rustc складывал бы отчёты о своих сбоях в папку проекта.
        if std::env::var_os("RUSTC_ICE").is_none() {
            command.env("RUSTC_ICE", "0");
        }
        let mut allow = ALLOW.to_string();
        if !self.check && let Ok(backend) = std::env::var(BACKEND) {
            allow += ",codegen-backend";
            if backend != NONE {
                command.arg(format!("-Zcodegen-backend={backend}"));
            } else if self.empty() {
                command.arg("-Zcodegen-backend=dummy");
            }
        }
        if std::env::var_os(PASSES).is_some() {
            allow += ",time-passes,time-passes-format";
            command.args(["-Ztime-passes", "-Ztime-passes-format=json"]);
        }
        command.arg(REMAP).env_remove("SFAH_RUST_DRIVER").env_remove("SFAH_RUST_STORE").env_remove(NIGHTLY);
        if std::env::var_os(NIGHTLY).is_none() {
            command.env("RUSTC_BOOTSTRAP", allow);
        }
        command
    }
}

/// Записи делает эта программа и наш rustc. Версию самого rustc cargo уже учёл в имени папки единицы.
fn identity(fine: Option<&Path>) -> String {
    let stamp = |path: &Path| {
        let data = fs::metadata(path).ok()?;
        Some(format!("{}@{}", data.len(), data.modified().ok()?.duration_since(SystemTime::UNIX_EPOCH).ok()?.as_nanos()))
    };
    let mut own = std::env::current_exe().ok().and_then(|path| stamp(&path)).unwrap_or_default();
    if let Ok(backend) = std::env::var(BACKEND) {
        own += &format!(" {backend} {}", stamp(Path::new(&backend)).unwrap_or_default());
    }
    format!("{own} {}", fine.and_then(stamp).unwrap_or_default())
}

pub fn run(rustc: &str, args: &[String]) -> ExitCode {
    let Some(call) = Call::parse(rustc, args) else {
        let error = Command::new(rustc).args(args).env_remove("SFAH_RUST_DRIVER").env_remove("SFAH_RUST_STORE").env_remove(NIGHTLY).exec();
        eprintln!("sfah-rust: {rustc}: {error}");
        return ExitCode::from(2);
    };
    let now = call.inputs();
    let old = Record::load(&call.out);
    // Пока ответа нет, записи тоже нет: оборванный или неудачный вызов не оставит старую рядом с новым результатом.
    let _ = fs::remove_file(Record::path(&call.out));
    let mut refusal = "первая компиляция".to_string();
    let own = old.map(|old| (old, call.out.clone()));
    let kept = store::kept(&call.out).into_iter().filter_map(|folder| Some((Record::load(&folder.join("out"))?, folder.join("out"))));
    for (i, (old, from)) in own.into_iter().chain(kept).enumerate() {
        match reuse(&call, &now, old, &from) {
            Ok(notices) => {
                log(format_args!("{}\t{}", call.name, if from == call.out { "пропущен" } else { "взят из хранилища" }));
                eprint!("{notices}");
                return ExitCode::SUCCESS;
            }
            Err(reason) if i == 0 => refusal = reason,
            Err(reason) => refusal = format!("{refusal}; {reason}"),
        }
    }
    log(format_args!("{}\tкомпилируется: {refusal}", call.name));
    compile(&call, now)
}

/// Прошлый ответ верен, если то же всё, что читал компилятор. С хешем интерфейса зависимости могут измениться там, где этого не видно
/// снаружи: тогда в rmeta меняются лишь записанные в нём их хеши. Возвращает всё, что rustc сообщил бы cargo.
/// from — папка с прошлым результатом: наша же или в хранилище.
fn reuse(call: &Call, now: &Record, mut old: Record, from: &Path) -> Result<String, String> {
    if old.compiler != now.compiler || old.arguments != now.arguments || old.environment != now.environment {
        return Err("другие параметры".into());
    }
    if now.package.is_empty() || old.package != now.package {
        return Err(format!("другие файлы пакета: {} и {}", old.package, now.package));
    }
    if old.located && old.place != call.place {
        return Err("в результате путь папки".into());
    }
    if !old.files_same(&call.place) {
        return Err("другие исходники".into());
    }
    if let Some((name, _)) = old.variables.iter().find(|(name, value)| variable(name) != *value) {
        return Err(format!("другая переменная {name}"));
    }
    if let Some(what) = observe::differs(old.observed.iter().map(String::as_str), &call.place, old.place != call.place) {
        return Err(format!("макрос прочёл другое: {what}"));
    }
    let known = record::outputs(from).ok_or("прошлый результат изменён или неполон")?;
    let mut changed = Vec::new();
    if call.fine.is_some() {
        if old.interface.is_empty() {
            return Err("нет интерфейса".into());
        }
        for (path, identity, hash) in &mut old.crates {
            let file = record::there(path, &call.place);
            if record::identity(&file).as_ref() != Some(identity) {
                return Err(format!("другой интерфейс {}", file.display()));
            }
            if hash.is_empty() {
                continue;
            }
            let current = record::crate_hash(&file).ok_or("нет хеша зависимости")?;
            if hex(&current) != *hash {
                if !places_same(&file, path, &old.places, &old.expansions) {
                    return Err(format!("сдвинулся раскрытый здесь макрос {}", file.display()));
                }
                changed.push((unhex(hash).ok_or("запись повреждена")?, current));
                *hash = hex(&current);
            }
        }
    } else if let Some(other) = old.crates.iter().chain(&now.crates).find(|one| !old.crates.contains(one) || !now.crates.contains(one)) {
        return Err(format!("другая зависимость {}", other.0));
    }
    // В предупреждениях места и строки исходников, поэтому они повторяются, только если не изменилось совсем ничего.
    if !old.clean && (!changed.is_empty() || old.width != now.width || old.below != below(call, &old.crates).ok_or("исходники зависимостей не прочитаны")?) {
        return Err("в прошлый раз были сообщения".into());
    }
    let fail = |error: std::io::Error| error.to_string();
    let own = from == call.out;
    let (rmeta, dep_info) = (call.rmeta(), call.dep_info());
    let mut metadata = None;
    if known.iter().any(|(name, ..)| rmeta.ends_with(name)) {
        let mut bytes = fs::read(from.join(rmeta.file_name().unwrap())).map_err(fail)?;
        let mut places = Vec::new();
        for (was, to) in &changed {
            let found: Vec<usize> = memchr::memmem::find_iter(&bytes, was).collect();
            // Программу никто не загружает, и списка зависимостей в её rmeta нет.
            if found.is_empty() && !call.program {
                return Err("хеш зависимости не найден в rmeta".into());
            }
            places.extend(found.into_iter().map(|at| (at, *to)));
        }
        for (at, to) in places {
            bytes[at..at + to.len()].copy_from_slice(&to);
        }
        metadata = Some(bytes);
    }
    let text = fs::read_to_string(from.join(dep_info.file_name().unwrap())).map_err(fail)?;
    let text = record::here(&text, &old.place).replace(record::HERE, &call.place);
    let notices: String = old.notices.iter().map(|line| line.replace(record::HERE, &call.place) + "\n").collect();
    old.place = call.place.clone();
    let _ = fs::remove_file(record::list(&call.out));
    // cargo сравнивает время результата и зависимостей, поэтому хотя бы один файл должен быть новым. Новый именно файл: на старый
    // могут вести ссылки из другого worktree.
    let moment = record::next_tick();
    let kept = if own { store::current(&call.out).filter(|kept| record::outputs(kept).is_some()) } else { None };
    for (name, was, _) in &known {
        let to = call.out.join(name);
        if to == rmeta || to == dep_info {
            continue;
        }
        if !own {
            let part = call.out.join(format!(".{name}.sfah-{}", std::process::id()));
            store::place(&from.join(name), &part).map_err(fail)?;
            // Программа в хранилище — тот же файл, что в target, где она собрана, и её могли изменить, пока шла копия.
            if record::stamp(&from.join(name)).as_ref() != Some(was) {
                let _ = fs::remove_file(&part);
                return Err("сохранённый файл изменился".into());
            }
            fs::rename(&part, &to).map_err(fail)?;
        }
        if to.extension().is_none_or(|kind| kind != SHARED) {
            fs::File::options().write(true).open(&to).and_then(|file| file.set_modified(moment)).map_err(fail)?;
        }
    }
    if let Some(kept) = kept {
        store::restamp(&kept, &call.out).map_err(fail)?;
    }
    if let Some(bytes) = metadata {
        record::write_new(&rmeta, &bytes).map_err(fail)?;
    }
    record::write_new(&dep_info, text.as_bytes()).map_err(fail)?;
    let names: Vec<String> = known.iter().map(|(name, ..)| name.clone()).collect();
    // dep-info другой папки другой, а rmeta — если в нём исправлены хеши.
    let same: Vec<_> = known.into_iter().filter(|(name, ..)| !dep_info.ends_with(name) && !(rmeta.ends_with(name) && !changed.is_empty())).collect();
    record::write_outputs(&call.out, &names, &same).map_err(fail)?;
    old.save(&call.out).map_err(fail)?;
    if !own && let Some(folder) = from.parent() {
        // Последними уходят из хранилища те, что ещё нужны.
        let _ = fs::File::open(folder).and_then(|file| file.set_modified(moment));
    }
    Ok(notices)
}

/// Хеш исходников загруженных крейтов workspace. Они названы в dep-info, который готов раньше, чем начинают зависимые крейты.
fn below(call: &Call, crates: &[(String, String, String)]) -> Option<String> {
    let mut all = Vec::new();
    for (path, ..) in crates {
        let file = record::there(path, &call.place);
        let folder = file.parent()?;
        if !record::list(folder).exists() {
            continue;
        }
        for entry in fs::read_dir(folder).ok()?.flatten().filter(|entry| entry.path().extension().is_some_and(|kind| kind == "d")) {
            for source in sources(&fs::read_to_string(entry.path()).ok()?) {
                let source = record::there(&source, &call.place);
                all.push(record::here(&format!("{} {}", source.to_str()?, record::hash_file(&source).ok()?), &call.place));
            }
        }
    }
    all.sort();
    all.dedup();
    Some(record::hash(all.join("\n").as_bytes()))
}

/// Файлы, названные в dep-info.
fn sources(dep_info: &str) -> impl Iterator<Item = String> {
    dep_info.lines().filter(|line| !line.starts_with('#')).filter_map(|line| Some(line.strip_suffix(':')?.replace("\\ ", " ")))
}

/// Верны ли в новом rmeta зависимости места, записанные в нашем: те же файлы под теми же номерами.
fn places_same(file: &Path, path: &String, places: &[(String, usize, String)], expansions: &[String]) -> bool {
    let mut ours = places.iter().filter(|(owner, ..)| owner == path).peekable();
    if ours.peek().is_none() {
        return !expansions.contains(path);
    }
    let sources = file.parent().and_then(Record::load).map(|record| record.sources).unwrap_or_default();
    !expansions.contains(path) && ours.all(|(_, number, hash)| sources.get(*number) == Some(hash))
}

/// Значение переменной в том виде, в каком rustc пишет его в dep-info.
fn variable(name: &str) -> Option<String> {
    std::env::var(name).ok().map(|value| value.replace('\\', r"\\").replace('\n', r"\n").replace('\r', r"\r"))
}

fn compile(call: &Call, mut now: Record) -> ExitCode {
    let started = record::next_tick();
    let _ = fs::remove_file(record::list(&call.out));
    let interface = call.out.with_file_name("sfah.interface");
    let _ = fs::remove_file(&interface);
    let (mut code, mut lines) = attempt(call, true, &interface);
    if code == ICE && !lines.sent && lines.errors {
        // Ошибки в коде уже найдены, и ответ «не компилируется» верен. Сток после них показал бы и свой сбой.
        log(format_args!("{}\tвнутренняя ошибка rustc после ошибок в коде", call.name));
        lines.held.retain(|line| line.starts_with('{') && !about_itself(line));
    } else if code == ICE && !lines.sent {
        // Внутренняя ошибка rustc часто живёт в инкрементальном состоянии. Без него ответ даёт обычная компиляция с нуля.
        log(format_args!("{}\tвнутренняя ошибка rustc, повтор без состояния: {}", call.name, lines.held.iter().find(|line| !line.starts_with('{') && !line.is_empty() && !line.contains("thread '")).map_or("", String::as_str)));
        forget(call);
        (code, lines) = attempt(call, false, &interface);
    }
    if code == 0 && call.empty() && let Err(error) = call.stand_in(&mut lines) {
        log(format_args!("{}\tпустая программа не записана: {error}", call.name));
    }
    // Список файлов нужен и без записи: по нему зависимые крейты узнают тот же результат.
    if code == 0 && let Err(error) = record::write_outputs(&call.out, &produced(call, &lines), &[]) {
        log(format_args!("{}\tсписок файлов не сделан: {error}", call.name));
    }
    if code == 0 && let Err(reason) = fill(call, &mut now, &lines, started, &interface) {
        log(format_args!("{}\tзапись не сделана: {reason}", call.name));
    }
    let _ = fs::remove_file(&interface);
    // Только теперь cargo может начать зависимые крейты: они читают запись.
    lines.flush();
    ExitCode::from(code as u8)
}

/// Весь ли путь папки в программе пришёл из готовых библиотек, как у библиотек на C с отладочной информацией. Содержимое библиотек
/// сверяется отдельно, и с ними же компоновщик сделал бы то же самое. Строка сравнивается целиком, до непечатных байтов вокруг,
/// и в библиотеках их должно быть не меньше, чем в программе: лишнюю записал сам крейт или его макрос.
fn inherited(call: &Call, now: &Record, bytes: &[u8]) -> bool {
    if !call.links || call.fine.is_some() {
        return false;
    }
    let mut missing: std::collections::HashMap<&[u8], usize> = std::collections::HashMap::new();
    for text in placed(bytes, &call.place) {
        *missing.entry(text).or_default() += 1;
    }
    for (path, ..) in &now.crates {
        if missing.is_empty() {
            break;
        }
        if path.ends_with(".rlib") || path.ends_with(".a") {
            let Ok(library) = fs::read(record::there(path, &call.place)) else { return false };
            for text in placed(&library, &call.place) {
                if let Some(count) = missing.get_mut(text) {
                    *count -= 1;
                    if *count == 0 {
                        missing.remove(text);
                    }
                }
            }
        }
    }
    missing.is_empty()
}

/// Строки с путём папки, каждая целиком.
fn placed<'a>(bytes: &'a [u8], place: &str) -> Vec<&'a [u8]> {
    let printable = |byte: &u8| (0x20..0x7f).contains(byte);
    memchr::memmem::find_iter(bytes, place.as_bytes())
        .map(|at| {
            let start = bytes[..at].iter().rposition(|byte| !printable(byte)).map_or(0, |i| i + 1);
            let end = bytes[at..].iter().position(|byte| !printable(byte)).map_or(bytes.len(), |i| at + i);
            &bytes[start..end]
        })
        .collect()
}

/// Файлы, о которых rustc сообщил cargo.
fn produced(call: &Call, lines: &Lines) -> Vec<String> {
    let start = r#""artifact":""#;
    let mut names: Vec<String> = lines
        .notices
        .iter()
        .filter(|line| line.starts_with(r#"{"$message_type":"artifact""#))
        .filter_map(|line| line[line.find(start)? + start.len()..].split('"').next())
        .filter_map(|path| Path::new(path).strip_prefix(&call.out).ok()?.to_str().map(String::from))
        .collect();
    names.sort();
    names.dedup();
    names
}

/// Удаляет законченные сеансы крейта, с которых мог начать упавший rustc. Папка у проверки и сборки одного крейта бывает общая
/// (библиотека с макросами), и в незаконченном сеансе сейчас может работать сосед. Свой такой rustc потом уберёт сам.
fn forget(call: &Call) {
    let Some(state) = &call.incremental else { return };
    let start = format!("{}-", call.name);
    let folders = fs::read_dir(state).into_iter().flatten().flatten().filter(|entry| entry.file_name().to_string_lossy().starts_with(&start));
    for session in folders.filter_map(|folder| fs::read_dir(folder.path()).ok()).flatten().flatten() {
        let name = session.file_name();
        if !name.to_string_lossy().ends_with("-working") && !name.to_string_lossy().ends_with(".lock") {
            let _ = fs::remove_dir_all(session.path());
        }
    }
}

/// Строки rustc для cargo. Придерживаются, пока ответ ещё можно отменить.
#[derive(Default)]
struct Lines {
    held: Vec<String>,
    notices: Vec<String>,
    messages: bool,
    /// Среди сообщений есть ошибка в самом коде.
    errors: bool,
    sent: bool,
}

impl Lines {
    fn flush(&mut self) {
        let mut stderr = std::io::stderr().lock();
        for line in self.held.drain(..) {
            let _ = writeln!(stderr, "{line}");
        }
    }
}

/// REMAP укорачивает до точки и пути файлов, которые названы полностью, например созданных build.rs. Место в сообщении такой путь
/// узнаёт по словам перед ним: точка из самого исходника, как в include_str!("./note.txt"), остаётся как есть.
fn unmapped(line: &str, place: &str) -> String {
    let mut text = String::with_capacity(line.len() + place.len());
    let mut done = 0;
    for at in memchr::memmem::find_iter(line.as_bytes(), b"./") {
        let mut before = &line[..at];
        // Цвет: \u001b[0m внутри JSON.
        while let Some(start) = before.strip_suffix('m').and_then(|rest| rest.trim_end_matches(|c: char| c.is_ascii_digit() || c == ';').strip_suffix("\\u001b[")) {
            before = start;
        }
        if ["--> ", "::: ", r#""file_name":""#, "couldn't read `"].iter().any(|word| before.ends_with(word)) {
            text += &line[done..at];
            text += place;
            done = at + 1;
        }
    }
    text + &line[done..]
}

fn line_is_metadata(line: Option<&String>) -> bool {
    line.is_some_and(|line| line.contains(r#""emit":"metadata""#))
}

fn attempt(call: &Call, incremental: bool, interface: &Path) -> (i32, Lines) {
    let mut lines = Lines::default();
    let mut command = call.command(incremental);
    if call.macros() {
        observe::compiler(&mut command, call.unit());
    }
    let child = command.env("SFAH_INTERFACE", interface).stdin(Stdio::null()).stderr(Stdio::piped()).spawn();
    let mut child = match child {
        Ok(child) => child,
        Err(error) => {
            lines.held.push(format!("sfah-rust: {:?}: {error}", command.get_program()));
            return (2, lines);
        }
    };
    let mut reader = BufReader::new(child.stderr.take().unwrap());
    let mut bytes = Vec::new();
    while reader.read_until(b'\n', &mut bytes).is_ok_and(|read| read > 0) {
        let line = call.restore(String::from_utf8_lossy(&bytes).trim_end_matches('\n').to_string());
        bytes.clear();
        if let Some(pass) = line.strip_prefix("time: ").filter(|_| std::env::var_os(PASSES).is_some()) {
            log(format_args!("{}\tпроход\t{pass}", call.name));
            continue;
        }
        let artifact = line.starts_with(r#"{"$message_type":"artifact""#);
        if artifact || line.starts_with(r#"{"$message_type":"unused_extern""#) {
            lines.notices.push(line.clone());
        } else {
            lines.notices.push(line.clone());
            lines.messages = true;
            lines.errors |= line.starts_with(r#"{"$message_type":"diagnostic""#) && line.contains(r#""level":"error""#) && !about_itself(&line);
        }
        // При сборке с кодом зависимые крейты начинают по готовым метаданным, не дожидаясь конца. Записи они не читают.
        // О списке файлов rustc сообщает ещё до проверки типов: он cargo не нужен, а ответ пока можно отменить.
        lines.sent |= artifact && !call.check && line.contains(r#""emit":"metadata""#);
        lines.held.push(line);
        if lines.sent {
            // Зависимый крейт начнёт сразу и спросит, тот ли это rmeta.
            if artifact && line_is_metadata(lines.held.last()) {
                let name = call.rmeta().file_name().unwrap().to_string_lossy().into_owned();
                let _ = record::write_outputs(&call.out, &[name], &[]);
            }
            lines.flush();
        }
    }
    let code = child.wait().ok().and_then(|status| status.code()).unwrap_or(ICE);
    (code, lines)
}

/// Ошибка — чего-то не узнать, и записи не будет: этот результат никогда не пойдёт в дело второй раз.
fn fill(call: &Call, now: &mut Record, lines: &Lines, started: SystemTime, interface: &Path) -> Result<(), String> {
    let fail = |error: std::io::Error| error.to_string();
    now.clean = !lines.messages;
    now.notices = lines.notices.iter().map(|line| record::here(line, &call.place)).collect();
    for line in fs::read_to_string(call.dep_info()).map_err(fail)?.lines() {
        if let Some(variable) = line.strip_prefix("# env-dep:") {
            now.variables.push(match variable.split_once('=') {
                Some((name, value)) => (name.into(), Some(value.into())),
                None => (variable.into(), None),
            });
        } else if let Some(file) = line.strip_suffix(':') {
            let path = record::here(&file.replace("\\ ", " "), &call.place);
            let file = record::there(&path, &call.place);
            // Файл мог измениться, пока rustc работал.
            let changed = fs::metadata(&file).and_then(|data| data.modified()).map_err(fail)?;
            if changed >= started {
                return Err(format!("{} изменён в {changed:?}, а rustc запущен в {started:?}", file.display()));
            }
            now.files.insert(path, record::hash_file(&file).map_err(fail)?);
        }
    }
    if call.macros() && observe::is_on() {
        let declared = |path: &str| now.files.contains_key(&record::here(path, &call.place));
        now.observed = observe::finish_compiler(call.unit(), &call.place, &declared)?;
    }
    if now.files.is_empty() || call.package().as_ref() != Some(&now.package) {
        return Err("файлы пакета изменились".into());
    }
    now.located = fs::read_dir(&call.out).map_err(fail)?.flatten().any(|entry| {
        entry.path() != call.dep_info() && fs::read(entry.path()).is_ok_and(|bytes| record::contains(&bytes, &call.place) && !inherited(call, now, &bytes))
    });
    // После повтора обычным rustc интерфейса нет, и запись не делается.
    if call.fine.is_some() {
        let mut sources = Vec::new();
        for line in fs::read_to_string(interface).map_err(fail)?.lines() {
            let (kind, value) = line.split_once('\t').ok_or("интерфейс не прочитан")?;
            let path = record::here(value, &call.place);
            match kind {
                "interface" => now.interface = value.into(),
                "expansion" => now.expansions.push(path),
                "source" => sources.push(value.into()),
                "place" => {
                    let mut fields = path.splitn(3, '\t');
                    let (Some(number), Some(hash), Some(path)) = (fields.next().and_then(|text| text.parse().ok()), fields.next(), fields.next()) else {
                        return Err("интерфейс не прочитан".into());
                    };
                    now.places.push((path.to_string(), number, hash.to_string()));
                }
                "crate" => {
                    let file = record::there(&path, &call.place);
                    let hash = if value.ends_with(".rmeta") { hex(&record::crate_hash(&file).ok_or("нет хеша зависимости")?) } else { String::new() };
                    now.crates.push((path, record::identity(&file).ok_or("нет интерфейса зависимости")?, hash));
                }
                _ => return Err("интерфейс не прочитан".into()),
            }
        }
        sources.sort();
        sources.dedup();
        now.sources = record::source_order(&fs::read(call.rmeta()).map_err(fail)?, &sources).unwrap_or_default();
    }
    now.below = if now.clean { String::new() } else { below(call, &now.crates).ok_or("исходники зависимостей не прочитаны")? };
    now.save(&call.out).map_err(fail)?;
    if let Err(error) = store::keep(&call.out) {
        log(format_args!("{}\tне сохранён в хранилище: {error}", call.name));
    }
    Ok(())
}

fn hex(bytes: &[u8; 16]) -> String {
    bytes.iter().map(|b| format!("{b:02x}")).collect()
}

fn unhex(text: &str) -> Option<[u8; 16]> {
    (text.len() == 32).then_some(())?;
    let mut bytes = [0; 16];
    for (i, byte) in bytes.iter_mut().enumerate() {
        *byte = u8::from_str_radix(text.get(2 * i..2 * i + 2)?, 16).ok()?;
    }
    Some(bytes)
}

#[cfg(test)]
mod tests {
    use super::unmapped;

    #[test]
    fn only_places_in_messages_get_the_whole_path() {
        assert_eq!(unmapped(r#"{"file_name":"./target/a.rs"}"#, "/w"), r#"{"file_name":"/w/target/a.rs"}"#);
        assert_eq!(unmapped(r"\u001b[1m\u001b[94m--> \u001b[0m./target/a.rs:1", "/w"), r"\u001b[1m\u001b[94m--> \u001b[0m/w/target/a.rs:1");
        let source = r#"--> a/src/lib.rs:1\n1 | include_str!(\"./note.txt\")"#;
        assert_eq!(unmapped(source, "/w"), source);
    }
}
