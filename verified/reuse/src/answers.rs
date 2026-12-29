//! Готовые ответы: ключ до работы, ключ после неё, запись только при равных ключах. Так же решает CompilerHost с ResultCache.
#[allow(unused_imports)] // утверждения видит только Verus
use crate::answers_theorem::*;
#[allow(unused_imports)]
use crate::theorem::*;
use vstd::prelude::*;

verus! {

/// Файлы вопроса и то, что в них было. Времена в ключ записи не входят: ими сравниваются только два ключа одной работы.
pub struct Key {
    pub files: Vec<(u32, u64)>,
    pub stamps: Vec<u64>,
}

/// Файлы и содержимое, которые назвал бы ключ на этом диске.
pub open spec fn key_of(c: Compiler, question: u64, d: Disk) -> Seq<(File, int)> {
    (c.declared)(question, d).map_values(|f: File| (f, d(f)))
}

pub open spec fn said(files: Seq<(u32, u64)>) -> Seq<(File, int)> {
    files.map_values(|one: (u32, u64)| (one.0, one.1 as int))
}

/// Каждое содержимое прочитано вместе с его временем в какой-то миг между этими двумя.
pub open spec fn read_between(h: History, from: nat, to: nat, key: Key) -> bool {
    &&& key.files.len() == key.stamps.len()
    &&& forall|i: int| #![trigger key.files[i]] 0 <= i < key.files.len() ==> exists|t: nat| from <= t <= to
        && #[trigger] (h.disk)(t)(key.files[i].0) == key.files[i].1 && (h.stamp)(t)(key.files[i].0) == key.stamps[i]
}

/// Машина, на которой всё происходит. Её контракт — допущение о GetKey и о самом компиляторе.
pub trait Machine: Sized {
    spec fn compiler(&self) -> Compiler;

    spec fn history(&self) -> History;

    spec fn now(&self) -> nat;

    /// Читает файлы вопроса по одному. Хеши считаются без совпадений: разное содержимое — разные числа.
    fn key(&mut self, question: u64) -> (key: Key)
        ensures
            final(self).compiler() == old(self).compiler(),
            final(self).history() == old(self).history(),
            old(self).now() <= final(self).now(),
            read_between(old(self).history(), old(self).now(), final(self).now(), key),
            exists|d: Disk| #[trigger] seen(old(self).history(), old(self).now(), final(self).now(), d)
                && said(key.files@) == key_of(old(self).compiler(), question, d),
    ;

    /// Настоящая работа компилятора.
    fn run(&mut self, question: u64) -> (answer: u64)
        ensures
            final(self).compiler() == old(self).compiler(),
            final(self).history() == old(self).history(),
            old(self).now() <= final(self).now(),
            answer_is_right(old(self).compiler(), old(self).history(), old(self).now(), final(self).now(), question, answer),
    ;
}

pub struct Entry {
    pub question: u64,
    pub files: Vec<(u32, u64)>,
    pub answer: u64,
}

/// Запись верна навсегда и для любого worktree: ни время, ни диск в ней не названы.
pub open spec fn holds(c: Compiler, entry: Entry) -> bool {
    forall|d: Disk| #[trigger] key_of(c, entry.question, d) == said(entry.files@) ==> (c.answer)(entry.question, d) == entry.answer
}

pub struct Answers {
    pub entries: Vec<Entry>,
}

fn same_files(a: &Vec<(u32, u64)>, b: &Vec<(u32, u64)>) -> (same: bool)
    ensures
        same ==> a@ == b@,
{
    if a.len() != b.len() {
        return false;
    }
    let mut i = 0;
    while i < a.len()
        invariant
            i <= a.len(),
            a.len() == b.len(),
            forall|j: int| 0 <= j < i ==> a[j] == b[j],
        decreases a.len() - i,
    {
        if a[i].0 != b[i].0 || a[i].1 != b[i].1 {
            return false;
        }
        i += 1;
    }
    assert(a@ =~= b@);
    true
}

fn same_stamps(a: &Vec<u64>, b: &Vec<u64>) -> (same: bool)
    ensures
        same ==> a@ == b@,
{
    if a.len() != b.len() {
        return false;
    }
    let mut i = 0;
    while i < a.len()
        invariant
            i <= a.len(),
            a.len() == b.len(),
            forall|j: int| 0 <= j < i ==> a[j] == b[j],
        decreases a.len() - i,
    {
        if a[i] != b[i] {
            return false;
        }
        i += 1;
    }
    assert(a@ =~= b@);
    true
}

/// Диски, чьи ключи равны, одинаковы на всех файлах ключа.
proof fn same_key_agrees(c: Compiler, question: u64, a: Disk, b: Disk)
    requires
        key_of(c, question, a) == key_of(c, question, b),
    ensures
        agree(a, b, (c.declared)(question, a).to_set()),
{
    let list = (c.declared)(question, a);
    assert forall|f: File| #[trigger] list.to_set().contains(f) implies a(f) == b(f) by {
        let i = choose|i: int| 0 <= i < list.len() && list[i] == f;
        assert(key_of(c, question, a)[i] == (f, a(f)));
        let other = (c.declared)(question, b);
        assert(key_of(c, question, a).len() == list.len());
        assert(key_of(c, question, b).len() == other.len());
        assert(key_of(c, question, b)[i] == (other[i], b(other[i])));
    }
}

