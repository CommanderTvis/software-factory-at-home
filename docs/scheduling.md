# Scheduling: calculation and measurements

How long `sfah check` takes when projects do not wait for each other's method bodies and share one core budget. How it works is described in [architecture.md](architecture.md).

Everything marked "measured" comes from a 4-core Linux VM with SDK 11.0.100, a 6000 MB budget and a cached project plan, one run per number. Nothing was measured on a Mac. "Calculated" is the output of `profiling/schedule.py`.

## Repeating it

```shell
SFAH_TRACE=trace.tsv SFAH_PARALLEL=1 sfah check App.slnx    # with a fresh daemon and an empty result cache
uv run --no-project profiling/schedule.py trace.tsv --cores 4 --stages
```

`--cores` is the number of cores of the machine that recorded the trace.

## Calculation against real runs

Cold check, seconds. "Before" is the original worker, "after" the current one. Runs on 1 and 2 cores use `taskset`.

| Solution | Cores | Before, calculated | Before, measured | After, calculated | After, measured |
|---|---|---|---|---|---|
| OrchardCore, 263 projects | 1 | 266 | 365 | 197 | 199 |
| | 2 | 142 | 151 | 99 | 119 |
| | 4 | 100 | 131 | 51 | 69 |
| eShop.Web, 25 projects | 1 | | 28.9 | 28.1 | 24.6 |
| | 2 | | 18.1 | 14.0 | 16.0 |
| | 4 | | 13.8 | 7.0 | 9.0 |

The calculation knows nothing about garbage collection, shared caches and clock speed. It is too optimistic, and the gap grows with the number of cores: at 4 cores a real run takes about a third longer.

## Expected on a laptop

Calculated only, OrchardCore, cold. A slow core is assumed to do 0.4 of the work of a fast one. Real times will be longer, at least by the gap above.

| | 8 cores | 12 cores | 8 fast and 4 slow |
|---|---|---|---|
| Before | 82 | 53 | 56 |
| Current worker, old schedule | 57 | 38 | 40 |
| and dependents do not wait for bodies | 56 | 36 | 39 |
| and projects start while cores are idle | 37 | 31 | 34 |
| and the longest path goes first | 36 | 30 | 33 |
| and bodies go after declarations | 33 | 29 | 32 |

The critical path is 22 s. Most of it is `OrchardCore.Tests`: its generators run on one thread and need almost every other project first. More than 12 cores would give little.

## Edits and memory

OrchardCore on 4 cores, measured.

| | Before | After |
|---|---|---|
| Body edit | 1.4 s | 1.4 s |
| API edit in a base project | 66.8 s | 52.3 s |
| Peak worker memory, cold check | 2961 MB | 3133 MB |
| Peak worker memory, after the API edit | 3496 MB | 3556 MB |

With a 4000 MB budget the cold check peaked at 3014 MB (2685 MB before). With the core count forced to 12 on the same VM the peaks were 3038 MB for a 4000 MB budget and 2716 MB for 2500 MB. The budget is a target for the managed heap, and the process can exceed it.

MSBuild nodes are not in the memory budget. Four nodes together took up to 1940 MB while planning OrchardCore.

On an API edit the generators of some dependents run twice: first over the root, then, when that is refused, in the full check. In `OrchardCore.Tests` this costs about 15 s of the critical path. The refusals in this run were changes reaching more than half of the files, or a file with global usings or assembly attributes.
