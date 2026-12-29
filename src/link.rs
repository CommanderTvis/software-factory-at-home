//! Подключает к sfah обычные сборки одного репозитория git. Файл импорта MSBuild лежит у пользователя и один на всех,
//! в нём список подключённых репозиториев. Здесь же `doctor`, который объясняет, почему сборка не пойдёт через sfah.

use std::path::{Path, PathBuf};
use std::process::Command;
use std::{env, fs, io};

use serde::Serialize;

use crate::advice::advise;
use crate::csharp::{self, Sdk};
use crate::protocol::Request;
use crate::repository::{self, Repository};
use crate::{client, paths};

const TARGETS: &str = include_str!("sfah.targets");

/// По этой строке узнаётся файл, созданный sfah: чужой `sfah.targets` не перезаписывается и не удаляется.
const OURS: &str = "Создано командой sfah link";

/// После этой строки в файле импорта идут подключённые репозитории.
const LIST: &str = "<!-- Подключённые репозитории, по строке на каждый. -->\n";
const ENTRY: &str = "    <SfahLinked Condition=";

/// Имя, под которым MSBuild запускает подмену. По нему программа узнаёт, что вызвана вместо csc.
pub const SHIM: &str = if cfg!(windows) {
    "sfah-csc.exe"
} else {
    "sfah-csc"
};

fn shim_path() -> io::Result<PathBuf> {
    Ok(paths::home()?.join("bin").join(SHIM))
}

/// Папку пользовательских расширений MSBuild вычисляет сам, и на разных системах она разная.
fn targets_path(sdk: &Sdk) -> io::Result<PathBuf> {
    let probe = paths::home()?.join("probe.proj");
    fs::create_dir_all(paths::home()?)?;
    fs::write(&probe, "<Project />\n")?;
    create_data_directory()?;
    let answer = evaluate(
        sdk,
        &probe,
        &[
            "-getProperty:MSBuildUserExtensionsPath",
            "-getProperty:MSBuildToolsVersion",
        ],
    )?;
    let (extensions, version) = (
        property(&answer, "MSBuildUserExtensionsPath"),
        property(&answer, "MSBuildToolsVersion"),
    );
    if extensions.is_empty() || version.is_empty() {
        return Err(io::Error::other(
            "MSBuild did not name the folder of user extensions",
        ));
    }
    // На macOS и Linux MSBuild возвращает этот путь со смешанными разделителями.
    let extensions = if cfg!(windows) {
        extensions.to_owned()
    } else {
        extensions.replace('\\', "/")
    };
    Ok(Path::new(&extensions)
        .join(version)
        .join("Microsoft.Common.targets/ImportAfter/sfah.targets"))
}

/// Пока в Linux нет `~/.local/share`, MSBuild считает папкой пользовательских расширений папку внутри SDK.
fn create_data_directory() -> io::Result<()> {
    if cfg!(all(unix, not(target_os = "macos"))) {
        let directory = env::var_os("XDG_DATA_HOME")
            .filter(|value| !value.is_empty())
            .map(PathBuf::from)
            .or_else(|| env::home_dir().map(|home| home.join(".local/share")));
        if let Some(directory) = directory {
            fs::create_dir_all(directory)?;
        }
    }
    Ok(())
}

/// Свойства проекта, как их видит MSBuild. Ключей должно быть не меньше двух: один он печатает без JSON.
fn evaluate(sdk: &Sdk, project: &Path, arguments: &[&str]) -> io::Result<serde_json::Value> {
    let run = || {
        Command::new(&sdk.dotnet)
            .arg("msbuild")
            .arg(project)
            // Иначе MSBuild 11 оставляет после себя в памяти сервер.
            .arg("-nodeReuse:false")
            .args(arguments)
            .current_dir(project.parent().unwrap_or(Path::new(".")))
            .output()
    };
    let mut output = run()?;
    // MSBuild 11 в новой домашней папке иногда молча падает при первом запуске: гонка при создании
    // `~/.dotnet/corefx/Runtime/SharedMemory`, отчёт остаётся в /tmp/MSBuildTemp*. Повтор проходит.
    if !output.status.success() && output.stdout.iter().all(u8::is_ascii_whitespace) {
        output = run()?;
    }
    serde_json::from_slice(&output.stdout).map_err(|_| {
        let text = String::from_utf8_lossy(&output.stdout).into_owned()
            + &String::from_utf8_lossy(&output.stderr);
        let line = text
            .lines()
            .find(|line| line.contains("error"))
            .unwrap_or_else(|| text.trim());
        io::Error::other(format!(
            "MSBuild did not read {}: {line}",
            project.display()
        ))
    })
}

