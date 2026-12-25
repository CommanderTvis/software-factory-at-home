#[cfg(target_os = "linux")]
use std::time::Duration;

use super::{Cores, Pressure, Usage};

/// Виды ядер различаются только на macOS.
pub fn cores() -> Cores {
    Cores {
        performance: std::thread::available_parallelism().map_or(1, std::num::NonZero::get),
        efficiency: 0,
    }
}

fn memory() -> sysinfo::System {
    let mut system = sysinfo::System::new();
    system.refresh_memory();
    system
}

pub fn total_memory() -> u64 {
    memory().total_memory()
}

pub fn available_memory() -> u64 {
    memory().available_memory()
}

pub fn pressure() -> Pressure {
    Pressure::Normal
}

pub fn leave_background() {}

/// Ближайшее к footprint в Linux: собственные страницы процесса и то, что ушло в своп.
#[cfg(target_os = "linux")]
pub fn usage(pid: u32) -> Option<Usage> {
    let read = |name: &str| std::fs::read_to_string(format!("/proc/{pid}/{name}")).ok();
    let status = read("status")?;
    let field = |name: &str| -> u64 {
        status
            .lines()
            .find_map(|line| line.strip_prefix(name)?.split_whitespace().next())
            .and_then(|value| value.parse().ok())
            .unwrap_or(0)
    };
    let stat = read("stat")?;
    // Имя процесса стоит в скобках и само может содержать пробелы и скобки.
    let times: Vec<u64> = stat
        .rsplit_once(')')?
        .1
        .split_whitespace()
        .skip(11)
        .take(4)
        .filter_map(|value| value.parse().ok())
        .collect();
    let &[user, system, child_user, child_system] = times.as_slice() else {
        return None;
    };
    // SAFETY: обычный системный вызов.
    let rate = u64::try_from(unsafe { libc::sysconf(libc::_SC_CLK_TCK) }).ok()?;
    let time = |count: u64| Duration::from_millis(count * 1000 / rate.max(1));
    // Счётчик переключений в `status` относится к одному главному потоку.
    let wakeups = std::fs::read_dir(format!("/proc/{pid}/task"))
        .into_iter()
        .flatten()
        .flatten()
        .filter_map(|task| std::fs::read_to_string(task.path().join("status")).ok())
        .filter_map(|text| {
            let line = text
                .lines()
                .find_map(|line| line.strip_prefix("voluntary_ctxt_switches:"))?;
            line.trim().parse::<u64>().ok()
        })
        .sum();
    Some(Usage {
        footprint: (field("RssAnon:") + field("VmSwap:")) << 10,
        cpu: time(user + system),
        children: time(child_user + child_system),
        wakeups,
        ..Usage::default()
    })
}

#[cfg(not(target_os = "linux"))]
pub fn usage(_: u32) -> Option<Usage> {
    None
}
