# Incremental NativeAOT compiler

Built by `mise run ilc:report` from `ilc/results/`, do not edit. Numbers are medians.

NativeAOT turns a .NET program into one native file. The compiler that does it, ILC, looks at the whole program: the application, its packages and the framework. It keeps nothing between runs, so a one-line edit costs as much as the first build. This page shows where that time goes and how much of it is repeated work.

## The answer

The premise is true. After an edit of one method body ILC needs 15 s for a small ASP.NET Core program and 56 s for SourceGit, the same as a clean build, and 99.99% of the methods it compiles for the first one come out byte for byte the same.

Keeping compiled methods alone does not help enough. Compiling the unchanged methods takes 3.7 s of those 15 s; without it ILC would still be only 1.3 times faster. The rest is reading the program, walking the graph of what needs what, and writing the object file. An incremental compiler has to skip those too, so it has to keep the whole analysis, not a cache of methods.

The prototype does that: it stays in memory after the first build. For an edit inside a method body ILC takes 2.3 s instead of 16 s on the web program, 7.0 times faster, and 12 s instead of 59 s on SourceGit, 4.8 times faster. The object file is the same to the byte as a clean build by the shipped ILC. An edit that adds a method, a type or a call to something the program did not use yet gets a clean build, as slow as before.

## Where the time goes

Publish after an edit of one method body, 4 cores.

| Program | Runs | Whole publish | C# compiler | ILC | Scan | Graph | Method code | Object file | Link | ILC memory |
|---|---|---|---|---|---|---|---|---|---|---|
| Empty console | 5 | 3.9 s (3.9–4.3) | 1.2 s | 1.4 s | 0.73 s | 0.08 s | 0.42 s | 0.19 s | 0.35 s | 162 MB |
| ASP.NET Core minimal API | 5 | 22 s (21–22) | 2.9 s | 15 s | 5.9 s | 2.6 s | 3.7 s | 2.9 s | 1.9 s | 899 MB |
| SourceGit, a desktop Git client | 3 | 92 s (92–96) | 29 s | 56 s | 18 s | 8.7 s | 14 s | 15 s | 6.0 s | 2.3 GB |

Scan finds which code the program can reach. Graph works out what goes into the file, on one core. Method code is the JIT, the only part that uses all cores. The five parts of ILC do not add up to its time: starting and preparing data is not listed. A clean build takes the same: 4.0 s for the console, 21 s for the web program, 94 s for SourceGit.

## How much of it repeats

We compared every piece of code and data in the object file before and after the edit, by name and content.

| Program | Methods | Same code | Other data | Same data | JIT time spent on the same code |
|---|---|---|---|---|---|
| Empty console | 2,402 | 99.12% | 2,618 | 99.38% | 99.43% |
| ASP.NET Core minimal API | 27,322 | 99.99% | 74,016 | 99.99% | 99.99% |
| SourceGit, a desktop Git client | 96,839 | 99.99% | 268,761 | 99.99% | 99.99% |

## What the existing settings give

ILC and link together. A prototype has to beat the best of these, not the default.

| Setting | Empty console | ASP.NET Core minimal API | SourceGit, a desktop Git client |
|---|---|---|---|
| Default | 1.8 s | 18 s | 63 s |
| `OptimizationPreference=Size` | 1.8 s | 18 s | not measured |
| `OptimizationPreference=Speed` | 1.8 s | 18 s | not measured |
| Without optimisation | 2.1 s | 14 s | not measured |
| Without native debug data | 1.5 s | 16 s | not measured |
| Linker lld | 1.7 s | 16 s | not measured |
| Without debug data, lld | 1.5 s | 15 s | 55 s |
| Without optimisation and debug data, lld | 1.6 s | 11 s | 38 s |
| Every assembly on its own, framework ready, no debug data, lld | 2.4 s | does not link | not measured |

The best one that works for the web program is "Without optimisation and debug data, lld", 1.6 times faster than the default, and its program is not the one you ship. Compiling every assembly on its own (`IlcMultiModule`) would be the natural incremental mode, but it is not supported for programs: the web program does not link. Its first run, with the framework, took 73 s.

## The prototype

The first build runs in a process that stays in memory. After an edit it compares the old and new assembly, compiles again only the methods whose body changed and the methods that read those bodies, for example to inline them. Then it walks the graph again from recorded answers and writes the object file. If anything other than method bodies changed, or the program gained or lost code, it stops and makes a clean build.