fn property<'a>(answer: &'a serde_json::Value, name: &str) -> &'a str {
    answer["Properties"][name].as_str().unwrap_or("")
}

pub struct Change {
    /// Общая папка git репозитория.
    pub repository: PathBuf,
    pub targets: PathBuf,
    /// Ложь, если всё уже было в нужном состоянии.
    pub changed: bool,
    /// Сколько репозиториев подключено после команды.
    pub linked: usize,
}

fn foreign(targets: &Path) -> io::Error {
    advise(
        format!(
            "{} was not created by sfah and stays as it is",
            targets.display()
        ),
        format!("rename {} and repeat the command", targets.display()),
    )
}

/// Записывает, где лежит файл импорта: `status` и `unlink` узнают это, не спрашивая MSBuild.
fn record() -> io::Result<PathBuf> {
    Ok(paths::home()?.join("import"))
}

fn recorded() -> Option<PathBuf> {
    let path = PathBuf::from(fs::read_to_string(record().ok()?).ok()?);
    path.is_file().then_some(path)
}

/// Команды разных агентов меняют общий файл по очереди. Блокировка держится, пока открыт возвращённый файл.
fn lock() -> io::Result<fs::File> {
    let file = fs::File::create(paths::home()?.join("link.lock"))?;
    file.lock()?;
    Ok(file)
}

/// Файл импорта целиком. Пустая строка, если его нет.
fn read(targets: &Path) -> io::Result<String> {
    match fs::read_to_string(targets) {
        Ok(text) if text.contains(OURS) => Ok(text),
        Ok(_) => Err(foreign(targets)),
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(String::new()),
        Err(error) => Err(error),
    }
}

/// MSBuild читает все файлы из ImportAfter, поэтому недописанный файл готовится этажом выше.
fn write(targets: &Path, content: &str) -> io::Result<()> {
    let directory = targets.parent().unwrap_or(Path::new("."));
    fs::create_dir_all(directory)?;
    let partial = directory
        .parent()
        .unwrap_or(directory)
        .join(format!("sfah.targets.{}", std::process::id()));
    fs::write(&partial, content)?;
    fs::rename(&partial, targets)
}

/// Репозитории из файла импорта. Одна строка условия на каждый, путь в ней в последних кавычках.
fn repositories(content: &str) -> Vec<PathBuf> {
    content
        .lines()
        .filter(|line| line.starts_with(ENTRY))
        .filter_map(|line| Some(unescape(line.rsplit('\'').nth(1)?).into()))
        .collect()
}

fn is_linked(repositories: &[PathBuf], repository: &Repository) -> bool {
    repositories.contains(&repository.git)
        || cfg!(any(windows, target_os = "macos"))
            && repositories.iter().any(|known| {
                known.to_string_lossy().to_lowercase()
                    == repository.git.to_string_lossy().to_lowercase()
            })
}

pub fn link(sdk: &Sdk, repository: &Repository) -> io::Result<Change> {
    let shim = shim_path()?;
    let targets = targets_path(sdk)?;
    let exe = env::current_exe()?;
    let _lock = lock()?;
    let present = read(&targets)?;
    let mut linked = repositories(&present);
    // Удалённые с диска репозитории из списка уходят.
    linked.retain(|git| git.exists());
    // MSBuild сравнивает пути как текст, поэтому рядом с настоящим путём нужен и тот, которым пользуются здесь.
    for git in [&repository.real, &repository.git] {
        if git.to_str().is_none() {
            return Err(advise(
                format!("the path is not UTF-8: {}", git.display()),
                "sfah check works anyway, dotnet build uses stock csc",
            ));
        }
        if !linked.contains(git) {
            linked.push(git.clone());
        }
    }
    let content = render(&shim, &linked);
    let shim_ready = shim_points_to(&shim, &exe);
    let changed = !shim_ready || present != content;
    if !shim_ready {
        install_shim(&shim, &exe)?;
    }
    if present != content {
        write(&targets, &content)?;
    }
    fs::write(record()?, targets.to_string_lossy().as_bytes())?;
    Ok(Change {
        repository: repository.git.clone(),
        targets,
        changed,
        linked: count(&linked),
    })
}

