//! Роль команды: новый worktree без target получает target другого worktree того же репозитория, затем работает обычный cargo.
use std::fs::{self, File};
use std::io;
use std::os::fd::AsRawFd;
use std::os::unix::process::ExitStatusExt;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode, Stdio};
use std::time::{Duration, Instant, SystemTime};

use crate::record::{self, Record};
use crate::{limit, log, observe, off, own_rustc, store};

/// Метка в target: его собирала эта программа. Внутри версия rustc.
const MARK: &str = "sfah.root";
/// В копии target: папка workspace, корень репозитория и его общая папка .git.
pub const ORIGIN: &str = "sfah.origin";
/// Рядом с выводом build.rs: хеш того, что он прочёл.
const INPUTS: &str = "sfah.inputs";
/// Файл, который все пишут заново под новым именем. Его можно разделить между папками жёсткой ссылкой. rmeta своего крейта нельзя:
/// он же лежит в состоянии rustc, и тот, взяв его оттуда, обновляет ему время — сразу во всех папках.
pub const SHARED: &str = "rlib";
/// Не стабильный выпуск: нестабильные флаги разрешены и так, а разрешение только своего запретило бы те, что ставит сам cargo.
pub const NIGHTLY: &str = "SFAH_RUST_NIGHTLY";

pub fn run(args: &[String]) -> ExitCode {
    let cargo = std::env::var_os("CARGO").unwrap_or("cargo".into());
    let mut command = Command::new(&cargo);
    command.args(args);
    let prepared = prepare(&cargo, args, &mut command);
    if let Err(reason) = &prepared {
        log(format_args!("cargo\tкак есть: {reason}"));
    }
    let status = command.status();
    if let Ok((root, _, profiles)) = &prepared
        && let Err(error) = observed(root, profiles)
    {
        log(format_args!("cargo\tзаписи о build.rs не сделаны: {error}"));
    }
    if let (Ok(status), Ok((root, version, profiles))) = (&status, &prepared)
        && status.success()
    {
        let started = Instant::now();
        match save(root, version, profiles) {
            Ok(()) => log(format_args!("cargo\tкопия target обновлена за {:.2} с", started.elapsed().as_secs_f64())),
            Err(error) => log(format_args!("cargo\tкопия target не обновлена: {error}")),
        }
        limit::now_and_then();
    }
    match status {
        Ok(status) => ExitCode::from(status.code().unwrap_or(128 + status.signal().unwrap_or(0)) as u8),
        Err(error) => {
            eprintln!("sfah-rust: {}: {error}", cargo.display());
            ExitCode::from(2)
        }
    }
}

/// Папки профилей внутри target, в которых cargo будет работать.
fn profiles(own: &[String]) -> Vec<PathBuf> {
    let value = |name: &str| own.iter().enumerate().find_map(|(i, arg)| if arg == name { own.get(i + 1).cloned() } else { arg.strip_prefix(name)?.strip_prefix('=').map(String::from) });
    let named = value("--profile").or(own.iter().any(|arg| arg == "-r" || arg == "--release").then(|| "release".into()));
    let folder = match named.as_deref() {
        None | Some("dev" | "test") => "debug".into(),
        Some("bench") => "release".into(),
        Some(name) => name.to_string(),
    };
    // С --target там же, где без него, остаются build.rs и макросы.
    let mut all = vec![PathBuf::from(&folder)];
    all.extend(value("--target").map(|target| Path::new(&target).join(&folder)));
    all
}

