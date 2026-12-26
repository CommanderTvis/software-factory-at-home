# Incremental NativeAOT compiler

Built by `mise run ilc:report` from `ilc/results/`, do not edit. Numbers are medians.

NativeAOT turns a .NET program into one native file. The compiler that does it, ILC, looks at the whole program: the application, its packages and the framework. It keeps nothing between runs, so a one-line edit costs as much as the first build. This page shows where that time goes and how much of it is repeated work.

## The answer

The premise is true. After an edit of one method body ILC needs 15 s for a small ASP.NET Core program and 56 s for SourceGit, the same as a clean build, and 99.99% of the methods it compiles for the first one come out byte for byte the same.

Keeping compiled methods alone does not help enough. Compiling the unchanged methods takes 3.7 s of those 15 s; without it ILC would still be only 1.3 times faster. The rest is reading the program, walking the graph of what needs what, and writing the object file. An incremental compiler has to skip those too, so it has to keep the whole analysis, not a cache of methods.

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

## Who gains

Agents mostly need errors, and nearly all of them come without an AOT build. In a test program with typical mistakes, `dotnet build` with `IsAotCompatible` reported `CA1416`, `IL2026`, `IL2050`, `IL2057`, `IL3050`. Only the AOT publish reported `IL2104`, `IL3053`, `IL3054`, `undefined reference`. Those are warnings inside packages, generics that nest without end and native functions that are missing at link time. They depend on the packages and native libraries used, so they rarely change with an edit.

An AOT build repeats often enough to matter in three kinds of work: fixing behaviour that differs only in the native program, tuning its size or speed, and running tests against the native file. For everything else `dotnet build` with the analyzers answers sooner.

## What upstream does

- [dotnet/runtime#132977](https://github.com/dotnet/runtime/issues/132977) asks for incremental NativeAOT. It is open, without an assignee, in the milestone Future. The maintainers call a proper solution a rearchitecture over several years that they do not plan to fund, and point to the JIT for the daily edit loop.
- [dotnet/runtime#132962](https://github.com/dotnet/runtime/pull/132962) is a community prototype that keeps the compiler in memory. It was closed without merging. It handles unoptimised Windows builds and edits of constants of the same size.

## How to repeat

`mise run ilc:measure` repeats every measurement (Linux x64, clang and lld), `mise run ilc:report -- --check` checks this page against the data. The timers in ILC are a patch, [ilc/patches](../ilc/patches). How the compiler is built is in [ilc/README.md](../ilc/README.md).
