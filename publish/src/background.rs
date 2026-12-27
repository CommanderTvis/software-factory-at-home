//! Работа после ответа. Команда пользователя уже закончилась, а наполнение хранилища идёт в отдельном процессе с низшим приоритетом.
//! Всё, что скрипт может тут же сменить или удалить, до ответа переснимается в сторону.

use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::{fs, io, thread};

use crate::publish::hashes::{Stat, threads};

/// Выполняет работу в отдельном процессе и сразу возвращается. Где так нельзя, выполняет её на месте.
/// Замки, открытые до вызова, остаются у нового процесса, пока он их не закроет.
pub fn detach(work: impl FnOnce()) {
    #[cfg(unix)]
    {
        use std::io::Write;
        let _ = io::stdout().flush();
        // Потоков в этот момент нет: все они закончились вместе со своими областями.
        match unsafe { libc::fork() } {
            0 => {
                unsafe {
                    // Ни Ctrl+C, ни закрытый терминал к работе уже не относятся, а чужой канал вывода держал бы того, кто его читает.
                    libc::setsid();
                    let nothing = libc::open(c"/dev/null".as_ptr(), libc::O_RDWR);
                    for stream in 0..3 {
                        libc::dup2(nothing, stream);
                    }
                    for signal in [libc::SIGINT, libc::SIGTERM, libc::SIGHUP] {
                        libc::signal(signal, libc::SIG_DFL);
                    }
                    libc::setpriority(libc::PRIO_PROCESS, 0, 10);
                }
                let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(work));
                unsafe { libc::_exit(0) };
            }
            -1 => work(),
            // Уборка за собой теперь дело нового процесса.
            _ => std::mem::forget(work),
        }
    }
    #[cfg(not(unix))]
    work();
}

/// Делает одно и то же с каждым элементом в нескольких потоках. Первая ошибка — ошибка всего.
pub fn each<T: Sync, R: Send>(
    items: &[T],
    act: impl Fn(&T) -> io::Result<R> + Sync,
) -> io::Result<Vec<R>> {
    let next = AtomicUsize::new(0);
    let mut found = thread::scope(|scope| {
        let workers: Vec<_> = (0..threads(items.len() * 16))
            .map(|_| {
                scope.spawn(|| {
                    let mut mine = Vec::new();
                    loop {
                        let at = next.fetch_add(1, Ordering::Relaxed);
                        let Some(item) = items.get(at) else {
                            return Ok::<_, io::Error>(mine);
                        };
                        mine.push((at, act(item)?));
                    }
                })
            })
            .collect();
        workers
            .into_iter()
            .map(|worker| worker.join().unwrap())
            .collect::<io::Result<Vec<_>>>()
    })?
    .into_iter()
    .flatten()
    .collect::<Vec<_>>();
    found.sort_by_key(|(at, _)| *at);
    Ok(found.into_iter().map(|(_, result)| result).collect())
}

/// Копия файла, который за это время не менялся. Отдаёт его состояние.
pub fn capture(file: &Path, copy: &PathBuf) -> io::Result<Stat> {
    let before = Stat::of(&fs::metadata(file)?);
    fs::copy(file, copy)?;
    if Stat::of(&fs::metadata(file)?) != before {
        return Err(io::Error::other(format!(
            "{} changed while it was copied",
            file.display()
        )));
    }
    Ok(before)
}