/// Ошибка означает, что cargo пойдёт без нас.
fn prepare(cargo: &std::ffi::OsStr, args: &[String], command: &mut Command) -> Result<(PathBuf, String, Vec<PathBuf>), String> {
    for name in ["RUSTC_BOOTSTRAP", "RUSTC_WRAPPER", "RUSTC_WORKSPACE_WRAPPER", "CARGO_TARGET_DIR", "CARGO_BUILD_TARGET_DIR", "CARGO_BUILD_BUILD_DIR"] {
        if std::env::var_os(name).is_some() {
            return Err(format!("задана {name}"));
        }
    }
    let own = args.split(|arg| arg == "--").next().unwrap_or_default();
    if own.iter().any(|arg| arg.starts_with("--target-dir") || arg.starts_with("--config")) {
        return Err("свои настройки cargo в параметрах".into());
    }
    let manifest = own.iter().position(|arg| arg == "--manifest-path").map(|at| own[at..].iter().take(2).cloned().collect::<Vec<_>>())
        .or_else(|| own.iter().find(|arg| arg.starts_with("--manifest-path=")).map(|arg| vec![arg.clone()]))
        .unwrap_or_default();
    let metadata = output(Command::new(cargo).args(["metadata", "--no-deps", "--offline", "--format-version", "1"]).args(&manifest))?;
    let text = |name: &str| json_text(&metadata, name).ok_or(format!("cargo metadata без {name}"));
    let root = PathBuf::from(text("workspace_root")?);
    // Компилятор и макросы увидели бы путь со ссылкой, а мы искали бы в результатах настоящий.
    if fs::canonicalize(&root).ok().as_ref() != Some(&root) {
        return Err("путь workspace проходит через символическую ссылку".into());
    }
    let target = root.join("target");
    if Path::new(&text("target_directory")?) != target || json_text(&metadata, "build_directory").is_some_and(|build| Path::new(&build) != target) {
        return Err("target не в папке workspace".into());
    }
    let version = output(Command::new("rustc").arg("-vV").current_dir(&root))?;
    // Наш rustc годится только к той версии, чьи метаданные он умеет хешировать.
    if !off("driver")
        && let Some(driver) = own_rustc()
        && fs::read_to_string(driver.with_file_name("rustc-version")).is_ok_and(|built| built == version)
    {
        command.env("SFAH_RUST_DRIVER", driver);
    }
    if version.lines().any(|line| line.starts_with("release: ") && line.contains('-')) {
        command.env(NIGHTLY, "1");
    }
    command.env("RUSTC_WORKSPACE_WRAPPER", std::env::current_exe().map_err(|e| e.to_string())?);
    if observe::is_on() {
        let sysroot = output(Command::new("rustc").args(["--print", "sysroot"]).current_dir(&root))?;
        // SAFETY: других потоков ещё нет. Значение нужно и здесь, и вызовам rustc.
        unsafe { std::env::set_var("SFAH_RUST_SYSROOT", sysroot.trim_end()) };
        observe::scripts(command);
    }
    let profiles = profiles(own);
    if !target.join(&profiles[0]).exists() && !off("seed") {
        let started = Instant::now();
        match seed(&root, &version, &profiles) {
            Ok(from) => log(format_args!("cargo\ttarget взят из {} за {:.2} с", from.display(), started.elapsed().as_secs_f64())),
            Err(reason) => log(format_args!("cargo\tс нуля: {reason}")),
        }
    }
    // Метка ставится заранее: оборванную сборку cargo продолжит, а мы берём только то, что он признал готовым.
    if fs::read_to_string(target.join(MARK)).ok().as_deref() != Some(&version) {
        let _ = fs::create_dir_all(&target);
        let _ = record::write_new(&target.join(MARK), version.as_bytes());
    }
    Ok((root, version, profiles))
}

fn output(command: &mut Command) -> Result<String, String> {
    let result = command.stderr(Stdio::null()).output().map_err(|error| error.to_string())?;
    if !result.status.success() {
        return Err(format!("{:?}: {}", command.get_program(), result.status));
    }
    String::from_utf8(result.stdout).map_err(|error| error.to_string())
}

/// Строковое поле верхнего уровня из ответа cargo metadata. Эти поля стоят после списка пакетов, поэтому берётся последнее.
fn json_text(json: &str, name: &str) -> Option<String> {
    let start = json.rfind(&format!("\"{name}\":\""))? + name.len() + 4;
    let text = &json[start..start + json[start..].find('"')?];
    // Путь с кавычкой или обратной чертой: проще отказаться.
    (!text.contains('\\')).then(|| text.to_string())
}

