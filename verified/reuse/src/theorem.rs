//! Единственное, что нужно прочесть человеку: что такое сборка с нуля, что мы предполагаем о задачах и что доказано.
//! The only file a person has to read. Each statement has a plain English sentence in front of it.
use vstd::prelude::*;

verus! {

/// A thing on disk that a task can look at: the content of a file, the fact that it is absent, the list of names in a folder.
pub type File = u32;

/// The disk: what every such thing is now.
pub type Disk = spec_fn(File) -> int;

/// The value of a file that is not there.
pub open spec fn absent() -> int {
    0
}

/// A step of the build, for example one compilation or one copy. Which files it may write is part of the plan.
pub struct Job {
    pub tool: int,
    pub writes: Set<File>,
}

/// The project files and the tools. Nothing is known about them except that they are functions of the disk: whoever reads
/// the clock, the network or an environment variable that the engine ignores is outside of the theorem.
pub struct World {
    /// The steps that the project files ask for, in an order in which they can run.
    pub plan: spec_fn(Disk) -> Seq<Job>,
    /// What a tool would write when it runs on this disk.
    pub run: spec_fn(int, Disk) -> Disk,
}

/// The disk after a step: its own files are new, all the others stay.
pub open spec fn after(w: World, job: Job, d: Disk) -> Disk {
    |f: File| if job.writes.contains(f) { (w.run)(job.tool, d)(f) } else { d(f) }
}

/// The disk after the first `n` steps.
pub open spec fn run_first(w: World, jobs: Seq<Job>, n: nat, d: Disk) -> Disk
    decreases n,
{
    if n == 0 { d } else { after(w, jobs[n - 1], run_first(w, jobs, (n - 1) as nat, d)) }
}

/// A file that some step of the build writes.
pub open spec fn is_output(jobs: Seq<Job>, f: File) -> bool {
    exists|i: int| 0 <= i < jobs.len() && (#[trigger] jobs[i]).writes.contains(f)
}

/// The same disk without the results of this plan. What an older plan left behind counts as a source here, as it does for MSBuild:
/// the engine deletes such files itself, and no theorem covers that.
pub open spec fn cleaned(jobs: Seq<Job>, d: Disk) -> Disk {
    |f: File| if is_output(jobs, f) { absent() } else { d(f) }
}

/// The reference answer: read the project files, delete all results, run every step.
pub open spec fn from_scratch(w: World, d: Disk) -> Disk {
    let jobs = (w.plan)(d);
    run_first(w, jobs, jobs.len(), cleaned(jobs, d))
}

/// Two disks look the same to somebody who reads only these files.
pub open spec fn agree(a: Disk, b: Disk, on: Set<File>) -> bool {
    forall|f: File| #[trigger] on.contains(f) ==> a(f) == b(f)
}

/// ASSUMPTION "all reads were noted", for a step: on any disk with the same noted files the tool writes the same.
pub open spec fn reads_noted(w: World, job: Job, reads: Set<File>, d: Disk) -> bool {
    forall|other: Disk| #[trigger] agree(d, other, reads) ==>
        forall|f: File| #[trigger] job.writes.contains(f) ==> (w.run)(job.tool, other)(f) == (w.run)(job.tool, d)(f)
}

/// ASSUMPTION "all reads were noted", for the project files: with the same noted files they ask for the same steps.
pub open spec fn plan_noted(w: World, reads: Set<File>, d: Disk) -> bool {
    forall|other: Disk| #[trigger] agree(d, other, reads) ==> (w.plan)(other) == (w.plan)(d)
}

/// What the engine remembers about a build.
pub struct Notes {
    pub plan_reads: Set<File>,
    pub reads: Seq<Set<File>>,
}

/// A record tells the truth about a disk: the disk is what a build from scratch gives, and all reads were noted.
pub open spec fn is_true(w: World, notes: Notes, d: Disk) -> bool {
    let jobs = (w.plan)(d);
    &&& d == from_scratch(w, d)
    &&& plan_noted(w, notes.plan_reads, d)
    &&& notes.reads.len() == jobs.len()
    &&& forall|i: int| 0 <= i < jobs.len() ==> #[trigger] reads_noted(w, jobs[i], notes.reads[i], d)
}

/// Somebody changed these files and no others.
pub open spec fn edited(before: Disk, now: Disk, files: Set<File>) -> bool {
    forall|f: File| !(#[trigger] files.contains(f)) ==> now(f) == before(f)
}

/// THE THEOREM "reuse". The disk held a true record, then somebody edited files, then the engine did what it decided to do.
/// The disk is now exactly what a build from scratch would give, and the new record is true again, so any number of edits may follow.
/// Nobody else writes while the steps run, and the very first record, which a full build makes, is assumed to be true.
/// `rebuild` in rebuild.rs has this as its postcondition whenever it does not refuse.
pub open spec fn reuse_is_correct(w: World, edited_disk: Disk, result: Disk, notes: Notes) -> bool {
    &&& result == from_scratch(w, edited_disk)
    &&& is_true(w, notes, result)
}

/// When the engine refuses half way, nothing is lost: a build from scratch of what is on the disk still gives the right answer.
pub open spec fn refusal_is_harmless(w: World, edited_disk: Disk, result: Disk) -> bool {
    from_scratch(w, result) == from_scratch(w, edited_disk)
}

} // verus!