| Program | Runs | Shipped ILC | Prototype after the edit | Faster | Prototype, first build | Shipped ILC, peak memory | Prototype, peak memory | Kept between builds |
|---|---|---|---|---|---|---|---|---|
| Empty console | 5 | 1.3 s | 1.4 s, clean build | no | 1.4 s | 159 MB | 178 MB | 178 MB |
| ASP.NET Core minimal API | 5 | 16 s | 2.3 s | 7.0× | 17 s | 945 MB | 1.4 GB | 1.3 GB |
| SourceGit, a desktop Git client | 3 | 59 s | 12 s | 4.8× | 62 s | 2.2 GB | 3.6 GB | 3.4 GB |

These are times of ILC alone. The C# compiler and the linker still run: for the web program they add 4.7 s. The edit of the console program calls a framework method that was not in the program, so it falls back. Compared with the fastest existing setting, ILC and link together take 4.1 s instead of 11 s on the web program, and the result is the optimised program you ship.

### Which edits are fast

`mise run ilc:check` edits a [test program](../ilc/lab/Program.cs), builds it with the shipped ILC and with the prototype, and compares the object files and messages. All 35 builds were the same.

Fast: small method, inlined into its caller; same method again; large method; large method calls a known method; text; two texts become one; comment moves lines; comment moves lines of a method with a removed branch; renamed local; property that switches a branch; virtual method body; generic method body; async method body; iterator body; exception filter; another exception type; lambda body.

Clean build: new lambda; static initializer, array; static initializer, text; new method; new type; new generic instantiation; new override; another allocated type; new framework call; reflection on another type; reflection with a warning; attribute.

To test the check itself we planted 3 bugs in the prototype ([ilc/planted](../ilc/planted)). It found every one: `inlined-callers` by the edit "small method, inlined into its caller"; `stale-lines` by the edit "comment moves lines of a method with a removed branch"; `stale-strings` by the edit "text".

### What blocks more

Adding code is the common edit that stays slow. ILC first scans the whole program and uses the result to decide about every other method: which virtual calls have one target, which types are ever created. New code can change any of these decisions, so the prototype would have to record which method relied on which one. Added methods and types also shift the numbers in the assembly that all recorded answers refer to. After that comes the object file: it is written whole every time and takes most of a fast build.

The prototype watches only the assembly being published. A change in a referenced project gets a clean build. It was tested on Linux x64 only.

### What a product would take

Three things are missing. Edits that add code need the records described above; this is the largest part and touches most of ILC. Referenced projects have to be watched like the main one. Each .NET release needs the patch ported and checked again, because upstream does not plan to take such a change: today it is 1,934 added lines over 39 files.

The Software Factory at Home daemon could own the process. It would start it, count its memory in the budget, stop it when memory is short, and point `IlcToolsPath` at the patched compiler. The client part inside ILC already returns the same output and exit code, so builds need no other change.

## Who gains

Agents mostly need errors, and nearly all of them come without an AOT build. In a test program with typical mistakes, `dotnet build` with `IsAotCompatible` reported `CA1416`, `IL2026`, `IL2050`, `IL2057`, `IL3050`. Only the AOT publish reported `IL2104`, `IL3053`, `IL3054`, `undefined reference`. Those are warnings inside packages, generics that nest without end and native functions that are missing at link time. They depend on the packages and native libraries used, so they rarely change with an edit.

An AOT build repeats often enough to matter in three kinds of work: fixing behaviour that differs only in the native program, tuning its size or speed, and running tests against the native file. For everything else `dotnet build` with the analyzers answers sooner.

## What upstream does

- [dotnet/runtime#132977](https://github.com/dotnet/runtime/issues/132977) asks for incremental NativeAOT. It is open, without an assignee, in the milestone Future. The maintainers call a proper solution a rearchitecture over several years that they do not plan to fund, and point to the JIT for the daily edit loop.
- [dotnet/runtime#132962](https://github.com/dotnet/runtime/pull/132962) is a community prototype that keeps the compiler in memory. It was closed without merging. It handles unoptimised Windows builds and edits of constants of the same size.

## How to repeat

`mise run ilc:measure` repeats the measurements of the shipped ILC (Linux x64, clang and lld), `mise run ilc:warm` those of the prototype, `mise run ilc:check -- --save` and `mise run ilc:check -- --planted --save` the comparison. `mise run ilc:report -- --check` checks this page against the data. The timers and the prototype are patches, [ilc/patches](../ilc/patches). How the compiler is built is in [ilc/README.md](../ilc/README.md).