/// Готовая к работе подмена csc: её же вызывает сборка, которую записывает `sfah test`.
pub fn shim() -> io::Result<PathBuf> {
    let (shim, exe) = (shim_path()?, paths::program()?);
    if !shim_points_to(&shim, &exe) {
        let _lock = lock()?;
        install_shim(&shim, &exe)?;
    }
    Ok(shim)
}

/// Один репозиторий может стоять в списке под двумя путями.
fn count(linked: &[PathBuf]) -> usize {
    let mut real: Vec<_> = linked.iter().map(|git| repository::real(git)).collect();
    real.sort();
    real.dedup();
    real.len()
}

/// Подключён ли репозиторий, без вопросов к MSBuild.
pub fn linked(repository: &Repository) -> bool {
    recorded()
        .and_then(|targets| fs::read_to_string(targets).ok())
        .is_some_and(|content| is_linked(&repositories(&content), repository))
        && shim_path().is_ok_and(|shim| shim.exists())
}

/// Стоит ли первым в `PATH` подменённый `dotnet` из `sfah front` и не выключен ли он.
pub fn front_serves_builds() -> bool {
    if env::var("SFAH_BUILD").is_ok_and(|value| value == "off" || value == "0") {
        return false;
    }
    let name = if cfg!(windows) {
        "dotnet.exe"
    } else {
        "dotnet"
    };
    let Some(path_var) = env::var_os("PATH") else {
        return false;
    };
    let Some(first) = env::split_paths(&path_var)
        .map(|folder| folder.join(name))
        .find(|candidate| candidate.is_file())
    else {
        return false;
    };
    if let Ok(home) = paths::home() {
        let front = home.join("front").join(name);
        if first == front
            || fs::canonicalize(&first)
                .ok()
                .zip(fs::canonicalize(&front).ok())
                .is_some_and(|(a, b)| a == b)
        {
            return true;
        }
    }
    env::current_exe()
        .and_then(fs::canonicalize)
        .ok()
        .zip(fs::canonicalize(&first).ok())
        .is_some_and(|(mine, found)| mine == found)
}

fn shim_points_to(shim: &Path, exe: &Path) -> bool {
    if cfg!(windows) {
        // Здесь это копия: сравниваются сами файлы и записанный рядом путь оригинала.
        return fs::read_to_string(shim.with_extension(paths::ORIGIN))
            .is_ok_and(|origin| Path::new(&origin) == exe)
            && fs::read(shim)
                .ok()
                .is_some_and(|copy| fs::read(exe).ok() == Some(copy));
    }
    fs::read_link(shim).is_ok_and(|target| target == exe)
}

/// Замена переименованием: идущая сборка видит либо старую подмену, либо новую.
fn install_shim(shim: &Path, exe: &Path) -> io::Result<()> {
    if let Some(parent) = shim.parent() {
        fs::create_dir_all(parent)?;
    }
    let partial = shim.with_extension(std::process::id().to_string());
    let _ = fs::remove_file(&partial);
    #[cfg(unix)]
    std::os::unix::fs::symlink(exe, &partial)?;
    #[cfg(windows)]
    {
        // Копия не знает, где лежат воркеры. Путь оригинала появляется раньше неё: прежняя копия с ним тоже работает.
        fs::write(&partial, exe.to_string_lossy().as_bytes())?;
        fs::rename(&partial, shim.with_extension(paths::ORIGIN))?;
        fs::copy(exe, &partial)?;
    }
    fs::rename(&partial, shim)
}

fn render(shim: &Path, repositories: &[PathBuf]) -> String {
    let directory = shim.parent().unwrap_or(Path::new("")).to_string_lossy();
    let entries: String = repositories
        .iter()
        .map(|git| {
            let git = escape(&git.to_string_lossy());
            // `==` в MSBuild не различает регистр, а на Linux это разные папки.
            let condition = if cfg!(any(windows, target_os = "macos")) {
                format!("'$(_SfahGit)' == '{git}'")
            } else {
                format!("$(_SfahGit.Equals('{git}'))")
            };
            format!("{ENTRY}\"{condition}\">true</SfahLinked>\n")
        })
        .collect();
    TARGETS
        .replace("{directory}", &escape(&directory))
        .replace("{shim}", SHIM)
        .replace(LIST, &format!("{LIST}{entries}"))
}