/// Чья это копия target: папка workspace, корень репозитория и общая папка .git.
pub struct Origin {
    pub root: PathBuf,
    pub top: PathBuf,
    pub common: PathBuf,
}

impl Origin {
    pub fn load(copy: &Path) -> Option<Origin> {
        let text = fs::read_to_string(copy.join(ORIGIN)).ok()?;
        let [root, top, common] = text.lines().map(PathBuf::from).collect::<Vec<_>>().try_into().ok()?;
        Some(Origin { root, top, common })
    }

    pub fn save(&self, copy: &Path) -> io::Result<()> {
        record::write_new(&copy.join(ORIGIN), format!("{}\n{}\n{}\n", self.root.display(), self.top.display(), self.common.display()).as_bytes())
    }
}

/// Готовый target, с которого можно начать: чужой или сохранённый копией.
struct Source {
    target: PathBuf,
    /// Папка workspace, в которой он собран, и корень её репозитория.
    old: PathBuf,
    old_top: PathBuf,
}

/// Копирует готовые папки профилей и отмечает готовым то, что верно и здесь. Возвращает, откуда взято.
fn seed(root: &Path, version: &str, profiles: &[PathBuf]) -> Result<PathBuf, String> {
    let place = root.to_str().ok_or("путь не в UTF-8")?;
    let marked = |target: &Path| fs::read_to_string(target.join(MARK)).is_ok_and(|mark| mark == version);
    let mut sources = Vec::new();
    // Прежде всего своя копия: в ней верны и крейты с путём папки. Она есть, если target удалили.
    let repository = repository(root);
    if let Some(copy) = store::snapshot(root) {
        let old_top = repository.as_ref().map_or(root, |(top, _)| top).into();
        sources.push(Source { target: copy, old: root.into(), old_top });
    }
    if let Ok((top, common)) = &repository {
        let inside = root.strip_prefix(top).map_err(|_| "workspace вне репозитория")?;
        let list = output(Command::new("git").args(["worktree", "list", "--porcelain"]).current_dir(root))?;
        for worktree in list.lines().filter_map(|line| line.strip_prefix("worktree ")).filter(|worktree| Path::new(worktree) != top) {
            let old = Path::new(worktree).join(inside);
            sources.push(Source { target: old.join("target"), old, old_top: worktree.into() });
        }
        // Тот же репозиторий: worktree, у которого target удалён, или которого уже нет.
        for copy in store::snapshots().and_then(|folder| fs::read_dir(folder).ok()).into_iter().flatten().flatten() {
            if let Some(origin) = Origin::load(&copy.path()).filter(|origin| origin.common == *common) {
                sources.push(Source { target: copy.path(), old: origin.root, old_top: origin.top });
            }
        }
    }
    for source in sources.iter().filter(|source| marked(&source.target)) {
        let present: Vec<&PathBuf> = profiles.iter().filter(|profile| source.target.join(profile).join("build").is_dir()).collect();
        if present.is_empty() {
            continue;
        }
        // cargo держит этот замок всю сборку. Общий замок не мешает другим новым worktree копировать отсюда же.
        let _locks: Vec<File> = present.iter().flat_map(|profile| locks(&source.target.join(profile))).collect();
        // А этот не даёт удалить копию из хранилища, пока мы её читаем.
        let _copy = lock(&source.target.join("lock"));
        let copy = root.join(format!("target.sfah-{}", std::process::id()));
        // Файл, изменённый после этого момента, cargo увидит сам: он новее метки. Запас — на грубые часы файловой системы.
        let checked = SystemTime::now() - Duration::from_millis(20);
        let old = source.old.to_str().ok_or("путь не в UTF-8")?;
        let result = (|| {
            for name in [".rustc_info.json", "CACHEDIR.TAG", MARK] {
                if source.target.join(name).exists() && !root.join("target").join(name).exists() {
                    fs::create_dir_all(root.join("target"))?;
                    duplicate(&source.target.join(name), &root.join("target").join(name))?;
                }
            }
            for profile in &present {
                let (from, made) = (source.target.join(profile), root.join("target").join(profile));
                let judge = Judge { old, old_top: &source.old_top, place, checked, source: &from, made: &made };
                judge.fill(&copy.join(profile), &source.old.join("target").join(profile))?;
                let ready = root.join("target").join(profile);
                fs::create_dir_all(ready.parent().unwrap())?;
                fs::rename(copy.join(profile), ready)?;
            }
            io::Result::Ok(())
        })();
        let _ = fs::remove_dir_all(&copy);
        return result.map(|()| source.target.clone()).map_err(|error| error.to_string());
    }
    repository.and(Err("нет другого worktree с готовым target".into()))
}

