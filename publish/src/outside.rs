//! Всё, что лежит вне рабочей копии и от чего зависит результат: сам .NET, пакеты, настройки пользователя и системы, программы
//! компоновки, процессор и переменные окружения.

use std::collections::{BTreeMap, BTreeSet};
use std::ffi::OsStr;
use std::fmt::Write as _;
use std::path::{Path, PathBuf};
use std::{env, fs, io, thread};

use serde::{Deserialize, Serialize};

use crate::publish::hashes::{Found, Hashes, hex, text_hash};
use crate::publish::planted;

/// Что из внешнего нужно именно этой публикации. Остальное одинаково для всех.
#[derive(Serialize, Deserialize, Default, Clone, PartialEq, Debug)]
pub struct Needs {
    /// Папки пакетов: `~/.nuget/packages/имя/версия`.
    pub packages: BTreeSet<PathBuf>,
    /// Прочитанные файлы вне рабочей копии, .NET и пакетов.
    pub files: BTreeSet<PathBuf>,
    /// Программы, которые запускала сборка, именами из её команд.
    pub programs: BTreeSet<String>,
    /// Запускалось что-то незнакомое: ему видны и PATH, и вся история git.
    pub is_opaque: bool,
    /// Версии SDK внутри папки .NET, которые использовала сборка (пусто — проверяется вся папка .NET).
    #[serde(default)]
    pub sdks: BTreeSet<String>,
}

/// Файлы, которые MSBuild, NuGet и компилятор ищут во всех папках выше проекта.
const ABOVE: &[&str] = &[
    "global.json",
    "nuget.config",
    "NuGet.config",
    "NuGet.Config",
    "Directory.Build.props",
    "Directory.Build.targets",
    "Directory.Build.rsp",
    "Directory.Packages.props",
    "Directory.Solution.props",
    "Directory.Solution.targets",
    ".editorconfig",
    ".globalconfig",
    "dotnet-tools.json",
];

/// Программы, которые запускает сам SDK: компилятор C как компоновщик и то, что он ищет рядом.
const LINKERS: &[&str] = &[
    "clang",
    "gcc",
    "cc",
    "ld",
    "ld.lld",
    "ld.bfd",
    "ld.gold",
    "ld.mold",
    "mold",
    "lld",
    "objcopy",
    "llvm-objcopy",
    "strip",
    "dsymutil",
    "xcrun",
    "xcodebuild",
    "codesign",
    "zig",
];

/// Переменные, которые меняются от окна к окну и сборке безразличны. Всё остальное входит в ключ: незнакомую переменную видит любой проект.
const PASSING: &[&str] = &[
    "PWD",
    "OLDPWD",
    "SHLVL",
    "_",
    "TERM",
    "COLORTERM",
    "COLUMNS",
    "LINES",
    "DISPLAY",
    "WAYLAND_DISPLAY",
    "WINDOWID",
    "XAUTHORITY",
    "STY",
    "LS_COLORS",
    "LSCOLORS",
    "PAGER",
    "LESS",
    "LESSOPEN",
    "LESSCLOSE",
    "EDITOR",
    "VISUAL",
    "PS1",
    "PROMPT",
    "HISTFILE",
    "HISTSIZE",
    "SECURITYSESSIONID",
    "COMMAND_MODE",
    "MAIL",
    "TMPDIR",
    "DOTNET_CLI_TELEMETRY_SESSIONID",
    "DOTNET_CLI_TELEMETRY_OPTOUT",
    "DOTNET_NOLOGO",
    // Её ставит себе сам dotnet, и программа из `dotnet run` её наследует.
    "MSBUILDFAILONDRIVEENUMERATINGWILDCARD",
    "PATH",
    "INVOCATION_ID",
    "JOURNAL_STREAM",
    "OLDCWD",
    "AI_AGENT",
    "NO_COLOR",
    "FORCE_COLOR",
    "GIT_PAGER",
    "GIT_EDITOR",
    "COREPACK_ENABLE_AUTO_PIN",
    "DOTNET_CLI_CONTEXT_VERBOSE",
];
const PASSING_PREFIXES: &[&str] = &[
    "SFAH_",
    "SSH_",
    "GPG_",
    "XDG_SESSION",
    "XDG_RUNTIME",
    "XDG_SEAT",
    "XDG_VTNR",
    "DBUS_",
    "TMUX",
    "ITERM",
    "LC_TERMINAL",
    "TERM_",
    "__CF",
    "XPC_",
    "CLAUDE",
    "VSCODE_",
    "CURSOR_",
    "MISE_",
    "__MISE",
    "STARSHIP",
    "ZELLIJ",
    "KITTY",
    "WEZTERM",
    "GHOSTTY",
    "ALACRITTY",
    "VTE_",
    "KONSOLE",
    "WT_",
];

