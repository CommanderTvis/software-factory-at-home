//! Решение, что повторить после правки, и доказательство, что результат тот же, что у сборки с нуля.
//!
//! Какую настоящую ошибку исключает доказательство: 1) файл скопировали, а компиляцию, которая читает копию, не повторили
//! (`copied_source`); 2) при повторе задача прочла новый файл, а запись о нём не узнала (`new_read`). Обе жили в QuickEdit.cs.
use crate::theorem::*;
use vstd::prelude::*;

verus! {

/// Запись о сборке: что прочли проекты, что прочёл и что пишет каждый шаг. Файлы пронумерованы от нуля до `files`.
pub struct Record {
    pub files: u32,
    pub plan_reads: Vec<File>,
    pub reads: Vec<Vec<File>>,
    pub writes: Vec<Vec<File>>,
}

/// Почему движок сам не справится и цели нужно выполнить целиком.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Refusal {
    /// Номер файла за пределами записи.
    UnknownFile,
    /// Два шага пишут один файл.
    TwoWriters,
    /// Шаг читает то, что пишет он сам или шаг после него.
    WrongOrder,
    /// Проекты читают результат сборки.
    PlanReadsOutput,
    /// Правка меняет сами шаги.
    PlanChanged,
    /// Кто-то изменил результат сборки.
    OutputChanged,
}

impl View for Record {
    type V = Notes;

    open spec fn view(&self) -> Notes {
        Notes { plan_reads: self.plan_reads@.to_set(), reads: Seq::new(self.reads@.len(), |i: int| self.reads@[i]@.to_set()) }
    }
}