/// Символы, которые по-своему понимают MSBuild, его функции или XML.
fn escape(path: &str) -> String {
    let mut result = String::new();
    for character in path.chars() {
        if "%;$@'\"(),`&<>*?".contains(character) || character.is_ascii_control() {
            result.push_str(&format!("%{:02X}", character as u32));
        } else {
            result.push(character);
        }
    }
    result
}

fn unescape(text: &str) -> String {
    let mut parts = text.split('%');
    let mut result = parts.next().unwrap_or_default().to_owned();
    for part in parts {
        let code = part
            .get(..2)
            .and_then(|hex| u8::from_str_radix(hex, 16).ok());
        match code {
            Some(code) => {
                result.push(code.into());
                result.push_str(&part[2..]);
            }
            None => result.push_str(part),
        }
    }
    result
}

/// Файл импорта, чтобы его убрать. Если записи нет, например удалили `~/.sfah`, путь называет MSBuild.
fn import(sdk: impl FnOnce() -> io::Result<Sdk>) -> io::Result<PathBuf> {
    recorded().map_or_else(|| targets_path(&sdk()?), Ok)
}

/// Отключает один репозиторий. С последним уходят файл импорта и подмена.
pub fn unlink(
    sdk: impl FnOnce() -> io::Result<Sdk>,
    repository: &Repository,
) -> io::Result<Change> {
    let targets = import(sdk)?;
    let _lock = lock()?;
    let present = read(&targets)?;
    let before = repositories(&present);
    let mut linked = before.clone();
    linked.retain(|git| git.exists() && repository::real(git) != repository.real);
    if linked.is_empty() {
        remove(&targets)?;
    } else if linked != before {
        write(&targets, &render(&shim_path()?, &linked))?;
    }
    Ok(Change {
        repository: repository.git.clone(),
        targets,
        changed: is_linked(&before, repository) || before.contains(&repository.real),
        linked: count(&linked),
    })
}

/// Удаляет только своё: импорт, созданный sfah, и подмену.
fn remove(targets: &Path) -> io::Result<()> {
    if !read(targets)?.is_empty() {
        fs::remove_file(targets)?;
        // Папки могла создать эта же программа. Непустые система удалить не даст.
        for directory in targets.ancestors().skip(1).take(5) {
            if fs::remove_dir(directory).is_err() {
                break;
            }
        }
    }
    let shim = shim_path()?;
    for file in [shim.with_extension(paths::ORIGIN), shim, record()?] {
        let _ = fs::remove_file(file);
    }
    Ok(())
}

/// Одна проверка `doctor`. Без `fix` всё в порядке.
#[derive(Serialize)]
pub struct Finding {
    pub ok: bool,
    pub text: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub fix: Option<String>,
}

fn fine(text: impl Into<String>) -> Finding {
    Finding {
        ok: true,
        text: text.into(),
        fix: None,
    }
}

fn problem(text: impl Into<String>, fix: impl Into<String>) -> Finding {
    Finding {
        ok: false,
        text: text.into(),
        fix: Some(fix.into()),
    }
}

/// Все причины, по которым `dotnet build` в этой папке не пойдёт через sfah.
pub fn doctor(cwd: &Path) -> io::Result<Vec<Finding>> {
    let mut findings = Vec::new();
    let selection = csharp::select(cwd);
    let directory = selection
        .as_ref()
        .ok()
        .and_then(|s| s.target.parent())
        .unwrap_or(cwd);
    let sdk = match Sdk::find(directory) {
        Ok(sdk) => sdk,
        Err(error) => {
            findings.push(problem(
                format!(".NET SDK not found: {error}"),
                "a .NET SDK is needed, or another version in global.json",
            ));
            return Ok(findings);
        }
    };
    environment(&mut findings);
    worker(&mut findings, &sdk);
    let linked = user_import(&mut findings, &sdk, cwd)?;
    match &selection {
        Ok(selection) => projects(&mut findings, &csharp::projects(&selection.target), &linked)?,
        Err(reason) => findings.push(fine(format!("project settings were not checked: {reason}"))),
    }
    if cfg!(windows) {
        findings.push(fine(
            "msbuild.exe of Visual Studio uses its own csc: sfah works only in dotnet build",
        ));
    }
    Ok(findings)
}

