//! Вызов из прямого компилятора. Доверенный код: Verus его не проверяет. Любая неясность — отказ, а не согласие.
use crate::{check, claims, explain, text};

/// Читает ровно один метод и спрашивает доказанную проверку. Ошибка — почему методу нельзя верить.
fn judge(bytes: &[u8]) -> Result<(), String> {
    let text = std::str::from_utf8(bytes).map_err(|e| format!("не UTF-8: {e}"))?;
    let mut records = text::read(text);
    let record = records.next().ok_or("пустая запись")??;
    if records.next().is_some() {
        return Err("больше одного метода".into());
    }
    let found = claims::find(&record.method);
    check::check(&record.method, &found).map_err(|refusal| explain::explain(&record, &found, refusal))
}

/// Проверяет один метод в записи из README.md. 0: принят. Иначе отвергнут, и в `reason` лежит начало причины в UTF-8,
/// а ответ — её длина в байтах, не меньше 1 и не больше `room`, если `room` не ноль.
///
/// # Safety
/// `method` указывает на `count` байтов, `reason` — на `room` байтов, доступных для записи.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn sfah_regalloc_check(method: *const u8, count: usize, reason: *mut u8, room: usize) -> usize {
    let bytes = unsafe { std::slice::from_raw_parts(method, count) };
    // Паника не должна ни уйти в чужой код, ни сойти за согласие.
    let answer = std::panic::catch_unwind(|| judge(bytes)).unwrap_or_else(|_| Err("проверка упала".into()));
    let Err(mut why) = answer else { return 0 };
    if why.is_empty() {
        why.push('?');
    }
    let size = why.floor_char_boundary(room);
    unsafe { std::ptr::copy_nonoverlapping(why.as_ptr(), reason, size) };
    size.max(1)
}
