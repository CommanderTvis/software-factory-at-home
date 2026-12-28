# Analyzers in `sfah check`

`sfah check` runs the analyzers of a project after the compiler check, so it reports what `dotnet build` reports. This costs time. The tables compare stock `dotnet build`, Software Factory at Home before the change (no analyzers) and with it. Seconds are the whole command: the median, the smallest and the largest in parentheses. The first check starts with an empty cache and a new daemon, the packages already restored. The edit adds one statement to a method body in a project others depend on; stock then runs an incremental `dotnet build`.

"Missing" counts lines `dotnet build --no-incremental` prints and the check does not: any number above zero is a wrong answer. "Extra" counts lines only the check prints. A check goes on to the dependents of a failed project and a build stops there, so extra lines are expected after a failure.

This file is generated: `mise run bench:analyzers:report`.

## Quartz.NET

https://github.com/quartznet/quartznet, commit `12c8a25`, `Quartz.slnx`, SDK 11.0.100. Runs: 3. Before: `8b4d138`.

| Seconds | `dotnet build` | Check without analyzers | Check |
|---|---|---|---|
| Full build or first check | 192.7 (186.8–193.4) | 32.1 (31.9–32.8) | 90.0 (89.8–92.0) |
| After an edit in a method body | 65.5 (59.2–68.5) | 1.2 (1.2–1.2) | 20.1 (19.3–20.6) |

| Compared with `dotnet build` | Lines in the build | Without analyzers: missing / extra | Check: lines, missing / extra | Exit codes: build, check |
|---|---|---|---|---|
| Unchanged code | 0 | 0 / 0 | 0, 0 / 0 | 0, 0 |
| A file with planted violations | 9 | 8 / 0 | 9, 0 / 0 | 1, 1 |
| Rules switched on in `.editorconfig` | 0 | 0 / 0 | 0, 0 / 0 | 0, 0 |
| Another version of an analyzer package | 1 | 1 / 0 | 1, 0 / 0 | 1, 1 |

Machine: Intel(R) Xeon(R) Processor @ 2.30GHz, 4 cores, 15.7 GB, cgroup limit 12288 MB, Linux 6.18.44-fc-v5796 X64, 2026-12-28. Data and passport: `bench/results/analyzers`.

```shell
mise run bench:analyzers -- --before 8b4d138 --project quartz --runs 3
```

## Jellyfin (StyleCop)

https://github.com/jellyfin/jellyfin, commit `8d9b2e8`, `Jellyfin.slnx`, SDK 11.0.100. Runs: 3. Before: `8b4d138`.

| Seconds | `dotnet build` | Check without analyzers | Check |
|---|---|---|---|
| Full build or first check | 157.8 (146.7–169.5) | 17.8 (16.2–18.1) | 63.5 (63.4–71.0) |
| After an edit in a method body | 26.9 (24.1–27.0) | 0.3 (0.3–0.4) | 3.5 (3.2–4.0) |

| Compared with `dotnet build` | Lines in the build | Without analyzers: missing / extra | Check: lines, missing / extra | Exit codes: build, check |
|---|---|---|---|---|
| Unchanged code | 209 | 209 / 0 | 209, 0 / 0 | 0, 0 |
| A file with planted violations | 17 | 16 / 0 | 226, 0 / 209 | 1, 1 |
| Rules switched on in `.editorconfig` | 372 | 372 / 0 | 453, 0 / 81 | 1, 1 |
| Another version of an analyzer package | 209 | 209 / 0 | 209, 0 / 0 | 0, 0 |

Machine: Intel(R) Xeon(R) Processor @ 2.30GHz, 4 cores, 15.7 GB, cgroup limit 12288 MB, Linux 6.18.44-fc-v5796 X64, 2026-12-28. Data and passport: `bench/results/analyzers`.

```shell
mise run bench:analyzers -- --before 8b4d138 --project jellyfin --runs 3
```

## MudBlazor

https://github.com/MudBlazor/MudBlazor, commit `ae24f03`, `src/MudBlazor.slnx`, SDK 11.0.100. Runs: 3. Before: `8b4d138`.

| Seconds | `dotnet build` | Check without analyzers | Check |
|---|---|---|---|
| Full build or first check | 202.4 (199.4–208.4) | 43.4 (41.8–44.6) | 113.2 (97.7–114.3) |
| After an edit in a method body | 92.9 (90.9–108.6) | 2.4 (2.2–2.5) | 39.6 (34.2–55.6) |

| Compared with `dotnet build` | Lines in the build | Without analyzers: missing / extra | Check: lines, missing / extra | Exit codes: build, check |
|---|---|---|---|---|
| Unchanged code | 0 | 0 / 0 | 0, 0 / 0 | 0, 0 |
| A file with planted violations | 1 | 0 / 0 | 1, 0 / 0 | 1, 1 |
| Rules switched on in `.editorconfig` | 13 | 13 / 0 | 55, 0 / 42 | 1, 1 |

Machine: Intel(R) Xeon(R) Processor @ 2.30GHz, 4 cores, 15.7 GB, cgroup limit 12288 MB, Linux 6.18.44-fc-v5796 X64, 2026-12-28. Data and passport: `bench/results/analyzers`.

```shell
mise run bench:analyzers -- --before 8b4d138 --project mudblazor --runs 3
```
