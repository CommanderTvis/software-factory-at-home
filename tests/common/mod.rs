//! То, чем проверки отличаются на Unix и на Windows.
#![allow(dead_code)] // каждому набору нужна своя часть

use std::env::consts::EXE_SUFFIX;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;

use sysinfo::{Pid, ProcessRefreshKind, ProcessStatus, ProcessesToUpdate, System, UpdateKind};

/// Имя подмены csc. На Windows у неё расширение программы.
pub fn shim() -> String {
    format!("sfah-csc{EXE_SUFFIX}")
}

/// Собранный `artifacts/dist`.
pub fn dist_program() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("artifacts/dist/bin")
        .join(format!("sfah{EXE_SUFFIX}"))
}

/// Есть ли в `artifacts/dist` воркер и движок в машинном коде. `SFAH_NATIVE_BUILD=0` собирает без них, и тогда их проверкам нечего проверять.
/// За тем, чтобы они были там, где должны, следят задачи CI, которые их собирают.
pub fn has_native_code() -> bool {
    let workers = Path::new(env!("CARGO_MANIFEST_DIR")).join("artifacts/dist/libexec/sfah/workers");
    let found = ["10.0.404", "11.0.100"].iter().all(|sdk| {
        let worker = workers.join(format!("roslyn-{sdk}"));
        worker
            .join(format!("sfah-worker-native{EXE_SUFFIX}"))
            .is_file()
            && worker
                .join(format!("engine/{sdk}/MSBuild{EXE_SUFFIX}"))
                .is_file()
    });
    if !found {
        eprintln!("НЕ ПРОВЕРЕНО: программ в машинном коде в artifacts/dist нет");
    }
    found
}

/// Настоящий путь: на macOS временная папка доступна и через символическую ссылку.
/// На Windows `canonicalize` добавил бы префикс, который не понимает MSBuild.
pub fn real(path: &Path) -> PathBuf {
    if cfg!(windows) {
        std::path::absolute(path).unwrap()
    } else {
        path.canonicalize().unwrap()
    }
}

/// Пути в тексте с разделителями этой системы.
pub fn native(text: &str) -> String {
    text.replace('/', std::path::MAIN_SEPARATOR_STR)
}

/// Копирует программу отдельным процессом. Если писать файл самим, соседний тест, запуская в этот момент процесс,
/// унаследует открытый дескриптор, и система откажется выполнять файл.
pub fn install(from: &Path, to: &Path) {
    if cfg!(windows) {
        fs::copy(from, to).unwrap();
        return;
    }
    let status = Command::new("cp").args([from, to]).status().unwrap();
    assert!(status.success());
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fs::set_permissions(to, fs::Permissions::from_mode(0o755)).unwrap();
    }
}

/// Подмена csc, какой её делает `sfah link`.
pub fn install_shim(program: &Path, shim: &Path) {
    #[cfg(unix)]
    std::os::unix::fs::symlink(program, shim).unwrap();
    #[cfg(windows)]
    {
        fs::copy(program, shim).unwrap();
        fs::write(shim.with_extension("origin"), program.to_str().unwrap()).unwrap();
    }
}

/// Обновляет программу, не трогая работающих процессов: старый файл заменяется, а не переписывается.
pub fn upgrade(from: &Path, program: &Path) {
    let fresh = program.with_extension("new");
    install(from, &fresh);
    if cfg!(windows) {
        // Файл работающей программы заменить нельзя, а переименовать можно. Копия наследует время оригинала,
        // у настоящей новой версии оно своё.
        fs::rename(program, program.with_extension("old")).unwrap();
        let file = fs::File::options().write(true).open(&fresh).unwrap();
        file.set_modified(std::time::SystemTime::now()).unwrap();
    }
    fs::rename(&fresh, program).unwrap();
}

/// Завершённый процесс, которого ещё не забрал родитель, живым не считается.
pub fn alive(pid: u32) -> bool {
    let pid = Pid::from_u32(pid);
    let mut system = System::new();
    system.refresh_processes(ProcessesToUpdate::Some(&[pid]), true);
    system
        .process(pid)
        .is_some_and(|process| process.status() != ProcessStatus::Zombie)
}

pub fn kill(pid: u32) {
    let pid = Pid::from_u32(pid);
    let mut system = System::new();
    system.refresh_processes(ProcessesToUpdate::Some(&[pid]), true);
    assert!(system.process(pid).unwrap().kill());
}

/// Командная строка и окружение каждого процесса, который удаётся прочитать.
pub fn processes() -> Vec<(String, Vec<String>)> {
    let mut system = System::new();
    system.refresh_processes_specifics(
        ProcessesToUpdate::All,
        true,
        ProcessRefreshKind::nothing()
            .with_cmd(UpdateKind::Always)
            .with_environ(UpdateKind::Always)
            .without_tasks(),
    );
    let text = |parts: &[std::ffi::OsString]| -> Vec<String> {
        parts
            .iter()
            .map(|part| part.to_string_lossy().into_owned())
            .collect()
    };
    system
        .processes()
        .values()
        .map(|process| (text(process.cmd()).join(" "), text(process.environ())))
        .collect()
}