/// Корень репозитория и общая для всех его worktree папка .git.
fn repository(root: &Path) -> Result<(PathBuf, PathBuf), String> {
    let text = output(Command::new("git").args(["rev-parse", "--path-format=absolute", "--show-toplevel", "--git-common-dir"]).current_dir(root))?;
    let (top, common) = text.trim_end().split_once('\n').ok_or("git rev-parse")?;
    Ok((top.into(), common.into()))
}

fn locks(profile: &Path) -> Vec<File> {
    [".cargo-build-lock", ".cargo-lock"].iter().filter_map(|name| lock(&profile.join(name))).collect()
}

/// Единицы cargo: папки build/<пакет>/<хеш> профиля.
fn units(profile: &Path) -> io::Result<Vec<PathBuf>> {
    let mut units = Vec::new();
    for package in fs::read_dir(profile.join("build"))? {
        for unit in fs::read_dir(package?.path())? {
            units.push(unit?.path());
        }
    }
    Ok(units)
}

/// Подводит итог слежки за build.rs этой сборки. Удачна она или нет, неважно: сами они отработали.
fn observed(root: &Path, profiles: &[PathBuf]) -> io::Result<()> {
    let place = root.to_str().ok_or(io::Error::other("путь не в UTF-8"))?;
    let scene = observe::Scene::new(place);
    for profile in profiles.iter().map(|profile| root.join("target").join(profile)).filter(|profile| profile.join("build").is_dir()) {
        // Иначе соседний cargo мог бы как раз запустить build.rs, и запись вышла бы неполной.
        let _locks = locks(&profile);
        parallel(&units(&profile)?, |unit| observe::finish_script(unit, &scene))?;
    }
    Ok(())
}

