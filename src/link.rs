//! Связывает sfah с тем, что им пользуется: импорт MSBuild уровня пользователя и скилл агентов.
//! Здесь же `doctor`, который объясняет, почему сборка не пойдёт через sfah.

use std::path::{Path, PathBuf};
use std::process::Command;
use std::{env, fs, io};

use serde::Serialize;

use crate::csharp::{self, Sdk};
use crate::protocol::Request;
use crate::{client, paths};

const TARGETS: &str = include_str!("sfah.targets");
const SKILL: &str = include_str!("../skills/software-factory-at-home/SKILL.md");
const SKILL_NAME: &str = "software-factory-at-home";

/// По этой строке узнаётся файл, созданный sfah: чужой `sfah.targets` не перезаписывается и не удаляется.
const OURS: &str = "Создано командой sfah link";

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
            "MSBuild не сообщил папку пользовательских расширений",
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
        io::Error::other(format!("MSBuild не прочитал {}: {line}", project.display()))
    })
}

fn property<'a>(answer: &'a serde_json::Value, name: &str) -> &'a str {
    answer["Properties"][name].as_str().unwrap_or("")
}

pub struct Change {
    pub targets: PathBuf,
    pub shim: PathBuf,
    /// Ложь, если всё уже было в нужном состоянии.
    pub changed: bool,
}

fn foreign(targets: &Path) -> io::Error {
    io::Error::other(format!(
        "{} создан не sfah, он не изменён: переименуйте его и повторите",
        targets.display()
    ))
}

pub fn link(sdk: &Sdk) -> io::Result<Change> {
    let shim = shim_path()?;
    let targets = targets_path(sdk)?;
    let present = fs::read_to_string(&targets);
    if let Ok(present) = &present
        && !present.contains(OURS)
    {
        return Err(foreign(&targets));
    }
    let exe = env::current_exe()?;
    let content = render(&shim);
    let shim_ready = shim_points_to(&shim, &exe);
    let changed = !shim_ready || present.ok().as_deref() != Some(content.as_str());

    if !shim_ready {
        install_shim(&shim, &exe)?;
    }
    if changed {
        let directory = targets.parent().unwrap_or(Path::new("."));
        fs::create_dir_all(directory)?;
        // MSBuild читает все файлы из ImportAfter, поэтому недописанный файл готовится этажом выше.
        let partial = directory
            .parent()
            .unwrap_or(directory)
            .join(format!("sfah.targets.{}", std::process::id()));
        fs::write(&partial, content)?;
        fs::rename(&partial, &targets)?;
    }
    Ok(Change {
        targets,
        shim,
        changed,
    })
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

fn render(shim: &Path) -> String {
    let directory = shim.parent().unwrap_or(Path::new("")).to_string_lossy();
    // Символы, которые MSBuild или XML понимают по-своему. `%` заменяется первым.
    let escaped = directory
        .replace('%', "%25")
        .replace(';', "%3B")
        .replace('$', "%24")
        .replace('@', "%40")
        .replace('\'', "%27")
        .replace('&', "&amp;")
        .replace('<', "&lt;");
    TARGETS
        .replace("{directory}", &escaped)
        .replace("{shim}", SHIM)
}

/// Удаляет только своё: импорт, созданный sfah, и подмену.
pub fn unlink(sdk: &Sdk) -> io::Result<Change> {
    let shim = shim_path()?;
    let targets = targets_path(sdk)?;
    let changed = match fs::read_to_string(&targets) {
        Ok(present) if present.contains(OURS) => {
            fs::remove_file(&targets)?;
            true
        }
        Ok(_) => return Err(foreign(&targets)),
        Err(error) if error.kind() == io::ErrorKind::NotFound => false,
        Err(error) => return Err(error),
    };
    let _ = fs::remove_file(&shim);
    let _ = fs::remove_file(shim.with_extension(paths::ORIGIN));
    Ok(Change {
        targets,
        shim,
        changed,
    })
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
                format!(".NET SDK не найден: {error}"),
                "установите .NET SDK или поправьте версию в global.json",
            ));
            return Ok(findings);
        }
    };
    environment(&mut findings);
    worker(&mut findings, &sdk);
    let linked = user_import(&mut findings, &sdk)?;
    match &selection {
        Ok(selection) => projects(&mut findings, &csharp::projects(&selection.target), linked)?,
        Err(reason) => findings.push(fine(format!("настройки проектов не проверены: {reason}"))),
    }
    if cfg!(windows) {
        findings.push(fine(
            "msbuild.exe из Visual Studio собирает своим csc: sfah работает только в dotnet build",
        ));
    }
    Ok(findings)
}