/// Равные ключи до и после работы: компилятор видел то, что записано в ключе.
proof fn unchanged_while_running(c: Compiler, h: History, times: (nat, nat, nat, nat), question: u64, before: Key, after: Key, answer: u64, files: Vec<(u32, u64)>)
    requires
        all_declared(c),
        stamps_tell(h),
        times.0 <= times.1 <= times.2 <= times.3,
        read_between(h, times.0, times.1, before),
        read_between(h, times.2, times.3, after),
        exists|d: Disk| #[trigger] seen(h, times.0, times.1, d) && said(before.files@) == key_of(c, question, d),
        before.files@ == after.files@,
        before.stamps@ == after.stamps@,
        answer_is_right(c, h, times.1, times.2, question, answer),
        files@ == before.files@,
    ensures
        holds(c, Entry { question, files, answer }),
{
    let view = choose|d: Disk| #[trigger] seen(h, times.0, times.1, d) && said(before.files@) == key_of(c, question, d);
    let ran = choose|d: Disk| #[trigger] seen(h, times.1, times.2, d) && answer == (c.answer)(question, d);
    let list = (c.declared)(question, view);
    assert forall|f: File| #[trigger] list.to_set().contains(f) implies view(f) == ran(f) by {
        let i = choose|i: int| 0 <= i < list.len() && list[i] == f;
        assert(key_of(c, question, view)[i] == (f, view(f)));
        assert(said(before.files@).len() == key_of(c, question, view).len());
        assert(said(before.files@)[i] == (before.files[i].0, before.files[i].1 as int));
        assert(before.stamps[i] == before.stamps@[i] && after.stamps[i] == after.stamps@[i] && after.files[i] == after.files@[i]);
        let a = choose|t: nat| times.0 <= t <= times.1 && #[trigger] (h.disk)(t)(before.files[i].0) == before.files[i].1
            && (h.stamp)(t)(before.files[i].0) == before.stamps[i];
        let b = choose|t: nat| times.2 <= t <= times.3 && #[trigger] (h.disk)(t)(after.files[i].0) == after.files[i].1
            && (h.stamp)(t)(after.files[i].0) == after.stamps[i];
        assert(held(h, times.1, times.2, f, ran(f)));
        let t = choose|t: nat| times.1 <= t <= times.2 && #[trigger] (h.disk)(t)(f) == ran(f);
        assert(before.files[i].0 == f && after.files[i].0 == f);
        assert((h.stamp)(a)(f) == (h.stamp)(b)(f));
        assert((h.disk)(t)(f) == (h.disk)(a)(f));
    }
    assert(agree(view, ran, list.to_set()));
    assert forall|d: Disk| #[trigger] key_of(c, question, d) == said(files@) implies (c.answer)(question, d) == answer by {
        same_key_agrees(c, question, view, d);
        assert((c.answer)(question, d) == (c.answer)(question, view));
        assert((c.answer)(question, ran) == (c.answer)(question, view));
    }
}

