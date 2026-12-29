//! Первая сборка нового worktree рядом с собранным: что взять, что выполнить, и доказательство, что вышло то же, что с нуля.
//!
//! Какие ошибки исключает доказательство: 1) взят результат шага, который читает заново скомпилированное (`mentioned` и `replaced` в
//! Neighbour.cs — о том же); 2) взят результат шага, чей вход здесь другой; 3) проекты здесь просят других шагов.
#[allow(unused_imports)]
use crate::rebuild::*;
use crate::theorem::*;
use crate::worktree_theorem::*;
use vstd::prelude::*;

verus! {

/// Что верно, когда закончены шаги до `at`.
#[allow(dead_code)]
spec fn going(w: World, jobs: Seq<Job>, start: Disk, disk: Disk, like: Disk, again: Seq<bool>, stale: Seq<bool>, at: int) -> bool {
    let goal = from_scratch(w, start);
    &&& (w.plan)(start) == jobs
    &&& (w.plan)(disk) == jobs
    &&& (w.plan)(goal) == jobs
    &&& forall|f: File| !(#[trigger] is_output(jobs, f)) ==> disk(f) == start(f)
    &&& forall|f: File| #[trigger] settled(jobs, at, f) ==> disk(f) == goal(f)
    &&& forall|f: File| #[trigger] settled(jobs, at, f) && f < stale.len() && !stale[f as int] ==> disk(f) == like(f)
    &&& forall|i: int, f: File| at <= i < jobs.len() && !again[i] && #[trigger] jobs[i].writes.contains(f) ==> disk(f) == like(f)
}

/// Диск, на котором отличаются только результаты, просит тех же шагов и даёт с нуля тот же ответ.
proof fn lemma_same_answer(w: World, jobs: Seq<Job>, start: Disk, disk: Disk)
    requires
        (w.plan)(start) == jobs,
        (w.plan)(disk) == jobs,
        forall|f: File| !(#[trigger] is_output(jobs, f)) ==> disk(f) == start(f),
    ensures
        from_scratch(w, disk) == from_scratch(w, start),
{
    assert(cleaned(jobs, disk) =~= cleaned(jobs, start));
}

/// Отмечает файлы.
fn mark(stale: &mut Vec<bool>, files: &Vec<File>)
    ensures
        final(stale)@.len() == old(stale)@.len(),
        forall|f: int| 0 <= f < old(stale)@.len() && #[trigger] old(stale)@[f] ==> final(stale)@[f],
        forall|f: File| #[trigger] files@.contains(f) && f < old(stale)@.len() ==> final(stale)@[f as int],
{
    let mut k = 0;
    while k < files.len()
        invariant
            0 <= k <= files@.len(),
            stale@.len() == old(stale)@.len(),
            forall|f: int| 0 <= f < old(stale)@.len() && #[trigger] old(stale)@[f] ==> stale@[f],
            forall|j: int| 0 <= j < k && (#[trigger] files@[j]) < stale@.len() ==> stale@[files@[j] as int],
        decreases files@.len() - k,
    {
        let f = files[k] as usize;
        if f < stale.len() {
            stale.set(f, true);
        }
        k += 1;
    }
}

/// Нет ли среди файлов отмеченного.
fn is_clean(stale: &Vec<bool>, files: &Vec<File>) -> (yes: bool)
    ensures
        yes ==> forall|f: File| #[trigger] files@.contains(f) ==> f < stale@.len() && !stale@[f as int],
{
    let mut k = 0;
    while k < files.len()
        invariant
            0 <= k <= files@.len(),
            forall|j: int| 0 <= j < k ==> (#[trigger] files@[j]) < stale@.len() && !stale@[files@[j] as int],
        decreases files@.len() - k,
    {
        let f = files[k] as usize;
        if f >= stale.len() || stale[f] {
            return false;
        }
        k += 1;
    }
    true
}

/// Готово ли всё это до шага `at`. Файл, которого запись не знает, не пишет никто.
fn is_before(writer: &Vec<usize>, steps: usize, files: &Vec<File>, at: usize) -> (yes: bool)
    ensures
        yes ==> forall|f: File| #[trigger] files@.contains(f) && f < writer@.len() ==> writer@[f as int] == steps || writer@[f as int] < at,
{
    let mut k = 0;
    while k < files.len()
        invariant
            0 <= k <= files@.len(),
            forall|j: int| 0 <= j < k && (#[trigger] files@[j]) < writer@.len() ==> writer@[files@[j] as int] == steps || writer@[files@[j] as int] < at,
        decreases files@.len() - k,
    {
        let f = files[k] as usize;
        if f < writer.len() && writer[f] != steps && writer[f] >= at {
            return false;
        }
        k += 1;
    }
    true
}

/// Номера всех этих файлов меньше ответа.
fn room(files: u32, more: &Vec<File>) -> (answer: Option<u32>)
{
    let mut most = files;
    let mut k = 0;
    while k < more.len()
        invariant
            0 <= k <= more@.len(),
        decreases more@.len() - k,
    {
        if more[k] == u32::MAX {
            return None;
        }
        if more[k] >= most {
            most = more[k] + 1;
        }
        k += 1;
    }
    Some(most)
}

/// Выполняет здесь ровно то, что нужно. `again` — шаги, чьи результаты у соседа не взяты: их выполняют всегда.
/// Постусловие — теорема о новом worktree.
pub fn settle<T: Tools>(tools: &mut T, record: Record, again: &Vec<bool>, edited: &Vec<File>, Ghost(built): Ghost<Disk>, Ghost(text): Ghost<Text>) -> (answer: Result<Record, Refusal>)
    requires
        record.reads@.len() == record.writes@.len(),
        again@.len() == record.writes@.len(),
        plan_noted(old(tools).world(), record@.plan_reads, moved(text, built)),
        names(record, (old(tools).world().plan)(moved(text, built))),
        is_taken_over((old(tools).world().plan)(moved(text, built)), again@, record.files, edited@.to_set(), text, built, old(tools).disk()),
        forall|i: int| 0 <= i < again@.len() && !(#[trigger] again@[i]) ==> step_moves(old(tools).world(), (old(tools).world().plan)(moved(text, built))[i], record@.reads[i], text, built),
    ensures
        final(tools).world() == old(tools).world(),
        refusal_is_harmless(old(tools).world(), old(tools).disk(), final(tools).disk()),
        answer matches Ok(new) ==> {
            &&& worktree_is_correct(old(tools).world(), old(tools).disk(), final(tools).disk(), new@)
            &&& names(new, (old(tools).world().plan)(final(tools).disk()))
        },
{
    let ghost w = tools.world();
    let ghost start = tools.disk();
    let ghost like = moved(text, built);
    let ghost jobs = (w.plan)(like);
    let ghost goal = from_scratch(w, start);
    let steps = record.writes.len();
    let writer = match writers(&record) {
        Ok(writer) => writer,
        Err(refusal) => return Err(refusal),
    };
    let mut stale: Vec<bool> = vec![false; record.files as usize];
    mark(&mut stale, edited);
    if !is_clean(&stale, &record.plan_reads) {
        return Err(Refusal::PlanChanged);
    }
    if !is_before(&writer, steps, &record.plan_reads, 0) {
        return Err(Refusal::PlanReadsOutput);
    }
    proof {
        assert forall|i: int, f: File| 0 <= i < jobs.len() && #[trigger] jobs[i].writes.contains(f) implies f < record.files && writer@[f as int] == i by {
            assert(record.writes@[i]@.contains(f));
        }
        assert(one_writer(jobs));
        assert forall|f: File| #[trigger] record@.plan_reads.contains(f) implies !is_output(jobs, f) && start(f) == like(f) by {
            assert(record.plan_reads@.contains(f));
            assert(!edited@.to_set().contains(f)) by {
                if edited@.contains(f) {
                    assert(stale@[f as int]);
                }
            }
        }
        assert(agree(like, start, record@.plan_reads));
        assert((w.plan)(start) == jobs);
        assert forall|f: File| !is_output(jobs, f) implies goal(f) == start(f) by {
            lemma_source(w, jobs, start, f);
        }
        assert(agree(like, goal, record@.plan_reads));
        assert forall|f: File| #[trigger] settled(jobs, 0, f) implies !is_output(jobs, f) by {}
        assert forall|f: File| #[trigger] settled(jobs, 0, f) && f < stale@.len() && !stale@[f as int] implies start(f) == like(f) by {
            if edited@.contains(f) {
                assert(stale@[f as int]);
            }
            assert(!edited@.to_set().contains(f));
        }
        assert(going(w, jobs, start, start, like, again@, stale@, 0));
        assert(record@.reads =~= record@.reads);
    }
    let ghost first = record;
    let mut record = record;
    let mut at = 0;
    while at < steps
        invariant
            w == old(tools).world(),
            start == old(tools).disk(),
            tools.world() == w,
            goal == from_scratch(w, start),
            like == moved(text, built),
            steps == jobs.len(),
            again@.len() == steps,
            0 <= at <= steps,
            going(w, jobs, start, tools.disk(), like, again@, stale@, at as int),
            is_table(first, writer@),
            stale@.len() == writer@.len(),
            one_writer(jobs),
            names(first, jobs),
            plan_noted(w, first@.plan_reads, like),
            agree(like, goal, first@.plan_reads),
            forall|f: File| #[trigger] first@.plan_reads.contains(f) ==> !is_output(jobs, f),
            forall|i: int, f: File| 0 <= i < jobs.len() && #[trigger] jobs[i].writes.contains(f) ==> f < writer@.len() && writer@[f as int] == i,
            forall|i: int| 0 <= i < steps && !(#[trigger] again@[i]) ==> step_moves(w, jobs[i], first@.reads[i], text, built),
            record.writes == first.writes,
            record.plan_reads == first.plan_reads,
            record.reads@.len() == steps,
            first.reads@.len() == steps,
            forall|i: int| at <= i < steps ==> #[trigger] record.reads@[i] == first.reads@[i],
            forall|i: int| 0 <= i < at ==> #[trigger] reads_noted(w, jobs[i], record.reads@[i]@.to_set(), goal),
        decreases steps - at,
    {
        let ghost was = tools.disk();
        let ghost job = jobs[at as int];
        let ghost old_stale = stale@;
        proof {
            assert(record.reads@[at as int] == first.reads@[at as int]);
            assert forall|f: File| #[trigger] first.reads@[at as int]@.contains(f) implies settled(jobs, at as int, f) by {
                assert(f < writer@.len());
            }
        }
        if !again[at] && is_clean(&stale, &record.reads[at]) {
            proof {
                let reads = first.reads@[at as int]@.to_set();
                assert(first@.reads[at as int] == reads);
                assert forall|f: File| #[trigger] reads.contains(f) implies goal(f) == like(f) && settled(jobs, at as int, f) by {
                    assert(first.reads@[at as int]@.contains(f));
                }
                assert(agree(like, goal, reads));
                assert(step_moves(w, job, reads, text, built));
                assert(reads_noted(w, job, reads, goal)) by {
                    assert forall|other: Disk| #[trigger] agree(goal, other, reads) implies forall|f: File| #[trigger] job.writes.contains(f) ==> (w.run)(job.tool, other)(f) == (w.run)(job.tool, goal)(f) by {
                        assert(agree(like, other, reads));
                    }
                }
                assert forall|f: File| #[trigger] job.writes.contains(f) implies was(f) == goal(f) && was(f) == like(f) by {
                    lemma_output(w, jobs, cleaned(jobs, start), at as int, reads, f);
                }
                assert forall|f: File| #[trigger] settled(jobs, at + 1, f) && !job.writes.contains(f) implies settled(jobs, at as int, f) by {}
                assert(going(w, jobs, start, was, like, again@, stale@, at + 1));
            }
        } else {
            let ran = tools.run(at);
            proof {
                let now = tools.disk();
                assert(now == after(w, job, was));
                assert forall|f: File| !(#[trigger] is_output(jobs, f)) implies now(f) == start(f) by {
                    assert(!job.writes.contains(f));
                }
                assert forall|f: File| #[trigger] first@.plan_reads.contains(f) implies like(f) == now(f) by {
                    assert(!is_output(jobs, f));
                    lemma_source(w, jobs, start, f);
                }
                assert(agree(like, now, first@.plan_reads));
                lemma_same_answer(w, jobs, start, now);
            }
            if !is_before(&writer, steps, &ran.reads, at) {
                return Err(Refusal::WrongOrder);
            }
            let Some(files) = room(record.files, &ran.reads) else {
                return Err(Refusal::UnknownFile);
            };
            if again[at] {
                // С чем сравнивать такой результат, неизвестно: он считается новым.
                mark(&mut stale, &record.writes[at]);
            } else {
                mark(&mut stale, &ran.changed);
            }
            let Ran { reads: noted, changed: _ } = ran;
            record.files = files;
            record.reads.set(at, noted);
            proof {
                let now = tools.disk();
                let reads = noted@.to_set();
                assert forall|f: File| #[trigger] reads.contains(f) implies settled(jobs, at as int, f) by {
                    assert(noted@.contains(f));
                }
                assert(agree(was, goal, reads));
                assert(reads_noted(w, job, reads, goal)) by {
                    assert forall|other: Disk| #[trigger] agree(goal, other, reads) implies forall|f: File| #[trigger] job.writes.contains(f) ==> (w.run)(job.tool, other)(f) == (w.run)(job.tool, goal)(f) by {
                        assert(agree(was, other, reads));
                    }
                }
                assert forall|f: File| #[trigger] job.writes.contains(f) implies now(f) == goal(f) by {
                    lemma_output(w, jobs, cleaned(jobs, start), at as int, reads, f);
                }
                assert forall|f: File| #[trigger] settled(jobs, at + 1, f) implies now(f) == goal(f) && (f < stale@.len() && !stale@[f as int] ==> now(f) == like(f)) by {
                    if job.writes.contains(f) {
                        assert(first.writes@[at as int]@.contains(f));
                        if !again@[at as int] {
                            assert(was(f) == like(f));
                        }
                    } else {
                        assert(settled(jobs, at as int, f));
                        if f < stale@.len() && !stale@[f as int] {
                            assert(!old_stale[f as int]);
                        }
                    }
                }
                assert forall|i: int, f: File| at + 1 <= i < jobs.len() && !again@[i] && #[trigger] jobs[i].writes.contains(f) implies now(f) == like(f) by {
                    assert(!job.writes.contains(f));
                }
                assert(going(w, jobs, start, now, like, again@, stale@, at + 1));
            }
        }
        at += 1;
    }
    proof {
        let disk = tools.disk();
        assert forall|f: File| #[trigger] disk(f) == goal(f) by {
            assert(settled(jobs, steps as int, f));
        }
        assert(disk =~= goal);
        lemma_same_answer(w, jobs, start, disk);
        assert(record@.plan_reads == first@.plan_reads);
        assert(plan_noted(w, record@.plan_reads, disk)) by {
            assert forall|other: Disk| #[trigger] agree(disk, other, record@.plan_reads) implies (w.plan)(other) == (w.plan)(disk) by {
                assert(agree(like, other, first@.plan_reads));
            }
        }
        assert forall|i: int| 0 <= i < jobs.len() implies #[trigger] reads_noted(w, jobs[i], record@.reads[i], disk) by {
            assert(record@.reads[i] == record.reads@[i]@.to_set());
        }
    }
    Ok(record)
}

} // verus!
