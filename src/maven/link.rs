//! Включает и выключает загрузчик для всех сборок Gradle пользователя: один файл в `init.d` домашней папки Gradle.

use std::path::{Path, PathBuf};
use std::{env, fs, io};

const SCRIPT: &str = include_str!("link.init.gradle");
const NAME: &str = "sfah-maven.init.gradle";

fn script() -> io::Result<PathBuf> {
    let home = match env::var_os("GRADLE_USER_HOME").filter(|it| !it.is_empty()) {
        Some(path) => std::path::absolute(path)?,
        None => env::home_dir()
            .ok_or_else(|| io::Error::other("the home folder is not found"))?
            .join(".gradle"),
    };
    Ok(home.join("init.d").join(NAME))
}

/// Строка Groovy в одинарных кавычках.
fn quoted(path: &Path) -> String {
    let text = path.to_string_lossy();
    format!("'{}'", text.replace('\\', "\\\\").replace('\'', "\\'"))
}

/// Подмена, которая лежит рядом с программой.
pub fn hook() -> Option<PathBuf> {
    crate::paths::workers()
        .map(|it| it.join("maven").join("hook.jar"))
        .filter(|it| it.is_file())
}

pub fn on() -> io::Result<PathBuf> {
    let hook = hook().ok_or_else(|| {
        io::Error::new(
            io::ErrorKind::NotFound,
            "maven/hook.jar is missing next to the workers of sfah",
        )
    })?;
    let text = SCRIPT
        .replace("@HOOK@", &quoted(&std::path::absolute(hook)?))
        .replace("@PROGRAM@", &quoted(&crate::paths::program()?));
    let path = script()?;
    if fs::read_to_string(&path).is_ok_and(|it| it == text) {
        return Ok(path);
    }
    fs::create_dir_all(path.parent().unwrap_or(Path::new(".")))?;
    // Рядом могут начинаться сборки, и половину файла видеть они не должны.
    // Имя без `.gradle` на конце: такой файл Gradle не выполняет.
    let temporary = path.with_extension(format!("{}.tmp", std::process::id()));
    fs::write(&temporary, text)?;
    fs::rename(&temporary, &path)?;
    Ok(path)
}

/// `false`, если загрузчик и не был включён.
pub fn off() -> io::Result<bool> {
    match fs::remove_file(script()?) {
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(false),
        result => result.map(|()| true),
    }
}

pub fn is_on() -> bool {
    script().is_ok_and(|it| it.is_file())
}
