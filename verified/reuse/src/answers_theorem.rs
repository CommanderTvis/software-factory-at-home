//! Вторая половина теоремы о повторном использовании: готовые ответы (ResultCache, сохранённые проверки). Только утверждения.
//! Read this after theorem.rs. A stored answer may come from another moment or another worktree, and files may change while they are read.
use crate::theorem::*;
use vstd::prelude::*;

verus! {

/// The compiler or the checker. Nothing is known about it except that it is a function of the question and of the files.
pub struct Compiler {
    /// Its answer to a question (the command line, the version of the compiler) on a disk.
    pub answer: spec_fn(u64, Disk) -> u64,
    /// The files that the key of this question lists on this disk. The list may depend on contents, as with `<include>`.
    pub declared: spec_fn(u64, Disk) -> Seq<File>,
}

/// ASSUMPTION "all reads are in the key": on any disk with the same listed files the answer is the same.
pub open spec fn all_declared(c: Compiler) -> bool {
    forall|question: u64, d: Disk, other: Disk| #[trigger] agree(d, other, (c.declared)(question, d).to_set()) ==>
        #[trigger] (c.answer)(question, other) == (c.answer)(question, d)
}

/// The disk and the write times at every moment. Anybody may change files at any moment.
pub struct History {
    pub disk: spec_fn(nat) -> Disk,
    pub stamp: spec_fn(nat) -> Disk,
}

/// ASSUMPTION "a write changes the write time": the same time at two moments means that nobody changed the file in between.
pub open spec fn stamps_tell(h: History) -> bool {
    forall|f: File, a: nat, t: nat, b: nat| #![trigger (h.stamp)(a)(f), (h.disk)(t)(f), (h.stamp)(b)(f)]
        a <= t <= b && (h.stamp)(a)(f) == (h.stamp)(b)(f) ==> (h.disk)(t)(f) == (h.disk)(a)(f)
}

/// The file had this content at some moment between these two.
pub open spec fn held(h: History, from: nat, to: nat, f: File, content: int) -> bool {
    exists|t: nat| from <= t <= to && #[trigger] (h.disk)(t)(f) == content
}

/// Somebody who reads the files one after another between two moments can see this disk.
pub open spec fn seen(h: History, from: nat, to: nat, d: Disk) -> bool {
    forall|f: File| #[trigger] held(h, from, to, f, d(f))
}

/// THE THEOREM "answers". Whether the answer was stored or not, it is what the compiler itself could give if it ran from scratch
/// during this request: every file is as it was at some moment between the start and the end of the request.
pub open spec fn answer_is_right(c: Compiler, h: History, from: nat, to: nat, question: u64, answer: u64) -> bool {
    exists|d: Disk| #[trigger] seen(h, from, to, d) && answer == (c.answer)(question, d)
}

} // verus!
