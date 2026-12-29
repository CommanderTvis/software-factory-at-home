//! Вызов из C#. Этот файл Verus не проверяет: он только перекладывает числа и сам смотрит, выполнены ли условия `keep` и `repeated`.
use crate::rebuild::{Ran, Rebuild, Record, Refusal};
use vstd::prelude::Ghost;

/// Шаг ещё не готов, уже закончен или просят оставить то, что нужно повторить.
pub(crate) const MISUSE: i32 = -1;

pub(crate) fn code(refusal: Refusal) -> i32 {
    match refusal {
        Refusal::UnknownFile => 1,
        Refusal::TwoWriters => 2,
        Refusal::WrongOrder => 3,
        Refusal::PlanReadsOutput => 4,
        Refusal::PlanChanged => 5,
        Refusal::OutputChanged => 6,
    }
}

pub struct Session(Option<Rebuild>);

impl Session {
    fn ask(&self, step: usize) -> i32 {
        match &self.0 {
            Some(state) if state.is_ready(step, Ghost::assume_new(), Ghost::assume_new()) => {
                state.must_repeat(step, Ghost::assume_new(), Ghost::assume_new()) as i32
            }
            _ => MISUSE,
        }
    }
}

/// Списки подряд, перед каждым его длина: что прочли проекты, затем чтения и записи каждого шага, затем правка.
pub(crate) fn lists(mut words: &[u32]) -> Option<Vec<Vec<u32>>> {
    let mut all = Vec::new();
    while let Some((&count, rest)) = words.split_first() {
        let list = rest.get(..count as usize)?;
        all.push(list.to_vec());
        words = &rest[count as usize..];
    }
    Some(all)
}

/// Начинает сборку после правки. Null: нужны цели, причина в `refusal`.
///
/// # Safety
/// `words` указывает на `count` чисел, `refusal` — на одно.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn sfah_rebuild_start(files: u32, words: *const u32, count: usize, refusal: *mut i32) -> *mut Session {
    let fail = |why: i32| {
        unsafe { *refusal = why };
        std::ptr::null_mut()
    };
    let Some(mut all) = lists(unsafe { std::slice::from_raw_parts(words, count) }) else {
        return fail(MISUSE);
    };
    if all.len() < 2 || all.len() % 2 != 0 {
        return fail(MISUSE);
    }
    let edited = all.pop().unwrap();
    let mut all = all.into_iter();
    let plan_reads = all.next().unwrap();
    let (mut reads, mut writes) = (Vec::new(), Vec::new());
    while let (Some(read), Some(written)) = (all.next(), all.next()) {
        reads.push(read);
        writes.push(written);
    }
    let record = Record { files, plan_reads, reads, writes };
    match Rebuild::start(record, &edited, Ghost::assume_new(), Ghost::assume_new(), Ghost::assume_new()) {
        Ok(state) => Box::into_raw(Box::new(Session(Some(state)))),
        Err(why) => fail(code(why)),
    }
}

/// 1: шаг нужно повторить, 0: оставить, -1: ещё рано или уже поздно.
///
/// # Safety
/// `session` получен от `sfah_rebuild_start` и не освобождён.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn sfah_rebuild_ask(session: *const Session, step: usize) -> i32 {
    unsafe { &*session }.ask(step)
}

/// Шаг оставлен. 0: принято.
///
/// # Safety
/// `session` получен от `sfah_rebuild_start` и не освобождён, других вызовов с ним сейчас нет.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn sfah_rebuild_keep(session: *mut Session, step: usize) -> i32 {
    let session = unsafe { &mut *session };
    if session.ask(step) != 0 {
        return MISUSE;
    }
    session.0.as_mut().unwrap().keep(step, Ghost::assume_new(), Ghost::assume_new());
    0
}

/// Шаг повторён. 0: принято, иначе причина отказа, и сессия больше не годится.
///
/// # Safety
/// `session` как в `sfah_rebuild_keep`; `changed` и `reads` указывают на столько чисел, сколько названо.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn sfah_rebuild_repeated(session: *mut Session, step: usize, changed: *const u32, changed_count: usize, reads: *const u32, reads_count: usize) -> i32 {
    let session = unsafe { &mut *session };
    if session.ask(step) < 0 {
        return MISUSE;
    }
    let ran = unsafe {
        Ran {
            changed: std::slice::from_raw_parts(changed, changed_count).to_vec(),
            reads: std::slice::from_raw_parts(reads, reads_count).to_vec(),
        }
    };
    match session.0.as_mut().unwrap().repeated(step, ran, Ghost::assume_new(), Ghost::assume_new(), Ghost::assume_new()) {
        Ok(()) => 0,
        Err(why) => {
            session.0 = None;
            code(why)
        }
    }
}

/// # Safety
/// `session` получен от `sfah_rebuild_start` и освобождается один раз.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn sfah_rebuild_free(session: *mut Session) {
    drop(unsafe { Box::from_raw(session) });
}
