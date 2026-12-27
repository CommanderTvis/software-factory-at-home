# Memory of one Roslyn compilation

The peak of a large project can be lowered from 1211 to 651 MB (23.5 s before, 20.3 s after). Almost all of the difference comes from the first patch and the garbage collector settings. A project with analyzers and a solution of small projects gain nothing from the patches.

Measured on 2026-12-26: Linux 6.18.44-fc-v5705 X64, Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 16 GB, SDK 11.0.100, with Roslyn built from source and processed by crossgen2. Nothing was measured on macOS or in sfah itself. The peak comes from the cgroup; the median of 3 runs unless said otherwise, the smallest and the largest in brackets. MB is 1048576 bytes. Percentages, differences and phase times are calculated from the measured values.

<img src="memory-profile.svg" width="560" alt="Memory by phase">

The chart shows `Microsoft.CodeAnalysis.CSharp` without analyzers, with a PDB and a reference assembly. On the left are parsing (0.7 s), generators (0.5 s) and declarations (1.2 s). Live objects were measured in a separate run.

## What the peak consists of

At the end of the method bodies 772 MB are live: red nodes 139, bound trees 116, green nodes 87, semantic models 77, source symbols 68, texts 53, binders 44. `CachingSemanticModelProvider` holds 326 MB of that. csc attaches it together with any analyzer, but here only suppressors from the SDK were running, and they do not need bodies. After this point at least 331 of 771 MB are never read (accounted by page, so this is a lower bound).

The rest up to the peak is not live objects. The collector keeps garbage and empty space: right after a full collection 904 MB are occupied with 772 live. At the same point the process has 46 MB of ordinary memory outside the heap, 50 MB of JIT code and 71 MB of mapped files. Duplicate strings (4 MB) and the empty part of dictionaries and sets (5 MB) weigh almost nothing. A compilation allocates 2.0 GB, of which 38% are live at the end of the bodies.

In MudBlazor with analyzers 397 MB are live at the end of the bodies, but 7.0 GB are allocated, 5.5 GB of them while analyzers run. There the peak is made by the pace of allocation, not by unneeded references.

## What lowers the peak

| | What to change | Roslyn peak, MB | Time, s | Size, risk |
|---|---|---|---|---|
| | stock, server GC | 1288 (1282–1349) | 24.0 | |
| 1 | `01`: do not keep bodies for suppressors | 834 (831–836) | 24.6 | small, low |
| 2 | `02`: do not rewrite the tree after nullable | 848 (808–852) with 01 | 22.6 | medium |
| 3 | `03`: release symbols of locals after IL | 786 (771–801) with 01 and 02 | 22.9 | small, low |
| 4 | `05`: file text at one byte per character | 818 (788–828) with 01 and 02 | 24.6 | medium, low |
| 5 | `04`: release bodies as IL is written | 866 (813–884) with 01 and 02 | 25.1 | small, medium |

Of 02–05 only 03 lowered the peak by more than the spread; 02, 04 and 05 did not. Patch 02 lowers CPU use by 8%. The outcome of a repeated series, 3 runs each:

| Project | Stock | Patches 01–06 | Patches and small generation 0 |
|---|---|---|---|
| Roslyn | 1211 MB (1210–1214), 23.5 s | 774 MB (760–801), 21.3 s | 651 MB (640–653), 20.3 s |
| MudBlazor | 905 MB (888–969), 38.8 s | 894 MB (857–943), 34.3 s | 851 MB (711–889), 45.0 s |
| OrchardCore, 192 projects, one server | 1101 MB (1091–1122), 96 s | 1122 MB (1116–1123), 101 s | 1008 MB (993–1059), 120 s |

Alternating stock and patches one run at a time, MudBlazor gave 906 MB (892–935) stock and 871 MB (855–901) patched in 4 runs each, OrchardCore 1070 MB (1041–1196) and 1142 MB (1103–1148) in 3. "Small generation 0" is the ordinary GC without a background thread and with `GCgen0size` of 16 MB. On MudBlazor with patches it moves the median peak by 43 MB, inside the spread, and takes 31% longer (stock: 15%). It should be enabled only without analyzers.

DLLs, PDBs, reference assemblies, XML and diagnostics matched stock byte for byte in all runs. In three OrchardCore projects only diagnostics were compared: their generator gives classes random names, and stock does not match itself. Roslyn's own tests were not run on the patches.

## What did not help

`06` (release bodies as analysis proceeds) and `08` (bind again for analyzers) did not lower the peak on MudBlazor, nor did `07` (references through file mapping). `GCConserveMemory` 5 and one or two heaps instead of four did not lower the peak; `GCHeapAffinitizeMask` was not tested on its own. Without DATAS the peak grew to 1520 MB. One core lowers the stock peak by 17% and slows it down by 25%; with the patches one core gives 628 MB in 27 s. The order of methods was not changed: after 01 a body lives only until its IL is generated.

## What the daemon should keep

After a compilation 31 MB are live, after all of OrchardCore 41 MB: common string and token tables, analyzer caches. The rest held from the OS is empty memory. After OrchardCore the tool's process had 994 MB of anonymous memory, after `GC.Collect(Aggressive)` 553, and after `malloc_trim(0)` 170 (one run). The stock server held 815 MB right after OrchardCore and 700 MB after 45 seconds of idling (one run).

A warm process by itself gives no noticeable speed-up: three compilations of Roslyn in a row took 23, 31, 25 s. Only stored results of phases will help:

| Keep | MB | Which phase it saves |
|---|---|---|
| green trees and texts (with patch 05) | 117 | parsing, 0.7 s |
| IL and sequence points per method, diagnostics | 27 | method bodies, 14–17 s |
| source and reference symbols | 63–80 | declarations, 1.2 s |

The gain is estimated from the time of the phase; reuse was not measured. Garbage is: bound trees, nullable snapshots, semantic models, binders, red nodes, substituted symbols, write buffers.

## Where to start

Take patch 01: 9 changed lines and 35% of the peak. It concerns `sfah check` too, because the worker attaches the driver for suppressors alone in the same way; the effect in the worker has to be measured. There is one risk: a suppressor that needs a semantic model will bind the body again. Then add `malloc_trim` to the worker's `Trim` on Linux, and after that 03 and 02. Patches 04 and 05 add nothing measurable to the peak, 06–08 are not needed.

This document is built from `profiling/memory/document.md` and `profiling/results/memory`, where a passport lies next to the data of each step. To measure again (Linux with cgroup v1, root, several hours), then to rebuild the document and to check it:

```shell
mise run profile:memory
mise run profile:memory -- chart
mise run profile:memory -- check
```
