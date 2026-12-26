//! Адаптер Kotlin: находит сборку Gradle, JDK для воркера и отвечает за воркер, когда тот не берётся, — запускает саму Gradle.

use std::collections::BTreeMap;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::{env, fs, io};

use crate::advice::advise;
use crate::csharp::which;
use crate::paths;
use crate::protocol::WorkerSpec;
use crate::report::{Diagnostic, Severity};

/// Самая старая Java, на которой работает воркер.
const OLDEST: u32 = 21;
/// Состояния модулей на диске: дальше удаляются давно не нужные.
const DISK_MB: u64 = 8 * 1024;
/// На сколько папок вниз искать сборку.
const DEPTH: usize = 4;
const SETTINGS: [&str; 2] = ["settings.gradle.kts", "settings.gradle"];
const SCRIPTS: [&str; 2] = ["build.gradle.kts", "build.gradle"];

#[derive(Debug, PartialEq)]
pub struct Selection {
    /// Корневая папка сборки Gradle.
    pub root: PathBuf,
    /// Диагностики показываются только для этого файла или папки.
    pub only: Option<PathBuf>,
}

/// Файл, по которому понятно, что спрашивают про Kotlin.
pub fn is_source(path: &Path) -> bool {
    matches!(
        path.extension().and_then(|e| e.to_str()),
        Some("kt" | "kts" | "java" | "gradle")
    )
}

/// Сборка Gradle с Kotlin для абсолютного пути: в самой папке, выше неё до корня worktree или единственная ниже.
pub fn select(path: &Path) -> Result<Option<Selection>, String> {
    let directory = if path.is_file() {
        path.parent().unwrap_or(path)
    } else {
        path
    };
    if let Some(root) = above(directory) {
        let only = (root != path && !is_script(path)).then(|| path.to_path_buf());
        return Ok(has_kotlin(&root).then_some(Selection { root, only }));
    }
    if path.is_file() {
        return Ok(None);
    }
    let mut level = vec![path.to_path_buf()];
    for _ in 0..DEPTH {
        level = level.iter().flat_map(|d| subdirectories(d)).collect();
        for names in [SETTINGS, SCRIPTS] {
            let mut found: Vec<_> = level
                .iter()
                .filter(|d| script(d, names).is_some() && has_kotlin(d))
                .cloned()
                .collect();
            found.sort();
            match found.len() {
                0 => {}
                1 => {
                    return Ok(Some(Selection {
                        root: found.remove(0),
                        only: None,
                    }));
                }
                _ => {
                    let names: Vec<_> = found.iter().map(|p| p.display().to_string()).collect();
                    return Err(format!(
                        "several Gradle builds match, name one: sfah check <folder>\n  {}",
                        names.join("\n  ")
                    ));
                }
            }
        }
    }
    Ok(None)
}

/// Главный файл сборки: им она названа в ответе.
pub fn entry(root: &Path) -> PathBuf {
    script(root, SETTINGS)
        .or_else(|| script(root, SCRIPTS))
        .unwrap_or_else(|| root.to_path_buf())
}

/// Лежит ли путь там, куда проверка не заглядывает: в тестах или в коде самой сборки.
pub fn is_unchecked(root: &Path, path: &Path) -> bool {
    let Ok(inside) = path.strip_prefix(root) else {
        return false;
    };
    let parts: Vec<_> = inside.iter().map(|p| p.to_string_lossy()).collect();
    parts.first().is_some_and(|p| p == "buildSrc")
        || parts.windows(2).any(|pair| {
            pair[0] == "src" && {
                let set = pair[1].to_lowercase();
                set.ends_with("test") || set.starts_with("test")
            }
        })
}

fn is_script(path: &Path) -> bool {
    path.file_name()
        .and_then(|n| n.to_str())
        .is_some_and(|n| SETTINGS.contains(&n) || SCRIPTS.contains(&n))
}

fn script(directory: &Path, names: [&str; 2]) -> Option<PathBuf> {
    names
        .map(|name| directory.join(name))
        .into_iter()
        .find(|p| p.is_file())
}