proof fn seen_longer(h: History, from: nat, to: nat, first: nat, last: nat, d: Disk)
    requires
        seen(h, from, to, d),
        first <= from,
        to <= last,
    ensures
        seen(h, first, last, d),
{
    assert forall|f: File| #[trigger] held(h, first, last, f, d(f)) by {
        assert(held(h, from, to, f, d(f)));
        let t = choose|t: nat| from <= t <= to && #[trigger] (h.disk)(t)(f) == d(f);
        assert(first <= t <= last && (h.disk)(t)(f) == d(f));
    }
}

impl Answers {
    pub open spec fn is_true(self, c: Compiler) -> bool {
        forall|i: int| 0 <= i < self.entries.len() ==> holds(c, #[trigger] self.entries[i])
    }

    pub fn new() -> (empty: Answers)
        ensures
            forall|c: Compiler| empty.is_true(c),
    {
        Answers { entries: Vec::new() }
    }

    pub fn find(&self, question: u64, files: &Vec<(u32, u64)>) -> (found: Option<usize>)
        ensures
            found matches Some(i) ==> i < self.entries.len() && self.entries[i as int].question == question && self.entries[i as int].files@ == files@,
    {
        let mut i = 0;
        while i < self.entries.len()
            invariant
                i <= self.entries.len(),
            decreases self.entries.len() - i,
        {
            if self.entries[i].question == question && same_files(&self.entries[i].files, files) {
                return Some(i);
            }
            i += 1;
        }
        None
    }

    /// Ответ на вопрос, готовый или посчитанный.
    pub fn ask<M: Machine>(&mut self, machine: &mut M, question: u64) -> (answer: u64)
        requires
            all_declared(old(machine).compiler()),
            stamps_tell(old(machine).history()),
            old(self).is_true(old(machine).compiler()),
        ensures
            final(machine).compiler() == old(machine).compiler(),
            final(machine).history() == old(machine).history(),
            final(self).is_true(final(machine).compiler()),
            answer_is_right(old(machine).compiler(), old(machine).history(), old(machine).now(), final(machine).now(), question, answer),
    {
        let ghost c = machine.compiler();
        let ghost h = machine.history();
        let ghost first = machine.now();
        let before = machine.key(question);
        let ghost second = machine.now();
        if let Some(i) = self.find(question, &before.files) {
            proof {
                let view = choose|d: Disk| #[trigger] seen(h, first, second, d) && said(before.files@) == key_of(c, question, d);
                assert(holds(c, self.entries[i as int]));
                assert((c.answer)(question, view) == self.entries[i as int].answer);
            }
            return self.entries[i].answer;
        }
        let answer = machine.run(question);
        let ghost third = machine.now();
        let after = machine.key(question);
        let ghost fourth = machine.now();
        proof {
            let ran = choose|d: Disk| #[trigger] seen(h, second, third, d) && answer == (c.answer)(question, d);
            seen_longer(h, second, third, first, fourth, ran);
        }
        if same_files(&before.files, &after.files) && same_stamps(&before.stamps, &after.stamps) {
            proof {
                unchanged_while_running(c, h, (first, second, third, fourth), question, before, after, answer, before.files);
            }
            self.entries.push(Entry { question, files: before.files, answer });
        }
        answer
    }
}

} // verus!
