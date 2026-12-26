//! `sfah keep`: шаг после публикации, например раскладка в .app и подпись, один раз на одинаковое содержимое. Команда обязана зависеть
//! только от названных папок и своих параметров: проверить это нечем, и за это отвечает тот, кто её пишет.

use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode};
use std::time::Instant;

use crate::paths;
use crate::publish::command::normal;
use crate::publish::hashes::{Hashes, hex, temporary, text_hash, write_whole};
use crate::publish::outside::resolve;
use crate::publish::tree::name_from;

const PREFIX: &str = "Software Factory at Home:";

pub fn keep(from: &[PathBuf], to: &Path, command: &[String]) -> io::Result<ExitCode> {
    let clock = Instant::now();
    let current = std::env::current_dir()?;
    let to = normal(&current.join(to));
    if from.iter().any(|from| {
        to.starts_with(normal(&current.join(from))) || normal(&current.join(from)).starts_with(&to)
    }) {
        return Err(io::Error::other(
            "--from and --to must not contain each other",
        ));
    }
    let folder = paths::home()?.join("cache/publish");
    paths::private_dir(&folder)?;
    let mut hashes = Hashes::load(folder.join("hashes"));
    let key = key(from, &to, command, &current, &mut hashes)?;
    let stored = folder.join("trees").join(&key);
    let (content, list) = (stored.join("content"), stored.join("listing"));
    if let Ok(expected) = fs::read_to_string(&list) {
        if listing(&to, &mut hashes).is_ok_and(|now| now == expected) {
            hashes.save()?;
            println!("{PREFIX} {} is already in place", to.display());
            return Ok(ExitCode::SUCCESS);
        }
        if listing(&content, &mut hashes).is_ok_and(|now| now == expected) {
            replace(&content, &to)?;
            hashes.save()?;
            println!(
                "{PREFIX} {} cloned in {} ms, the command did not run",
                to.display(),
                clock.elapsed().as_millis()
            );
            return Ok(ExitCode::SUCCESS);
        }
        eprintln!(
            "{PREFIX} the stored copy of {} is damaged, running the command",
            to.display()
        );
    }
    let status = Command::new(&command[0]).args(&command[1..]).status()?;
    if !status.success() {
        return Ok(ExitCode::from(
            status
                .code()
                .and_then(|code| u8::try_from(code).ok())
                .unwrap_or(1),
        ));
    }
    // Команда могла изменить и то, из чего делала: тогда результат получен не из того, что записано в ключе.
    if self::key(from, &to, command, &current, &mut hashes)? != key {
        eprintln!(
            "{PREFIX} {} is not kept: its sources changed during the command",
            to.display()
        );
        return Ok(ExitCode::SUCCESS);
    }
    let result = listing(&to, &mut hashes)?;
    if stored.exists() {
        fs::remove_dir_all(&stored)?;
    }
    fs::create_dir_all(&stored)?;
    clone(&to, &content)?;
    if listing(&content, &mut hashes)? == result {
        write_whole(&list, result.as_bytes())?;
    }
    hashes.save()?;
    Ok(ExitCode::SUCCESS)
}

fn key(
    from: &[PathBuf],
    to: &Path,
    command: &[String],
    current: &Path,
    hashes: &mut Hashes,
) -> io::Result<String> {
    let mut text = format!("1\n{}\n{command:?}\n", name_from(current, to));
    let program = resolve(&command[0]).ok_or_else(|| {
        io::Error::new(
            io::ErrorKind::NotFound,
            format!("{} is not found", command[0]),
        )
    })?;
    text.push_str(
        &hashes
            .one(&program)?
            .map(|found| hex(&found.hash))
            .unwrap_or_default(),
    );
    for source in from {
        text.push_str(&format!(
            "\n{}\n{}",
            source.display(),
            listing(&normal(&current.join(source)), hashes)?
        ));
    }
    Ok(text_hash(text.as_bytes())[..32].to_owned())
}

/// Имена, права, ссылки и содержимое всего, что лежит по этому пути.
fn listing(path: &Path, hashes: &mut Hashes) -> io::Result<String> {
    let mut entries = Vec::new();
    walk(path, &mut entries)?;
    let files: Vec<PathBuf> = entries
        .iter()
        .filter(|(_, kind)| kind == "file")
        .map(|(path, _)| path.clone())
        .collect();
    let mut found = hashes.of(&files)?.into_iter();
    let mut text = String::new();
    for (entry, kind) in &entries {
        let value = match kind.as_str() {
            "file" => {
                let found = found
                    .next()
                    .flatten()
                    .ok_or_else(|| io::Error::other(format!("{} disappeared", entry.display())))?;
                format!("{:o} {}", found.stat.mode & 0o777, hex(&found.hash))
            }
            other => other.to_owned(),
        };
        text.push_str(&format!("{}\t{value}\n", name_from(path, entry)));
    }
    Ok(text)
}

fn walk(path: &Path, entries: &mut Vec<(PathBuf, String)>) -> io::Result<()> {
    let data = fs::symlink_metadata(path)?;
    if data.is_symlink() {
        entries.push((
            path.to_path_buf(),
            format!("-> {}", fs::read_link(path)?.display()),
        ));
    } else if data.is_dir() {
        entries.push((path.to_path_buf(), "folder".into()));
        let mut nested: Vec<PathBuf> = fs::read_dir(path)?
            .map(|entry| Ok(entry?.path()))
            .collect::<io::Result<_>>()?;
        nested.sort();
        for path in nested {
            walk(&path, entries)?;
        }
    } else {
        entries.push((path.to_path_buf(), "file".into()));
    }
    Ok(())
}

/// Клон рядом с местом и замена одним переименованием: прерванная команда не оставит половину программы.
fn replace(content: &Path, to: &Path) -> io::Result<()> {
    let copy = temporary(to);
    let old = temporary(to);
    let result = clone(content, &copy).and_then(|()| {
        let had = fs::symlink_metadata(to).is_ok();
        if had {
            fs::rename(to, &old)?;
        }
        fs::rename(&copy, to).inspect_err(|_| {
            if had {
                let _ = fs::rename(&old, to);
            }
        })
    });
    for path in [&copy, &old] {
        if let Ok(data) = fs::symlink_metadata(path) {
            let _ = if data.is_dir() {
                fs::remove_dir_all(path)
            } else {
                fs::remove_file(path)
            };
        }
    }
    result
}

/// `fs::copy` на macOS клонирует файл вместе с его атрибутами, а в них codesign хранит подпись файлов, которые не являются Mach-O.
fn clone(from: &Path, to: &Path) -> io::Result<()> {
    let data = fs::symlink_metadata(from)?;
    if let Some(parent) = to.parent() {
        fs::create_dir_all(parent)?;
    }
    if data.is_symlink() {
        #[cfg(unix)]
        return std::os::unix::fs::symlink(fs::read_link(from)?, to);
        #[cfg(not(unix))]
        return Err(io::Error::other(format!("{} is a link", from.display())));
    }
    if !data.is_dir() {
        return fs::copy(from, to).map(|_| ());
    }
    fs::create_dir(to)?;
    for entry in fs::read_dir(from)? {
        let entry = entry?;
        clone(&entry.path(), &to.join(entry.file_name()))?;
    }
    Ok(())
}
