//! Вызов `settle` и `replace` из C#. Как и ffi.rs, этот файл Verus не проверяет: шаги выполняет тот, кто зовёт, а здесь только перекладываются числа.
use crate::ffi::{MISUSE, code, lists};
use crate::rebuild::{Ran, Record, Tools};
use crate::relocate::{Names, replace};
use crate::worktree::settle;
use std::ffi::c_void;
use vstd::prelude::Ghost;

/// Что рассказал выполненный шаг. Память принадлежит тому, кто зовёт, и нужна до следующего вызова.
#[repr(C)]
pub struct Told {
    changed: *const u32,
    changed_count: usize,
    reads: *const u32,
    reads_count: usize,
}

type Run = unsafe extern "C" fn(*mut c_void, usize, *mut Told);

struct Caller {
    run: Run,
    context: *mut c_void,
}

impl Tools for Caller {
    fn run(&mut self, at: usize) -> Ran {
        let mut told = Told { changed: std::ptr::null(), changed_count: 0, reads: std::ptr::null(), reads_count: 0 };
        let copy = |from: *const u32, count: usize| if count == 0 { Vec::new() } else { unsafe { std::slice::from_raw_parts(from, count) }.to_vec() };
        unsafe { (self.run)(self.context, at, &mut told) };
        Ran { changed: copy(told.changed, told.changed_count), reads: copy(told.reads, told.reads_count) }
    }
}

/// Сборка нового worktree рядом с собранным. 0: закончена, иначе причина отказа. Списки идут подряд, перед каждым его длина: что прочли
/// проекты, чтения и записи каждого шага, отличия от соседа, номера шагов, чьи результаты у него не взяты.
///
/// # Safety
/// `words` указывает на `count` чисел, `run` выполняет шаг и отвечает указателями, которые живут до следующего вызова.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn sfah_worktree_settle(files: u32, words: *const u32, count: usize, run: Run, context: *mut c_void) -> i32 {
    let Some(mut all) = lists(unsafe { std::slice::from_raw_parts(words, count) }) else {
        return MISUSE;
    };
    if all.len() < 3 || all.len().is_multiple_of(2) {
        return MISUSE;
    }
    let (not_taken, edited) = (all.pop().unwrap(), all.pop().unwrap());
    let mut all = all.into_iter();
    let plan_reads = all.next().unwrap();
    let (mut reads, mut writes) = (Vec::new(), Vec::new());
    while let (Some(read), Some(written)) = (all.next(), all.next()) {
        reads.push(read);
        writes.push(written);
    }
    let again = (0..writes.len()).map(|step| not_taken.contains(&(step as u32))).collect();
    match settle(&mut Caller { run, context }, Record { files, plan_reads, reads, writes }, &again, &edited, Ghost::assume_new(), Ghost::assume_new()) {
        Ok(_) => 0,
        Err(why) => code(why),
    }
}

/// Замена места в тексте. Списки: текст, затем для каждого имени — прежнее, новое и список из одного числа, папка ли это; байт — это число.
/// Ответ: сколько байт получилось; если их не больше `room`, они записаны в `result`.
///
/// # Safety
/// `words` указывает на `count` чисел, `result` — на `room` байт.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn sfah_replace(words: *const u32, count: usize, result: *mut u8, room: usize) -> isize {
    let Some(all) = lists(unsafe { std::slice::from_raw_parts(words, count) }) else {
        return MISUSE as isize;
    };
    let bytes = |list: &Vec<u32>| list.iter().map(|&b| b as u8).collect::<Vec<u8>>();
    let Some((text, names)) = all.split_first() else {
        return MISUSE as isize;
    };
    let names = names.chunks_exact(3).map(|one| Names { from: bytes(&one[0]), to: bytes(&one[1]), is_path: one[2] == [1] }).collect();
    let made = replace(&bytes(text), &names);
    if made.len() <= room {
        unsafe { std::ptr::copy_nonoverlapping(made.as_ptr(), result, made.len()) };
    }
    made.len() as isize
}
