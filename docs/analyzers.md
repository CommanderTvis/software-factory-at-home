# Analyzers in `sfah check`

`sfah check` runs the analyzers of a project after the compiler check, so it reports what `dotnet build` reports. After an edit inside a method it repeats only what the edit can change: the edited files, and the whole project only for analyzers that sum up all method bodies. The tables compare stock `dotnet build`, Software Factory at Home when it repeated every analyzer, and now. Seconds are the whole command: the median, the smallest and the largest in parentheses. The first check starts with an empty cache and a new daemon, the packages already restored. The edit adds one statement to a method body in a project others depend on; stock then runs an incremental `dotnet build`.

A change of a declaration still repeats every analyzer of the project. Six analyzers of .NET, ASP.NET Core and Meziantou that ask for the whole project are repeated for less, because their source was reviewed: `worker/src/Analysis/Reviewed.cs` names the exact builds, and any other build is repeated in full.

The edit is the first one after a check of the whole solution. If that check ran short of memory, the daemon moved the compiled state of some projects to disk, and the first edit also reads it back (stage `restore`) and starts the generators of the project from nothing (`generate`).

"Missing" counts lines `dotnet build --no-incremental` prints and the check does not: any number above zero is a wrong answer. "Extra" counts lines only the check prints. A check goes on to the dependents of a failed project and a build stops there, so extra lines are expected after a failure.

This file is generated: `mise run bench:analyzers:report`.

## Quartz.NET

https://github.com/quartznet/quartznet, commit `12c8a25`, `Quartz.slnx`, SDK 11.0.100. Runs: 3. Before: `beeeae5`.

| Seconds | `dotnet build` | Check before | Check now |
|---|---|---|---|
| Full build or first check | 294.3 (274.4–294.4) | 131.4 (126.3–134.3) | 142.8 (131.6–161.4) |
| After an edit in a method body | 92.7 (84.8–94.5) | 27.7 (27.3–28.7) | 2.4 (2.0–2.5) |

| Compared with `dotnet build` | Lines in the build | Before: missing / extra | Now: lines, missing / extra | Exit codes: build, check |
|---|---|---|---|---|
| Unchanged code | 0 | 0 / 0 | 0, 0 / 0 | 0, 0 |
| A file with planted violations | 9 | 0 / 0 | 9, 0 / 0 | 1, 1 |
| Rules switched on in `.editorconfig` | 0 | 0 / 0 | 0, 0 / 0 | 0, 0 |
| Another version of an analyzer package | 1 | 0 / 0 | 1, 0 / 0 | 1, 1 |

Largest stages after the edit, in seconds added up over projects and frameworks that run at the same time. Before: analyzers 33.6, generate 2.0, declare 0.2, bodies 0.1, cached 0.1. Now: generate 1.8, declare 0.2, analysis rest 0.1, analysis saved 0.1, bodies 0.1.

Machine: Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 15.7 GB, cgroup limit 12288 MB, Linux 6.18.44-fc-v5796 X64, 2026-12-28. Data and passport: `bench/results/analyzers`.

```shell
mise run bench:analyzers -- --before beeeae5 --project quartz --runs 3
```

## Jellyfin (StyleCop)

https://github.com/jellyfin/jellyfin, commit `8d9b2e8`, `Jellyfin.slnx`, SDK 11.0.100. Runs: 3. Before: `beeeae5`.

| Seconds | `dotnet build` | Check before | Check now |
|---|---|---|---|
| Full build or first check | 245.6 (228.9–258.9) | 101.4 (97.5–108.2) | 103.5 (100.9–111.7) |
| After an edit in a method body | 41.0 (38.2–45.0) | 5.2 (4.9–6.0) | 3.2 (3.0–3.4) |

| Compared with `dotnet build` | Lines in the build | Before: missing / extra | Now: lines, missing / extra | Exit codes: build, check |
|---|---|---|---|---|
| Unchanged code | 209 | 0 / 0 | 209, 0 / 0 | 0, 0 |
| A file with planted violations | 17 | 0 / 209 | 226, 0 / 209 | 1, 1 |
| Rules switched on in `.editorconfig` | 372 | 0 / 81 | 453, 0 / 81 | 1, 1 |
| Another version of an analyzer package | 209 | 0 / 0 | 209, 0 / 0 | 0, 0 |

Largest stages after the edit, in seconds added up over projects and frameworks that run at the same time. Before: analyzers 5.7, reference 0.1, bodies 0.1, generate 0.1. Now: analysis rest 1.2, analysis bodies 0.8, analysis declare 0.1, reference 0.1, bodies 0.1.

Machine: Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 15.7 GB, cgroup limit 12288 MB, Linux 6.18.44-fc-v5796 X64, 2026-12-28. Data and passport: `bench/results/analyzers`.

```shell
mise run bench:analyzers -- --before beeeae5 --project jellyfin --runs 3
```

## MudBlazor

https://github.com/MudBlazor/MudBlazor, commit `ae24f03`, `src/MudBlazor.slnx`, SDK 11.0.100. Runs: 3. Before: `beeeae5`.

| Seconds | `dotnet build` | Check before | Check now |
|---|---|---|---|
| Full build or first check | 313.3 (286.5–325.8) | 149.6 (143.8–173.1) | 143.4 (141.8–153.2) |
| After an edit in a method body | 157.2 (152.8–161.8) | 75.5 (75.1–86.5) | 5.7 (4.9–5.8) |

| Compared with `dotnet build` | Lines in the build | Before: missing / extra | Now: lines, missing / extra | Exit codes: build, check |
|---|---|---|---|---|
| Unchanged code | 0 | 0 / 0 | 0, 0 / 0 | 0, 0 |
| A file with planted violations | 1 | 0 / 0 | 1, 0 / 0 | 1, 1 |
| Rules switched on in `.editorconfig` | 13 | 0 / 42 | 55, 0 / 42 | 1, 1 |

Largest stages after the edit, in seconds added up over projects and frameworks that run at the same time. Before: analyzers 138.6, bodies 9.2, generate 7.4, declare 6.9, read 2.8. Now: generate 8.2, restore 2.9, declare 1.7, cached 0.7, analysis generate 0.5.

Machine: Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 15.7 GB, cgroup limit 12288 MB, Linux 6.18.44-fc-v5796 X64, 2026-12-28. Data and passport: `bench/results/analyzers`.

```shell
mise run bench:analyzers -- --before beeeae5 --project mudblazor --runs 3
```