/// Ближайшая папка с settings.gradle, а без него самая верхняя с build.gradle.
fn above(start: &Path) -> Option<PathBuf> {
    let worktree = paths::worktree_root(start);
    let limit = worktree.join(".git").exists();
    let mut directories = Vec::new();
    for directory in start.ancestors() {
        directories.push(directory);
        if limit && directory == worktree {
            break;
        }
    }
    directories
        .iter()
        .find(|d| script(d, SETTINGS).is_some())
        .or_else(|| {
            directories
                .iter()
                .rev()
                .find(|d| script(d, SCRIPTS).is_some())
        })
        .map(|d| d.to_path_buf())
}

fn subdirectories(directory: &Path) -> Vec<PathBuf> {
    fs::read_dir(directory)
        .into_iter()
        .flatten()
        .flatten()
        .filter(|entry| entry.file_type().is_ok_and(|kind| kind.is_dir()))
        .filter(|entry| {
            let name = entry.file_name();
            let name = name.to_string_lossy();
            !name.starts_with('.')
                && !matches!(
                    name.as_ref(),
                    "build" | "bin" | "obj" | "node_modules" | "artifacts"
                )
        })
        .map(|entry| entry.path())
        .collect()
}

/// Есть ли в сборке хоть один .kt. Обычно он находится сразу.
fn has_kotlin(root: &Path) -> bool {
    let mut left = vec![root.to_path_buf()];
    while let Some(directory) = left.pop() {
        let found = fs::read_dir(&directory)
            .into_iter()
            .flatten()
            .flatten()
            .any(|entry| Path::new(&entry.file_name()).extension() == Some("kt".as_ref()));
        if found {
            return true;
        }
        left.extend(subdirectories(&directory));
    }
    false
}

// JDK

/// Основная версия Java из файла `release` в её папке.
fn version(home: &Path) -> Option<u32> {
    let text = fs::read_to_string(home.join("release")).ok()?;
    let line = text
        .lines()
        .find_map(|line| line.strip_prefix("JAVA_VERSION="))?;
    let number = line.trim_matches('"');
    let number = number.strip_prefix("1.").unwrap_or(number);
    number.split(['.', '-', '+']).next()?.parse().ok()
}

fn java(home: &Path) -> PathBuf {
    home.join(if cfg!(windows) {
        "bin/java.exe"
    } else {
        "bin/java"
    })
}

fn is_jdk(home: &Path) -> bool {
    java(home).is_file() && home.join("lib/modules").is_file()
}

/// Java, которую взял бы сам `gradlew`: из `JAVA_HOME`, иначе из PATH.
fn current() -> Option<PathBuf> {
    if let Some(home) = env::var_os("JAVA_HOME").filter(|home| !home.is_empty()) {
        return Some(home.into());
    }
    let java = which("java")?;
    // На macOS это заглушка: без установленной Java она только предлагает её скачать.
    if cfg!(target_os = "macos") && java == Path::new("/usr/bin/java") {
        return None;
    }
    let real = fs::canonicalize(java).ok()?;
    Some(real.parent()?.parent()?.to_path_buf())
}

/// Все JDK, которые удалось найти: там, куда их кладут установщики, и там, где их ищет Gradle.
fn installed() -> Vec<PathBuf> {
    let mut found: Vec<PathBuf> = current().into_iter().collect();
    let home = env::home_dir().unwrap_or_default();
    let gradle =
        env::var_os("GRADLE_USER_HOME").map_or_else(|| home.join(".gradle"), PathBuf::from);
    let sdkman = env::var_os("SDKMAN_DIR").map_or_else(|| home.join(".sdkman"), PathBuf::from);
    let mise =
        env::var_os("MISE_DATA_DIR").map_or_else(|| home.join(".local/share/mise"), PathBuf::from);
    for folder in [
        sdkman.join("candidates/java"),
        gradle.join("jdks"),
        home.join(".jdks"),
        mise.join("installs/java"),
        home.join(".asdf/installs/java"),
        "/usr/lib/jvm".into(),
        "/opt/java".into(),
        home.join("Library/Java/JavaVirtualMachines"),
        "/Library/Java/JavaVirtualMachines".into(),
        "/opt/homebrew/opt".into(),
    ] {
        for entry in fs::read_dir(&folder).into_iter().flatten().flatten() {
            let is_java = !folder.ends_with("homebrew/opt")
                || entry.file_name().to_string_lossy().starts_with("openjdk");
            if is_java {
                found.push(entry.path());
            }
        }
    }
    let properties = fs::read_to_string(gradle.join("gradle.properties")).unwrap_or_default();
    found.extend(
        properties
            .lines()
            .filter_map(|line| {
                line.trim()
                    .strip_prefix("org.gradle.java.installations.paths")
            })
            .filter_map(|rest| rest.trim_start().strip_prefix('='))
            .flat_map(|paths| paths.split(','))
            .map(|path| PathBuf::from(path.trim())),
    );
    let mut homes: Vec<_> = found
        .into_iter()
        // На macOS сама Java лежит глубже.
        .flat_map(|path| {
            [
                path.join("Contents/Home"),
                path.join("libexec/openjdk.jdk/Contents/Home"),
                path,
            ]
        })
        .filter(|path| is_jdk(path))
        .filter_map(|path| fs::canonicalize(path).ok())
        .collect();
    homes.sort();
    homes.dedup();
    homes
}

