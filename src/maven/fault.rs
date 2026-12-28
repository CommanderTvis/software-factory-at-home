//! Нарочные ошибки для сверки: `gradle/restore/verify.cs` обязана найти каждую.
//! Есть только в сборке с `--features faults`, в обычной программе этот код пуст.

#[cfg(feature = "faults")]
pub fn is(name: &str) -> bool {
    use std::sync::OnceLock;
    static FAULT: OnceLock<String> = OnceLock::new();
    FAULT.get_or_init(|| std::env::var("SFAH_FAULT").unwrap_or_default()) == name
}

#[cfg(not(feature = "faults"))]
pub const fn is(_: &str) -> bool {
    false
}

/// Журнал ответов для лаборатории: файл из `SFAH_TRACE`. В нём адреса, поэтому в готовой программе его нет.
#[cfg(feature = "faults")]
pub fn note(is_guess: bool, begun: std::time::Instant, url: &str, answer: &super::http::Answer) {
    use super::http::Answer;
    use std::io::Write;
    static FILE: std::sync::OnceLock<Option<std::fs::File>> = std::sync::OnceLock::new();
    let file = FILE.get_or_init(|| {
        let path = std::env::var_os("SFAH_TRACE")?;
        let mut options = std::fs::File::options();
        options.create(true).append(true).open(path).ok()
    });
    if let Some(mut file) = file.as_ref() {
        let kind = if is_guess { "G" } else { "A" };
        let wait = begun.elapsed().as_millis();
        let size = match answer {
            Answer::Found(entry) => entry.size.to_string(),
            Answer::Missing { .. } => "missing".into(),
            Answer::Pass(reason) => (*reason).into(),
        };
        let now = super::store::now();
        let _ = file.write_all(format!("{now}\t{kind}\t{wait}\t{size}\t{url}\n").as_bytes());
    }
}