fn environment(findings: &mut Vec<Finding>) {
    let set = |name: &str| env::var_os(name).filter(|value| !value.is_empty());
    for name in ["CscToolExe", "CscToolPath"] {
        if set(name).is_some() {
            findings.push(problem(
                format!("переменная окружения {name} задаёт другой csc"),
                format!("unset {name}"),
            ));
        }
    }
    if set("SfahDisabled").is_some_and(|value| value.eq_ignore_ascii_case("true")) {
        findings.push(problem(
            "переменная окружения SfahDisabled=true отключает подмену",
            "unset SfahDisabled",
        ));
    }
    if set(client::DAEMON_MARK).is_some() {
        findings.push(problem(
            format!(
                "переменная окружения {} ломает подмену csc",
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
                "воркеры sfah не найдены, работает стоковый csc",
                "переустановите sfah или укажите папку воркеров в SFAH_WORKERS",
            )
        } else {
            problem(
                format!(
                    "нет воркера для .NET SDK {}, работает стоковый csc",
                    sdk.version
                ),
                format!(
                    "выберите в global.json версию, для которой есть воркер: {}",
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
                ".NET SDK {}: демон и воркер запускаются",
                sdk.version
            )),
            Some(error) => problem(error, format!("смотрите журналы в {}", log.display())),
        },
        Err(error) => problem(
            format!("демон не запускается: {error}"),
            format!(
                "смотрите {}; путь SFAH_HOME для сокета должен быть короче 80 символов",
                log.display()
            ),
        ),
    });
}

fn user_import(findings: &mut Vec<Finding>, sdk: &Sdk) -> io::Result<bool> {
    let (targets, shim) = (targets_path(sdk)?, shim_path()?);
    let name = targets.display();
    let finding = match fs::read_to_string(&targets) {
        Err(_) => problem(
            "sfah не подключён: сборки идут через стоковый csc",
            "sfah link",
        ),
        Ok(content) if !content.contains(OURS) => problem(
            format!("{name} создан не sfah"),
            "переименуйте этот файл и выполните sfah link",
        ),
        Ok(content) if content != render(&shim) => problem(
            format!("{name} от другой версии sfah или другой SFAH_HOME"),
            "sfah link",
        ),
        Ok(_) if !shim.exists() => problem(
            format!("подмены нет или она ведёт в никуда: {}", shim.display()),
            "sfah link",
        ),
        Ok(_) if !shim_points_to(&shim, &env::current_exe()?) => problem(
            format!("{} запускает другую сборку sfah", shim.display()),
            "sfah link",
        ),
        Ok(_) => fine(format!("подключён: {name}")),
    };
    let linked = finding.ok;
    findings.push(finding);
    Ok(linked)
}

/// Настройки, из-за которых отдельный проект обходит подмену. MSBuild спрашивается о каждом.
fn projects(findings: &mut Vec<Finding>, projects: &[PathBuf], linked: bool) -> io::Result<()> {
    let mut failed = false;
    for chunk in projects.chunks(4) {
        let results: Vec<io::Result<Vec<Finding>>> = std::thread::scope(|scope| {
            let started: Vec<_> = chunk
                .iter()
                .map(|project| scope.spawn(move || inspect(project, linked)))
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
            "проектов проверено: {}, их настройки не мешают",
            projects.len()
        )));
    }
    Ok(())
}