/// Запись называет те же шаги, что и проекты.
pub open spec fn names(record: Record, jobs: Seq<Job>) -> bool {
    &&& record.writes@.len() == jobs.len()
    &&& forall|i: int| 0 <= i < jobs.len() ==> (#[trigger] jobs[i]).writes == record.writes@[i]@.to_set()
}

/// Что рассказал повторённый шаг: какие из его файлов стали другими и что он прочёл на этот раз.
pub struct Ran {
    pub changed: Vec<File>,
    pub reads: Vec<File>,
}

/// Настоящие инструменты и диск. Требования к `run` — это предположения о компиляторе, задачах и слежке за чтениями,
/// и о том, что во время работы диск не правит никто другой: за этим следит Facts.Observe.
pub trait Tools {
    spec fn world(&self) -> World;

    spec fn disk(&self) -> Disk;

    /// Выполняет шаг `at` на нынешнем диске.
    fn run(&mut self, at: usize) -> (ran: Ran)
        ensures
            final(self).world() == old(self).world(),
            ({
                let w = old(self).world();
                let was = old(self).disk();
                let job = (w.plan)(was)[at as int];
                &&& final(self).disk() == after(w, job, was)
                &&& reads_noted(w, job, ran.reads@.to_set(), was)
                &&& forall|f: File| #[trigger] job.writes.contains(f) && !ran.changed@.contains(f) ==> final(self).disk()(f) == was(f)
            }),
    ;
}

// ---------- Порядок шагов ----------

/// Файл пишет шаг с номером меньше `n`.
spec fn written_before(jobs: Seq<Job>, n: int, f: File) -> bool {
    exists|i: int| 0 <= i < n && (#[trigger] jobs[i]).writes.contains(f)
}

/// Файл не пишет никто, начиная с шага `n`.
pub open spec fn settled(jobs: Seq<Job>, n: int, f: File) -> bool {
    forall|i: int| n <= i < jobs.len() ==> !(#[trigger] jobs[i]).writes.contains(f)
}

pub open spec fn one_writer(jobs: Seq<Job>) -> bool {
    forall|i: int, k: int, f: File| 0 <= i < jobs.len() && 0 <= k < jobs.len() && #[trigger] jobs[i].writes.contains(f) && #[trigger] jobs[k].writes.contains(f) ==> i == k
}

pub open spec fn ordered(jobs: Seq<Job>, reads: Seq<Set<File>>) -> bool {
    forall|i: int, f: File| 0 <= i < jobs.len() && #[trigger] reads[i].contains(f) ==> settled(jobs, i, f)
}

/// Файл, который после `n` шагов уже никто не пишет, остаётся таким до конца.
pub proof fn lemma_settled(w: World, jobs: Seq<Job>, n: nat, m: nat, d: Disk, f: File)
    requires
        n <= m <= jobs.len(),
        settled(jobs, n as int, f),
    ensures
        run_first(w, jobs, m, d)(f) == run_first(w, jobs, n, d)(f),
    decreases m,
{
    if n < m {
        lemma_settled(w, jobs, n, (m - 1) as nat, d, f);
        assert(!jobs[m - 1].writes.contains(f));
    }
}

/// Файл, который не пишет никто, сборка не трогает.
pub proof fn lemma_source(w: World, jobs: Seq<Job>, d: Disk, f: File)
    requires
        !is_output(jobs, f),
    ensures
        run_first(w, jobs, jobs.len(), cleaned(jobs, d))(f) == d(f),
{
    assert(settled(jobs, 0, f));
    lemma_settled(w, jobs, 0, jobs.len(), cleaned(jobs, d), f);
}

/// Результат шага в готовой сборке — это то, что он пишет на её же диске: его чтения к тому времени уже окончательные.
pub proof fn lemma_output(w: World, jobs: Seq<Job>, d: Disk, i: int, reads: Set<File>, f: File)
    requires
        0 <= i < jobs.len(),
        one_writer(jobs),
        jobs[i].writes.contains(f),
        forall|g: File| #[trigger] reads.contains(g) ==> settled(jobs, i, g),
        reads_noted(w, jobs[i], reads, run_first(w, jobs, jobs.len(), d)),
    ensures
        run_first(w, jobs, jobs.len(), d)(f) == (w.run)(jobs[i].tool, run_first(w, jobs, jobs.len(), d))(f),
{
    let done = run_first(w, jobs, jobs.len(), d);
    let then = run_first(w, jobs, i as nat, d);
    assert(settled(jobs, i + 1, f)) by {
        assert forall|k: int| i + 1 <= k < jobs.len() implies !(#[trigger] jobs[k]).writes.contains(f) by {}
    }
    lemma_settled(w, jobs, (i + 1) as nat, jobs.len(), d, f);
    assert(agree(done, then, reads)) by {
        assert forall|g: File| #[trigger] reads.contains(g) implies done(g) == then(g) by {
            lemma_settled(w, jobs, i as nat, jobs.len(), d, g);
        }
    }
}

/// Устройство записи: у файла один писатель, и шаг читает только то, что готово до него. Таблица: номер шага, который пишет файл; число
/// шагов, если файл не пишет никто.
pub open spec fn is_table(record: Record, writer: Seq<usize>) -> bool {
    let steps = record.writes@.len();
    &&& writer.len() == record.files
    &&& forall|f: int| 0 <= f < writer.len() ==> #[trigger] writer[f] <= steps
    &&& forall|f: int| 0 <= f < writer.len() && #[trigger] writer[f] < steps ==> record.writes@[writer[f] as int]@.contains(f as File)
    &&& forall|i: int, f: File| 0 <= i < steps && #[trigger] record.writes@[i]@.contains(f) ==> f < record.files && writer[f as int] == i
    &&& forall|i: int, f: File| 0 <= i < steps && #[trigger] record.reads@[i]@.contains(f) ==> f < record.files && (writer[f as int] == steps || writer[f as int] < i)
}

/// Проверяет устройство записи.
pub fn writers(record: &Record) -> (answer: Result<Vec<usize>, Refusal>)
    requires
        record.reads@.len() == record.writes@.len(),
    ensures
        answer matches Ok(writer) ==> is_table(*record, writer@),
{
    let steps = record.writes.len();
    let files = record.files as usize;
    let mut writer: Vec<usize> = vec![steps; files];
    let mut at = 0;
    while at < steps
        invariant
            steps == record.writes@.len(),
            files == record.files,
            writer@.len() == files,
            0 <= at <= steps,
            forall|f: int| 0 <= f < files ==> #[trigger] writer@[f] <= steps,
            forall|f: int| 0 <= f < files && #[trigger] writer@[f] < steps ==> writer@[f] < at && record.writes@[writer@[f] as int]@.contains(f as File),
            forall|i: int, f: File| 0 <= i < at && #[trigger] record.writes@[i]@.contains(f) ==> f < files && writer@[f as int] == i,
        decreases steps - at,
    {
        let writes = &record.writes[at];
        let mut k = 0;
        while k < writes.len()
            invariant
                steps == record.writes@.len(),
                files == record.files,
                writer@.len() == files,
                0 <= at < steps,
                *writes == record.writes@[at as int],
                0 <= k <= writes@.len(),
                forall|f: int| 0 <= f < files ==> #[trigger] writer@[f] <= steps,
                forall|f: int| 0 <= f < files && #[trigger] writer@[f] < steps ==> writer@[f] <= at && record.writes@[writer@[f] as int]@.contains(f as File),
                forall|i: int, f: File| 0 <= i < at && #[trigger] record.writes@[i]@.contains(f) ==> f < files && writer@[f as int] == i,
                forall|j: int| 0 <= j < k ==> (#[trigger] writes@[j]) < files && writer@[writes@[j] as int] == at,
            decreases writes@.len() - k,
        {
            let f = writes[k] as usize;
            if f >= files {
                return Err(Refusal::UnknownFile);
            }
            if writer[f] != steps && writer[f] != at {
                return Err(Refusal::TwoWriters);
            }
            assert(record.writes@[at as int]@.contains(writes@[k as int]));
            writer.set(f, at);
            k += 1;
        }
        assert forall|f: File| #[trigger] record.writes@[at as int]@.contains(f) implies f < files && writer@[f as int] == at by {
            let j = choose|j: int| 0 <= j < writes@.len() && writes@[j] == f;
            assert(writes@[j] == f);
        }
        at += 1;
    }
    let mut at = 0;
    while at < steps
        invariant
            steps == record.reads@.len(),
            files == record.files,
            writer@.len() == files,
            0 <= at <= steps,
            forall|i: int, f: File| 0 <= i < at && #[trigger] record.reads@[i]@.contains(f) ==> f < files && (writer@[f as int] == steps || writer@[f as int] < i),
        decreases steps - at,
    {
        let reads = &record.reads[at];
        let mut k = 0;
        while k < reads.len()
            invariant
                files == record.files,
                writer@.len() == files,
                0 <= k <= reads@.len(),
                forall|j: int| 0 <= j < k ==> (#[trigger] reads@[j]) < files && (writer@[reads@[j] as int] == steps || writer@[reads@[j] as int] < at),
            decreases reads@.len() - k,
        {
            let f = reads[k] as usize;
            if f >= files {
                return Err(Refusal::UnknownFile);
            }
            if writer[f] != steps && writer[f] >= at {
                return Err(Refusal::WrongOrder);
            }
            k += 1;
        }
        at += 1;
    }
    Ok(writer)
}

// ---------- Состояние ----------

/// Сборка после правки. Шаги можно вести в любом порядке и одновременно: шаг начинается, когда закончены все, чьи файлы он читает.
#[allow(dead_code)] // призрачные поля нужны только доказательству
pub struct Rebuild {
    record: Record,
    /// Номер шага, который пишет файл; число шагов, если файл не пишет никто.
    writer: Vec<usize>,
    /// Файл окончательный, и содержимое у него уже не то, что в прошлой сборке.
    stale: Vec<bool>,
    done: Vec<bool>,
    /// Диск прошлой сборки и диск сразу после правки.
    before: Ghost<Disk>,
    start: Ghost<Disk>,
}

impl Rebuild {
    pub closed spec fn before(&self) -> Disk {
        self.before@
    }

    pub closed spec fn edited_disk(&self) -> Disk {
        self.start@
    }

    pub closed spec fn spec_done(&self) -> Seq<bool> {
        self.done@
    }

    pub closed spec fn steps(&self) -> nat {
        self.record.writes@.len()
    }

    spec fn is_final(&self, f: File) -> bool {
        f < self.writer@.len() ==> self.writer@[f as int] == self.done@.len() || self.done@[self.writer@[f as int] as int]
    }

    /// Устройство самой записи, без диска.
    spec fn shape(&self, jobs: Seq<Job>) -> bool {
        &&& names(self.record, jobs)
        &&& self.record.reads@.len() == jobs.len()
        &&& self.done@.len() == jobs.len()
        &&& self.writer@.len() == self.record.files
        &&& self.stale@.len() == self.record.files
        &&& one_writer(jobs)
        &&& ordered(jobs, self.record@.reads)
        &&& forall|f: File| f < self.record.files ==> #[trigger] self.writer@[f as int] <= jobs.len()
        &&& forall|f: File| f < self.record.files && #[trigger] self.writer@[f as int] < jobs.len() ==> jobs[self.writer@[f as int] as int].writes.contains(f)
        &&& forall|i: int, f: File| 0 <= i < jobs.len() && #[trigger] jobs[i].writes.contains(f) ==> f < self.record.files && self.writer@[f as int] == i
        &&& forall|i: int, f: File| 0 <= i < jobs.len() && #[trigger] self.record@.reads[i].contains(f) ==> f < self.record.files
    }

    /// Что верно между шагами. `w` и `disk` — настоящий мир.
    pub closed spec fn holds(&self, w: World, disk: Disk) -> bool {
        let jobs = (w.plan)(self.start@);
        let goal = from_scratch(w, self.start@);
        &&& self.shape(jobs)
        &&& (w.plan)(self.before@) == jobs
        &&& (w.plan)(disk) == jobs
        &&& (w.plan)(goal) == jobs
        &&& plan_noted(w, self.record@.plan_reads, goal)
        &&& forall|f: File| #[trigger] self.record@.plan_reads.contains(f) ==> !is_output(jobs, f)
        &&& self.before@ == from_scratch(w, self.before@)
        &&& forall|f: File| #[trigger] self.is_final(f) ==> disk(f) == goal(f)
        &&& forall|f: File| !(#[trigger] self.is_final(f)) ==> disk(f) == self.before@(f)
        &&& forall|f: File| #[trigger] self.is_final(f) && (f < self.stale@.len() ==> !self.stale@[f as int]) ==> disk(f) == self.before@(f)
        &&& forall|i: int| 0 <= i < jobs.len() && #[trigger] self.done@[i] ==> reads_noted(w, jobs[i], self.record@.reads[i], goal)
        &&& forall|i: int| 0 <= i < jobs.len() && !(#[trigger] self.done@[i]) ==> reads_noted(w, jobs[i], self.record@.reads[i], self.before@)
    }

    /// Проверяет запись и отмечает правку. Дальше шаги идут через `is_ready`, `must_repeat`, `keep` и `repeated`.
    pub fn start(record: Record, edited: &Vec<File>, Ghost(w): Ghost<World>, Ghost(before): Ghost<Disk>, Ghost(now): Ghost<Disk>) -> (answer: Result<Rebuild, Refusal>)
        requires
            is_true(w, record@, before),
            names(record, (w.plan)(before)),
            crate::theorem::edited(before, now, edited@.to_set()),
        ensures
            answer matches Ok(new) ==> new.holds(w, now) && new.edited_disk() == now && new.steps() == record.writes@.len() && new.spec_done() == Seq::new(new.steps(), |i: int| false),
    {
        let ghost jobs = (w.plan)(before);
        let steps = record.writes.len();
        let files = record.files as usize;
        let writer = match writers(&record) {
            Ok(writer) => writer,
            Err(refusal) => return Err(refusal),
        };
        let mut stale: Vec<bool> = vec![false; files];
        let mut k = 0;
        while k < edited.len()
            invariant
                files == record.files,
                writer@.len() == files,
                stale@.len() == files,
                0 <= k <= edited@.len(),
                forall|j: int| 0 <= j < k ==> (#[trigger] edited@[j]) < files && writer@[edited@[j] as int] == steps && stale@[edited@[j] as int],
            decreases edited@.len() - k,
        {
            let f = edited[k] as usize;
            if f >= files {
                return Err(Refusal::UnknownFile);
            }
            if writer[f] != steps {
                return Err(Refusal::OutputChanged);
            }
            stale.set(f, true);
            k += 1;
        }
        let mut k = 0;
        while k < record.plan_reads.len()
            invariant
                files == record.files,
                writer@.len() == files,
                stale@.len() == files,
                0 <= k <= record.plan_reads@.len(),
                forall|j: int| 0 <= j < k ==> (#[trigger] record.plan_reads@[j]) < files && writer@[record.plan_reads@[j] as int] == steps && !stale@[record.plan_reads@[j] as int],
            decreases record.plan_reads@.len() - k,
        {
            let f = record.plan_reads[k] as usize;
            if f >= files {
                return Err(Refusal::UnknownFile);
            }
            if writer[f] != steps {
                return Err(Refusal::PlanReadsOutput);
            }
            if stale[f] {
                return Err(Refusal::PlanChanged);
            }
            k += 1;
        }
        let done: Vec<bool> = vec![false; steps];
        let new = Rebuild { record, writer, stale, done, before: Ghost(before), start: Ghost(now) };
        proof {
            let goal = from_scratch(w, now);
            let plan_reads = record@.plan_reads;
            assert forall|i: int, f: File| 0 <= i < jobs.len() && #[trigger] jobs[i].writes.contains(f) implies f < record.files && writer@[f as int] == i by {
                assert(record.writes@[i]@.contains(f));
            }
            assert forall|f: File| f < files && #[trigger] writer@[f as int] < jobs.len() implies jobs[writer@[f as int] as int].writes.contains(f) by {}
            assert forall|i: int, f: File| 0 <= i < jobs.len() && #[trigger] record@.reads[i].contains(f) implies f < files && settled(jobs, i, f) by {
                assert(record.reads@[i]@.contains(f));
            }
            assert(new.shape(jobs));
            assert forall|f: File| #[trigger] plan_reads.contains(f) implies !is_output(jobs, f) && now(f) == before(f) by {
                let j = choose|j: int| 0 <= j < record.plan_reads@.len() && record.plan_reads@[j] == f;
                assert(record.plan_reads@[j] == f);
                if edited@.to_set().contains(f) {
                    let e = choose|e: int| 0 <= e < edited@.len() && edited@[e] == f;
                    assert(edited@[e] == f);
                }
            }
            assert(agree(before, now, plan_reads));
            assert((w.plan)(now) == jobs);
            assert forall|f: File| !is_output(jobs, f) implies goal(f) == now(f) by {
                lemma_source(w, jobs, now, f);
            }
            assert(agree(before, goal, plan_reads));
            assert forall|other: Disk| #[trigger] agree(goal, other, plan_reads) implies (w.plan)(other) == (w.plan)(goal) by {
                assert(agree(before, other, plan_reads));
            }
            assert forall|f: File| #[trigger] new.is_final(f) implies now(f) == goal(f) by {
                assert(!is_output(jobs, f));
            }
            assert forall|f: File| #[trigger] edited@.to_set().contains(f) implies f < files && new.is_final(f) && stale@[f as int] by {
                let e = choose|e: int| 0 <= e < edited@.len() && edited@[e] == f;
                assert(edited@[e] == f);
            }
            assert(new.done@ =~= Seq::new(new.steps(), |i: int| false));
            assert(new.start@ == now && new.before@ == before);
            assert((w.plan)(goal) == jobs);
            assert(plan_noted(w, plan_reads, goal));
            assert forall|f: File| !(#[trigger] new.is_final(f)) implies now(f) == before(f) by {
                assert(!edited@.to_set().contains(f));
            }
            assert forall|f: File| #[trigger] new.is_final(f) && (f < stale@.len() ==> !stale@[f as int]) implies now(f) == before(f) by {
                assert(!edited@.to_set().contains(f));
            }
            assert forall|i: int| 0 <= i < jobs.len() && !(#[trigger] new.done@[i]) implies reads_noted(w, jobs[i], new.record@.reads[i], before) by {}
        }
        Ok(new)
    }

    /// Все, чьи файлы читает шаг, закончены.
    pub closed spec fn spec_ready(&self, at: int) -> bool {
        &&& 0 <= at < self.done@.len()
        &&& !self.done@[at]
        &&& forall|f: File| #[trigger] self.record@.reads[at].contains(f) ==> self.is_final(f)
    }

    /// Шаг прочёл бы не то, что в прошлый раз.
    pub closed spec fn spec_must_repeat(&self, at: int) -> bool {
        exists|f: File| #[trigger] self.record@.reads[at].contains(f) && self.stale@[f as int]
    }

    /// Можно ли начинать шаг: все, чьи файлы он читает, закончены.
    pub fn is_ready(&self, at: usize, Ghost(w): Ghost<World>, Ghost(disk): Ghost<Disk>) -> (yes: bool)
        requires
            self.holds(w, disk),
        ensures
            yes == self.spec_ready(at as int),
    {
        if at >= self.done.len() || self.done[at] {
            return false;
        }
        let reads = &self.record.reads[at];
        assert(self.record@.reads[at as int] == reads@.to_set());
        let mut k = 0;
        while k < reads.len()
            invariant
                self.shape((w.plan)(self.start@)),
                at < self.done@.len(),
                *reads == self.record.reads@[at as int],
                self.record@.reads[at as int] == reads@.to_set(),
                0 <= k <= reads@.len(),
                forall|j: int| 0 <= j < k ==> self.is_final(#[trigger] reads@[j]),
            decreases reads@.len() - k,
        {
            assert(self.record@.reads[at as int].contains(reads@[k as int]));
            let who = self.writer[reads[k] as usize];
            if who != self.done.len() && !self.done[who] {
                assert(!self.is_final(reads@[k as int]));
                return false;
            }
            assert(self.is_final(reads@[k as int]));
            k += 1;
        }
        true
    }

    /// Нужно ли повторять готовый к началу шаг.
    pub fn must_repeat(&self, at: usize, Ghost(w): Ghost<World>, Ghost(disk): Ghost<Disk>) -> (yes: bool)
        requires
            self.holds(w, disk),
            at < self.steps(),
        ensures
            yes == self.spec_must_repeat(at as int),
    {
        let reads = &self.record.reads[at];
        assert(self.record@.reads[at as int] == reads@.to_set());
        let mut k = 0;
        while k < reads.len()
            invariant
                self.shape((w.plan)(self.start@)),
                at < self.done@.len(),
                *reads == self.record.reads@[at as int],
                self.record@.reads[at as int] == reads@.to_set(),
                0 <= k <= reads@.len(),
                forall|j: int| 0 <= j < k ==> !self.stale@[(#[trigger] reads@[j]) as int],
            decreases reads@.len() - k,
        {
            assert(self.record@.reads[at as int].contains(reads@[k as int]));
            if self.stale[reads[k] as usize] {
                return true;
            }
            k += 1;
        }
        false
    }

    /// Шаг оставлен как есть: он прочёл бы то же самое и записал бы то же самое.
    pub fn keep(&mut self, at: usize, Ghost(w): Ghost<World>, Ghost(disk): Ghost<Disk>)
        requires
            old(self).holds(w, disk),
            old(self).spec_ready(at as int),
            !old(self).spec_must_repeat(at as int),
        ensures
            final(self).holds(w, disk),
            final(self).edited_disk() == old(self).edited_disk(),
            final(self).steps() == old(self).steps(),
            final(self).spec_done() == old(self).spec_done().update(at as int, true),
    {
        let ghost jobs = (w.plan)(self.start@);
        let ghost goal = from_scratch(w, self.start@);
        let ghost was = *self;
        self.done.set(at, true);
        proof {
            let job = jobs[at as int];
            let reads = was.record@.reads[at as int];
            let before = was.before@;
            assert(reads_noted(w, job, reads, before));
            assert(agree(before, goal, reads)) by {
                assert forall|f: File| #[trigger] reads.contains(f) implies before(f) == goal(f) by {
                    assert(was.is_final(f));
                }
            }
            assert(reads_noted(w, job, reads, goal)) by {
                assert forall|other: Disk| #[trigger] agree(goal, other, reads) implies forall|f: File| #[trigger] job.writes.contains(f) ==> (w.run)(job.tool, other)(f) == (w.run)(job.tool, goal)(f) by {
                    assert(agree(before, other, reads));
                }
            }
            assert forall|f: File| #[trigger] job.writes.contains(f) implies disk(f) == goal(f) && disk(f) == before(f) by {
                assert(!was.is_final(f));
                assert forall|g: File| #[trigger] reads.contains(g) implies settled(jobs, at as int, g) by {}
                lemma_output(w, jobs, cleaned(jobs, before), at as int, reads, f);
                lemma_output(w, jobs, cleaned(jobs, was.start@), at as int, reads, f);
            }
            self.lemma_one_more(was, at as int, jobs);
            assert forall|f: File| #[trigger] self.is_final(f) implies disk(f) == goal(f) && ((f < self.stale@.len() ==> !self.stale@[f as int]) ==> disk(f) == before(f)) by {
                if !was.is_final(f) {
                    assert(job.writes.contains(f));
                }
            }
            assert(self.record@ == was.record@);
        }
    }

    /// Закончить ещё один шаг — значит сделать окончательными ровно его файлы.
    proof fn lemma_one_more(&self, was: Rebuild, at: int, jobs: Seq<Job>)
        requires
            was.shape(jobs),
            0 <= at < jobs.len(),
            !was.done@[at],
            self.done@ == was.done@.update(at, true),
            self.writer@.len() >= was.writer@.len(),
            forall|f: File| f < was.writer@.len() ==> self.writer@[f as int] == was.writer@[f as int],
            forall|f: File| was.writer@.len() <= f < self.writer@.len() ==> #[trigger] self.writer@[f as int] == jobs.len(),
        ensures
            forall|f: File| #[trigger] self.is_final(f) <==> was.is_final(f) || jobs[at].writes.contains(f),
    {
        assert forall|f: File| #[trigger] self.is_final(f) <==> was.is_final(f) || jobs[at].writes.contains(f) by {
            if f < was.writer@.len() {
                assert(self.writer@[f as int] == was.writer@[f as int]);
            } else if f < self.writer@.len() {
                assert(self.writer@[f as int] == jobs.len());
            }
        }
    }

    /// Шаг повторён. Запись узнаёт, что он прочёл на этот раз. Отказ: он прочёл то, что ещё не готово.
    pub fn repeated(&mut self, at: usize, ran: Ran, Ghost(w): Ghost<World>, Ghost(disk): Ghost<Disk>, Ghost(now): Ghost<Disk>) -> (answer: Result<(), Refusal>)
        requires
            old(self).holds(w, disk),
            old(self).spec_ready(at as int),
            now == after(w, (w.plan)(disk)[at as int], disk),
            reads_noted(w, (w.plan)(disk)[at as int], ran.reads@.to_set(), disk),
            forall|f: File| #[trigger] (w.plan)(disk)[at as int].writes.contains(f) && !ran.changed@.contains(f) ==> now(f) == disk(f),
        ensures
            answer is Ok ==> {
                &&& final(self).holds(w, now)
                &&& final(self).edited_disk() == old(self).edited_disk()
                &&& final(self).steps() == old(self).steps()
                &&& final(self).spec_done() == old(self).spec_done().update(at as int, true)
            },
    {
        let ghost jobs = (w.plan)(self.start@);
        let ghost goal = from_scratch(w, self.start@);
        let ghost was = *self;
        let steps = self.done.len();
        // Новые чтения: файл, которого запись не знала, получает место. Пишет его никто, и правка его не касалась.
        let mut k = 0;
        while k < ran.reads.len()
            invariant
                steps == was.done@.len(),
                steps == self.done@.len(),
                was.writer@.len() == was.record.files,
                was.shape(jobs),
                self.done@ == was.done@,
                self.before@ == was.before@,
                self.start@ == was.start@,
                self.record.reads == was.record.reads,
                self.record.writes == was.record.writes,
                self.record.plan_reads == was.record.plan_reads,
                self.record.files == self.writer@.len(),
                self.record.files == self.stale@.len(),
                self.record.files >= was.record.files,
                forall|f: int| #![trigger self.writer@[f]] #![trigger self.stale@[f]] 0 <= f < was.writer@.len() ==> self.writer@[f] == was.writer@[f] && self.stale@[f] == was.stale@[f],
                forall|f: int| #![trigger self.writer@[f]] #![trigger self.stale@[f]] was.writer@.len() <= f < self.writer@.len() ==> self.writer@[f] == steps && !self.stale@[f],
                0 <= k <= ran.reads@.len(),
                forall|j: int| 0 <= j < k ==> (#[trigger] ran.reads@[j]) < self.record.files && was.is_final(ran.reads@[j]) && (self.writer@[ran.reads@[j] as int] == steps || self.writer@[ran.reads@[j] as int] < at),
            decreases ran.reads@.len() - k,
        {
            let f = ran.reads[k];
            assert(was.stale@.len() == was.writer@.len());
            assert(forall|f: int| #![trigger self.writer@[f]] was.writer@.len() <= f < self.writer@.len() ==> self.writer@[f] == steps);
            if f == u32::MAX {
                return Err(Refusal::UnknownFile);
            }
            while self.record.files <= f
                invariant
                    f < u32::MAX,
                    steps == was.done@.len(),
                    was.stale@.len() == was.writer@.len(),
                    self.done@ == was.done@,
                    self.before@ == was.before@,
                    self.start@ == was.start@,
                    self.record.reads == was.record.reads,
                self.record.writes == was.record.writes,
                    self.record.plan_reads == was.record.plan_reads,
                    was.record.files == was.writer@.len(),
                    self.record.files == self.writer@.len(),
                    self.record.files == self.stale@.len(),
                    self.record.files >= was.record.files,
                    forall|f: int| #![trigger self.writer@[f]] #![trigger self.stale@[f]] 0 <= f < was.writer@.len() ==> self.writer@[f] == was.writer@[f] && self.stale@[f] == was.stale@[f],
                    forall|f: int| #![trigger self.writer@[f]] #![trigger self.stale@[f]] was.writer@.len() <= f < self.writer@.len() ==> self.writer@[f] == steps && !self.stale@[f],
                    0 <= k < ran.reads@.len(),
                    forall|j: int| 0 <= j < k ==> (#[trigger] ran.reads@[j]) < self.record.files && was.is_final(ran.reads@[j]) && (self.writer@[ran.reads@[j] as int] == steps || self.writer@[ran.reads@[j] as int] < at),
                decreases f + 1 - self.record.files,
            {
                self.writer.push(steps);
                self.stale.push(false);
                self.record.files = self.record.files + 1;
            }
            let who = self.writer[f as usize];
            if who != steps && (who >= at || !self.done[who]) {
                return Err(Refusal::WrongOrder);
            }
            k += 1;
        }
        let ghost grown = *self;
        let mut k = 0;
        while k < ran.changed.len()
            invariant
                self.done@ == grown.done@,
                self.before@ == grown.before@,
                self.start@ == grown.start@,
                self.record == grown.record,
                self.writer@ == grown.writer@,
                self.record.files == self.stale@.len(),
                self.stale@.len() == grown.stale@.len(),
                forall|f: int| 0 <= f < grown.stale@.len() && #[trigger] grown.stale@[f] ==> self.stale@[f],
                0 <= k <= ran.changed@.len(),
                forall|j: int| 0 <= j < k && (#[trigger] ran.changed@[j]) < self.record.files ==> self.stale@[ran.changed@[j] as int],
            decreases ran.changed@.len() - k,
        {
            let f = ran.changed[k];
            if f < self.record.files {
                self.stale.set(f as usize, true);
            }
            k += 1;
        }
        let Ran { reads: noted, changed: _ } = ran;
        self.record.reads.set(at, noted);
        self.done.set(at, true);
        proof {
            let job = jobs[at as int];
            let reads = noted@.to_set();
            let before = was.before@;
            assert(self.record@.reads =~= was.record@.reads.update(at as int, reads));
            assert forall|f: File| #[trigger] reads.contains(f) implies f < self.record.files && was.is_final(f) && settled(jobs, at as int, f) by {
                let j = choose|j: int| 0 <= j < noted@.len() && noted@[j] == f;
                assert(noted@[j] == f);
            }
            assert(self.shape(jobs));
            assert(agree(disk, goal, reads));
            assert(reads_noted(w, job, reads, goal)) by {
                assert forall|other: Disk| #[trigger] agree(goal, other, reads) implies forall|f: File| #[trigger] job.writes.contains(f) ==> (w.run)(job.tool, other)(f) == (w.run)(job.tool, goal)(f) by {
                    assert(agree(disk, other, reads));
                }
            }
            assert forall|f: File| #[trigger] job.writes.contains(f) implies now(f) == goal(f) by {
                lemma_output(w, jobs, cleaned(jobs, was.start@), at as int, reads, f);
            }
            self.lemma_one_more(was, at as int, jobs);
            assert forall|f: File| #[trigger] self.is_final(f) implies now(f) == goal(f) && ((f < self.stale@.len() ==> !self.stale@[f as int]) ==> now(f) == before(f)) by {
                if job.writes.contains(f) {
                    assert(!was.is_final(f));
                    if ran.changed@.contains(f) {
                        let j = choose|j: int| 0 <= j < ran.changed@.len() && ran.changed@[j] == f;
                        assert(ran.changed@[j] == f);
                    }
                } else {
                    assert(was.is_final(f));
                }
            }
            assert forall|f: File| !(#[trigger] self.is_final(f)) implies now(f) == before(f) by {
                assert(!was.is_final(f));
            }
            assert(agree(goal, now, self.record@.plan_reads)) by {
                assert forall|f: File| #[trigger] self.record@.plan_reads.contains(f) implies goal(f) == now(f) by {
                    assert(self.is_final(f));
                }
            }
            assert(self.done@ =~= was.done@.update(at as int, true));
        }
        Ok(())
    }

    /// Все шаги закончены: на диске ответ сборки с нуля, и запись о нём верна.
    pub fn finish(self, Ghost(w): Ghost<World>, Ghost(disk): Ghost<Disk>) -> (record: Record)
        requires
            self.holds(w, disk),
            forall|i: int| 0 <= i < self.steps() ==> self.spec_done()[i],
        ensures
            reuse_is_correct(w, self.edited_disk(), disk, record@),
            names(record, (w.plan)(disk)),
    {
        proof {
            let jobs = (w.plan)(self.start@);
            let goal = from_scratch(w, self.start@);
            assert forall|f: File| #[trigger] disk(f) == goal(f) by {
                if f < self.writer@.len() && self.writer@[f as int] != self.done@.len() {
                    assert(self.spec_done()[self.writer@[f as int] as int]);
                }
                assert(self.is_final(f));
            }
            assert(disk =~= goal);
            assert forall|i: int| 0 <= i < jobs.len() implies #[trigger] reads_noted(w, jobs[i], self.record@.reads[i], disk) by {
                assert(self.spec_done()[i]);
            }
            assert(cleaned(jobs, goal) =~= cleaned(jobs, self.start@)) by {
                assert forall|f: File| !is_output(jobs, f) implies goal(f) == self.start@(f) by {
                    lemma_source(w, jobs, self.start@, f);
                }
            }
        }
        self.record
    }
}

