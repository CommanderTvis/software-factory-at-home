//! Какой Gradle исполнил бы стоковую команду и установка движка той же версии. В архиве sfah лежат только наши jar, по папке на версию;
//! сама установка — жёсткие ссылки на Gradle, который уже скачала обёртка или поставил пользователь.

use std::collections::BTreeSet;
use std::ffi::OsString;
use std::os::unix::fs::{MetadataExt, symlink};
use std::path::{Path, PathBuf};
use std::process::Command;
use std::{env, fs, io};

use md5::{Digest, Md5};

use super::{fetch, start, variable};
use crate::paths;

/// Как позвали движок. От этого зависит, какой Gradle взял бы сток.
pub enum Called<'a> {
    /// `sfah gradle`: обёртка проекта, а без неё Gradle из PATH.
    Sfah,
    /// `gradle` из PATH: обёртка проекта ни при чём.
    Gradle,
    /// `./gradlew`: вся командная строка `java`, место в ней `gradle-wrapper.jar` и начало аргументов Gradle.
    Wrapper {
        java: &'a [OsString],
        jar: usize,
        rest: usize,
    },
}

impl Called<'_> {
    /// Имя программы, которое Gradle ставит в свои сообщения.
    pub fn name(&self) -> OsString {
        let Called::Wrapper { java, .. } = self else {
            return "gradle".into();
        };
        java.iter()
            .find_map(|word| word.to_str()?.strip_prefix("-Dorg.gradle.appname="))
            .unwrap_or("gradlew")
            .into()
    }
}

/// Gradle, который работал бы без нас.
pub struct Stock {
    pub version: String,
    /// Распакованная установка. None: обёртка её ещё не скачала.
    home: Option<PathBuf>,
    /// Чем запустить стоковую команду.
    pub program: PathBuf,
    leading: Vec<OsString>,
}

impl Stock {
    /// None: стокового Gradle нет или его описание нам непонятно.
    pub fn of(called: &Called, cwd: &Path, arguments: &[OsString]) -> Option<Self> {
        match called {
            Called::Wrapper { java, jar, rest } => {
                let path = absolute(cwd, Path::new(&java[*jar]));
                let program = in_path("java")?;
                Self::wrapped(
                    path.parent()?,
                    arguments,
                    program,
                    java[..*rest].to_vec(),
                    cwd,
                )
            }
            Called::Gradle => Self::installed().or_else(|| Self::project(cwd, arguments)),
            Called::Sfah => Self::project(cwd, arguments).or_else(Self::installed),
        }
    }

    fn project(cwd: &Path, arguments: &[OsString]) -> Option<Self> {
        let root = cwd.ancestors().find(|folder| {
            folder
                .join("gradle/wrapper/gradle-wrapper.properties")
                .is_file()
        })?;
        let program = root.join("gradlew");
        Self::wrapped(
            &root.join("gradle/wrapper"),
            arguments,
            program,
            Vec::new(),
            cwd,
        )
    }

    fn wrapped(
        folder: &Path,
        arguments: &[OsString],
        program: PathBuf,
        leading: Vec<OsString>,
        cwd: &Path,
    ) -> Option<Self> {
        let text = fs::read_to_string(folder.join("gradle-wrapper.properties")).ok()?;
        let project = folder.parent()?.parent()?;
        let user = user_home(arguments, cwd)?;
        let distribution = Distribution::parse(&text)?;
        Some(Self {
            home: distribution.unpacked(&user, project),
            version: distribution.version,
            program,
            leading,
        })
    }

    /// Первый чужой `gradle` в PATH, если за ним видна обычная установка.
    fn installed() -> Option<Self> {
        let program = in_path("gradle")?;
        let real = fs::canonicalize(&program).ok()?;
        let home = real
            .parent()
            .filter(|bin| bin.ends_with("bin"))?
            .parent()?
            .to_path_buf();
        Some(Self {
            version: version(&home)?,
            home: Some(home),
            program,
            leading: Vec::new(),
        })
    }

    pub fn command(&self, arguments: &[OsString]) -> Command {
        let mut command = Command::new(&self.program);
        command.args(&self.leading).args(arguments);
        command
    }