/// Обновляет копию target после удачной сборки: переносится только изменившееся.
fn save(root: &Path, version: &str, profiles: &[PathBuf]) -> io::Result<()> {
    let Some(copy) = store::snapshot(root) else { return Ok(()) };
    let target = root.join("target");
    fs::create_dir_all(&copy)?;
    let guard = File::create(copy.join("lock"))?;
    // SAFETY: дескриптор открыт, пока жив guard. Одну копию обновляет одна команда, остальные не ждут.
    if unsafe { libc::flock(guard.as_raw_fd(), libc::LOCK_EX | libc::LOCK_NB) } != 0 {
        return Ok(());
    }
    if fs::read_to_string(copy.join(MARK)).ok().as_deref() != Some(version) {
        // Другой rustc: старая копия уже не пригодится. Метка вернётся, когда новая будет готова.
        let _ = fs::remove_file(copy.join(MARK));
    }
    for profile in profiles.iter().filter(|profile| target.join(profile).join("build").is_dir()) {
        let (from, to) = (target.join(profile), copy.join(profile));
        let _locks = locks(&from);
        let mut pairs = units(&from)?;
        let place = root.to_str().ok_or(io::Error::other("путь не в UTF-8"))?;
        parallel(&pairs, |unit| {
            // Сразу после запуска: позже исходники уже могут быть другими.
            let Ok(ran) = modified(&unit.join("run/invoked.timestamp")) else { return Ok(()) };
            if modified(&unit.join(INPUTS)).is_ok_and(|time| time > ran) {
                return Ok(());
            }
            let inputs = script_inputs(unit, place, place, Some(ran)).unwrap_or_default();
            record::write_new(&unit.join(INPUTS), inputs.as_bytes())
        })?;
        for state in fs::read_dir(from.join("incremental")).into_iter().flatten() {
            pairs.push(state?.path());
        }
        parallel(&pairs, |path| {
            let inside = path.strip_prefix(&from).unwrap();
            let ready = to.join(inside);
            if kept(path, &ready)? {
                return Ok(());
            }
            let part = to.join(format!("part-{}", record::hash(inside.as_os_str().as_encoded_bytes())));
            let _ = fs::remove_dir_all(&part);
            if inside.starts_with("incremental") {
                state(path, &part)?;
            } else {
                let out = path.join("out");
                // Программу в target мог уже изменить кто-то ещё, например strip: такой крейт не сохраняется.
                if Record::path(&out).exists() && record::outputs(&out).is_none() {
                    let _ = fs::remove_dir_all(&ready);
                    return Ok(());
                }
                let kept = store::current(&out).filter(|kept| kept.exists());
                tree(path, &part, &|path| linked(path, &out, external(path_unit(&out))), kept.as_deref())?;
            }
            let _ = fs::remove_dir_all(&ready);
            fs::create_dir_all(ready.parent().unwrap())?;
            fs::rename(&part, &ready)
        })?;
    }
    for name in [".rustc_info.json", "CACHEDIR.TAG"] {
        if target.join(name).exists() {
            record::write_new(&copy.join(name), &fs::read(target.join(name))?)?;
        }
    }
    if let Ok((top, common)) = repository(root) {
        Origin { root: root.into(), top, common }.save(&copy)?;
    }
    record::write_new(&copy.join(MARK), version.as_bytes())
}

/// Копия ещё годится: файлы те же, а у меток cargo могло стать новее только время. Своё время им дал уже сам перенос из этой копии,
/// и при следующем переносе верность всё равно решит содержимое исходников.
fn kept(path: &Path, ready: &Path) -> io::Result<bool> {
    let (now, old) = (listing(path)?, listing(ready).unwrap_or_default());
    Ok(now.len() == old.len()
        && now.iter().zip(&old).all(|(now, old)| {
            let mark = now.0.starts_with("fingerprint") || now.0.starts_with("run");
            now == old || mark && (&now.0, now.1) == (&old.0, old.1) && matches!((fs::read(path.join(&now.0)), fs::read(ready.join(&now.0))), (Ok(now), Ok(old)) if now == old)
        }))
}

/// Имя, размер и время каждого файла.
fn listing(folder: &Path) -> io::Result<Vec<(PathBuf, u64, SystemTime)>> {
    let (mut found, mut folders) = (Vec::new(), vec![folder.to_path_buf()]);
    while let Some(next) = folders.pop() {
        for entry in fs::read_dir(&next)? {
            let entry = entry?;
            let data = entry.metadata()?;
            if data.is_dir() {
                folders.push(entry.path());
            } else {
                found.push((entry.path().strip_prefix(folder).unwrap().to_path_buf(), data.len(), data.modified()?));
            }
        }
    }
    found.sort();
    Ok(found)
}

fn path_unit(out: &Path) -> &Path {
    out.parent().unwrap()
}

/// Внешняя зависимость под тем же именем всегда одна и та же, поэтому делится целиком: программы build.rs и макросы — половина
/// её места. Папка build.rs и метки cargo у каждого свои.
fn external(unit: &Path) -> bool {
    !Record::path(&unit.join("out")).exists() && !unit.join("run").exists()
}

fn linked(path: &Path, out: &Path, external: bool) -> bool {
    let kind = path.extension().unwrap_or_default();
    kind == SHARED || external && path.starts_with(out) && kind != "d"
}

