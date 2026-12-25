//! Что система знает о машине и процессах: виды ядер, свободная память и её давление, расход процесса.
//! Всё, чем здесь отличается macOS, собрано в `machine/macos.rs`.

use std::time::Duration;

#[cfg(target_os = "macos")]
#[path = "machine/macos.rs"]
mod system;
#[cfg(not(target_os = "macos"))]
#[path = "machine/other.rs"]
mod system;

pub use system::{available_memory, cores, leave_background, total_memory, usage};

/// Ядра по видам. Экономичные в несколько раз медленнее, и считать их наравне с быстрыми нельзя.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Cores {
    pub performance: usize,
    pub efficiency: usize,
}

/// Давление памяти, как его объявляет macOS. На других системах всегда обычное.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub enum Pressure {
    Normal,
    /// Система сжимает память и просит отдать лишнее.
    Warning,
    /// Дальше своп.
    Critical,
}

impl Pressure {
    pub fn name(self) -> &'static str {
        match self {
            Self::Normal => "normal",
            Self::Warning => "warning",
            Self::Critical => "critical",
        }
    }
}

/// Давление сейчас. `SFAH_LIMITS=pressure=2` или `4` подменяет ответ системы: настоящее давление в тестах не создать.
pub fn pressure() -> Pressure {
    match crate::paths::limit("pressure", 0) {
        0 => system::pressure(),
        level => level_of(level),
    }
}

/// Уровни `DISPATCH_MEMORYPRESSURE_*`: 1 обычный, 2 предупреждение, 4 критический.
fn level_of(level: u64) -> Pressure {
    match level {
        0 | 1 => Pressure::Normal,
        2 | 3 => Pressure::Warning,
        _ => Pressure::Critical,
    }
}

/// Расход процесса с его запуска.
#[derive(Clone, Copy, Debug, Default)]
pub struct Usage {
    /// Память, которую система числит за процессом вместе со сжатой. На macOS это столбец «Память» в Мониторинге системы.
    pub footprint: u64,
    /// Наибольшая такая память. Известна только на macOS.
    pub peak: Option<u64>,
    pub cpu: Duration,
    /// Время завершившихся потомков, которых процесс дождался, например MSBuild.
    pub children: Duration,
    /// Часть `cpu`, которая прошла на быстрых ядрах. Известна только на Apple Silicon.
    pub fast: Option<Duration>,
    /// Сколько раз процесс просыпался.
    pub wakeups: u64,
}

/// Строки `имя=значение` о машине и о каждом процессе: их читает `scripts/machine-check.cs`.
pub fn describe(processes: &[u32]) -> String {
    let cores = cores();
    let mut text = format!(
        "performance_cores={}\nefficiency_cores={}\nmemory_mb={}\navailable_mb={}\npressure={}\n",
        cores.performance,
        cores.efficiency,
        total_memory() >> 20,
        available_memory() >> 20,
        pressure().name()
    );
    for pid in processes {
        let Some(usage) = usage(*pid) else {
            text.push_str(&format!("pid={pid} gone=1\n"));
            continue;
        };
        text.push_str(&format!(
            "pid={pid} footprint_mb={} cpu_ms={} children_ms={} wakeups={}",
            usage.footprint >> 20,
            usage.cpu.as_millis(),
            usage.children.as_millis(),
            usage.wakeups
        ));
        if let Some(peak) = usage.peak {
            text.push_str(&format!(" peak_mb={}", peak >> 20));
        }
        if let Some(fast) = usage.fast {
            text.push_str(&format!(" fast_ms={}", fast.as_millis()));
        }
        text.push('\n');
    }
    text
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn machine_is_described_truthfully() {
        let cores = cores();
        assert!(cores.performance > 0);
        let all = std::thread::available_parallelism().unwrap().get();
        assert!(cores.performance + cores.efficiency <= all.max(1) * 2);
        assert!(available_memory() > 0 && available_memory() <= total_memory());
    }

    #[test]
    fn own_usage_grows_with_work() {
        let pid = std::process::id();
        let Some(before) = usage(pid) else {
            return; // Windows
        };
        let block = vec![1_u8; 64 << 20];
        let mut sum = 0_u64;
        for _ in 0..20 {
            sum += block.iter().map(|byte| u64::from(*byte)).sum::<u64>();
        }
        let after = usage(pid).unwrap();
        assert_eq!(std::hint::black_box(sum), 20 * (64 << 20));
        assert!(
            after.footprint >= before.footprint + (50 << 20),
            "{before:?} {after:?}"
        );
        assert!(after.cpu > before.cpu, "{before:?} {after:?}");
        // Единицы времени: полсекунды работы не могут выглядеть как час или наносекунда.
        assert!(after.cpu < Duration::from_secs(600));
        assert!(after.fast.is_none_or(|fast| fast <= after.cpu));
        drop(block);
    }

    #[test]
    fn pressure_levels_follow_dispatch() {
        assert_eq!(level_of(1), Pressure::Normal);
        assert_eq!(level_of(2), Pressure::Warning);
        assert_eq!(level_of(4), Pressure::Critical);
        assert!(Pressure::Critical > Pressure::Warning);
    }
}
