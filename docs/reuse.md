# What a worktree takes from the root compilation

A root is a checked compilation of a project. A worktree is described as the root plus differences, always relative to the root and not to another worktree. It declares and binds the changed files itself. All other types are thin wrappers over the symbols of the root, the same Roslyn mechanism that substitutes another version of an assembly. A wrapper is created only when its type is accessed.

This is how the worker checks: the library is in `worker/src/Reuse/`, the choice of the root in `worker/src/Roots.cs`, and the order of a check is described in `docs/architecture.md`. `reuse/` still holds the meter and the comparison, which build the same library.

The table shows the memory of its own that the second compilation needs and the share of objects taken from the root. Measured with a heap snapshot: own is what is reachable only from the second compilation. Newtonsoft.Json has 244 files and a root of 40 MB; the C# compiler has 1171 files and a root of 289 MB. "Before" is a second compilation built the ordinary way on shared trees and metadata: this is how the worker used to keep a worktree. Now the second compilation lives only during the check. The share includes metadata and syntax, so the megabytes matter more. Numbers for Polly and the Roslyn core are in `reuse/numbers/`.

| What changed | Target | Newtonsoft.Json, before | after | C# compiler, before | after |
|---|---|---|---|---|---|
| Edit of a method body | ≥99% | 6.5 MB, 83.3% | 0.3 MB, 99.1% | 68.2 MB, 76.1% | 8.1 MB, 97.1% |
| Edit of one type's API | ≥95% | 6.5 MB, 83.3% | 0.3 MB, 99.1% | 68.3 MB, 76.1% | 8.1 MB, 97.1% |
| `NoWarn`, warning levels | everything | 10.5 MB, 72.9% | 0.0 MB, 99.9% | 118.2 MB, 58.7% | 0.0 MB, 99.9% |
| Optimize, debug, output file | everything | 10.5 MB, 72.9% | 0.0 MB, 99.9% | 118.2 MB, 58.6% | 0.0 MB, 99.9% |
| A preprocessor symbol nobody asks about | everything | 23.3 MB, 39.6% | 0.0 MB, 99.9% | 208.9 MB, 27.3% | 0.0 MB, 99.9% |
| A preprocessor symbol that is asked about | except files with `#if` and dependents | 23.5 MB, 39.2% | 4.6 MB, 89.3% | 211.4 MB, 26.8% | 116.0 MB, 55.2% |
| Another version of one dependency | everything except it and its dependents | 11.0 MB, 71.6% | 1.7 MB, 95.6% | 127.0 MB, 55.6% | 2.3 MB, 99.1% |
| Language version | part of the syntax, metadata | 23.6 MB, 39.1% | 9.8 MB, 74.5% | 210.9 MB, 26.7% | 110.6 MB, 60.2% |
| Nullable | trees, metadata, declarations | 10.5 MB, 72.9% | 5.8 MB, 85.0% | 117.6 MB, 58.8% | 59.7 MB, 78.5% |
| Overflow checking | trees, metadata, declarations | 10.5 MB, 72.9% | 5.8 MB, 85.0% | 118.1 MB, 58.7% | 60.3 MB, 78.3% |
| `unsafe` | trees, metadata, declarations | 10.4 MB, 73.0% | 0.1 MB, 99.6% | 118.3 MB, 58.6% | 2.5 MB, 99.1% |
| Another target framework | syntax without `#if`, packages | 33.9 MB, 16.9% | 16.1 MB, 59.8% | 244.9 MB, 18.8% | 93.3 MB, 68.0% |

The target for bodies is met on an ordinary file: 99.1% and 99.4% (`OverloadResolutionResult.cs`). For the C# compiler the table shows a file of a partial class with 39 parts: they share members and are repeated together. The small Polly comes to 98.4%, which is 0.2 MB. The target for API is met in the table, but not always: dependent files are found by member name, and a new overload of a method with a common name in the C# compiler repeated 296 files, and the share fell to 87%.

## What came out in the worker

`src/Quartz` from Quartz.NET, 673 files, SDK 11.0.100, 4 cores, up to two target frameworks per check. Worktrees differ from the first by one edit: a body, a member, `NoWarn`, a preprocessor symbol or a new file. Live heap of the worker after a garbage collection:

