//! Когда воркеру оптимизировать горячий код. Числа обоих режимов — в docs/first-check.md.
//!
//! Обычно .NET ждёт, пока 100 мс не появится новых методов. Небольшое решение за это время уже проверено, и ранняя
//! оптимизация стоила бы ему больше, чем дала. На большом проекте новые методы идут подряд несколько секунд, и всё это
//! время работал бы медленный код. Какие проекты проверяет пользователь, видно по корням на диске: они остались от прошлых проверок.

use std::env;
use std::fs;
use std::path::Path;

/// Запись Microsoft.CodeAnalysis.CSharp занимает 6 МБ, самая большая у eShop.Web — 0,4 МБ.
const BIG: u64 = 1_000_000;

/// Числа шестнадцатеричные, так их читает .NET: без задержки и после 3000 вызовов.
const EARLY: [(&str, &str); 2] = [
    ("DOTNET_TC_CallCountingDelayMs", "0"),
    ("DOTNET_TC_CallCountThreshold", "BB8"),
];

/// Переменные для нового воркера. Заданное пользователем важнее.
pub fn variables(cache: &Path) -> &'static [(&'static str, &'static str)] {
    if has_big_project(cache) && EARLY.iter().all(|(name, _)| env::var_os(name).is_none()) {
        &EARLY
    } else {
        &[]
    }
}

fn has_big_project(cache: &Path) -> bool {
    fs::read_dir(cache.join("roots")).is_ok_and(|entries| {
        entries
            .flatten()
            .any(|entry| entry.metadata().is_ok_and(|data| data.len() > BIG))
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_big_projects_are_optimized_early() {
        let cache = tempfile::tempdir().unwrap();
        assert!(variables(cache.path()).is_empty());
        let roots = cache.path().join("roots");
        fs::create_dir(&roots).unwrap();
        fs::write(roots.join("small"), [0; 1000]).unwrap();
        assert!(variables(cache.path()).is_empty());
        let big = usize::try_from(BIG).unwrap() + 1;
        fs::write(roots.join("big"), vec![0; big]).unwrap();
        assert_eq!(variables(cache.path()), EARLY);
    }
}
