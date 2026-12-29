# Proven parts of Software Factory at Home

This folder holds statements about our compilers and the proofs of them. The proofs are checked by [Verus](https://github.com/verus-lang/verus), a verifier for Rust. A person reads only the statements. The code and the proofs may be written by anybody.

    mise run verified                       proofs, tests, planted mistakes, comparison with the running code
    mise run verified -- --only reuse       one section

The command prints how much was proven and how long it took. CI runs it on every push. It covers x64 Linux and Apple silicon, where Verus has a release.

## What to read

| Statement | File | In one sentence |
|---|---|---|
| Reuse of build steps | [reuse/src/theorem.rs](reuse/src/theorem.rs) | After any edit the disk holds what a build from scratch would give, however many edits came before. |
| A new worktree | [reuse/src/worktree_theorem.rs](reuse/src/worktree_theorem.rs) | A new worktree that takes results over from a built neighbour ends with what a build from scratch would give there. |
| The place in a text | [reuse/src/relocate_theorem.rs](reuse/src/relocate_theorem.rs) | Replacing the folder and the commit in a file that a task wrote there gives exactly what the task would write here. |
| Reuse of answers | [reuse/src/answers_theorem.rs](reuse/src/answers_theorem.rs) | An answer from the cache is one that the compiler itself could give during this request, even if files change meanwhile. |
| Register allocation | [regalloc/src/theorem.rs](regalloc/src/theorem.rs) | If the checker accepts a method, every instruction finds exactly the operands that the program means. |
| Translation | [translation/src/theorem.rs](translation/src/theorem.rs) | If the checker accepts a method, its machine code ends whenever its IL ends, and in the same way. |

[regalloc/README.md](regalloc/README.md) and [translation/README.md](translation/README.md) describe the last two in detail.

## Which code is proven

The theorems are about the Rust code in this folder. The programs that people run are written in C#, and they are connected to it in two ways.

`reuse`: `rebuild.rs` is a small engine that decides which steps to repeat. The product still runs `worker/src/Engine/QuickEdit.cs`. `reuse/against` puts the real `QuickEdit.cs`, `Facts.cs` and `Record.cs` on random projects with an invented compiler. It compares the folder with a build from scratch, and each decision with the proven engine. The running code may repeat more or refuse more than the proven engine. It may never repeat less. This is a random test and not a proof. To show that it can find something, the same run is made with the engine's planted faults, and each has to be found.

`worktree.rs` decides for a new worktree which steps of a neighbour's build have to run here. In the product `Neighbour.cs` and `QuickEdit.cs` do this. `reuse/against` starts every second project as a new worktree beside a built one, with the real `Neighbour.cs`, `Relocation.cs` and `QuickEdit.cs`, and compares the folder with a build from scratch and the steps with `worktree.rs`. Three mistakes planted in `Neighbour.cs` have to be found. The same program compares the replacement in `Relocation.cs` with the proven one on random texts.

`answers.rs` follows the order of work in `CompilerHost` and `ResultCache`: key, look up, compile, key again, store only if both keys and all file times are equal. Nothing compares it with the C# code automatically.

`regalloc` and `translation` check the result of a compilation, so the compiler itself needs no proof. The checkers read what exporters in the direct compiler write. These are patches for `direct/`, which is not in this branch. With `regalloc/export/0003-prove.patch` the compiler asks the first checker about every method, and a refused method falls back to the stock compiler openly. The second checker reads exported files only. It knows integer methods without calls and without memory access, which is a small part of a real program.

An analyzer that runs on one file is a step too: it reads files and writes one answer. So the first theorem says when its old answer may stay. That `PartialAnalysis.cs` and `SavedCheck.cs` note everything an analyzer or a check reads is not tested here.

## Assumptions

Inside the proofs nothing is taken on trust, except for what [assumptions.tsv](assumptions.tsv) lists. `mise run verified` fails when the code has an `assume`, `admit`, `external_body` or the like without a line there. The rest are assumptions about the world, and each is a named definition or the contract of a trait:

- A tool is a function of the files it reads (`World`, `Compiler`). A step that reads the clock, the network or an environment variable that the engine ignores is not covered.
- All reads were noted, for the steps and for the project files (`reads_noted`, `plan_noted`), and the key of an answer lists every file that matters (`all_declared`). A source generator that opens a file nobody declared breaks this.
- The record of the first full build is true (`is_true`).
- The place matters only as text (`step_moves`): a step whose results are taken over would write the same here, with the folder and the commit replaced. The engine takes nothing over from a compiler or from an unknown program. It refuses when a source or a project file names one of the two worktrees, tests a piece of its path, or when only one of them has a settings file in a folder above.
- The place is recognised in a text (`is_recognised`): its name stands where the task wrote it and nowhere else.
- Nobody else writes to the disk while the steps run (`Tools::run`). `Facts.Observe` watches for it.
- A change of a file changes its time (`stamps_tell`). On Linux this is ctime, which programs cannot set. On macOS and Windows the worker still uses the write time, which programs can set back.
- Different contents have different hashes.
- Verus, Z3 and the Rust compiler are right.

- The definitions of IL and x64 instructions in `translation` are right. The tests compare them with the .NET runtime and the processor.
- A caller extends arguments shorter than 32 bits. The direct compiler relies on it, and call sites are not checked.

Trusted code that no proof covers: `reuse/src/ffi.rs` and `regalloc/src/ffi.rs` (the C interfaces), `reuse/against`, the readers `text.rs` and the exporter patches.

## Bugs that the proofs exclude, and those they found

A proof about reuse excludes a stale result: a step that should have been repeated and was not. The engine's planted faults `reference`, `late` and `copy` are of this kind.

Work on the proofs showed these mistakes in our own code. All but the one in the direct compiler are fixed and have tests:

| Mistake | What a user saw | Test |
|---|---|---|
| A file that the build copies and then compiles | the copy was new, the program old, later builds said that nothing changed | `a_copied_source_is_compiled_again` |
| A file that the compiler reads for the first time after an edit | the next edits of that file were ignored | `a_file_first_read_after_an_edit_is_watched` |
| An edit that keeps the length and the write time | the old assembly came from the cache | `an_edit_that_keeps_length_and_time_is_compiled` |
| A file added while a build runs | it was never compiled | `a_file_added_during_a_build_is_compiled_by_the_next_one` |
| Two sources of one copy, equal until an edit | seen only with the invented compiler: the wrong one could win | `reuse/against` |
| A new worktree whose path a project file tests | it got the neighbour's setting, so another program | `a_setting_for_the_path_of_the_new_worktree_is_kept` |
| A settings file such as `Directory.Build.props` above the new worktree only | the file was ignored | `a_file_above_the_new_worktree_is_seen` |
| A folder whose name overlaps with itself, such as `/ab/b`, in a copied text | seen only in the comparison: the neighbour's path stayed in the text | `reuse/against` |
| Direct compiler: a ring of moves through the frame | a program printed wrong numbers | `vector_cycle_through_the_frame` in `regalloc`; the fix is a patch, because `direct/` is not in this branch |

The first two and the fifth came from the comparison with the proven engine. The overlapping folder came from the comparison with the proven replacement. The others in the engine came from asking, for each assumption, whether the running code keeps it.

The files `mutants.tsv` list mistakes that are planted in the proven code. The proof has to fail for each one. That shows that the statements are not empty.

## Not covered

- Calls, memory, objects, floats, exception handlers, GC information and unwind data in the translation of a method.
- The replacement of hashes and of UTF-16 texts in `Relocation.cs`, `CodeFragment.cs`, `Kept.cs`, and the move of a compiled assembly without compiling (`QuickMove.cs`).
- Files left behind by an older plan of the build.
- An input that a build reads and that is deleted before the build ends.
- Embedded resources that change and change back during a compilation: their times are not in the key.
