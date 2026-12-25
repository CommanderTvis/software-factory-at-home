//! Когда свободному воркеру отдавать память системе. Бюджет ограничивает воркеры сверху, а здесь речь о том,
//! что держать без дела: память ноутбука общая с IDE, браузером и агентами.

use std::time::Duration;

use crate::machine::Pressure;

/// Чем дальше, тем больше отдаётся и тем дороже следующая проверка.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub enum Relief {
    None,
    /// Собрать мусор и вернуть свободные страницы. Кэши остаются, следующая проверка так же быстра.
    Garbage,
    /// Вытеснить кэши: следующая проверка заново читает файлы.
    Caches,
    /// Завершить воркер: следующая проверка ждёт его запуска.
    Process,
}

/// Агент после ответа обычно правит следующий файл через несколько секунд, и мешать ему сборкой мусора не стоит.
const QUIET: Duration = Duration::from_secs(30);
/// Когда система уже просит память, ждать так долго нельзя.
const SHORT: Duration = Duration::from_secs(5);

/// Что должен отдать воркер, у которого столько времени нет запросов.
pub fn wanted(pressure: Pressure, idle: Duration) -> Relief {
    match pressure {
        Pressure::Critical if idle >= crate::paths::time_limit("relief-short", SHORT) => {
            Relief::Process
        }
        Pressure::Warning if idle >= crate::paths::time_limit("relief-short", SHORT) => {
            Relief::Caches
        }
        _ if idle >= crate::paths::time_limit("relief-quiet", QUIET) => Relief::Garbage,
        _ => Relief::None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn idle_worker_gives_more_under_pressure() {
        let after = |pressure, seconds| wanted(pressure, Duration::from_secs(seconds));
        assert_eq!(after(Pressure::Normal, 1), Relief::None);
        assert_eq!(after(Pressure::Normal, 60), Relief::Garbage);
        assert_eq!(after(Pressure::Warning, 1), Relief::None);
        assert_eq!(after(Pressure::Warning, 10), Relief::Caches);
        assert_eq!(after(Pressure::Critical, 10), Relief::Process);
    }
}