/// Проект читает переменную как свойство или через GetEnvironmentVariable.
fn is_named(projects: &str, name: &str) -> bool {
    let name = name.to_lowercase();
    projects.contains(&format!("$({name})"))
        || projects.contains("getenvironmentvariable")
            && ["'", "\"", "`"]
                .iter()
                .any(|quote| projects.contains(&format!("{quote}{name}{quote}")))
}

/// `dotnet run` передаёт своей программе место dotnet. Пока это тот же dotnet, переменная ничего не говорит.
fn names_the_same_dotnet(name: &str, value: &str, dotnet: &Path) -> bool {
    (name.starts_with("DOTNET_ROOT") || name == "DOTNET_HOST_PATH")
        && fs::canonicalize(value)
            .is_ok_and(|path| path == dotnet || Some(path.as_path()) == dotnet.parent())
}

/// Переменные, от которых может зависеть сборка. `projects` — тексты проектов строчными буквами: названное в них нужно всегда.
pub fn environment(dotnet: &Path, projects: &str) -> BTreeMap<String, String> {
    env::vars_os()
        .map(|(name, value)| {
            (
                name.to_string_lossy().into_owned(),
                value.to_string_lossy().into_owned(),
            )
        })
        .filter(|(name, _)| {
            // Переменные кросс-сборки меняют компоновщик и его результат.
            if matches!(name.as_str(), "SFAH_CROSS" | "SFAH_ZIG" | "SFAH_GLIBC") {
                return true;
            }
            let is_passing = PASSING.contains(&name.as_str())
                || PASSING_PREFIXES
                    .iter()
                    .any(|prefix| name.starts_with(prefix));
            !is_passing || is_named(projects, name)
        })
        .filter(|(name, value)| {
            !names_the_same_dotnet(name, value, dotnet) || is_named(projects, name)
        })
        // Значение может быть секретом, поэтому хранится только его хеш.
        .map(|(name, value)| (name, text_hash(value.as_bytes())[..16].to_owned()))
        .collect()
}

pub fn home() -> PathBuf {
    env::home_dir().unwrap_or_default()
}

pub fn packages() -> PathBuf {
    env::var_os("NUGET_PACKAGES")
        .filter(|value| !value.is_empty())
        .map_or_else(|| home().join(".nuget/packages"), PathBuf::from)
}

pub fn processor() -> io::Result<String> {
    if cfg!(feature = "planted")
        && let Ok(other) = env::var("SFAH_PUBLISH_PROCESSOR")
    {
        return Ok(if planted("processor") {
            String::new()
        } else {
            other
        });
    }
    #[cfg(target_os = "macos")]
    let text = {
        let output = std::process::Command::new("/usr/sbin/sysctl")
            .args(["machdep.cpu", "hw.optional", "hw.cputype", "hw.cpusubtype"])
            .output()?;
        String::from_utf8_lossy(&output.stdout).into_owned()
    };
    #[cfg(target_os = "linux")]
    let text: String = fs::read_to_string("/proc/cpuinfo")?
        .lines()
        .filter(|line| {
            ["model name", "flags", "Features", "CPU part"]
                .iter()
                .any(|name| line.starts_with(name))
        })
        .collect::<BTreeSet<_>>()
        .into_iter()
        .collect();
    #[cfg(not(any(target_os = "macos", target_os = "linux")))]
    let text = env::var("PROCESSOR_IDENTIFIER").unwrap_or_default();
    Ok(text_hash(text.as_bytes()))
}