fn environment(findings: &mut Vec<Finding>) {
    let set = |name: &str| env::var_os(name).filter(|value| !value.is_empty());
    for name in ["CscToolExe", "CscToolPath"] {
        if set(name).is_some() {
            findings.push(problem(
                format!("the environment variable {name} sets another csc"),
                format!("unset {name}"),
            ));
        }
    }
    if set("SfahDisabled").is_some_and(|value| value.eq_ignore_ascii_case("true")) {
        findings.push(problem(
            "the environment variable SfahDisabled=true turns sfah off",
            "unset SfahDisabled",
        ));
    }
    if set(client::DAEMON_MARK).is_some() {
        findings.push(problem(
            format!(
                "the environment variable {} breaks the stand-in for csc",
                client::DAEMON_MARK
            ),
            format!("unset {}", client::DAEMON_MARK),
        ));
    }
}

/// Есть ли воркер для этого SDK, запускается ли демон и сам воркер.
fn worker(findings: &mut Vec<Finding>, sdk: &Sdk) {
    let Some(spec) = sdk.worker() else {
        let installed: Vec<_> = paths::workers()
            .and_then(|directory| fs::read_dir(directory).ok())
            .into_iter()
            .flatten()
            .flatten()
            .filter_map(|entry| {
                entry
                    .file_name()
                    .to_str()?
                    .strip_prefix("roslyn-")
                    .map(str::to_owned)
            })
            .collect();
        findings.push(if installed.is_empty() {
            problem(
                "the workers of sfah are not found, stock csc is used",
                "install sfah again, or set the folder of the workers in SFAH_WORKERS",
            )
        } else {
            problem(
                format!("no worker for .NET SDK {}, stock csc is used", sdk.version),
                format!(
                    "dotnet build works as before; versions with a worker: {}",
                    installed.join(", ")
                ),
            )
        });
        return;
    };
    let response = client::request(&Request {
        op: "stats".into(),
        worker: Some(spec),
        ..Request::default()
    });
    let log = paths::home().map_or_else(|_| "logs".into(), |home| home.join("logs"));
    findings.push(match response {
        Ok(response) => match response.error {
            None => fine(format!(
                ".NET SDK {}: the daemon and the worker start",
                sdk.version
            )),
            Some(error) => problem(error, format!("read the logs in {}", log.display())),
        },
        Err(error) => problem(
            format!("the daemon does not start: {error}"),
            format!("read {}", log.display()),
        ),
    });
}

/// Подключён ли репозиторий этой папки. Возвращает подключённые, если импорт исправен.
fn user_import(
    findings: &mut Vec<Finding>,
    sdk: &Sdk,
    cwd: &Path,
) -> io::Result<Option<Vec<PathBuf>>> {
    let Some(repository) = Repository::find(cwd) else {
        findings.push(problem(
            format!(
                "{} is not in a git repository: dotnet build here uses stock csc",
                cwd.display()
            ),
            "nothing to do, sfah check works outside git too; only a repository can be linked",
        ));
        return Ok(None);
    };
    let (targets, shim) = (targets_path(sdk)?, shim_path()?);
    let name = targets.display();
    let git = repository.git.display();
    let content = match read(&targets) {
        Ok(content) => content,
        Err(_) => {
            findings.push(problem(
                format!("{name} was not created by sfah"),
                format!("rename {name} and run sfah link"),
            ));
            return Ok(None);
        }
    };
    let linked = repositories(&content);
    let finding = if !is_linked(&linked, &repository) {
        problem(
            format!("repository {git} is not linked: dotnet build uses stock csc"),
            "sfah link",
        )
    } else if content != render(&shim, &linked) {
        problem(
            format!("{name} is from another version of sfah or another SFAH_HOME"),
            "sfah link",
        )
    } else if !shim.exists() {
        problem(
            format!(
                "the stand-in for csc is missing or leads nowhere: {}",
                shim.display()
            ),
            "sfah link",
        )
    } else if !shim_points_to(&shim, &env::current_exe()?) {
        problem(
            format!("{} runs another build of sfah", shim.display()),
            "sfah link",
        )
    } else {
        fine(format!("repository {git} is linked: {name}"))
    };
    let ready = finding.ok;
    findings.push(finding);
    Ok(ready.then_some(linked))
}