| Worktrees | Before | After |
|---|---|---|
| 1 | 173 MB | 322 MB |
| 8 | 307 MB | 327 MB |
| 30 | 659 MB | 334 MB |

The first root is more expensive: it keeps bound symbols of both frameworks. Each further worktree costs 0.4 MB instead of 17. Time of `sfah check` after one difference in the second worktree, one measurement each:

| Difference | Before, s | After, s |
|---|---|---|
| method body | 14.3 | 3.6 |
| new member | 11.3 | 6.6 |
| error in a body | 20.0 | 12.4 |
| `NoWarn` | 11.3 | 4.4 |
| optimize | 11.9 | 4.0 |
| a preprocessor symbol nobody asks about | 12.2 | 4.3 |
| `unsafe` | 9.9 | 7.2 |
| language version | 12.4 | 10.0 |
| nullable | 10.2 | 8.1 |
| overflow checking | 10.5 | 10.2 |

The last three are checked in full. The next body edit in the same worktree takes 1.3 s instead of 8.3. The project has interceptors, and the old worker did not speed up such edits.

## How it is decided what to repeat

- The declarations of changed files are compared with the old ones. Files that mention a changed name and derived types are repeated, and so on until the set stops growing.
- A tree is valid under another set of preprocessor symbols if its `#if` and `[Conditional]` do not ask about the differences. Otherwise the file is parsed again, and if the result is the same the internal nodes stay shared.
- Diagnostics are stored before filtering, so `NoWarn` and warning levels require no work.
- Two versions of a dependency are compared: files that name the differences are repeated.
- An interceptor is tied to the text of another file, so the file with it and the file with the call are always both repeated.
- If the differences affect more than half of the files, global usings, assembly attributes or a type known to the compiler, the project is checked in full. Trees and metadata still stay shared.

## What cannot be shared

- The language version is stored in every tree and is visible to binding and analyzers. The internal nodes are shared; the tree wrappers and symbols are not.
- Nullable and overflow checking change the binding of every body. A body is bound only on symbols of its own compilation, and the root has other options, so symbols are declared again. The target "declarations are shared" is not met here: it needs two owners of one symbol, which is no longer a small patch.
- Another framework changes the base library, and with it `object`, `string` and every type that refers to them.
- A preprocessor symbol on which a type needed by everyone depends affects almost the whole project: 766 of 1171 files in the C# compiler, 1032 of 1055 in the Roslyn core.
- Wrappers are not fit for emitting an assembly. If the surface of a project has changed, a temporary compilation makes the reference assembly, and nobody keeps it after the emit.

## Why an overlay

Three ways were considered. The estimates of the second and third come from reading the code; they have no prototype.

| Way | Memory | Patch | Risk |
|---|---|---|---|
| Wrappers over the symbols of the root | own memory only for differences | 24 files, 260 new lines, 186 of them in a separate file | checks that recognise a symbol by its class; the comparison looks for them |
| The root as an assembly with private members | similar, plus metadata symbols | smaller | source locations, partial, nullable analysis and error texts are lost |
| Content-addressed state under a thin shell | the best, for nullable too | rewrite source symbols | very high, all over again for every new SDK |

The first prototype was good enough, and a second was not needed.

## How it was verified

Random edits were compared with a clean check: diagnostics and the reference assembly. Before the move into the worker, 36,500 edits of the small project `reuse/probe`, made of dangerous constructs, and 1185 edits of four real projects on SDK 10.0.404 and 11.0.100 gave no mismatches. Earlier the comparison had found bugs, which are fixed. After the move, 600 edits of `reuse/probe` and 60 for each difference in options were repeated without mismatches. A changed dependency version was checked on Polly, Newtonsoft.Json and `reuse/probe` with a modified `System.Console`. Roslyn's own tests passed with the patch on 10.0.404: 13,885 symbol tests and 1132 tests of records, partial and required members. They were not run on 11.0.100. The edits are artificial, so a comparison on commit history is still needed.

A root does not keep a dead worktree alive, and it is released itself after the last worktree dies. To repeat: `dotnet run --file reuse/build.cs`, then `dotnet run --file reuse/fuzz.cs`.

A shared tree carries the preprocessor symbols of the root. Only those differ that the file does not ask about, but an analyzer can read them through `tree.Options`. Therefore generators and suppressors in the worker get trees with the options of their own worktree. The internal nodes of such trees are shared.