    /// Обёртка скачивает и сверяет Gradle сама: адрес, пароль, прокси и сумма описаны у неё.
    fn download(&self) -> io::Result<bool> {
        let output = self
            .command(&[OsString::from("--version")])
            .env("SFAH_GRADLE_INSIDE", "1")
            .stderr(std::process::Stdio::inherit())
            .output()?;
        if output.status.success() {
            // Ход загрузки сток тоже показал бы, а версию никто не спрашивал.
            let text = String::from_utf8_lossy(&output.stdout);
            print!(
                "{}",
                text.split("\n-----").next().unwrap_or("").trim_start()
            );
        }
        Ok(output.status.success())
    }
}

/// Что сказано в gradle-wrapper.properties.
struct Distribution {
    version: String,
    /// Имя архива без расширения, как его видит обёртка.
    name: String,
    hash: String,
    base: String,
    path: String,
}

impl Distribution {
    fn parse(text: &str) -> Option<Self> {
        let of = |wanted: &str| property(text, wanted);
        let url = of("distributionUrl")??;
        let file = url.split(['?', '#']).next()?.rsplit('/').next()?;
        let name = file.strip_suffix(".zip")?;
        let version = name.strip_prefix("gradle-").and_then(|rest| {
            rest.strip_suffix("-bin")
                .or_else(|| rest.strip_suffix("-all"))
        })?;
        Some(Self {
            version: version.to_string(),
            name: name.to_string(),
            hash: hash(&without_credentials(&url)),
            base: of("distributionBase")?.unwrap_or_else(|| "GRADLE_USER_HOME".into()),
            path: of("distributionPath")?.unwrap_or_else(|| "wrapper/dists".into()),
        })
    }

    /// Папка установки, если обёртка закончила её распаковывать.
    fn unpacked(&self, user: &Path, project: &Path) -> Option<PathBuf> {
        let base = if self.base == "PROJECT" {
            project
        } else {
            user
        };
        let folder = base.join(&self.path).join(&self.name).join(&self.hash);
        if !folder.join(format!("{}.zip.ok", self.name)).is_file() {
            return None;
        }
        let mut inside = fs::read_dir(folder)
            .ok()?
            .flatten()
            .map(|entry| entry.path())
            .filter(|path| path.is_dir());
        inside.next().filter(|_| inside.next().is_none())
    }
}

/// Значение из файла свойств Java. Внешний None: файл записан так, как мы не читаем (продолжение строки, \u).
#[allow(clippy::option_option)]
fn property(text: &str, wanted: &str) -> Option<Option<String>> {
    let mut found = None;
    for line in text.lines() {
        let line = line.trim_start();
        if line.starts_with(['#', '!']) || line.is_empty() {
            continue;
        }
        let mut parts = [String::new(), String::new()];
        let mut at = 0;
        let mut chars = line.chars();
        while let Some(char) = chars.next() {
            match char {
                '\\' => match chars.next()? {
                    'u' | 't' | 'n' | 'r' | 'f' => return None,
                    other => parts[at].push(other),
                },
                '=' | ':' if at == 0 => at = 1,
                other => parts[at].push(other),
            }
        }
        if parts[0].trim_end() == wanted {
            found = Some(parts[1].trim_start().to_string());
        }
    }
    Some(found)
}

/// Имя папки у обёртки: MD5 адреса как число по основанию 36.
fn hash(url: &str) -> String {
    let mut number = u128::from_be_bytes(Md5::digest(url.as_bytes()).into());
    let mut digits = Vec::new();
    while number > 0 {
        let digit = u32::try_from(number % 36).unwrap_or(0);
        digits.push(char::from_digit(digit, 36).unwrap_or('0'));
        number /= 36;
    }
    digits.iter().rev().collect()
}

fn without_credentials(url: &str) -> String {
    let Some((scheme, rest)) = url.split_once("://") else {
        return url.to_string();
    };
    let end = rest.find('/').unwrap_or(rest.len());
    match rest[..end].rfind('@') {
        Some(at) => format!("{scheme}://{}", &rest[at + 1..]),
        None => url.to_string(),
    }
}

/// Папка Gradle по правилам обёртки: параметр, свойство, переменная.
fn user_home(arguments: &[OsString], cwd: &Path) -> Option<PathBuf> {
    let mut option = None;
    let mut property = start::client_properties()
        .unwrap_or_default()
        .into_iter()
        .rfind(|(name, _)| name == "gradle.user.home")
        .map(|(_, value)| value);
    let mut words = arguments.iter();
    while let Some(word) = words.next() {
        let text = word.to_str()?;
        if text == "-g" || text == "--gradle-user-home" {
            option = words.next().cloned();
        } else if let Some(value) = text.strip_prefix("-Dgradle.user.home=") {
            property = Some(value.into());
        } else if let Some(value) = text
            .strip_prefix("--gradle-user-home=")
            .or_else(|| text.strip_prefix("-g"))
        {
            option = Some(value.into());
        }
    }
    option
        .or(property)
        .or_else(|| variable("GRADLE_USER_HOME"))
        .map(|home| absolute(cwd, Path::new(&home)))
        .or_else(|| Some(PathBuf::from(variable("HOME")?).join(".gradle")))
}