/// Настройки, из-за которых отдельный проект обходит подмену. MSBuild спрашивается о каждом.
fn projects(
    findings: &mut Vec<Finding>,
    projects: &[PathBuf],
    linked: &Option<Vec<PathBuf>>,
) -> io::Result<()> {
    let mut failed = false;
    for chunk in projects.chunks(4) {
        let results: Vec<io::Result<Vec<Finding>>> = std::thread::scope(|scope| {
            let started: Vec<_> = chunk
                .iter()
                .map(|project| scope.spawn(move || inspect(project, linked.as_deref())))
                .collect();
            started
                .into_iter()
                .map(|thread| thread.join().unwrap_or_else(|_| Ok(Vec::new())))
                .collect()
        });
        for result in results {
            for finding in result? {
                failed = true;
                findings.push(finding);
            }
        }
    }
    if !failed && !projects.is_empty() {
        findings.push(fine(format!(
            "projects checked: {}, their settings do not interfere",
            projects.len()
        )));
    }
    Ok(())
}

fn inspect(project: &Path, linked: Option<&[PathBuf]>) -> io::Result<Vec<Finding>> {
    let directory = project.parent().unwrap_or(Path::new("."));
    let sdk = Sdk::find(directory)?;
    let ask = |framework: Option<&str>| {
        let framework = framework.map(|f| format!("-property:TargetFramework={f}"));
        let mut arguments = vec![
            "-getProperty:CscToolExe",
            "-getProperty:CscToolPath",
            "-getProperty:SfahDisabled",
            "-getProperty:TargetFrameworks",
            "-getProperty:ImportUserLocationsByWildcardAfterMicrosoftCommonTargets",
            "-getItem:PackageReference",
        ];
        arguments.extend(framework.as_deref());
        evaluate(&sdk, project, &arguments)
    };
    let name = project.display();
    let mut answer = match ask(None) {
        Ok(answer) => answer,
        Err(error) => {
            return Ok(vec![problem(
                error.to_string(),
                "fix the error in the project",
            )]);
        }
    };
    // Во внешней сборке проекта с несколькими TargetFramework общих targets нет.
    if let Some(first) = property(&answer, "TargetFrameworks")
        .split(';')
        .find(|f| !f.is_empty())
        .map(str::to_owned)
    {
        answer = ask(Some(&first))?;
    }

    let mut found = Vec::new();
    let tool = property(&answer, "CscToolExe");
    let toolset = answer["Items"]["PackageReference"]
        .as_array()
        .is_some_and(|items| {
            items.iter().any(|item| {
                item["Identity"]
                    .as_str()
                    .is_some_and(|id| id.eq_ignore_ascii_case("Microsoft.Net.Compilers.Toolset"))
            })
        });
    if property(&answer, "SfahDisabled").eq_ignore_ascii_case("true") {
        found.push(problem(
            format!("{name}: SfahDisabled=true"),
            "remove this property from the project, Directory.Build.* or Directory.Build.rsp",
        ));
    } else if !property(&answer, "CscToolPath").is_empty() && tool != SHIM
        || !tool.is_empty() && tool != SHIM
    {
        found.push(problem(
            format!("{name}: sets its own CscToolExe or CscToolPath"),
            "remove these properties from the project and Directory.Build.*",
        ));
    } else if let Some(linked) = linked
        && tool != SHIM
        && !toolset
    {
        if let Some(own) = Repository::find(directory)
            && !is_linked(linked, &own)
        {
            // Подмодуль или соседний репозиторий того же решения.
            return Ok(vec![problem(
                format!(
                    "{name}: a project of another repository, {}",
                    own.git.display()
                ),
                format!("(cd {} && sfah link)", quoted(directory)),
            )]);
        }
        let wildcard = property(
            &answer,
            "ImportUserLocationsByWildcardAfterMicrosoftCommonTargets",
        );
        found.push(problem(
            format!("{name}: the import of sfah does not apply"),
            if wildcard.eq_ignore_ascii_case("false") {
                "remove ImportUserLocationsByWildcardAfterMicrosoftCommonTargets=false"
            } else {
                "make sure that it is an SDK-style C# project and that Directory.Build.targets does not change CscToolExe"
            },
        ));
    }
    if toolset {
        let package = "the compiler comes from the package Microsoft.Net.Compilers.Toolset";
        found.push(if tool == SHIM {
            problem(
                format!(
                    "{name}: {package}, and sfah would replace it with the compiler of the SDK"
                ),
                "update the package or set SfahDisabled=true in this project",
            )
        } else {
            problem(
                format!("{name}: {package}, the build uses it and not sfah"),
                "nothing to do; without the package the build would go through sfah",
            )
        });
    }
    Ok(found)
}