fn inspect(project: &Path, linked: bool) -> io::Result<Vec<Finding>> {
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
                "исправьте ошибку в проекте",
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
            "уберите это свойство из проекта, Directory.Build.* или Directory.Build.rsp",
        ));
    } else if !property(&answer, "CscToolPath").is_empty() && tool != SHIM
        || !tool.is_empty() && tool != SHIM
    {
        found.push(problem(
            format!("{name}: задан свой CscToolExe или CscToolPath"),
            "уберите эти свойства из проекта и Directory.Build.*",
        ));
    } else if linked && tool != SHIM && !toolset {
        let wildcard = property(
            &answer,
            "ImportUserLocationsByWildcardAfterMicrosoftCommonTargets",
        );
        found.push(problem(
            format!("{name}: импорт sfah не применяется"),
            if wildcard.eq_ignore_ascii_case("false") {
                "уберите ImportUserLocationsByWildcardAfterMicrosoftCommonTargets=false"
            } else {
                "проверьте, что это SDK-проект C#, и что Directory.Build.targets не меняет CscToolExe"
            },
        ));
    }
    if toolset {
        let package = "компилятор из пакета Microsoft.Net.Compilers.Toolset";
        found.push(if tool == SHIM {
            problem(
                format!("{name}: {package}, а sfah подменит его компилятором SDK"),
                "обновите пакет или задайте SfahDisabled=true в этом проекте",
            )
        } else {
            problem(
                format!("{name}: {package}, сборка идёт им, а не через sfah"),
                "уберите пакет, если компилятора SDK достаточно",
            )
        });
    }
    Ok(found)
}

pub struct Skill {
    pub path: PathBuf,
    pub changed: bool,
    /// Куда сохранён прежний, отличавшийся файл.
    pub backup: Option<PathBuf>,
}

/// Кладёт скилл туда, где его ищут Claude Code (`~/.claude/skills`) и Codex (`~/.agents/skills`).
pub fn install_skill() -> io::Result<Vec<Skill>> {
    let home = env::home_dir()
        .ok_or_else(|| io::Error::new(io::ErrorKind::NotFound, "не найдена домашняя папка"))?;
    let claude = env::var_os("CLAUDE_CONFIG_DIR")
        .filter(|value| !value.is_empty())
        .map_or_else(|| home.join(".claude"), PathBuf::from);
    [claude, home.join(".agents")]
        .into_iter()
        .map(|base| write_skill(base.join("skills").join(SKILL_NAME).join("SKILL.md")))
        .collect()
}

fn write_skill(path: PathBuf) -> io::Result<Skill> {
    let present = fs::read(&path).ok();
    let changed = present.as_deref() != Some(SKILL.as_bytes());
    let mut backup = None;
    if changed {
        if let Some(parent) = path.parent() {
            fs::create_dir_all(parent)?;
        }
        // Правки пользователя не теряются: прежние версии получают свободные имена.
        if let Some(present) = present {
            let free = (1..)
                .map(|n| path.with_file_name(format!("SKILL.md.bak{n}")))
                .find(|candidate| !candidate.exists())
                .unwrap_or_else(|| path.with_extension("bak"));
            fs::write(&free, present)?;
            backup = Some(free);
        }
        fs::write(&path, SKILL)?;
    }
    Ok(Skill {
        path,
        changed,
        backup,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rendered_targets_have_no_placeholders() {
        let text = render(Path::new("/home/a & b $x/.sfah/bin/sfah-csc"));
        assert!(text.contains("/home/a &amp; b %24x/.sfah/bin"));
        assert!(text.contains(OURS));
        assert!(!text.contains("{directory}") && !text.contains("{shim}"));
    }
}