/// Повторяет после правки ровно то, что нужно. Постусловие — теорема о повторном использовании.
pub fn rebuild<T: Tools>(tools: &mut T, record: Record, edited: &Vec<File>, Ghost(before): Ghost<Disk>) -> (answer: Result<Record, Refusal>)
    requires
        is_true(old(tools).world(), record@, before),
        names(record, (old(tools).world().plan)(before)),
        crate::theorem::edited(before, old(tools).disk(), edited@.to_set()),
    ensures
        final(tools).world() == old(tools).world(),
        refusal_is_harmless(old(tools).world(), old(tools).disk(), final(tools).disk()),
        answer matches Ok(new) ==> {
            &&& reuse_is_correct(old(tools).world(), old(tools).disk(), final(tools).disk(), new@)
            &&& names(new, (old(tools).world().plan)(final(tools).disk()))
        },
{
    let ghost w = tools.world();
    let ghost start = tools.disk();
    let steps = record.writes.len();
    let mut state = match Rebuild::start(record, edited, Ghost(w), Ghost(before), Ghost(start)) {
        Ok(state) => state,
        Err(refusal) => return Err(refusal),
    };
    let mut at = 0;
    while at < steps
        invariant
            w == old(tools).world(),
            start == old(tools).disk(),
            tools.world() == w,
            refusal_is_harmless(w, start, tools.disk()),
            state.holds(w, tools.disk()),
            state.edited_disk() == start,
            state.steps() == steps,
            0 <= at <= steps,
            forall|i: int| 0 <= i < steps ==> (#[trigger] state.spec_done()[i] <==> i < at),
        decreases steps - at,
    {
        proof {
            state.lemma_next_is_ready(w, tools.disk(), at as int);
        }
        let ghost was = tools.disk();
        if state.must_repeat(at, Ghost(w), Ghost(was)) {
            let ran = tools.run(at);
            proof {
                state.lemma_harmless(w, was, tools.disk(), at as int);
            }
            if let Err(refusal) = state.repeated(at, ran, Ghost(w), Ghost(was), Ghost(tools.disk())) {
                return Err(refusal);
            }
        } else {
            state.keep(at, Ghost(w), Ghost(was));
        }
        at += 1;
    }
    Ok(state.finish(Ghost(w), Ghost(tools.disk())))
}

impl Rebuild {
    /// Шаг меняет только результаты, поэтому сборка с нуля по-прежнему даст тот же ответ.
    proof fn lemma_harmless(&self, w: World, disk: Disk, now: Disk, at: int)
        requires
            self.holds(w, disk),
            0 <= at < self.steps(),
            now == after(w, (w.plan)(disk)[at], disk),
        ensures
            refusal_is_harmless(w, self.edited_disk(), now),
    {
        let jobs = (w.plan)(self.start@);
        let goal = from_scratch(w, self.start@);
        assert forall|f: File| !is_output(jobs, f) implies now(f) == self.start@(f) && goal(f) == now(f) by {
            assert(self.is_final(f));
            assert(!jobs[at].writes.contains(f));
            lemma_source(w, jobs, self.start@, f);
        }
        assert(agree(goal, now, self.record@.plan_reads));
        assert(cleaned(jobs, now) =~= cleaned(jobs, self.start@));
    }

    /// Когда закончены все шаги до этого, он готов.
    proof fn lemma_next_is_ready(&self, w: World, disk: Disk, at: int)
        requires
            self.holds(w, disk),
            0 <= at < self.steps(),
            forall|i: int| 0 <= i < self.steps() ==> (#[trigger] self.spec_done()[i] <==> i < at),
        ensures
            self.spec_ready(at),
    {
        let jobs = (w.plan)(self.start@);
        assert(!self.spec_done()[at]);
        assert forall|f: File| #[trigger] self.record@.reads[at].contains(f) implies self.is_final(f) by {
            assert(settled(jobs, at, f));
            let who = self.writer@[f as int];
            if who < jobs.len() {
                assert(jobs[who as int].writes.contains(f));
                assert(self.spec_done()[who as int]);
            }
        }
    }
}

} // verus!
