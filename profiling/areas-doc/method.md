## Why the areas differ

Each number in this section is the largest size of one area during a scenario. Areas reach it at different moments, so they do not add up to the peak. The first number is from the C# compiler, the second in brackets from MudBlazor.

`runtime` is the code and data of the process outside the GC heap: {max sfah-root runtime} MB ({mudblazor max sfah-root runtime}) in our worker against {max stock-root-noemit runtime} MB ({mudblazor max stock-root-noemit runtime}) in stock. The sizes are close. Our Roslyn has no precompiled code, so the JIT compiles it in every new worker and keeps the result; how much of the area this takes was not measured.

`text` holds file contents and green trees and is the same in one compilation: {max sfah-root text} MB ({mudblazor max sfah-root text}) in ours, {max stock-root-noemit text} MB ({mudblazor max stock-root-noemit text}) in stock. Ours keeps it after the check, so the second worktree adds only what differs. In MudBlazor `sfah-worktree` still reaches {mudblazor max sfah-worktree text} MB.

`trees`, `metadata` and `symbols` stay in our worker after the first check: {max sfah-worktree trees}, {max sfah-worktree metadata} and {max sfah-worktree symbols} MB during the second one, almost all of it from the first worktree. Stock releases trees and symbols when a compilation ends and builds them again: {max stock-worktree-noemit trees} and {max stock-worktree-noemit symbols} MB.

`bodies` is bound method bodies and semantic models. In a build of the C# compiler stock reaches {max stock-root bodies} MB and ours {max sfah-build-root bodies} MB, because our patches release them earlier. MudBlazor gains almost nothing from this: {mudblazor max stock-root bodies} MB against {mudblazor max sfah-build-root bodies} MB. A check needs little in either compiler, because it runs no analyzers.

`emit` is IL, tables and PDB on their way to disk: {max stock-root emit} MB ({mudblazor max stock-root emit}) in stock and {max sfah-build-root emit} MB ({mudblazor max sfah-build-root emit}) in ours. A check writes only a reference assembly.

`garbage` is dead objects and free space the GC has not returned. It is the largest area almost everywhere: {max stock-worktree garbage} MB ({mudblazor max stock-worktree garbage}) in the second stock compilation, {max sfah-build-worktree garbage} MB ({mudblazor max sfah-build-worktree garbage}) in our second build, {max sfah-worktree garbage} MB ({mudblazor max sfah-worktree garbage}) in our second check. The stock server uses server GC, which prefers speed to memory; our worker uses workstation GC. The snapshots confirm the size: they count all objects of the heap, dead ones included.

## Where ours is worse

The C# compiler and MudBlazor were measured on different days, on different code and processors, so compare within one project. The first check with an empty cache: {summary sfah-root seconds} s and {summary sfah-root peak_mb} MB against {summary stock-root-noemit seconds} s and {summary stock-root-noemit peak_mb} MB in stock for the C# compiler, {mudblazor summary sfah-root seconds} s and {mudblazor summary sfah-root peak_mb} MB against {mudblazor summary stock-root-noemit seconds} s and {mudblazor summary stock-root-noemit peak_mb} MB for MudBlazor. With one worktree and no second check, only the time of the C# compiler is won back.

The first build: {summary sfah-build-root seconds} s against {summary stock-root seconds} s for the C# compiler, and slower for MudBlazor, {mudblazor summary sfah-build-root seconds} s against {mudblazor summary stock-root seconds} s. In MudBlazor it also needs more memory, {mudblazor summary sfah-build-root peak_mb} MB against {mudblazor summary stock-root peak_mb} MB, and the second build is no faster than in stock: {mudblazor summary sfah-build-worktree seconds} s against {mudblazor summary stock-worktree seconds} s.

An idle worker keeps {summary sfah-worktree retained_mb} MB ({mudblazor summary sfah-worktree retained_mb}) after the second check. Much of it is garbage: the worker collects it only when the daemon is over its memory budget.

## How far a repeated run may differ

Between runs of one scenario the time differs by {spread seconds} of the median, the peak by {spread peak_mb}. These are the middle and the largest spread over all scenarios with more than one run. Series with one run have no spread of their own, so a difference below the largest one here is not a contradiction. The peak depends on when the GC happens to run.