/// Первый файл с этим именем в PATH, без ссылок.
pub fn resolve(name: &str) -> Option<PathBuf> {
    if name.contains('/') {
        return fs::canonicalize(name).ok();
    }
    env::split_paths(&env::var_os("PATH")?)
        .map(|folder| folder.join(name))
        .find(|path| path.is_file())
        .and_then(|path| fs::canonicalize(path).ok())
}

/// Перечень внешнего состояния строками «имя, табуляция, хеш». Одинаковые перечни — одинаковое окружение сборки.
pub fn listing(
    root: &Path,
    dotnet: &Path,
    needs: &Needs,
    hashes: &mut Hashes,
) -> io::Result<String> {
    let mut lines = vec![format!("processor\t{}", processor()?)];
    let dotnet_root = dotnet.parent().unwrap_or(Path::new("/")).to_path_buf();
    let mut whole: Vec<PathBuf> = needs.packages.iter().cloned().collect();
    whole.push(dotnet_root.clone());
    whole.extend([
        home().join(".nuget/NuGet"),
        home().join(".config/NuGet"),
        "/etc/opt/NuGet".into(),
        "/usr/local/share/NuGet".into(),
        "/Library/Application Support/NuGet".into(),
    ]);
    let data = env::var_os("XDG_DATA_HOME")
        .filter(|value| !value.is_empty())
        .map_or_else(|| home().join(".local/share"), PathBuf::from);
    whole.extend([
        data.join("Microsoft/MSBuild"),
        home().join("Library/Application Support/Microsoft/MSBuild"),
    ]);
    if planted("packages") {
        whole.retain(|folder| !needs.packages.contains(folder));
    }

    // Если известны использованные версии SDK, перечисляем имена папок в sdk/ (добавление новой версии сбросит кэш)
    // и не обходим неиспользуемые SDK и шаблоны `dotnet new`.
    let prune_sdk = !needs.sdks.is_empty() && dotnet_root.join("sdk").is_dir();
    if prune_sdk {
        let mut versions = Vec::new();
        for entry in fs::read_dir(dotnet_root.join("sdk"))? {
            let entry = entry?;
            versions.push(entry.file_name().to_string_lossy().into_owned());
        }
        versions.sort();
        lines.push(format!("dotnet-sdks\t{}", versions.join(",")));
    }

    // Собираем списки файлов всех папок параллельно: одна папка .NET разбивается на подпапки.
    let mut tasks: Vec<(usize, PathBuf)> = Vec::new();
    let mut folder_exists = vec![false; whole.len()];
    let mut direct_files: Vec<Vec<PathBuf>> = vec![Vec::new(); whole.len()];
    for (index, folder) in whole.iter().enumerate() {
        if !folder.is_dir() {
            continue;
        }
        folder_exists[index] = true;
        if folder == &dotnet_root {
            expand_dotnet_root(
                folder,
                prune_sdk.then_some(&needs.sdks),
                index,
                &mut direct_files[index],
                &mut tasks,
            )?;
        } else {
            tasks.push((index, folder.clone()));
        }
    }
    let collected = collect_parallel(&tasks)?;
    let mut folder_files: Vec<Vec<PathBuf>> = direct_files;
    for ((index, _), files) in tasks.into_iter().zip(collected) {
        folder_files[index].extend(files);
    }
    for files in &mut folder_files {
        files.sort();
    }

    let mut files: BTreeSet<PathBuf> = needs.files.clone();
    for folder in root.ancestors().skip(1) {
        files.extend(ABOVE.iter().map(|name| folder.join(name)));
    }
    files.extend(system_state());
    for name in LINKERS
        .iter()
        .map(|name| (*name).to_owned())
        .chain(needs.programs.iter().cloned())
    {
        let resolved = resolve(&name).or_else(|| {
            (name == "zig")
                .then(|| {
                    crate::cross::find_zig("cross")
                        .ok()
                        .and_then(|path| fs::canonicalize(path).ok())
                })
                .flatten()
        });
        match resolved {
            Some(path) => {
                lines.push(format!("program {name}\t{}", path.display()));
                files.insert(path);
            }
            None => lines.push(format!("program {name}\t-")),
        }
    }
    files.extend(local_libraries()?);
    let loose_files: Vec<PathBuf> = files.into_iter().filter(|path| !path.is_dir()).collect();

    // Все файлы папок и отдельные файлы проверяем одним вызовом hashes.of: один пул потоков и ровная загрузка ядер.
    let total_paths: usize = folder_files.iter().map(Vec::len).sum::<usize>() + loose_files.len();
    let mut all_paths = Vec::with_capacity(total_paths);
    let mut ranges = Vec::with_capacity(whole.len());
    for files in &folder_files {
        let start = all_paths.len();
        all_paths.extend(files.iter().cloned());
        ranges.push(start..all_paths.len());
    }
    let loose_start = all_paths.len();
    all_paths.extend(loose_files.iter().cloned());

    let all_found = hashes.of(&all_paths)?;
    for ((folder, exists), range) in whole.iter().zip(folder_exists).zip(ranges) {
        let hash = if exists {
            hash_collected(folder, &all_paths[range.clone()], &all_found[range])?
        } else {
            "-".into()
        };
        lines.push(format!("{}\t{hash}", folder.display()));
    }
    for (path, found) in loose_files.iter().zip(&all_found[loose_start..]) {
        if let Some(found) = found {
            lines.push(format!("{}\t{}", path.display(), hex(&found.hash)));
        }
    }
    if needs.is_opaque {
        lines.push(format!(
            "PATH\t{}",
            text_hash(env::var_os("PATH").unwrap_or_default().as_encoded_bytes())
        ));
    }
    Ok(lines.iter().map(|line| format!("{line}\n")).collect())
}