fn lock(path: &Path) -> Option<File> {
    let file = File::open(path).ok()?;
    // SAFETY: дескриптор открыт, пока жив file.
    if unsafe { libc::flock(file.as_raw_fd(), libc::LOCK_SH | libc::LOCK_NB) } != 0 {
        eprintln!("sfah-rust: waiting for the build in {}", path.parent().unwrap_or(path).display());
        if unsafe { libc::flock(file.as_raw_fd(), libc::LOCK_SH) } != 0 {
            return None;
        }
    }
    Some(file)
}

/// Решает, что из чужого target верно здесь. cargo судит по времени файлов, а оно ничего не говорит о другом worktree: его правка
/// могла быть сделана раньше, чем собран первый. Поэтому всё, что собрано из файлов репозитория, либо доказано по содержимому
/// и помечено проверенным, либо теряет метку cargo и собирается обычным путём.
struct Judge<'a> {
    old: &'a str,
    old_top: &'a Path,
    place: &'a str,
    checked: SystemTime,
    /// Папка профиля, из которой копируем, и та, где она окажется.
    source: &'a Path,
    made: &'a Path,
}

impl Judge<'_> {
    /// copy — куда копируем, was — где source лежал при сборке.
    fn fill(&self, copy: &Path, was: &Path) -> io::Result<()> {
        let source = self.source;
        fs::create_dir_all(copy)?;
        // Готовые программы рядом с этими папками cargo выложит сам.
        let units = units(source)?;
        let states: Vec<PathBuf> = fs::read_dir(source.join("incremental")).into_iter().flatten().map(|entry| Ok(entry?.path())).collect::<io::Result<_>>()?;
        let to = |path: &Path| copy.join(path.strip_prefix(source).unwrap());
        parallel(&units, |unit| {
            let record = Record::load(&unit.join("out"));
            let (out, external) = (unit.join("out"), external(unit));
            tree(unit, &to(unit), &|path| linked(path, &out, external), None)?;
            match record {
                Some(record) if self.same(&record) => self.mark(&to(unit).join("fingerprint"), "dep-"),
                Some(_) => forget(&to(unit)),
                // Свои крейты без записи найдёт sources.
                None => Ok(()),
            }
        })?;
        parallel(&states, |state| self::state(state, &to(state)))?;
        self.sources(&units, source, was, &to)
    }

    /// Единицы без записи: по dep-info видно, из каких файлов они собраны.
    fn sources(&self, units: &[PathBuf], source: &Path, was: &Path, to: &(dyn Fn(&Path) -> PathBuf + Sync)) -> io::Result<()> {
        let (built, was) = (source.join("build"), was.join("build"));
        let targets = Path::new(self.old).join("target");
        let mut own = std::collections::HashSet::new();
        for unit in units {
            for entry in fs::read_dir(unit.join("out")).into_iter().flatten() {
                let path = entry?.path();
                if path.extension().is_none_or(|kind| kind != "d") {
                    continue;
                }
                for line in fs::read_to_string(&path).unwrap_or_default().lines() {
                    // Относительный путь rustc считал от папки workspace.
                    let Some(file) = line.strip_suffix(':').map(|file| Path::new(self.old).join(file.replace("\\ ", " "))) else { continue };
                    if let Ok(inside) = file.strip_prefix(&was) {
                        // build.rs мог записать путь worktree в файл, который потом прочёл rustc. В прочих файлах, например в Makefile
                        // чужой библиотеки, путь ни на что не влияет.
                        if self.old != self.place && fs::read(built.join(inside)).is_ok_and(|bytes| record::contains(&bytes, self.old)) {
                            let writer: PathBuf = inside.components().take(2).collect();
                            forget(&to(&built.join(writer)))?;
                            forget(&to(unit))?;
                        }
                    } else if file.starts_with(self.old_top) && !file.starts_with(&targets) {
                        own.insert(unit.parent().unwrap().to_path_buf());
                        if !Record::path(&unit.join("out")).exists() && to(unit).join("out").exists() {
                            forget(&to(unit))?;
                            fs::remove_dir_all(to(unit).join("out"))?;
                        }
                    }
                }
            }
        }
        for unit in units.iter().filter(|unit| unit.join("run").exists()) {
            if let Some(what) = observe::script_differs(unit, self.place, self.old != self.place) {
                log(format_args!("cargo\tbuild.rs заново: {}: {what}", unit.strip_prefix(&built).unwrap_or(unit).display()));
                forget(&to(unit))?;
            } else if own.contains(unit.parent().unwrap()) {
                if self.script_same(unit) { self.mark(&to(unit).join("run"), "stdout")? } else { forget(&to(unit))? }
            }
        }
        Ok(())
    }

    /// Верен ли результат другого worktree здесь без всякой проверки компилятором.
    fn same(&self, record: &Record) -> bool {
        let elsewhere = self.old != self.place;
        !(elsewhere && record.located)
            && !record.variables.iter().any(|(_, value)| value.as_ref().is_some_and(|value| elsewhere && (value.contains(&record.place) || value.contains(self.old))))
            && record.files.iter().all(|(path, old)| {
                // Файлы, которые создал build.rs, ещё не на месте.
                let file = record::there(path, self.place);
                let file = file.strip_prefix(self.made).map_or(file.clone(), |inside| self.source.join(inside));
                record::hash_file(&file).is_ok_and(|now| now == *old)
            })
            && !record.package.is_empty()
            && observe::differs(record.observed.iter().map(String::as_str), self.place, elsewhere).is_none()
            && record::package(&record::there(&record.manifest, self.place), record.macros).is_ok_and(|now| now == record.package)
    }

    /// Прочёл бы build.rs здесь то же самое: содержимое того, что он назвал, записано после его запуска.
    fn script_same(&self, unit: &Path) -> bool {
        fs::read_to_string(unit.join(INPUTS)).is_ok_and(|was| script_inputs(unit, self.old, self.place, None).as_ref() == Some(&was))
    }

    fn mark(&self, folder: &Path, start: &str) -> io::Result<()> {
        for entry in fs::read_dir(folder)? {
            let entry = entry?;
            if entry.file_name().to_string_lossy().starts_with(start) {
                File::options().write(true).open(entry.path())?.set_modified(self.checked)?;
            }
        }
        Ok(())
    }
}

