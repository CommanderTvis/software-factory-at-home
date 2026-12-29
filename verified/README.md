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

`answers.rs` follows the order of work in `CompilerHost` and `ResultCache`: key, look up, compile, key again, store only if both keys and all file times are equal. `reuse/against-answers` puts the real `ResultCache.cs`, `Caches.cs`, `CheckedFiles.cs`, `IncludedFiles.cs` and `PlaceFinder.cs` on real csc command lines and real files in three worktrees, with an invented compiler. The answer of this compiler depends on everything that csc would read for these inputs. Files change between the questions, and also while a key is taken or the compiler runs, and often change back. Two things are checked:

- An answer from the cache equals the answer from scratch on some disk that this request could see.
- Where the proven `Answers` has no answer, the C# code gives none either. It may miss where the proven code has one. This is compared only in cases where the disk is still while a key is taken.

The order of the calls is repeated in `Host.cs`, because `CompilerHost.cs` itself needs the patched Roslyn. Five planted mistakes in this order have to be found: keys compared without times, no second key, additional files left out of the key, the second key taken from what was already read, and an answer with the path of a worktree given to all.

`regalloc` and `translation` check the result of a compilation, so the compiler itself needs no proof. The checkers read what exporters in the direct compiler write. The first checker was called by the compiler itself through `regalloc/export/0003-prove.patch`. That patch fits an earlier state of `direct/` and has to move to the records of `SFAH_DIRECT_TRACE`. The second checker reads exported files only. It knows methods without calls, memory access and floating point: 3.5 % of the methods of ten real programs. The numbers are in [translation/README.md](translation/README.md).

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
- Floating point in `translation/src/float.rs`: five facts about sums and differences of floats, tested against the processor. The checker does not use this file yet.

Trusted code that no proof covers: `reuse/src/ffi.rs`, `reuse/src/answers_ffi.rs` and `regalloc/src/ffi.rs` (the C interfaces), `reuse/against`, `reuse/against-answers`, the readers `text.rs` and the exporters in the direct compiler.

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
| A project file that imports `../../common/common.props` from beside the repository | the new worktree got the program built with the neighbour's file | `a_file_beside_the_new_worktree_is_its_own` |
| A folder whose name overlaps with itself, such as `/ab/b`, in a copied text | seen only in the comparison: the neighbour's path stayed in the text | `reuse/against` |
| Direct compiler: a ring of moves through the frame | a program printed wrong numbers | `vector_cycle_through_the_frame` in `regalloc` |

The first two and the fifth came from the comparison with the proven engine. The overlapping folder came from the comparison with the proven replacement. The others in the engine came from asking, for each assumption, whether the running code keeps it.

The comparison of `ResultCache.cs` with the proven answers, and reading the code for it, led to these, all fixed:

| Mistake | What a user saw | Test |
|---|---|---|
| A ruleset that includes another one | after an edit of the included file `check` and `build` stayed green | `an_included_rule_set_is_an_input` |
| The signing key is named by `AssemblyKeyFile` in the source | the old key stayed in the assembly, and a deleted key was not noticed | `a_signing_key_named_in_the_source_is_an_input` |
| `PathMap` names a folder above the worktree | a second worktree got an assembly with the name of the first one in its paths | `second_worktree_does_not_copy_when_path_map_names_the_folder_above` |
| `#line` with a full path or a path out of the worktree | `check` in a second worktree named a wrong file, from the cache and from the check by a root | `a_path_in_a_line_directive_stays_in_a_checked_answer` |
| An embedded file whose name ends with `config` and that contains the path of the worktree | the PDB of another worktree, seen only with the invented compiler | none: the comparison finds it only when narrowed to such projects |
| A resource, or a file that is absent, changes during a compilation and changes back | seen only with the invented compiler: a wrong answer was stored | `reuse/against-answers` |
| A source changes while the key looks for the path of the worktree in it | found by reading the code | none |

The files `mutants.tsv` list mistakes that are planted in the proven code. The proof has to fail for each one. That shows that the statements are not empty.

## Not covered

- Calls, memory, objects, floats, exception handlers, GC information and unwind data in the translation of a method.
- The replacement of hashes and of UTF-16 texts in `Relocation.cs`, `CodeFragment.cs`, `Kept.cs`, and the move of a compiled assembly without compiling (`QuickMove.cs`).
- Files left behind by an older plan of the build.
- An input that a build reads and that is deleted before the build ends.
- Of `ResultCache.cs`: the second key of a check (`GetPortableKey`), the key of analyzers (`GetAnalysisKey`), and `Movable`, by which `Relocator` and `QuickMove` find a result to move. The comparison does not ask for them.
