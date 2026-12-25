//! Подключает и отключает подмену csc через импорт MSBuild уровня пользователя.

use std::path::{Path, PathBuf};
use std::process::Command;
use std::{env, fs, io};

use crate::csharp::Sdk;
use crate::paths;

const TARGETS: &str = include_str!("sfah.targets");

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
    let output = Command::new(&sdk.dotnet)
        .args([
            "msbuild",
            "-getProperty:MSBuildUserExtensionsPath",
            "-getProperty:MSBuildToolsVersion",
        ])
        .arg(probe_project()?)
        .output()?;
    let answer: serde_json::Value = serde_json::from_slice(&output.stdout).map_err(|_| {
        io::Error::other(format!(
            "MSBuild не ответил: {}",
            String::from_utf8_lossy(&output.stdout).trim()
        ))
    })?;
    let property = |name: &str| {
        answer["Properties"][name]
            .as_str()
            .filter(|value| !value.is_empty())
            .map(str::to_owned)
    };
    let (Some(extensions), Some(version)) = (
        property("MSBuildUserExtensionsPath"),
        property("MSBuildToolsVersion"),
    ) else {
        return Err(io::Error::other(
            "MSBuild не сообщил папку пользовательских расширений",
        ));
    };
    // На macOS и Linux MSBuild возвращает этот путь со смешанными разделителями.
    let extensions = if cfg!(windows) {
        extensions
    } else {
        extensions.replace('\\', "/")
    };
    Ok(Path::new(&extensions)
        .join(version)
        .join("Microsoft.Common.targets/ImportAfter/sfah.targets"))
}

fn probe_project() -> io::Result<PathBuf> {
    let path = paths::home()?.join("probe.proj");
    fs::write(&path, "<Project />\n")?;
    Ok(path)
}

pub fn link(sdk: &Sdk) -> io::Result<PathBuf> {
    let shim = shim_path()?;
    if let Some(parent) = shim.parent() {
        fs::create_dir_all(parent)?;
    }
    let _ = fs::remove_file(&shim);
    let exe = env::current_exe()?;
    #[cfg(unix)]
    std::os::unix::fs::symlink(&exe, &shim)?;
    #[cfg(windows)]
    fs::copy(&exe, &shim)?;

    let targets = targets_path(sdk)?;
    if let Some(parent) = targets.parent() {
        fs::create_dir_all(parent)?;
    }
    fs::write(&targets, render(&shim))?;
    Ok(targets)
}

fn render(shim: &Path) -> String {
    let directory = shim.parent().unwrap_or(Path::new("")).to_string_lossy();
    let escaped = directory
        .replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('\'', "%27");
    TARGETS
        .replace("{directory}", &escaped)
        .replace("{shim}", SHIM)
}

/// Возвращает false, если подмена не была подключена.
pub fn unlink(sdk: &Sdk) -> io::Result<bool> {
    let _ = fs::remove_file(shim_path()?);
    match fs::remove_file(targets_path(sdk)?) {
        Ok(()) => Ok(true),
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(false),
        Err(error) => Err(error),
    }
}

pub fn is_linked(sdk: &Sdk) -> io::Result<bool> {
    Ok(targets_path(sdk)?.is_file() && shim_path()?.exists())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rendered_targets_have_no_placeholders() {
        let text = render(Path::new("/home/a & b/.sfah/bin/sfah-csc"));
        assert!(text.contains("/home/a &amp; b/.sfah/bin"));
        assert!(!text.contains("{directory}") && !text.contains("{shim}"));
    }
}