/// Хеш всего, что назвал build.rs, а если не назвал ничего — всех файлов пакета: cargo тогда судит по ним. None — судить нельзя:
/// вход вне папки workspace, внутри .git или изменился после ran.
fn script_inputs(unit: &Path, old: &str, place: &str, ran: Option<SystemTime>) -> Option<String> {
    let text = fs::read_to_string(unit.join("run/stdout")).ok()?;
    // Папка пакета в выводе не записана, но её знают записи его крейтов.
    let siblings = fs::read_dir(unit.parent()?).ok()?.flatten();
    let mut packages: Vec<String> = siblings.filter_map(|sibling| Record::load(&sibling.path().join("out"))).map(|record| record.manifest).collect();
    packages.sort();
    packages.dedup();
    let [package] = &packages[..] else { return None };
    let package = record::there(package, place);
    let named: Vec<&str> = text.lines().filter_map(|line| line.strip_prefix("cargo::rerun-if-changed=").or(line.strip_prefix("cargo:rerun-if-changed="))).collect();
    let (mut files, mut folders) = (Vec::new(), Vec::new());
    if named.is_empty() {
        files = record::package_files(&package).ok()?;
    }
    // Абсолютный путь ведёт в ту папку, где build.rs работал.
    folders.extend(named.iter().map(|name| package.join(Path::new(name).strip_prefix(old).map_or(name.into(), |inside| Path::new(place).join(inside)))));
    while let Some(next) = folders.pop() {
        let inside = next.strip_prefix(place).ok()?;
        if inside.components().any(|part| part.as_os_str() == ".git" || part.as_os_str() == "..") || ran.is_some_and(|ran| modified(&next).is_ok_and(|time| time >= ran)) {
            return None;
        }
        if next.is_dir() {
            for entry in fs::read_dir(&next).ok()? {
                folders.push(entry.ok()?.path());
            }
        }
        files.push(next);
    }
    files.sort();
    let mut all = Vec::new();
    for file in files {
        if ran.is_some_and(|ran| modified(&file).is_ok_and(|time| time >= ran)) {
            return None;
        }
        let content = if file.is_dir() { "папка".into() } else if file.exists() { record::hash_file(&file).ok()? } else { "нет".into() };
        all.push(format!("{:?} {content}", file.strip_prefix(place).ok()?));
    }
    Some(record::hash(all.join("\n").as_bytes()))
}

