# Memory of one Roslyn compilation

The peak of a large project can be lowered from {{peak:peak:roslyn stock}} to {{peak:peak:roslyn patched, малое поколение 0}} MB ({{time:peak:roslyn stock}} s before, {{time:peak:roslyn patched, малое поколение 0}} s after). Almost all of the difference comes from the first patch and the garbage collector settings. A project with analyzers and a solution of small projects gain nothing from the patches.

Measured on {{date}}: {{system}}, {{cpu}}, {{cores}} cores, {{memory}} GB, SDK {{sdk}}, with Roslyn built from source and processed by crossgen2. Nothing was measured on macOS or in sfah itself. The peak comes from the cgroup; the median of {{runs}} runs unless said otherwise, the smallest and the largest in brackets. MB is 1048576 bytes. Percentages, differences and phase times are calculated from the measured values.

<img src="memory-profile.svg" width="560" alt="Memory by phase">

The chart shows `Microsoft.CodeAnalysis.CSharp` without analyzers, with a PDB and a reference assembly. On the left are parsing ({{parse}} s), generators ({{generators}} s) and declarations ({{declarations}} s). Live objects were measured in a separate run.

## What the peak consists of

At the end of the method bodies {{live}} MB are live: red nodes {{heap:roslyn-stock:красные узлы}}, bound trees {{heap:roslyn-stock:связанные деревья}}, green nodes {{heap:roslyn-stock:зелёные узлы}}, semantic models {{heap:roslyn-stock:анализаторы и семантические модели}}, source symbols {{heap:roslyn-stock:символы исходников}}, texts {{heap:roslyn-stock:тексты файлов}}, binders {{heap:roslyn-stock:биндеры}}. `CachingSemanticModelProvider` holds {{provider}} MB of that. csc attaches it together with any analyzer, but here only suppressors from the SDK were running, and they do not need bodies. After this point at least {{untouched}} of {{dumped}} MB are never read (accounted by page, so this is a lower bound).

The rest up to the peak is not live objects. The collector keeps garbage and empty space: right after a full collection {{occupied}} MB are occupied with {{live}} live. At the same point the process has {{outside}} MB of ordinary memory outside the heap, {{jit}} MB of JIT code and {{mapped}} MB of mapped files. Duplicate strings ({{duplicates}} MB) and the empty part of dictionaries and sets ({{empty-tables}} MB) weigh almost nothing. A compilation allocates {{allocated}} GB, of which {{survived-percent}}% are live at the end of the bodies.

In MudBlazor with analyzers {{razor-live}} MB are live at the end of the bodies, but {{razor-allocated}} GB are allocated, {{razor-analyzers}} GB of them while analyzers run. There the peak is made by the pace of allocation, not by unneeded references.

## What lowers the peak

| | What to change | Roslyn peak, MB | Time, s | Size, risk |
|---|---|---|---|---|
| | stock, server GC | {{peak:roslyn-gc-stock:server}} ({{range:roslyn-gc-stock:server}}) | {{time:roslyn-gc-stock:server}} | |
| 1 | `01`: do not keep bodies for suppressors | {{peak:roslyn-patches:p1}} ({{range:roslyn-patches:p1}}) | {{time:roslyn-patches:p1}} | small, low |
| 2 | `02`: do not rewrite the tree after nullable | {{peak:roslyn-patches:p12-5}} ({{range:roslyn-patches:p12-5}}) with 01 | {{time:roslyn-patches:p12-5}} | medium |
| 3 | `03`: release symbols of locals after IL | {{peak:roslyn-patches:p123-5}} ({{range:roslyn-patches:p123-5}}) with 01 and 02 | {{time:roslyn-patches:p123-5}} | small, low |
| 4 | `05`: file text at one byte per character | {{peak:roslyn-patches:p125-5}} ({{range:roslyn-patches:p125-5}}) with 01 and 02 | {{time:roslyn-patches:p125-5}} | medium, low |
| 5 | `04`: release bodies as IL is written | {{peak:roslyn-patches:p124-5}} ({{range:roslyn-patches:p124-5}}) with 01 and 02 | {{time:roslyn-patches:p124-5}} | small, medium |

Of 02–05 only 03 lowered the peak by more than the spread; 02, 04 and 05 did not. Patch 02 lowers CPU use by {{cpu-02}}%. The outcome of a repeated series, {{runs}} runs each:

| Project | Stock | Patches 01–06 | Patches and small generation 0 |
|---|---|---|---|
| Roslyn | {{peak:peak:roslyn stock}} MB ({{range:peak:roslyn stock}}), {{time:peak:roslyn stock}} s | {{peak:peak:roslyn patched}} MB ({{range:peak:roslyn patched}}), {{time:peak:roslyn patched}} s | {{peak:peak:roslyn patched, малое поколение 0}} MB ({{range:peak:roslyn patched, малое поколение 0}}), {{time:peak:roslyn patched, малое поколение 0}} s |
| MudBlazor | {{peak:peak:mudblazor stock}} MB ({{range:peak:mudblazor stock}}), {{time:peak:mudblazor stock}} s | {{peak:peak:mudblazor patched}} MB ({{range:peak:mudblazor patched}}), {{time:peak:mudblazor patched}} s | {{peak:peak:mudblazor patched, малое поколение 0}} MB ({{range:peak:mudblazor patched, малое поколение 0}}), {{time:peak:mudblazor patched, малое поколение 0}} s |
| OrchardCore, {{orchard-projects}} projects, one server | {{peak:peak:orchard stock}} MB ({{range:peak:orchard stock}}), {{seconds:peak:orchard stock}} s | {{peak:peak:orchard patched}} MB ({{range:peak:orchard patched}}), {{seconds:peak:orchard patched}} s | {{peak:peak:orchard patched, малое поколение 0}} MB ({{range:peak:orchard patched, малое поколение 0}}), {{seconds:peak:orchard patched, малое поколение 0}} s |

Alternating stock and patches one run at a time, MudBlazor gave {{razor-alternated-stock}} MB ({{razor-alternated-stock-range}}) stock and {{razor-alternated-patched}} MB ({{razor-alternated-patched-range}}) patched in {{razor-alternated-runs}} runs each, OrchardCore {{orchard-alternated-stock}} MB ({{orchard-alternated-stock-range}}) and {{orchard-alternated-patched}} MB ({{orchard-alternated-patched-range}}) in {{orchard-alternated-runs}}. "Small generation 0" is the ordinary GC without a background thread and with `GCgen0size` of 16 MB. On MudBlazor with patches it moves the median peak by {{razor-small}} MB, inside the spread, and takes {{razor-small-slower}}% longer (stock: {{razor-small-slower-stock}}%). It should be enabled only without analyzers.

DLLs, PDBs, reference assemblies, XML and diagnostics matched stock byte for byte in all runs. In three OrchardCore projects only diagnostics were compared: their generator gives classes random names, and stock does not match itself. Roslyn's own tests were not run on the patches.

## What did not help

`06` (release bodies as analysis proceeds) and `08` (bind again for analyzers) did not lower the peak on MudBlazor, nor did `07` (references through file mapping). `GCConserveMemory` 5 and one or two heaps instead of four did not lower the peak; `GCHeapAffinitizeMask` was not tested on its own. Without DATAS the peak grew to {{peak:roslyn-gc-stock:server-nodatas}} MB. One core lowers the stock peak by {{cpu1-lower}}% and slows it down by {{cpu1-slower}}%; with the patches one core gives {{peak:roslyn-patches:all-cpu1}} MB in {{seconds:roslyn-patches:all-cpu1}} s. The order of methods was not changed: after 01 a body lives only until its IL is generated.

## What the daemon should keep

After a compilation {{after}} MB are live, after all of OrchardCore {{after-orchard}} MB: common string and token tables, analyzer caches. The rest held from the OS is empty memory. After OrchardCore the tool's process had {{held}} MB of anonymous memory, after `GC.Collect(Aggressive)` {{held-aggressive}}, and after `malloc_trim(0)` {{held-trimmed}} (one run). The stock server held {{idle-before}} MB right after OrchardCore and {{idle-after}} MB after 45 seconds of idling (one run).

A warm process by itself gives no noticeable speed-up: three compilations of Roslyn in a row took {{repeats}} s. Only stored results of phases will help:

| Keep | MB | Which phase it saves |
|---|---|---|
| green trees and texts (with patch 05) | {{keep-trees}} | parsing, {{parse}} s |
| IL and sequence points per method, diagnostics | {{keep-il}} | method bodies, {{bodies-patched}}–{{bodies-stock}} s |
| source and reference symbols | {{keep-symbols}}–{{keep-symbols-stock}} | declarations, {{declarations}} s |

The gain is estimated from the time of the phase; reuse was not measured. Garbage is: bound trees, nullable snapshots, semantic models, binders, red nodes, substituted symbols, write buffers.

## Where to start

Take patch 01: {{lines-01}} changed lines and {{removed-first-percent}}% of the peak. It concerns `sfah check` too, because the worker attaches the driver for suppressors alone in the same way; the effect in the worker has to be measured. There is one risk: a suppressor that needs a semantic model will bind the body again. Then add `malloc_trim` to the worker's `Trim` on Linux, and after that 03 and 02. Patches 04 and 05 add nothing measurable to the peak, 06–08 are not needed.

This document is built from `profiling/memory/document.md` and `profiling/results/memory`, where a passport lies next to the data of each step. To measure again (Linux with cgroup v1, root, several hours), then to rebuild the document and to check it:

```shell
mise run profile:memory
mise run profile:memory -- chart
mise run profile:memory -- check
```