/// Порядок предпочтения: 25, затем ближайшие старшие из младших, затем новее 25. Меньше — лучше.
fn rank(version: u32) -> Option<u32> {
    match version {
        0..OLDEST => None,
        OLDEST..=25 => Some(25 - version),
        newer => Some(newer),
    }
}

/// Java для воркера. Выбор одинаков у всех агентов машины, чтобы воркер был общим. От Java проекта он не зависит:
/// ту передаёт компилятору сама сборка.
fn worker_java() -> Option<(u32, PathBuf)> {
    installed()
        .into_iter()
        .filter_map(|home| {
            let version = version(&home)?;
            Some((rank(version)?, version, home))
        })
        .min()
        .map(|(_, version, home)| (version, home))
}

/// Java для Gradle, если своей у пользователя в этом окружении нет: из `.sdkmanrc`, иначе лучшая из найденных.
fn missing_java(root: &Path) -> Option<PathBuf> {
    if current().is_some_and(|home| java(&home).is_file()) {
        return None;
    }
    let homes = installed();
    let wanted = fs::read_to_string(root.join(".sdkmanrc")).unwrap_or_default();
    let wanted = wanted
        .lines()
        .find_map(|line| line.trim().strip_prefix("java="))
        .map(str::trim);
    homes
        .iter()
        .find(|home| wanted.is_some() && home.file_name().and_then(|n| n.to_str()) == wanted)
        .cloned()
        .or_else(|| worker_java().map(|(_, home)| home))
}

/// Окружение, в котором Gradle запустил бы сам пользователь. У демона оно чужое.
pub fn environment(root: &Path) -> BTreeMap<String, String> {
    let mut result: BTreeMap<_, _> = env::vars_os()
        .filter_map(|(name, value)| Some((name.into_string().ok()?, value.into_string().ok()?)))
        .collect();
    if let Some(home) = missing_java(root) {
        result.insert("JAVA_HOME".into(), home.to_string_lossy().into_owned());
    }
    result
}

// Воркер

fn directory() -> Option<PathBuf> {
    paths::workers()
        .map(|workers| workers.join("kotlin"))
        .filter(|directory| directory.is_dir())
}

