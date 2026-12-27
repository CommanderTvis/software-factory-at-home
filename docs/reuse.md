# What a worktree takes from the root compilation

A root is a checked compilation of a project. A worktree is described as the root plus differences, always relative to the root and not to another worktree. It declares and binds the changed files itself. All other types are thin wrappers over the symbols of the root, the same Roslyn mechanism that substitutes another version of an assembly. A wrapper is created only when its type is accessed.

This is how the worker checks: the library is in `worker/src/Reuse/`, the choice of the root in `worker/src/Roots.cs`, and the order of a check is described in `docs/architecture.md`. `reuse/` still holds the meter and the comparison, which build the same library.

The tables show the memory of its own that the second compilation needs and the share of objects taken from the root. Measured with a heap snapshot: own is what is reachable only from the second compilation. "Before" is a second compilation built the ordinary way on shared trees and metadata: this is how the worker used to keep a worktree. Now the second compilation lives only during the check. The share includes metadata and syntax, so the megabytes matter more. The data is in `reuse/numbers/`.

<!-- begin main -->
| What changed | Target | Newtonsoft.Json, before | after | C# compiler, before | after |
|---|---|---|---|---|---|
| Edit of a method body | ≥99% | 6.1 MB, 83.5% | 0.3 MB, 99.1% | 68.1 MB, 76.2% | 8.1 MB, 97.2% |
| Edit of one type's API | ≥95% | 6.1 MB, 83.5% | 1.3 MB, 96.5% | 68.2 MB, 76.2% | 8.1 MB, 97.2% |
| `NoWarn`, warning levels | everything | 9.8 MB, 73.7% | 0.0 MB, 100.0% | 118.0 MB, 58.8% | 0.0 MB, 100.0% |
| Optimize, debug, output file | everything | 9.8 MB, 73.7% | 0.0 MB, 100.0% | 118.0 MB, 58.8% | 0.0 MB, 100.0% |
| A preprocessor symbol nobody asks about | everything | 22.4 MB, 39.9% | 0.0 MB, 100.0% | 207.8 MB, 27.5% | 0.0 MB, 100.0% |
| A preprocessor symbol that is asked about | except files with `#if` and dependents | 22.5 MB, 39.6% | 4.3 MB, 89.6% | 210.6 MB, 27.0% | 123.5 MB, 51.2% |
| Another version of one dependency | everything except it and its dependents | 9.9 MB, 73.5% | 0.4 MB, 98.9% | 127.0 MB, 55.7% | 3.3 MB, 98.8% |
| Language version | part of the syntax, metadata | 22.5 MB, 39.5% | 9.1 MB, 75.3% | 210.4 MB, 26.8% | 110.5 MB, 60.4% |
| Nullable | trees, metadata, declarations | 9.8 MB, 73.7% | 5.4 MB, 85.4% | 117.4 MB, 58.9% | 59.8 MB, 78.5% |
| Overflow checking | trees, metadata, declarations | 9.8 MB, 73.7% | 5.4 MB, 85.4% | 118.1 MB, 58.8% | 60.4 MB, 78.4% |
| `unsafe` | trees, metadata, declarations | 9.8 MB, 73.7% | 0.1 MB, 99.6% | 118.0 MB, 58.8% | 2.5 MB, 99.1% |
| Another target framework | syntax without `#if`, packages | 32.8 MB, 16.5% | 19.3 MB, 49.9% | 244.2 MB, 18.9% | 143.5 MB, 50.9% |
<!-- end main -->

For the other two projects:

<!-- begin other -->
| What changed | Target | Polly.Core, before | after | Roslyn core, before | after |
|---|---|---|---|---|---|
| Edit of a method body | ≥99% | 2.4 MB, 83.0% | 0.2 MB, 98.6% | 38.5 MB, 72.1% | 0.9 MB, 99.3% |
| Edit of one type's API | ≥95% | 2.4 MB, 82.9% | 0.2 MB, 98.5% | 38.6 MB, 72.0% | 2.9 MB, 97.9% |
| `NoWarn`, warning levels | everything | 3.5 MB, 75.2% | 0.0 MB, 100.0% | 59.9 MB, 56.6% | 0.0 MB, 100.0% |
| Optimize, debug, output file | everything | 3.5 MB, 75.3% | 0.0 MB, 100.0% | 60.0 MB, 56.5% | 0.0 MB, 100.0% |
| A preprocessor symbol nobody asks about | everything | 5.9 MB, 58.0% | 0.0 MB, 100.0% | 98.0 MB, 29.1% | 0.0 MB, 100.0% |
| A preprocessor symbol that is asked about | except files with `#if` and dependents | 5.9 MB, 57.7% | 0.6 MB, 95.9% | 98.5 MB, 28.9% | 63.6 MB, 53.0% |
| Another version of one dependency | everything except it and its dependents | 3.5 MB, 74.8% | 0.4 MB, 97.5% | 60.1 MB, 56.5% | 1.9 MB, 98.6% |
| Language version | part of the syntax, metadata | 5.9 MB, 57.6% | 3.2 MB, 76.9% | 98.1 MB, 29.0% | 56.6 MB, 58.1% |
| Nullable | trees, metadata, declarations | 3.4 MB, 75.5% | 2.1 MB, 85.1% | 59.6 MB, 56.7% | 34.6 MB, 74.3% |
| Overflow checking | trees, metadata, declarations | 3.5 MB, 75.3% | 2.1 MB, 84.8% | 60.1 MB, 56.5% | 35.0 MB, 74.0% |
| `unsafe` | trees, metadata, declarations | 3.5 MB, 75.3% | 0.1 MB, 99.2% | 60.0 MB, 56.5% | 2.6 MB, 98.1% |
| Another target framework | syntax without `#if`, packages | 12.2 MB, 14.2% | 9.4 MB, 32.3% | 112.7 MB, 18.7% | 71.2 MB, 47.3% |
<!-- end other -->

<!-- begin sizes -->
| Project | Files | Root, MB | Files repeated after an API edit | after a preprocessor symbol that is asked about |
|---|---|---|---|---|
| Newtonsoft.Json | 235 | 38 | 20 | 31 |
| C# compiler | 1173 | 290 | 39 | 1173 |
| Roslyn core | 1058 | 140 | 18 | 1058 |
| Polly.Core | 177 | 14 | 1 | 7 |
<!-- end sizes -->

<!-- begin origin -->
Measured with `mise run reuse:measure` on 2026-12-27: Intel(R) Xeon(R) Processor @ 2.30GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64. SDK 11.0.100. Sources: [Newtonsoft.Json](https://github.com/JamesNK/Newtonsoft.Json/tree/0a2e291c0d9c0c7675d445703e51750363a549ef), [Polly](https://github.com/App-vNext/Polly/tree/5f9462dc28e42c8ecacde41b208fdd0ed17b34ec) and the two compiler projects of [dotnet](https://github.com/dotnet/dotnet/tree/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f). The dependency that changes is `System.Console` with one method renamed.
<!-- end origin -->

The targets are not always met. Dependent files are found by member name, so a new overload of a method with a common name repeats many files. The sizes are those of the live objects reachable only from the second compilation, so on a small project a fraction of a megabyte is already a few per cent.

## What came out in the worker

The numbers in this section, and the counts of edits and tests under "How it was verified", were measured once by hand on 25 December 2026 on Linux x64 with 4 cores; their data is not in the repository.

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
- A preprocessor symbol on which a type needed by everyone depends affects most of the project; the table of sizes above counts the repeated files.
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
