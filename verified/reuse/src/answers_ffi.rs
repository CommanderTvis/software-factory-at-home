//! Готовые ответы, вызванные из C#: verified/reuse/against-answers. Обе стороны отвечают на одни и те же вопросы: ключи и ответ компилятора
//! модель получает уже записанными, а порядок работы и решения остаются за доказанным `ask`.
use crate::answers::*;
#[allow(unused_imports)] // утверждения видит только Verus
use crate::answers_theorem::*;
use vstd::prelude::*;

verus! {

/// Один вопрос, как он прошёл на самом деле: ключ до работы, ответ, ключ после неё.
pub struct Recorded {
    pub keys: Vec<Key>,
    pub answer: u64,
    pub ran: bool,
}

impl Machine for Recorded {
    uninterp spec fn compiler(&self) -> Compiler;

    uninterp spec fn history(&self) -> History;

    uninterp spec fn now(&self) -> nat;

    #[verifier::external_body]
    fn key(&mut self, _question: u64) -> (key: Key) {
        self.keys.pop().unwrap()
    }

    #[verifier::external_body]
    fn run(&mut self, _question: u64) -> (answer: u64) {
        self.ran = true;
        self.answer
    }
}

} // verus!

/// Файл, номер его содержимого и время, подряд.
unsafe fn files(words: *const u64, count: usize) -> Vec<(u32, u64)> {
    unsafe { std::slice::from_raw_parts(words, count * 3) }.chunks_exact(3).map(|one| (one[0] as u32, one[1])).collect()
}

unsafe fn key(words: *const u64, count: usize) -> Key {
    let stamps = unsafe { std::slice::from_raw_parts(words, count * 3) }.chunks_exact(3).map(|one| one[2]).collect();
    Key { files: unsafe { files(words, count) }, stamps }
}

#[unsafe(no_mangle)]
pub extern "C" fn sfah_answers_new() -> *mut Answers {
    Box::into_raw(Box::new(Answers::new()))
}

/// Есть ли готовый ответ. 1: он в `answer`.
///
/// # Safety
/// `answers` получен от `sfah_answers_new` и не освобождён, `words` указывает на `count` троек, `answer` — на одно число.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn sfah_answers_find(answers: *const Answers, question: u64, words: *const u64, count: usize, answer: *mut u64) -> i32 {
    let answers = unsafe { &*answers };
    match answers.find(question, &unsafe { files(words, count) }) {
        Some(at) => {
            unsafe { *answer = answers.entries[at].answer };
            1
        }
        None => 0,
    }
}

/// Весь вопрос. 0: взят готовый ответ, 1: ответ посчитан и записан, 2: посчитан, но не записан.
///
/// # Safety
/// `answers` как в `sfah_answers_find`, других вызовов с ним сейчас нет. `before` и `after` указывают на столько троек, сколько названо.
/// `answer` указывает на ответ компилятора и получает ответ модели.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn sfah_answers_ask(
    answers: *mut Answers, question: u64, before: *const u64, before_count: usize, after: *const u64, after_count: usize, answer: *mut u64,
) -> i32 {
    let answers = unsafe { &mut *answers };
    // Последний ключ достаётся первым.
    let mut machine = Recorded { keys: unsafe { vec![key(after, after_count), key(before, before_count)] }, answer: unsafe { *answer }, ran: false };
    let known = answers.entries.len();
    unsafe { *answer = answers.ask(&mut machine, question) };
    match (machine.ran, answers.entries.len() > known) {
        (false, _) => 0,
        (true, true) => 1,
        (true, false) => 2,
    }
}

/// # Safety
/// `answers` получен от `sfah_answers_new` и освобождается один раз.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn sfah_answers_free(answers: *mut Answers) {
    drop(unsafe { Box::from_raw(answers) });
}