Another machine gives other times. The number of cores and the amount of memory change the settings of the GC and with them `garbage`. The live areas depend on the sources and should repeat within a few percent; this is reasoned, not measured on a second machine.

A MacBook has cores of two kinds and shares its memory with other programs. macOS may put background work on the slow cores, compresses memory and counts it differently, so neither the times nor the totals here carry over to it. That the live areas are close there is reasoned too.

## Error of the split

The total is measured. The live areas come from snapshots of other runs and `garbage` is the rest, so an error in one area moves into `garbage`. `garbage` found this way differs from the garbage in the snapshots by {error garbage_median_diff median} MB in the middle scenario, and by {error garbage_max_diff max} MB at the worst moment. This includes the real difference between runs. Where the snapshots gave more live memory than was measured, the live areas are reduced to fit and `garbage` is zero; the largest such excess is {error over_mb max} MB, listed in `.error.tsv` as `over_mb`.

A stopped thread may hold objects in registers that the snapshot does not see, so `bodies` can be a little low during that phase.

An independent check: a stock compiler with phase marks collects all garbage at the end of every phase and reports what is alive. The two methods agree while bodies are bound and differ at the start of `emit`, where the snapshots find more. The cause is not known yet, so live memory in `emit` may be too high and `garbage` too low.

{live}

## Method

Memory is RssAnon + RssFile + RssShmem of the compiler process, read every 10 ms. The client, the daemon and MSBuild are not included. In the `-own` scenarios a second stock process, started from zero, compiles while the first one is idle; both are added and file pages they have in common are counted once. No cgroup limit is set, because it would change the settings of the GC.

| Scenario | What runs |
|---|---|
| `stock-root`, `stock-worktree` | the compiler server of the SDK, warmed by a one-file project, compiles the first worktree and then the second |
| `stock-worktree-own` | a second server, started by `csc` itself, compiles the second worktree while the first server is alive and idle |
| `stock-root-noemit`, `stock-worktree-noemit` | the same SDK assemblies in one process: generators, declarations, bodies, documentation and a reference assembly, server GC |
| `stock-worktree-own-noemit` | the same check of the second worktree in a new process, while the first one is alive and idle |
| `sfah-root`, `sfah-worktree` | `sfah check` of the first worktree with a cold worker, then of the second in the same worker |
| `sfah-build-root`, `sfah-build-worktree` | the project compiled to a DLL in place of `csc`, cold worker first |

The MSBuild plan of `sfah check` and the results of projects the subject depends on are cached beforehand, because the stock scenarios do not include MSBuild or other projects either. Its own result is removed before every run. In the second worktree our worker compiles analyzer projects of the same solution again before the subject; this is part of `sfah-worktree`.

Phase starts are observed from outside. Entries into stock methods are counted with uprobes on the SDK files, and with hardware breakpoints when the JIT has compiled a method again. Worker methods are seen in the perf map when they are called for the first time, and with hardware breakpoints after that.

Separate runs stop the process and write a dump at the start of every phase and at more moments in between. Every reachable object gets an area by its type; strings, arrays and collections get the area of the nearest dominator that has one. Metadata of references lives outside the GC heap and is added to `metadata`. A snapshot is carried over to the undisturbed run by its phase and the share of the phase that had passed. Between snapshots the composition changes linearly. The process is stopped while a dump is written and read; a dump taken during a garbage collection is taken again 30 ms later.

`shared_mb` is what was there before the scenario. For live objects of `sfah-worktree` it is what the first worktree and the caches of the worker reach. For the rest it is the level at the start of the scenario, or the memory of the first process in the `-own` scenarios.

The worker refuses to reuse a project if any of its sources contains the text `<include`, even in an ordinary comment. The C# compiler has two such comments. They are changed for every scenario, stock included.

## Data and reproduction

Tables are in `results/areas`. `<subject>-<edit>.tsv` is the course of memory, `.summary.tsv` the medians, `.runs.tsv` every run, `.shots.tsv` the snapshots, `.error.tsv` the errors, `.live.tsv` the independent check. `.run.json` records the command, code, machine and sources.

`mise run profile:areas` measures everything again from a clean clone. `mise run profile:areas -- --subject roslyn --edit body` measures one series. It needs Linux with `perf_event_open`, superuser rights, 16 GB of memory and about 30 GB of disk. `mise run profile:areas:doc` rebuilds this document from the tables, and `-- --check` fails when they do not match.