/// Команда воркера или причина, по которой его здесь нет.
pub fn worker() -> Result<WorkerSpec, String> {
    if cfg!(windows) {
        return Err("the Kotlin worker does not run on Windows yet".into());
    }
    let directory = directory().ok_or("this copy of sfah has no Kotlin worker")?;
    let (version, home) = worker_java().ok_or_else(|| {
        format!("the Kotlin worker needs JDK {OLDEST} or newer, and none was found")
    })?;
    let text = |path: &Path| path.to_string_lossy().into_owned();
    let mut jars: Vec<_> = fs::read_dir(&directory)
        .into_iter()
        .flatten()
        .flatten()
        .map(|entry| entry.path())
        .filter(|path| path.extension() == Some("jar".as_ref()))
        .map(|path| text(&path))
        .collect();
    jars.sort();
    let mut args: Vec<String> = [
        // Долю бюджета подставляет демон.
        "-Xmx{heap}m",
        "-Xss4m",
        "-XX:+IgnoreUnrecognizedVMOptions",
        "-XX:+ExitOnOutOfMemoryError",
        "-XX:+UseG1GC",
        "-XX:+UseCompactObjectHeaders",
        "-XX:G1PeriodicGCInterval=5000",
        "-XX:MaxHeapFreeRatio=30",
        "-XX:MinHeapFreeRatio=10",
        "-XX:+UseStringDeduplication",
        "--enable-native-access=ALL-UNNAMED",
    ]
    .map(String::from)
    .into();
    // Более старая Java такого параметра не знает и не запустилась бы.
    if version >= 23 {
        args.push("--sun-misc-unsafe-memory-access=allow".into());
    }
    let disk = paths::limit("kotlin-disk-mb", DISK_MB).saturating_mul(1 << 20);
    args.extend(["-cp".into(), jars.join(":"), "sfah.kotlin.Main".into()]);
    for script in ["plan.init.gradle", "inputs.init.gradle"] {
        args.extend(["--script".into(), text(&directory.join(script))]);
    }
    args.extend(["--disk".into(), disk.to_string()]);
    Ok(WorkerSpec {
        id: format!(
            "kotlin-{}",
            paths::digest(&[&text(&home), &args.join("\n")])
        ),
        program: text(&java(&home)),
        args,
    })
}

// Gradle

pub struct Built {
    pub diagnostics: Vec<Diagnostic>,
    pub green: bool,
    /// Сколько проектов скомпилировано.
    pub projects: u32,
    /// Почему сборка упала не из-за кода.
    pub failure: Vec<String>,
}

/// Проверяет сборку самой Gradle.
pub fn build(root: &Path, again: bool) -> io::Result<Built> {
    let script = directory()
        .map(|directory| directory.join("check.init.gradle"))
        .filter(|script| script.is_file())
        .ok_or_else(|| advise("this copy of sfah cannot check Kotlin", "./gradlew classes"))?;
    let wrapper = root.join(if cfg!(windows) {
        "gradlew.bat"
    } else {
        "gradlew"
    });
    let program =
        if wrapper.is_file() {
            wrapper
        } else {
            which("gradle").ok_or_else(|| {
            advise(
                format!("{} has no gradlew, and gradle is not in PATH", root.display()),
                "install Gradle or add the wrapper; the project does not build without it either",
            )
        })?
        };
    // Обёртка в git бывает и без права на запуск.
    let mut command = if cfg!(windows) || is_executable(&program) {
        Command::new(&program)
    } else {
        let mut shell = Command::new("sh");
        shell.arg(&program);
        shell
    };
    command.arg("--init-script").arg(&script).args([
        "--continue",
        "--console=plain",
        "--warning-mode=summary",
    ]);
    if again {
        command.args(["--rerun-tasks", "--no-build-cache"]);
    }
    if let Some(home) = missing_java(root) {
        command.env("JAVA_HOME", home);
    }
    let output = command
        .arg("sfahCheck")
        .current_dir(root)
        .stdin(Stdio::null())
        .output()?;
    let text = format!(
        "{}\n{}",
        String::from_utf8_lossy(&output.stdout),
        String::from_utf8_lossy(&output.stderr)
    );
    Ok(read(&text, output.status.success()))
}

fn is_executable(path: &Path) -> bool {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fs::metadata(path).is_ok_and(|metadata| metadata.permissions().mode() & 0o111 != 0)
    }
    #[cfg(not(unix))]
    path.is_file()
}

fn read(text: &str, green: bool) -> Built {
    let diagnostics = diagnostics(text);
    let has_errors = diagnostics.iter().any(|d| d.severity == Severity::Error);
    let mut failure = Vec::new();
    if !green && !has_errors {
        failure = text
            .lines()
            .skip_while(|line| !line.starts_with("* What went wrong:"))
            .skip(1)
            .take_while(|line| !line.starts_with("* Try:"))
            .filter(|line| !line.trim().is_empty())
            .take(10)
            .map(str::to_owned)
            .collect();
        if failure.is_empty() {
            failure = text
                .lines()
                .filter(|line| !line.trim().is_empty() && !line.starts_with("Picked up "))
                .take(10)
                .map(str::to_owned)
                .collect();
        }
    }
    let projects = text
        .lines()
        .filter_map(|line| line.strip_prefix("sfah compiled "))
        .filter_map(|count| count.trim().parse::<u32>().ok())
        .filter(|count| *count > 0)
        .count();
    Built {
        diagnostics,
        green,
        projects: u32::try_from(projects).unwrap_or(u32::MAX),
        failure,
    }
}

