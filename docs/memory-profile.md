# Memory of one Roslyn compilation

The peak of a large project can be lowered from 1303 to 605 MB without losing time. Almost all of the difference comes from the first patch and the garbage collector settings. A project with analyzers and a solution of small projects gain nothing from the patches.

Measured on Linux x64, 4 cores, 16 GB, SDK 11.0.100, with Roslyn built from source and processed by crossgen2. Nothing was measured on macOS or in sfah itself. The peak comes from the cgroup; the spread is in brackets next to the median.

<img src="memory-profile.svg" width="560" alt="Memory by phase">

The chart shows `Microsoft.CodeAnalysis.CSharp` without analyzers, with a PDB and a reference assembly. On the left are parsing (0.9 s), generators (0.6 s) and declarations (1.4 s). Live objects were measured in a separate run.

## What the peak consists of

At the end of the method bodies 771 MB are live: red nodes 139, bound trees 116, green nodes 86, semantic models 76, source symbols 68, texts 53, binders 44. `CachingSemanticModelProvider` holds 326 MB of that. csc attaches it together with any analyzer, but here only suppressors from the SDK were running, and they do not need bodies. After this point at least 333 of 769 MB are never read (accounted by page, so this is a lower bound).

The rest up to the peak is not live objects. The collector keeps garbage and empty space: right after a full collection 903 MB are occupied with 771 live. Another 45–85 MB is ordinary memory outside the heap, about 60 MB JIT code and as much again mapped files. Duplicate strings (4 MB) and half-empty dictionaries (1 MB) weigh almost nothing. A compilation allocates 2 GB, of which 38% are live at the end of the bodies.

In MudBlazor with analyzers the live peak is 392 MB, but 7.1 GB are allocated, 5.8 GB of them in analyzers. There the peak is made by the pace of allocation, not by unneeded references.

## What lowers the peak

| | What to change | Roslyn peak, MB | Time, s | Size, risk |
|---|---|---|---|---|
| | stock, server GC | 1250 (1230–1443) | 26.5 | |
| 1 | `01`: do not keep bodies for suppressors | 832 (806–842) | 26.6 | small, low |
| 2 | `02`: do not rewrite the tree after nullable | 848 (821–881) with 01 | 23.7 | medium |
| 3 | `03`: release symbols of locals after IL | 792 (751–820) with 01 and 02 | 22.8 | small, low |
| 4 | `05`: file text at one byte per character | 826 (814–835) with 01 and 02 | 22.7 | medium, low |
| 5 | `04`: release bodies as IL is written | 836 (813–849) with 01 and 02 | 22.2 | small, medium |

The contribution of 02, 04 and 05 to the peak is at the edge of the spread. Patch 02 lowers CPU use by about 10%. The outcome of a repeated series, three runs each:

| Project | Stock | Patches 01–06 | Patches and small generation 0 |
|---|---|---|---|
| Roslyn | 1303 MB (1192–1410), 26.3 s | 771 (765–783), 24.7 s | 605 (593–647), 24.2 s |
| MudBlazor | 918 (908–942), 45.2 s | 891 (878–913), 49.6 s | 809 (788–846), 55.4 s |
| OrchardCore, 192 projects, one server | 1117 (1053–1307), 120 s | 1014 (977–1086), 121 s | 1006 (953–1103), 137 s |

Alternating the variants showed that on MudBlazor the difference between the patches and stock is within the spread in both memory and time (908 and 892 MB), and that on OrchardCore there is none (1013 and 1047 MB). "Small generation 0" is the ordinary GC without a background thread and with `GCgen0size` of 16 MB. On MudBlazor it saves about 100 MB but slows projects with analyzers down by 12–26%. It should be enabled only without analyzers.

DLLs, PDBs, reference assemblies, XML and diagnostics matched stock byte for byte in all runs. In three OrchardCore projects only diagnostics were compared: their generator gives classes random names, and stock does not match itself. Roslyn's own tests were not run on the patches.

## What did not help

`06` (release bodies as analysis proceeds) and `08` (bind again for analyzers) did not lower the peak on MudBlazor, nor did `07` (references through file mapping). `GCConserveMemory` 5 and one or two heaps instead of four stayed within the spread; `GCHeapAffinitizeMask` was not tested on its own. Without DATAS the peak grew to 1627 MB. One core lowers the stock peak by 15% and slows it down by 16%; with the patches one core gives 622 MB in 28 s. The order of methods was not changed: after 01 a body lives only until its IL is generated.

## What the daemon should keep

After a compilation 30 MB are live, after all of OrchardCore 40 MB: common string and token tables, analyzer caches. The rest held from the OS is empty memory. After OrchardCore the tool's process occupied 1023 MB, after `GC.Collect(Aggressive)` 561, and after `malloc_trim(0)` 183 (one run). After 45 seconds of idling the stock server still holds 646–791 MB.

A warm process by itself gives no noticeable speed-up: three compilations of Roslyn in a row took 28, 33 and 25 s. Only stored results of phases will help:

| Keep | MB | Which phase it saves |
|---|---|---|
| green trees and texts (with patch 05) | 116 | parsing, 0.9 s |
| IL and sequence points per method, diagnostics | 27 | method bodies, 15–20 s |
| source and reference symbols | 64–80 | declarations, 1.4 s |

The gain is estimated from the time of the phase; reuse was not measured. Garbage is: bound trees, nullable snapshots, semantic models, binders, red nodes, substituted symbols, write buffers.

## Where to start

Take patch 01: five lines and a third of the peak. It concerns `sfah check` too, because the worker attaches the driver for suppressors alone in the same way; the effect in the worker has to be measured. There is one risk: a suppressor that needs a semantic model will bind the body again. Then add `malloc_trim` to the worker's `Trim` on Linux, and after that 03 and 02. Patches 04 and 05 give the last few per cent, 06–08 are not needed.

To repeat: `mise run profile:memory` (Linux with cgroup v1, root, more than an hour). The data is in `profiling/results/`.