/// Путь для команды, которую агент выполнит как есть.
fn quoted(path: &Path) -> String {
    let path = path.display().to_string();
    if path.contains(' ') {
        format!("\"{path}\"")
    } else {
        path
    }
}

/// Файл, который установщик кладёт рядом с программой. В нём путь ссылки на неё.
const INSTALLED: &str = "installed";

/// Удаляет всё, что появилось с sfah: подключения всех репозиториев, состояние и саму программу.
/// Возвращает удалённое и то, что осталось сделать, если программу ставил не установщик.
pub fn uninstall(
    sdk: impl FnOnce() -> io::Result<Sdk>,
) -> io::Result<(Vec<PathBuf>, Option<String>)> {
    let home = paths::home()?;
    let program = paths::program()?;
    let mut removed = Vec::new();
    // Без записи и без .NET SDK импорт не найти, но и подмены без SDK нет.
    if let Ok(targets) = import(sdk) {
        let _lock = lock()?;
        // Чужой файл с этим именем остаётся на месте.
        if targets.exists() && remove(&targets).is_ok() {
            removed.push(targets);
        }
    }
    if let Some(sockets) = paths::daemon_endpoint(&home)
        .ok()
        .as_deref()
        .and_then(|endpoint| Path::new(endpoint).parent())
        .filter(|sockets| cfg!(unix) && !sockets.starts_with(&home))
    {
        let _ = fs::remove_dir(sockets);
    }
    // Папку завёл sfah (`paths::home`), но с тех пор в неё могли положить и чужое: удаляются только свои имена.
    for name in [
        "bin",
        "cache",
        "gradle",
        "gradle-dists",
        "gradle-native",
        "logs",
        "maven",
        "run",
        "tmp",
    ] {
        remove_all(&home.join(name))?;
    }
    for name in ["probe.proj", "link.lock", paths::OWNED] {
        let _ = fs::remove_file(home.join(name));
    }
    if fs::remove_dir(&home).is_ok() {
        removed.push(home);
    }

    let root = program.parent().and_then(Path::parent);
    let Some((root, link)) = root.and_then(|root| {
        let link = fs::read_to_string(root.join(INSTALLED)).ok()?;
        Some((root, PathBuf::from(link.trim_end_matches('\n'))))
    }) else {
        let left = if cfg!(windows) {
            "the program itself, winget uninstall removes it".to_owned()
        } else {
            format!(
                "the program, because install.sh did not install it: {}",
                program.display()
            )
        };
        return Ok((removed, Some(left)));
    };
    if fs::canonicalize(&link).is_ok_and(|target| target == program) {
        fs::remove_file(&link)?;
        removed.push(link);
    }
    remove_all(root)?;
    removed.push(root.to_path_buf());
    Ok((removed, None))
}

fn remove_all(directory: &Path) -> io::Result<()> {
    match fs::remove_dir_all(directory) {
        Err(error) if error.kind() != io::ErrorKind::NotFound => Err(error),
        _ => Ok(()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rendered_targets_keep_the_repositories() {
        let repositories: Vec<PathBuf> =
            ["/home/a & b $x/%41 'q' (1), `;@.git", "/дом/проект/.git"]
                .map(PathBuf::from)
                .into();
        let text = render(
            Path::new("/home/a & b $x/.sfah/bin/sfah-csc"),
            &repositories,
        );
        assert!(text.contains("/home/a %26 b %24x/.sfah/bin"));
        assert!(text.contains(OURS) && text.contains(LIST));
        assert!(!text.contains("{directory}") && !text.contains("{shim}"));
        assert_eq!(super::repositories(&text), repositories);
        assert!(super::repositories(TARGETS).is_empty());
    }
}