/// Сообщения компиляторов Kotlin и Java из вывода воркера или Gradle. Продолжение сообщения стоит на следующих строках.
pub fn diagnostics(output: &str) -> Vec<Diagnostic> {
    let mut found: Vec<Diagnostic> = Vec::new();
    let mut open = false;
    for line in output.lines() {
        if let Some(diagnostic) = kotlin(line).or_else(|| javac(line)) {
            found.push(diagnostic);
            open = true;
        } else if line.trim().is_empty()
            || [
                "> ",
                "* ",
                "FAILURE:",
                "BUILD ",
                "Picked up ",
                "sfah compiled ",
            ]
            .iter()
            .any(|mark| line.starts_with(mark))
            || is_count(line)
        {
            open = false;
        } else if open && let Some(last) = found.last_mut() {
            last.message.push('\n');
            last.message.push_str(line.trim_end());
        }
    }
    found
}

/// Итог javac: `2 errors`.
fn is_count(line: &str) -> bool {
    line.split_once(' ').is_some_and(|(count, what)| {
        count.parse::<u32>().is_ok() && matches!(what, "error" | "errors" | "warning" | "warnings")
    })
}

fn kotlin(line: &str) -> Option<Diagnostic> {
    let (severity, rest) = [("e: ", Severity::Error), ("w: ", Severity::Warning)]
        .into_iter()
        .find_map(|(mark, severity)| Some((severity, line.strip_prefix(mark)?)))?;
    let mut result = Diagnostic {
        severity,
        file: None,
        line: None,
        column: None,
        code: String::new(),
        message: rest.trim_end().to_owned(),
        project: None,
    };
    if let Some(place) = rest.strip_prefix("file://") {
        // file:///папка с пробелом/A.kt:3:5 текст. В самом тексте двоеточия тоже бывают, поэтому ищется первое место с числами.
        for (at, _) in place.match_indices(':') {
            let mut numbers = place[at + 1..].splitn(2, ':');
            let row = numbers.next().and_then(|n| n.parse().ok());
            let rest = numbers.next().and_then(|n| n.split_once(' '));
            if let (Some(row), Some((column, message))) = (row, rest)
                && let Ok(column) = column.parse()
            {
                let file = &place[..at];
                // На Windows перед буквой диска стоит ещё одна черта.
                let file = if cfg!(windows) {
                    file.trim_start_matches('/')
                } else {
                    file
                };
                result.file = Some(file.to_owned());
                (result.line, result.column) = (Some(row), Some(column));
                result.message = message.trim_end().to_owned();
                break;
            }
        }
    }
    Some(result)
}