fn absolute(cwd: &Path, path: &Path) -> PathBuf {
    cwd.join(path)
}

/// Первая программа с этим именем в PATH, которая не мы сами.
pub fn in_path(program: &str) -> Option<PathBuf> {
    let own = paths::program().ok().and_then(|p| fs::canonicalize(p).ok());
    env::split_paths(&env::var_os("PATH")?)
        .map(|folder| folder.join(program))
        .find(|candidate| candidate.is_file() && fs::canonicalize(candidate).ok() != own)
}

/// Версия установки по имени `lib/gradle-launcher-<версия>.jar`.
pub fn version(home: &Path) -> Option<String> {
    fs::read_dir(home.join("lib"))
        .ok()?
        .flatten()
        .find_map(|entry| {
            let name = entry.file_name();
            let rest = name.to_str()?.strip_prefix("gradle-launcher-")?;
            rest.strip_suffix(".jar").map(str::to_string)
        })
}

/// Папка с нашими jar для разных версий: libexec/sfah/gradle рядом с программой.
fn overlays() -> Option<PathBuf> {
    let program = paths::program().ok()?;
    let folder = program.parent()?.parent()?.join("libexec/sfah/gradle");
    folder.is_dir().then_some(folder)
}

/// Папка с нашими jar для этой версии.
pub fn overlay(version: &str) -> Option<PathBuf> {
    overlays().map(|folder| folder.join(version))
}

/// Версии, для которых есть наши jar.
pub fn covered() -> BTreeSet<String> {
    overlays()
        .and_then(|folder| fs::read_dir(folder).ok())
        .into_iter()
        .flatten()
        .flatten()
        .filter(|entry| entry.path().join("id").is_file())
        .filter_map(|entry| entry.file_name().into_string().ok())
        .collect()
}

/// Установка движка для этого Gradle. None: такую версию мы не ведём или сам Gradle не тот, что мы ждали.
pub fn engine(
    stock: &mut Stock,
    offline: bool,
    find_again: impl Fn() -> Option<Stock>,
) -> io::Result<Option<PathBuf>> {
    let Some(overlay) = overlay(&stock.version) else {
        return Ok(None);
    };
    let Ok(id) = fs::read_to_string(overlay.join("id")) else {
        return Ok(None);
    };
    // Образ лежит рядом с jar, если его так собрали, или скачан отдельно.
    let native = native(&overlay.join("native"), &id).or_else(|| {
        let folder = fetch::ready(&overlay, &stock.version, offline)?;
        native(&folder, &id)
    });
    // Работающий демон держит свою папку, поэтому у другой сборки наших jar и у другого образа папка другая.
    let name = match &native {
        Some((_, image)) => format!("{}-{}-{image}", stock.version, id.trim()),
        None => format!("{}-{}", stock.version, id.trim()),
    };
    let folder = paths::home()?.join("gradle-dists");
    let target = folder.join(&name);
    if target.join("lib/sfah/patched.jar").is_file() {
        return Ok(Some(target));
    }
    if stock.home.is_none() {
        if !stock.download()? {
            return Ok(None);
        }
        stock.home = find_again().and_then(|stock| stock.home);
    }
    let Some(source) = stock.home.as_deref() else {
        return Ok(None);
    };
    if !is_expected(source, &fs::read_to_string(overlay.join("stock"))?) {
        return Ok(None);
    }
    paths::private_dir(&folder)?;
    let lock = fs::OpenOptions::new()
        .create(true)
        .append(true)
        .open(folder.join("lock"))?;
    lock.lock()?;
    if target.is_dir() {
        return Ok(Some(target));
    }
    let draft = folder.join(format!(".{name}"));
    if draft.exists() {
        fs::remove_dir_all(&draft)?;
    }
    link_tree(source, &draft)?;
    let own = draft.join("lib/sfah");
    fs::create_dir_all(&own)?;
    for jar in ["patched.jar", "patched-plugins.jar", "patched-workers.jar"] {
        fs::copy(overlay.join(jar), own.join(jar))?;
    }
    let init = draft.join("init.d");
    fs::create_dir_all(&init)?;
    fs::copy(overlay.join("sfah.gradle"), init.join("sfah.gradle"))?;
    // Жёсткая ссылка на стоковый скрипт рвётся: сам он не меняется.
    let script = draft.join("bin/gradle");
    fs::remove_file(&script)?;
    fs::copy(overlay.join("gradle"), &script)?;
    fs::set_permissions(&script, std::os::unix::fs::PermissionsExt::from_mode(0o755))?;
    if let Some((native, _)) = &native {
        let own = draft.join("lib/native");
        fs::create_dir_all(&own)?;
        fs::copy(native.join("patched.jar"), own.join("patched.jar"))?;
        // Образ большой: в папке установки ссылка, а копия только на другой файловой системе.
        let (from, to) = (
            native.join("gradle-native"),
            draft.join("bin/gradle-native"),
        );
        if fs::hard_link(&from, &to).is_err() {
            fs::copy(&from, &to)?;
        }
        link_tree(&native.join("jdk"), &draft.join("jdk"))?;
    }
    fs::rename(&draft, &target)?;
    Ok(Some(target))
}

