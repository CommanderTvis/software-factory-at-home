//! Прототип повторного использования работы rustc между worktree. Одна программа в двух ролях:
//!
//!   sfah-rust check|build [параметры cargo]   готовит target нового worktree и запускает обычный cargo
//!   sfah-rust clean-store                      чистит хранилище до предела, сама чистка идёт и после сборок, раз в час
//!   sfah-rust <rustc> <параметры rustc>       так её вызывает cargo как RUSTC_WORKSPACE_WRAPPER
//!
//! Правило одно: любое сомнение означает обычную компиляцию.
mod compile;
mod limit;
mod observe;
mod record;
mod seed;
mod store;

use std::path::{Path, PathBuf};
use std::process::ExitCode;

fn main() -> ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();
    match args.first().map(String::as_str) {
        Some("check" | "build" | "test") => seed::run(&args),
        Some(rustc) if Path::new(rustc).file_stem().is_some_and(|name| name == "rustc") => compile::run(rustc, &args[1..]),
        // Только наша команда: у cargo clean параметры другие, и чистит она target.
        Some("clean-store") => clean_store(),
        _ => {
            eprintln!("usage: sfah-rust check|build|test [cargo arguments]\n       sfah-rust clean-store");
            ExitCode::from(2)
        }
    }
}

fn clean_store() -> ExitCode {
    match store::root().map(|root| limit::clean(&root)) {
        Some(Ok(Some(done))) => println!("store: {} MB, was {} MB, removed {} entries", done.after >> 20, done.before >> 20, done.removed),
        Some(Ok(None)) => println!("store: nothing to clean"),
        Some(Err(error)) => {
            eprintln!("sfah-rust: {error}");
            return ExitCode::from(2);
        }
        None => println!("store: switched off"),
    }
    ExitCode::SUCCESS
}

/// Наш rustc с хешем интерфейса лежит рядом. Его нет, если для этого выпуска rustc он не собран.
fn own_rustc() -> Option<PathBuf> {
    let path = std::env::current_exe().ok()?.with_file_name("sfah-rustc");
    path.exists().then_some(path)
}

/// Папка этой программы: в ней лежит и наш rustc.
fn own_folder() -> Option<PathBuf> {
    Some(std::env::current_exe().ok()?.parent()?.to_path_buf())
}

/// SFAH_RUST_OFF выключает части прототипа: driver — свой rustc и с ним ранний останов, seed — перенос target, store — хранилище,
/// observe — слежку за build.rs и макросами. Нужна замеру и проверке.
fn off(part: &str) -> bool {
    std::env::var("SFAH_RUST_OFF").is_ok_and(|parts| parts.split(',').any(|p| p == part))
}

/// SFAH_RUST_LOG=1 печатает, что сделано с каждым крейтом.
fn log(text: impl std::fmt::Display) {
    if let Ok(file) = std::env::var("SFAH_RUST_LOG") {
        use std::io::Write;
        if let Ok(mut file) = std::fs::OpenOptions::new().create(true).append(true).open(file) {
            let _ = file.write_all(format!("{text}\n").as_bytes());
        }
    }
}