/// Учёт установленных пакетов системы: библиотеки и заголовки меняются только вместе с ним.
fn system_state() -> Vec<PathBuf> {
    let mut files: Vec<PathBuf> = [
        "/var/lib/dpkg/status",
        "/var/lib/rpm/rpmdb.sqlite",
        "/var/lib/rpm/Packages",
        "/usr/lib/sysimage/rpm/rpmdb.sqlite",
        "/lib/apk/db/installed",
    ]
    .map(PathBuf::from)
    .into();
    if cfg!(target_os = "macos") {
        // Набор Xcode: версия инструментов и описание SDK.
        for developer in [
            PathBuf::from("/Library/Developer/CommandLineTools"),
            fs::read_link("/var/db/xcode_select_link").unwrap_or_default(),
        ] {
            files.extend([
                developer.join("../version.plist"),
                developer.join("SDKs/MacOSX.sdk/SDKSettings.json"),
                developer
                    .join("Platforms/MacOSX.platform/Developer/SDKs/MacOSX.sdk/SDKSettings.json"),
                developer.join("usr/bin/clang"),
                developer.join("usr/bin/ld"),
                developer.join("Toolchains/XcodeDefault.xctoolchain/usr/bin/clang"),
                developer.join("Toolchains/XcodeDefault.xctoolchain/usr/bin/ld"),
            ]);
        }
    }
    files
}

/// То, что ставят мимо пакетов системы и что находит компоновщик.
fn local_libraries() -> io::Result<Vec<PathBuf>> {
    let mut folders: Vec<PathBuf> = vec![
        "/usr/local/lib".into(),
        "/usr/local/include".into(),
        "/usr/local/lib64".into(),
        "/opt/homebrew/lib".into(),
        "/opt/homebrew/include".into(),
    ];
    for name in ["LIBRARY_PATH", "CPATH", "C_INCLUDE_PATH", "SDKROOT"] {
        if let Some(value) = env::var_os(name) {
            folders.extend(env::split_paths(&value).filter(|path| path.is_absolute()));
        }
    }
    let mut result = Vec::new();
    for folder in folders {
        let Ok(entries) = fs::read_dir(&folder) else {
            continue;
        };
        for entry in entries {
            let path = entry?.path();
            let name = path
                .file_name()
                .unwrap_or_default()
                .to_string_lossy()
                .into_owned();
            if (name.ends_with(".a")
                || name.ends_with(".h")
                || name.ends_with(".tbd")
                || name.contains(".so")
                || name.ends_with(".dylib")
                || name.ends_with(".o"))
                && path.is_file()
            {
                result.push(path);
            }
        }
    }
    Ok(result)
}