/// Папка с образом и его собственный номер. В образ вкомпилированы классы jar, поэтому он годится только к тем, из которых собран.
fn native(folder: &Path, id: &str) -> Option<(PathBuf, String)> {
    let text = fs::read_to_string(folder.join("id")).ok()?;
    let (jars, image) = text.trim().split_once(' ')?;
    (jars == id.trim()).then(|| (folder.to_path_buf(), image.to_string()))
}

/// Наши jar собраны против стоковых: строка на каждый jar установки, размер и путь.
fn is_expected(home: &Path, list: &str) -> bool {
    list.lines().all(|line| {
        line.split_once(' ').is_some_and(|(size, path)| {
            fs::metadata(home.join(path)).is_ok_and(|file| size.parse() == Ok(file.size()))
        })
    })
}

fn link_tree(from: &Path, to: &Path) -> io::Result<()> {
    fs::create_dir_all(to)?;
    for entry in fs::read_dir(from)? {
        let entry = entry?;
        let (source, target) = (entry.path(), to.join(entry.file_name()));
        let kind = entry.file_type()?;
        if kind.is_dir() {
            link_tree(&source, &target)?;
        } else if kind.is_symlink() {
            symlink(fs::read_link(&source)?, &target)?;
        } else if fs::hard_link(&source, &target).is_err() {
            // Другая файловая система.
            fs::copy(&source, &target)?;
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_wrapper_file_names_version_and_folder() {
        let text = "#x\ndistributionBase=GRADLE_USER_HOME\ndistributionUrl=https\\://services.gradle.org/distributions/gradle-8.14.3-all.zip\n";
        let found = Distribution::parse(text).unwrap();
        assert_eq!(found.version, "8.14.3");
        assert_eq!(found.name, "gradle-8.14.3-all");
        assert_eq!(found.path, "wrapper/dists");
        let own = "distributionUrl=file:/x/own.zip";
        assert!(Distribution::parse(own).is_none());
        // Незнакомая запись — не повод угадывать.
        assert!(
            Distribution::parse("distributionUrl=https\\u003a//x/gradle-9.9.4-bin.zip").is_none()
        );
        assert!(
            Distribution::parse("distributionUrl=\\\nhttps://x/gradle-9.9.4-bin.zip").is_none()
        );
    }

    #[test]
    fn an_image_of_other_jars_is_not_used() {
        let folder = env::temp_dir().join(format!("sfah-native-{}", std::process::id()));
        fs::create_dir_all(&folder).unwrap();
        assert!(native(&folder, "abc\n").is_none());
        fs::write(folder.join("id"), "abc 123\n").unwrap();
        assert_eq!(native(&folder, "abc\n").unwrap().1, "123");
        assert!(native(&folder, "abd").is_none());
        fs::remove_dir_all(folder).unwrap();
    }

    #[test]
    fn folder_hash_is_that_of_the_wrapper() {
        // Папка, которую обёртка завела для этого адреса на настоящей машине.
        let url = "https://services.gradle.org/distributions/gradle-8.0-bin.zip";
        assert_eq!(hash(url), "ca5e32bp14vu59qr306oxotwh");
        assert_eq!(
            without_credentials("https://me:pw@host/a@b.zip"),
            "https://host/a@b.zip"
        );
    }
}