fn modified(path: &Path) -> io::Result<SystemTime> {
    fs::metadata(path)?.modified()
}

/// Без меток cargo соберёт единицу заново. Вывод build.rs уходит вместе с ними: по его времени cargo судит, верны ли крейты,
/// которым он нужен, и со старым выводом оставил бы их прежними, хотя сам build.rs запустит.
fn forget(unit: &Path) -> io::Result<()> {
    for name in ["fingerprint", "run"] {
        match fs::remove_dir_all(unit.join(name)) {
            Err(error) if error.kind() != io::ErrorKind::NotFound => return Err(error),
            _ => {}
        }
    }
    Ok(())
}

fn parallel(items: &[PathBuf], work: impl Fn(&Path) -> io::Result<()> + Sync) -> io::Result<()> {
    let next = std::sync::atomic::AtomicUsize::new(0);
    std::thread::scope(|scope| {
        let threads: Vec<_> = (0..4)
            .map(|_| {
                scope.spawn(|| -> io::Result<()> {
                    while let Some(item) = items.get(next.fetch_add(1, std::sync::atomic::Ordering::Relaxed)) {
                        work(item)?;
                    }
                    Ok(())
                })
            })
            .collect();
        threads.into_iter().try_for_each(|thread| thread.join().unwrap_or_else(|_| Err(io::Error::other("сбой копирования"))))
    })
}

/// Копия со временем оригинала.
pub fn duplicate(from: &Path, to: &Path) -> io::Result<()> {
    if fs::symlink_metadata(from)?.is_symlink() {
        return std::os::unix::fs::symlink(fs::read_link(from)?, to);
    }
    fs::copy(from, to)?;
    File::options().write(true).open(to)?.set_modified(fs::metadata(from)?.modified()?)
}

/// kept — папка с такими же файлами, как в out: на них можно сослаться вместо копии.
fn tree(from: &Path, to: &Path, link: &dyn Fn(&Path) -> bool, kept: Option<&Path>) -> io::Result<()> {
    fs::create_dir_all(to)?;
    for entry in fs::read_dir(from)? {
        let entry = entry?;
        let (path, copy) = (entry.path(), to.join(entry.file_name()));
        if entry.file_type()?.is_dir() {
            tree(&path, &copy, link, kept)?;
        } else if link(&path) {
            // Другая файловая система или предел числа ссылок.
            fs::hard_link(&path, &copy).or_else(|_| duplicate(&path, &copy))?;
        } else {
            let same = kept.map(|kept| kept.join(entry.file_name())).filter(|same| {
                path.parent().is_some_and(|folder| folder.ends_with("out")) && record::stamp(same).is_some() && record::stamp(same) == record::stamp(&path)
            });
            if !same.is_some_and(|same| fs::hard_link(same, &copy).is_ok()) {
                duplicate(&path, &copy)?;
            }
        }
    }
    Ok(())
}

/// Инкрементальное состояние крейта: только завершённые сеансы. rustc не пишет в их файлы, кроме времени rmeta, а замок у каждой папки свой.
fn state(from: &Path, to: &Path) -> io::Result<()> {
    fs::create_dir_all(to)?;
    for entry in fs::read_dir(from)? {
        let entry = entry?;
        let name = entry.file_name();
        if name.to_string_lossy().ends_with("-working") {
            continue;
        }
        if entry.file_type()?.is_dir() {
            tree(&entry.path(), &to.join(&name), &|path| path.extension().is_none_or(|kind| kind != "rmeta"), None)?;
        } else {
            duplicate(&entry.path(), &to.join(&name))?;
        }
    }
    Ok(())
}