fn javac(line: &str) -> Option<Diagnostic> {
    let at = line.find(".java:")? + ".java".len();
    let (row, rest) = line[at + 1..].split_once(": ")?;
    let (severity, message) = [
        ("error: ", Severity::Error),
        ("warning: ", Severity::Warning),
    ]
    .into_iter()
    .find_map(|(mark, severity)| Some((severity, rest.strip_prefix(mark)?)))?;
    Some(Diagnostic {
        severity,
        file: Some(line[..at].to_owned()),
        line: Some(row.parse().ok()?),
        column: None,
        code: String::new(),
        message: message.trim_end().to_owned(),
        project: None,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn tree(files: &[&str]) -> (tempfile::TempDir, PathBuf) {
        let temp = tempfile::tempdir().unwrap();
        let root = fs::canonicalize(temp.path()).unwrap();
        for file in files {
            let path = root.join(file);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, "").unwrap();
        }
        fs::create_dir_all(root.join(".git")).unwrap();
        (temp, root)
    }

    #[test]
    fn selection_finds_the_build_around_or_below() {
        let (_temp, root) = tree(&[
            "mobile/settings.gradle.kts",
            "mobile/app/build.gradle.kts",
            "mobile/app/src/main/kotlin/A.kt",
            "java/settings.gradle",
            "java/src/main/java/A.java",
            "web/index.ts",
        ]);
        let mobile = root.join("mobile");
        let pick = |path: &str| select(&root.join(path)).unwrap();
        let whole = |root: &PathBuf, only| {
            Some(Selection {
                root: root.clone(),
                only,
            })
        };
        assert_eq!(pick("mobile"), whole(&mobile, None));
        assert_eq!(pick(""), whole(&mobile, None));
        let file = mobile.join("app/src/main/kotlin/A.kt");
        assert_eq!(select(&file).unwrap(), whole(&mobile, Some(file.clone())));
        assert_eq!(pick("mobile/app"), whole(&mobile, Some(mobile.join("app"))));
        assert_eq!(pick("mobile/settings.gradle.kts"), whole(&mobile, None));
        // Без Kotlin сборка Gradle нас не касается.
        assert_eq!(pick("java"), None);
        assert_eq!(pick("web"), None);

        fs::create_dir_all(root.join("second")).unwrap();
        fs::write(root.join("second/settings.gradle"), "").unwrap();
        fs::write(root.join("second/B.kt"), "").unwrap();
        assert!(select(&root).unwrap_err().contains("second"));
    }

    #[test]
    fn tests_and_build_logic_are_not_checked() {
        let root = Path::new("/r");
        for path in [
            "/r/app/src/test/kotlin/A.kt",
            "/r/app/src/commonTest/kotlin/A.kt",
            "/r/app/src/testFixtures/A.kt",
            "/r/buildSrc/src/main/kotlin/A.kt",
        ] {
            assert!(is_unchecked(root, Path::new(path)), "{path}");
        }
        assert!(!is_unchecked(
            root,
            Path::new("/r/app/src/main/kotlin/test/A.kt")
        ));
    }

    #[test]
    fn worker_java_prefers_25_and_never_takes_an_old_one() {
        let mut versions = vec![17, 27, 21, 24, 25];
        versions.retain(|v| rank(*v).is_some());
        versions.sort_by_key(|v| rank(*v));
        assert_eq!(versions, [25, 24, 21, 27]);
    }

    #[test]
    fn version_is_read_from_the_release_file() {
        let (_temp, root) = tree(&[]);
        for (text, expected) in [
            ("IMPLEMENTOR=\"x\"\nJAVA_VERSION=\"25.0.1\"\n", Some(25)),
            ("JAVA_VERSION=\"1.8.0_402\"\n", Some(8)),
            ("JAVA_VERSION=\"27\"\n", Some(27)),
            ("", None),
        ] {
            fs::write(root.join("release"), text).unwrap();
            assert_eq!(version(&root), expected);
        }
    }

    #[test]
    #[cfg(unix)]
    fn reads_kotlin_and_java_messages() {
        let text = "> Task :app:compileKotlin FAILED\n\
            e: file:///r/a b/A.kt:3:5 Expected 'a:1:2 b'.\n  second line\n\
            \n\
            w: plain warning\n\
            /r/B.java:7: error: ';' expected\n        int a\n             ^\n1 error\n\
            FAILURE: Build failed with an exception.\n";
        let found = diagnostics(text);
        assert_eq!(found.len(), 3);
        assert_eq!(found[0].file.as_deref(), Some("/r/a b/A.kt"));
        assert_eq!((found[0].line, found[0].column), (Some(3), Some(5)));
        assert_eq!(found[0].message, "Expected 'a:1:2 b'.\n  second line");
        assert_eq!(found[1].severity, Severity::Warning);
        assert!(found[1].file.is_none());
        assert_eq!(found[2].line, Some(7));
        assert!(found[2].message.ends_with('^'));
    }

    #[test]
    fn a_failure_outside_the_code_is_not_an_error_in_it() {
        let text = "FAILURE: Build failed with an exception.\n\n* What went wrong:\n\
            Could not resolve all files.\n> No cached version.\n\n* Try:\n> Run with --info\n";
        let built = read(text, false);
        assert!(built.diagnostics.is_empty());
        assert_eq!(
            built.failure,
            ["Could not resolve all files.", "> No cached version."]
        );
        assert_eq!(read("sfah compiled 2\nsfah compiled 0\n", true).projects, 1);
    }
}
