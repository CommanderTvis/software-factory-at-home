<!-- Built by `mise run profile:areas:doc`. Edit profiling/areas-doc/*.md or profiling/areas-doc.cs, not this file. -->
# What fills the compiler's memory over time

This study records the memory of one compiler process from start to end and splits it into areas: the stock C# compiler, the stock compiler in a second worktree, and the worker of Software Factory at Home. Everything was measured on Linux. Nothing was measured on a Mac.

In scenario names `sfah` stands for Software Factory at Home, `stock` for the compiler of the SDK, `root` for the first worktree and `worktree` for the second one, which differs from the first by one edit. The command `sfah check` writes no DLL and runs no analyzers, only the suppressors, so its fair pair is `stock-*-noemit`. The fair pair of `sfah-build-*`, which writes a DLL, is `stock-root` and `stock-worktree`.

## C# compiler (`Microsoft.CodeAnalysis.CSharp`), edit in one method body

1173 source files, 5 runs per scenario, 1 run for `stock-worktree-own-noemit`. Edit in the second worktree: `Binder/Semantics/OverloadResolution/OverloadResolutionResult.cs: _ = this.ResultsBuilder.Count;`.

| Scenario | Time, s | Peak, MB | Held when idle, MB | CPU, s |
|---|---|---|---|---|
| `stock-root` | 20.0 (18.5–21.2) | 1266 | 1233 | 62 |
| `stock-worktree` | 24.9 (24.1–28.8) | 1613 | 1426 | 82 |
| `stock-root-noemit` | 14.7 (14.4–17.0) | 703 | 734 | 49 |
| `stock-worktree-noemit` | 18.8 (18.4–21.2) | 1148 | 1099 | 66 |
| `stock-worktree-own-noemit` | 12.5 | 1400 | 1418 | 38 |
| `sfah-root` | 25.1 (23.1–26.0) | 808 | 806 | 78 |
| `sfah-worktree` | 0.83 (0.81–0.91) | 850 | 837 | 1 |
| `sfah-build-root` | 31.0 (26.9–34.2) | 914 | 935 | 92 |
| `sfah-build-worktree` | 16.3 (12.3–20.0) | 1315 | 1336 | 47 |

Memory at the highest moment, MB. In brackets: what was there before the scenario and is not its own.

| Scenario | runtime | text | trees | metadata | symbols | bodies | emit | other | garbage |
|---|---|---|---|---|---|---|---|---|---|
| `stock-root` | 188 (91) | 142 | 114 | 20 (1) | 85 | 29 | 47 | 31 (4) | 736 (3) |
| `stock-worktree` | 237 (210) | 142 (13) | 114 | 22 (8) | 85 | 29 | 46 | 30 (17) | 725 (725) |
| `stock-root-noemit` | 147 (79) | 13 | 0 | 8 (1) | 0 | 0 | 0 | 16 (4) | 524 (1) |
| `stock-worktree-noemit` | 180 (173) | 142 (13) | 33 | 20 (8) | 53 | 0 | 0 | 25 (16) | 715 (512) |
| `stock-worktree-own-noemit` | 245 (167) | 156 (14) | 47 | 27 (8) | 103 | 0 | 11 | 46 (16) | 765 (551) |
| `sfah-root` | 157 | 142 | 0 | 7 | 0 | 0 | 0 | 19 | 463 |
| `sfah-worktree` | 185 (172) | 141 (141) | 47 (47) | 19 (19) | 59 (58) | 0 | 0 | 44 (42) | 342 (327) |
| `sfah-build-root` | 170 | 143 | 114 | 19 | 86 | 29 | 43 | 34 | 283 |
| `sfah-build-worktree` | 201 (182) | 143 (143) | 114 | 19 (7) | 86 | 29 | 42 | 36 (19) | 617 (546) |

## MudBlazor, edit in one method body

688 source files, 1 run per scenario. Edit in the second worktree: `Utilities/CssBuilder.cs: _ = string.Empty.Length;`.

| Scenario | Time, s | Peak, MB | Held when idle, MB | CPU, s |
|---|---|---|---|---|
| `stock-root` | 32.6 | 1005 | 927 | 102 |
| `stock-worktree` | 23.4 | 1618 | 1102 | 76 |
| `stock-root-noemit` | 11.5 | 642 | 676 | 26 |
| `stock-worktree-noemit` | 15.6 | 804 | 840 | 40 |
| `stock-worktree-own-noemit` | 10.7 | 1229 | 1366 | 23 |
| `sfah-root` | 16.6 | 785 | 783 | 36 |
| `sfah-worktree` | 3.5 | 820 | 825 | 6 |
| `sfah-build-root` | 44.0 | 1062 | 1068 | 128 |
| `sfah-build-worktree` | 22.8 | 1117 | 1367 | 58 |

Memory at the highest moment, MB. In brackets: what was there before the scenario and is not its own.

| Scenario | runtime | text | trees | metadata | symbols | bodies | emit | other | garbage |
|---|---|---|---|---|---|---|---|---|---|
| `stock-root` | 236 (91) | 104 | 80 | 14 (1) | 72 | 162 | 17 | 45 (4) | 274 (3) |
| `stock-worktree` | 315 (273) | 104 (10) | 80 | 14 (6) | 62 | 127 | 17 | 47 (28) | 853 (673) |
| `stock-root-noemit` | 193 (79) | 104 | 49 | 13 (1) | 53 | 1 | 11 | 36 (4) | 183 (1) |
| `stock-worktree-noemit` | 254 (223) | 103 (10) | 49 | 13 (6) | 22 | 0 | 0 | 31 (27) | 332 (332) |
| `stock-worktree-own-noemit` | 321 (208) | 20 (10) | 0 | 13 (6) | 0 | 0 | 0 | 53 (27) | 821 (422) |
| `sfah-root` | 184 | 106 | 51 | 13 | 66 | 1 | 14 | 85 | 265 |
| `sfah-worktree` | 205 (196) | 145 (107) | 51 (51) | 25 (25) | 58 (42) | 2 (1) | 0 | 94 (89) | 241 (241) |
| `sfah-build-root` | 218 | 104 | 74 | 14 | 55 | 17 | 17 | 43 | 520 |
| `sfah-build-worktree` | 258 (236) | 106 (55) | 74 | 14 (6) | 54 | 16 | 40 | 41 (30) | 514 (514) |

## Why the areas differ

Each number in this section is the largest size of one area during a scenario. Areas reach it at different moments, so they do not add up to the peak. The first number is from the C# compiler, the second in brackets from MudBlazor.

`runtime` is the code and data of the process outside the GC heap: 157 MB (184) in our worker against 147 MB (193) in stock. The sizes are close. Our Roslyn has no precompiled code, so the JIT compiles it in every new worker and keeps the result; how much of the area this takes was not measured.

`text` holds file contents and green trees and is the same in one compilation: 142 MB (106) in ours, 142 MB (104) in stock. Ours keeps it after the check, so the second worktree adds only what differs. In MudBlazor `sfah-worktree` still reaches 145 MB.

`trees`, `metadata` and `symbols` stay in our worker after the first check: 47, 19 and 59 MB during the second one, almost all of it from the first worktree. Stock releases trees and symbols when a compilation ends and builds them again: 47 and 103 MB.

`bodies` is bound method bodies and semantic models. In a build of the C# compiler stock reaches 267 MB and ours 31 MB, because our patches release them earlier. MudBlazor gains almost nothing from this: 167 MB against 153 MB. A check needs little in either compiler, because it runs no analyzers.

`emit` is IL, tables and PDB on their way to disk: 71 MB (17) in stock and 59 MB (17) in ours. A check writes only a reference assembly.

`garbage` is dead objects and free space the GC has not returned. It is the largest area almost everywhere: 1060 MB (969) in the second stock compilation, 740 MB (753) in our second build, 347 MB (301) in our second check. The stock server uses server GC, which prefers speed to memory; our worker uses workstation GC. The snapshots confirm the size: they count all objects of the heap, dead ones included.

## Where ours is worse

The first check is slower and larger than the same work in stock: 25.1 s and 808 MB against 14.7 s and 703 MB for the C# compiler, 16.6 s and 785 MB against 11.5 s and 642 MB for MudBlazor. With one worktree and no second check nothing is won back.

The first build is slower too: 31.0 s against 20.0 s, and 44.0 s against 32.6 s. In MudBlazor it also needs more memory, 1062 MB against 1005 MB, and the second build is no faster than in stock: 22.8 s against 23.4 s.

An idle worker keeps 837 MB (825) after the second check. Much of it is garbage: the worker collects it only when the daemon is over its memory budget.

## How far a repeated run may differ

Between runs of one scenario the time differs by 16 % (at most 47 %) of the median, the peak by 6 % (at most 23 %). These are the middle and the largest spread over all scenarios with more than one run. Series with one run have no spread of their own, so a difference below the largest one here is not a contradiction. The peak depends on when the GC happens to run.

Another machine gives other times. The number of cores and the amount of memory change the settings of the GC and with them `garbage`. The live areas depend on the sources and should repeat within a few percent; this is reasoned, not measured on a second machine.

A MacBook has cores of two kinds and shares its memory with other programs. macOS may put background work on the slow cores, compresses memory and counts it differently, so neither the times nor the totals here carry over to it. That the live areas are close there is reasoned too.

## Error of the split

The total is measured. The live areas come from snapshots of other runs and `garbage` is the rest, so an error in one area moves into `garbage`. `garbage` found this way differs from the garbage in the snapshots by 22 MB in the middle scenario, and by 527 MB at the worst moment. This includes the real difference between runs. Where the snapshots gave more live memory than was measured, the live areas are reduced to fit and `garbage` is zero; the largest such excess is 13 MB, listed in `.error.tsv` as `over_mb`.

A stopped thread may hold objects in registers that the snapshot does not see, so `bodies` can be a little low during that phase.

An independent check: a stock compiler with phase marks collects all garbage at the end of every phase and reports what is alive. The two methods agree while bodies are bound and differ at the start of `emit`, where the snapshots find more. The cause is not known yet, so live memory in `emit` may be too high and `garbage` too low.

| Series | Start of phase | Live after a full GC, MB | Live in snapshots, MB |
|---|---|---|---|
| mudblazor-body | refs | 68 | 58 |
| mudblazor-body | generators | 69 | 70 |
| mudblazor-body | declare | 121 | 148 |
| mudblazor-body | bodies | 199 | 200 |
| mudblazor-body | analyze | 399 | 379 |
| mudblazor-body | emit | 312 | 420 |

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
