//! Что доказано о новом worktree рядом с уже собранным. Определения — в theorem.rs.
//! What is proven about a new worktree beside a built one. A person reads this file after theorem.rs.
use crate::theorem::*;
use vstd::prelude::*;

verus! {

/// Two worktrees are two disks with the same names: number 7 is `Core/A.cs` here and there. What is outside of both, such as the SDK,
/// has the same content on both disks. `text(f, x)` is the content `x` of the file `f` with the folder and the commit of the other
/// worktree replaced by ours.
pub type Text = spec_fn(File, int) -> int;

/// The built worktree as it would look here.
pub open spec fn moved(text: Text, built: Disk) -> Disk {
    |f: File| text(f, built(f))
}

/// ASSUMPTION "the place matters only as text", for a step whose results are taken over: when it runs here and finds what it read there, with
/// the names replaced, it writes what it wrote there, with the names replaced. The engine takes nothing over from a compiler or from a program
/// that it does not know, and refuses when an author wrote one of the two places down or a project tests a piece of its path.
pub open spec fn step_moves(here: World, job: Job, reads: Set<File>, text: Text, built: Disk) -> bool {
    forall|d: Disk| #[trigger] agree(moved(text, built), d, reads) ==>
        forall|f: File| #[trigger] job.writes.contains(f) ==> (here.run)(job.tool, d)(f) == moved(text, built)(f)
}

/// What the engine has put on the disk before the first step: the results that it takes over are in place, and every other file that the record
/// knows is as it was there or is in the list `edited`. Nothing is said about the results of the steps that will run `again`.
pub open spec fn is_taken_over(jobs: Seq<Job>, again: Seq<bool>, files: u32, edited: Set<File>, text: Text, built: Disk, now: Disk) -> bool {
    &&& forall|i: int, f: File| 0 <= i < jobs.len() && !again[i] && #[trigger] jobs[i].writes.contains(f) ==> now(f) == moved(text, built)(f)
    &&& forall|f: File| f < files && !is_output(jobs, f) && !(#[trigger] edited.contains(f)) ==> now(f) == moved(text, built)(f)
}

/// THE THEOREM "worktree". A neighbour was built; its results were taken over; compilations and whatever the differences reach ran here. The
/// disk is now exactly what a build from scratch would give here, and the record is true, so `reuse_is_correct` covers every later edit.
/// `settle` in worktree.rs has this as its postcondition whenever it does not refuse.
pub open spec fn worktree_is_correct(here: World, now: Disk, result: Disk, notes: Notes) -> bool {
    reuse_is_correct(here, now, result, notes)
}

} // verus!