/// Разбивает папку .NET на независимые поддеревья для параллельного обхода; при известных SDK не обходит чужие версии и templates/.
fn expand_dotnet_root(
    folder: &Path,
    active_sdks: Option<&BTreeSet<String>>,
    index: usize,
    direct: &mut Vec<PathBuf>,
    tasks: &mut Vec<(usize, PathBuf)>,
) -> io::Result<()> {
    for entry in fs::read_dir(folder)? {
        let entry = entry?;
        let path = entry.path();
        let kind = entry.file_type()?;
        if kind.is_dir() || kind.is_symlink() && path.is_dir() {
            let name = entry.file_name();
            if active_sdks.is_some() && name == OsStr::new("templates") {
                continue;
            }
            if let Some(sdks) = active_sdks
                && name == OsStr::new("sdk")
            {
                for ver in sdks {
                    let sub = path.join(ver);
                    if sub.is_dir() {
                        tasks.push((index, sub));
                    }
                }
                continue;
            }
            if name == OsStr::new("packs") || name == OsStr::new("shared") {
                for sub_entry in fs::read_dir(&path)? {
                    let sub_entry = sub_entry?;
                    let sub_path = sub_entry.path();
                    let sub_kind = sub_entry.file_type()?;
                    if sub_kind.is_dir() || sub_kind.is_symlink() && sub_path.is_dir() {
                        tasks.push((index, sub_path));
                    } else if sub_kind.is_file() || sub_kind.is_symlink() && sub_path.is_file() {
                        direct.push(sub_path);
                    }
                }
                continue;
            }
            tasks.push((index, path));
        } else if kind.is_file() || kind.is_symlink() && path.is_file() {
            direct.push(path);
        }
    }
    Ok(())
}

/// Собирает списки файлов для набора папок параллельно.
fn collect_parallel(tasks: &[(usize, PathBuf)]) -> io::Result<Vec<Vec<PathBuf>>> {
    if tasks.is_empty() {
        return Ok(Vec::new());
    }
    let workers = thread::available_parallelism()
        .map_or(4, usize::from)
        .min(8)
        .min(tasks.len())
        .max(1);
    let next = std::sync::atomic::AtomicUsize::new(0);
    let parts = thread::scope(|scope| {
        let handles: Vec<_> = (0..workers)
            .map(|_| {
                scope.spawn(|| {
                    let mut mine = Vec::new();
                    loop {
                        let at = next.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
                        let Some((_, folder)) = tasks.get(at) else {
                            return Ok::<_, io::Error>(mine);
                        };
                        let mut files = Vec::new();
                        collect(folder, &mut files, 0)?;
                        mine.push((at, files));
                    }
                })
            })
            .collect();
        handles
            .into_iter()
            .map(|h| h.join().unwrap())
            .collect::<io::Result<Vec<_>>>()
    })?;
    let mut result = vec![Vec::new(); tasks.len()];
    for part in parts {
        for (at, files) in part {
            result[at] = files;
        }
    }
    Ok(result)
}

fn hash_collected(folder: &Path, files: &[PathBuf], found: &[Option<Found>]) -> io::Result<String> {
    let mut text = String::with_capacity(files.len() * 128);
    for (path, found) in files.iter().zip(found) {
        let name = path.strip_prefix(folder).unwrap_or(path);
        let found = found
            .ok_or_else(|| io::Error::other(format!("{} disappeared just now", path.display())))?;
        let _ = writeln!(
            text,
            "{}\t{}{}",
            name.display(),
            hex(&found.hash),
            if found.stat.is_executable() { "x" } else { "" }
        );
    }
    Ok(text_hash(text.as_bytes()))
}

fn collect(folder: &Path, files: &mut Vec<PathBuf>, depth: usize) -> io::Result<()> {
    if depth > 40 {
        return Err(io::Error::other(format!(
            "{}: links go in a circle",
            folder.display()
        )));
    }
    for entry in fs::read_dir(folder)? {
        let entry = entry?;
        let path = entry.path();
        let kind = entry.file_type()?;
        // NuGet отмечает здесь время последнего использования, содержимое пакета от этого не меняется.
        if entry.file_name() == OsStr::new(".nupkg.metadata.lock") {
            continue;
        }
        if kind.is_dir() || kind.is_symlink() && path.is_dir() {
            collect(&path, files, depth + 1)?;
        } else if kind.is_file() || kind.is_symlink() && path.is_file() {
            files.push(path);
        }
    }
    Ok(())
}
