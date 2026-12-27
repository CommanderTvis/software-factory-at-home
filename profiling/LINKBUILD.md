# Building after `sfah link`: memory and time

Built by `mise run profile:linkbuild:report` from `profiling/results/linkbuild`, do not edit.

After `sfah link` an ordinary `dotnet build` hands the compiling to Software Factory at Home, which does it in a long-running process called the worker. Patch 0004 is a small change to the C# compiler that lets the worker forget parts of its work as soon as nothing needs them. This page shows what the patch saves.

What is built: the C# compiler itself (`Microsoft.CodeAnalysis.CSharp`), one large project. Every run starts with an empty cache and a new worker, and the packages are already downloaded. The sides take turns. Each cell is the median, with the smallest and the largest run in brackets. All numbers are measured.

| Side | Build time, s | Largest memory of the worker, MB | Runs |
|---|---|---|---|
| Software Factory at Home | 17.9 (16.9–19.7) | 943 (926–953) | 5 |
| Software Factory at Home without patch 0004 | 20.4 (19.4–22.2) | 1519 (1439–1565) | 5 |
| Standard compiler, no `sfah link` | 30.4 (25.4–31.6) | not measured | 5 |

Calculated from the medians: with the patch the worker needs 576 MB less memory at its largest: 38 % less than without the patch.

The built library is the same in every run of all three sides, and its debugging file is the same in every run of all three sides.

Machine: Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5796 X64, 2026-12-27. SDK 11.0.100. The data and its passport are in `profiling/results/linkbuild`.

```shell
mise run profile:linkbuild -- --runs 5
mise run profile:linkbuild:report -- --check
```
