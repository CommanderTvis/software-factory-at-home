# Is it worth moving to Software Factory at Home

<!-- Built by `mise run bench:roi` from bench/roi.template.md and bench/results. Edit the template, not this file. -->

`sfah check` answers "does it compile"; `dotnet build` also produces the program. Measured below: how long one agent waits when N agents edit their own worktrees of one project and check them at the same time.

Software Factory at Home version: 8abdc53. Machine: Intel(R) Xeon(R) Processor @ 2.80GHz, cores: 4, RAM 16087 MB, cgroup limit 13312 MB, Linux 6.18.44-fc-v5705, SDK 10.0.404, 11.0.100. Daemon with default settings: budget 4021 MB, slots: 2.

## In short

- An edit in an existing file: `sfah check` saves 3.3–5.0 s at N = 1 and 13–15 s at N = 4 on eShop.
- A new file: at N = 1 `sfah check` takes 8.6 s in a leaf project against 3.8 s for `dotnet build`. At N = 30 the median wait is 111 s and the longest 227 s.
- `dotnet build` through Software Factory at Home takes about as long after an edit as without it, and longer after an API edit at N = 4: 27 s against 22. It is faster only in a fresh worktree with code the daemon has seen, and after an edit is undone.
- With stock, 8 eShop worktrees fit in 16 GB; at 16 a build did not finish in 900 s. With `sfah check` all 30 completed, with a memory peak of 3.1 GB.
- `sfah check` does not run analyzers. On eShop that hardly matters after an edit. On Quartz.NET, switching analyzers off alone brings an API edit from 71 s to 42 s, without Software Factory at Home.
- If your CI fails on analyzer warnings, you still need `dotnet build` before you push.

It is worth moving if you run several agents and they often ask "does it compile". If you need the built programs, for tests for example, this version of Software Factory at Home gives almost nothing.

## Time after an edit

Brackets show the range over all repeats and worktrees. A minus in the "saved" column means Software Factory at Home is slower. "Within spread" means that repeats of the two overlap. The leaf is a project nothing depends on, the root is the project most others depend on.

eShop, N = 1, seconds:

| step | `dotnet build` | `sfah check` | saved | `dotnet build` through Software Factory at Home |
|---|--:|--:|--:|--:|
| first build, cold servers | 41 (40–42) | 27 (27–28) | 14 | 45 (45–46) |
| first build, warm servers | 29 (24–34) | 0.20 (0.16–0.23) | 29 | 10 (8.2–12) |
| no edits | 3.5 (2.9–4.3) | 0.15 (0.12–0.17) | 3.4 | 3.2 (2.8–4.6) |
| method body, leaf | 4.0 (3.6–6.6) | 0.35 (0.29–0.48) | 3.6 | 3.7 (3.0–6.7) |
| method body, root | 3.5 (3.2–3.8) | 0.17 (0.14–0.18) | 3.3 | 3.3 (2.7–5.3) |
| API, root | 7.0 (5.8–8.3) | 2.0 (1.8–2.4) | 5.0 | 7.2 (5.6–9.3) |
| API edit undone | 7.0 (6.2–8.4) | 0.14 (0.11–0.17) | 6.9 | 4.1 (3.3–4.8) |
| new file, leaf | 3.8 (3.1–5.1) | 8.6 (7.1–12) | −4.8 | 3.0 (2.5–3.5) |
| new file, root | 6.8 (5.5–7.6) | 10 (9.1–11) | −3.5 | 6.3 (5.1–8.0) |
| type error, leaf | 3.5 (3.2–3.9) | 0.96 (0.83–1.6) | 2.5 | 3.6 (3.2–4.4) |

eShop, N = 4, seconds:

| step | `dotnet build` | `sfah check` | saved | `dotnet build` through Software Factory at Home |
|---|--:|--:|--:|--:|
| first build, cold servers | 142 (137–145) | 42 (38–45) | 101 | 118 (105–131) |
| first build, warm servers | 88 (86–90) | 0.44 (0.40–0.48) | 87 | 36 (31–40) |
| no edits | 16 (8.0–18) | 0.39 (0.20–0.49) | 16 | 13 (6.0–19) |
| method body, leaf | 16 (8.7–19) | 0.98 (0.68–1.5) | 16 | 15 (6.8–17) |
| method body, root | 15 (5.9–17) | 0.34 (0.25–0.49) | 15 | 13 (5.9–16) |
| API, root | 22 (17–25) | 8.5 (7.7–9.5) | 14 | 27 (18–33) |
| API edit undone | 23 (15–24) | 0.33 (0.20–0.55) | 23 | 14 (9.2–21) |
| new file, leaf | 15 (9.7–20) | 23 (8.7–40) | −6.9 | 12 (5.4–15) |
| new file, root | 24 (21–30) | 21 (8.3–34) | 2.4 | 26 (14–30) |
| type error, leaf | 14 (7.8–20) | 1.9 (1.1–2.9) | 12 | 14 (7.0–18) |

"Warm servers" means a fresh worktree whose code the daemon has already checked in another one. All worktrees here start from one commit. This is the best case for a shared cache: the further the branches diverge, the smaller the gain. Diverged branches were not measured.

## How much of this comes from analyzers

`dotnet build` runs analyzers and `sfah check` does not, so part of the gain does not come from Software Factory at Home. The "stock without analyzers" column is `dotnet build -p:RunAnalyzers=false`: you can have that saving without moving. Source generators run in all three cases.

eShop, N = 1, seconds:

| step | stock | stock without analyzers | due to analyzers | `sfah check` | due to Software Factory at Home |
|---|--:|--:|--:|--:|--:|
| first build, cold servers | 41 (40–42) | 27 | 14 | 27 (27–28) | within spread |
| first build, warm servers | 29 (24–34) | 22 | 7.2 | 0.20 (0.16–0.23) | 22 |
| no edits | 3.5 (2.9–4.3) | 3.6 (3.5–4.2) | within spread | 0.15 (0.12–0.17) | 3.5 |
| method body, leaf | 4.0 (3.6–6.6) | 5.6 (3.6–6.1) | within spread | 0.35 (0.29–0.48) | 5.2 |
| method body, root | 3.5 (3.2–3.8) | 4.0 (3.2–4.6) | within spread | 0.17 (0.14–0.18) | 3.9 |
| API, root | 7.0 (5.8–8.3) | 7.0 (6.0–8.8) | within spread | 2.0 (1.8–2.4) | 5.0 |
| API edit undone | 7.0 (6.2–8.4) | 7.0 (5.5–7.1) | within spread | 0.14 (0.11–0.17) | 6.9 |
| new file, leaf | 3.8 (3.1–5.1) | 3.2 (3.0–4.4) | within spread | 8.6 (7.1–12) | −5.4 |
| new file, root | 6.8 (5.5–7.6) | 5.5 (4.9–6.0) | within spread | 10 (9.1–11) | −4.8 |
| type error, leaf | 3.5 (3.2–3.9) | 3.0 (2.9–3.6) | within spread | 0.96 (0.83–1.6) | 2.0 |

eShop, N = 4, seconds:

| step | stock | stock without analyzers | due to analyzers | `sfah check` | due to Software Factory at Home |
|---|--:|--:|--:|--:|--:|
| first build, cold servers | 142 (137–145) | 126 (124–127) | 17 | 42 (38–45) | 84 |
| first build, warm servers | 88 (86–90) | 68 (65–69) | 20 | 0.44 (0.40–0.48) | 68 |
| no edits | 16 (8.0–18) | 16 (7.8–17) | within spread | 0.39 (0.20–0.49) | 16 |
| method body, leaf | 16 (8.7–19) | 17 (10–21) | within spread | 0.98 (0.68–1.5) | 17 |
| method body, root | 15 (5.9–17) | 15 (8.3–18) | within spread | 0.34 (0.25–0.49) | 15 |
| API, root | 22 (17–25) | 25 (19–27) | −2.9 | 8.5 (7.7–9.5) | 17 |
| API edit undone | 23 (15–24) | 24 (18–26) | −1.3 | 0.33 (0.20–0.55) | 24 |
| new file, leaf | 15 (9.7–20) | 13 (6.6–14) | 2.1 | 23 (8.7–40) | −9.0 |
| new file, root | 24 (21–30) | 21 (15–22) | 2.9 | 21 (8.3–34) | within spread |
| type error, leaf | 14 (7.8–20) | 12 (6.2–13) | within spread | 1.9 (1.1–2.9) | 11 |

Quartz.NET, N = 1, seconds:

| step | stock | stock without analyzers | due to analyzers |
|---|--:|--:|--:|
| first build, cold servers | 196 | 123 | 72 |
| first build, warm servers | 105 | 54 | 51 |
| no edits | 3.6 (3.2–5.8) | 4.5 (4.0–6.2) | within spread |
| method body, leaf | 20 (17–21) | 15 (15–17) | within spread |
| method body, root | 26 (26–28) | 16 (14–16) | 11 |
| API, root | 71 (61–73) | 42 (39–43) | 29 |
| API edit undone | 66 (60–69) | 42 (42–46) | 24 |
| new file, leaf | 19 (18–19) | 15 (14–17) | 3.4 |
| new file, root | 69 (67–70) | 37 (37–38) | 32 |
| type error, leaf | 18 (17–18) | 12 (9.7–13) | 5.6 |

On eShop analyzers matter mainly in the first build. At N = 1 a cold `sfah check` is no faster than stock without analyzers: its whole gain there comes from analyzers. After edits they cost little, and the gain comes from Software Factory at Home.

Quartz.NET is the opposite case: the compiler and analyzers take most of its build. There, analyzers alone cost 4.4–29 s after an edit at N = 1. This version of Software Factory at Home was not measured on Quartz.NET, so its own share there is unknown.

There is one run without analyzers for each N, so treat small differences in these tables as noise.

## How time grows with the number of worktrees

eShop, seconds:

| N | method body, leaf: stock | method body, leaf: check | API, root: stock | API, root: check | new file, leaf: stock | new file, leaf: check |
|---|--:|--:|--:|--:|--:|--:|
| 1 | 4.0 (3.6–6.6) | 0.35 (0.29–0.48) | 7.0 (5.8–8.3) | 2.0 (1.8–2.4) | 3.8 (3.1–5.1) | 8.6 (7.1–12) |
| 2 | 7.1 (4.3–11) | 0.44 (0.37–0.59) | 11 (7.7–14) | 4.1 (3.2–4.9) | 5.5 (3.5–8.7) | 13 (7.4–21) |
| 4 | 16 (8.7–19) | 0.98 (0.68–1.5) | 22 (17–25) | 8.5 (7.7–9.5) | 15 (9.7–20) | 23 (8.7–40) |
| 8 | 32 (23–33) | 1.1 (0.66–1.6) | 52 (39–55) | 14 (13–14) | 30 (27–30) | 31 (7.8–55) |
| 16 | — | 2.2 (0.72–3.3) | — | 15 (12–19) | — | 57 (7.8–112) |
| 30 | — | 3.6 (0.95–6.8) | — | 17 (8.6–29) | — | 111 (7.7–227) |

A dash means there is no measurement.

## Memory and disk

eShop, peak over all steps, GB:

| N | `dotnet build` | `sfah check` | `dotnet build` through Software Factory at Home |
|---|--:|--:|--:|
| 1 | 1.9 | 1.4 | 1.8 |
| 2 | 2.7 | 1.8 | 2.6 |
| 4 | 4.3 | 1.8 | 4.1 |
| 8 | 7.9 | 1.8 | — |
| 16 | 11.8, then over 900 s | 2.3 | — |
| 30 | — | 3.1 | — |

The bench limit is 13 GB: that is what a 16 GB machine leaves for builds. Building through Software Factory at Home at N = 8 and above was not measured. Quartz.NET is heavier: stock already peaks at 10.1 GB at N = 4.

`bin` and `obj` of one eShop worktree take 1008 MB. `sfah check` does not create them; it has one cache for all worktrees: 46 MB at N = 1 and 217 MB at N = 30.

## Building only the changed project

This way neither compiler sees errors in the projects that depend on it.

eShop, N = 1, seconds:

| step | `dotnet build <project>` | `sfah check <project>` |
|---|--:|--:|
| no edits | 1.1 (1.1–1.2) | 0.06 (0.03–0.11) |
| method body, leaf | 3.0 (2.6–4.1) | 0.28 (0.27–0.44) |
| method body, root | 0.55 (0.50–0.64) | 0.05 (0.05–1.4) |
| API, root | 0.52 (0.45–0.52) | 0.05 (0.05–0.08) |
| API edit undone | 0.48 (0.45–0.49) | 0.02 (0.02–0.02) |
| new file, leaf | 1.7 (1.7–3.0) | 3.3 (2.8–3.8) |
| new file, root | 0.49 (0.48–0.53) | 1.2 (1.2–1.4) |
| type error, leaf | 1.6 (1.6–1.8) | 0.76 (0.71–1.2) |

eShop, N = 4, seconds:

| step | `dotnet build <project>` | `sfah check <project>` |
|---|--:|--:|
| no edits | 5.2 (1.8–10) | 0.10 (0.07–0.10) |
| method body, leaf | 9.0 (4.0–14) | 0.54 (0.32–0.77) |
| method body, root | 2.2 (0.72–2.5) | 0.89 (0.07–1.7) |
| API, root | 1.9 (0.65–2.1) | 0.10 (0.06–0.14) |
| API edit undone | 2.0 (0.55–2.2) | 0.04 (0.02–0.06) |
| new file, leaf | 6.7 (2.5–7.7) | 8.2 (3.0–15) |
| new file, root | 2.5 (0.87–3.0) | 3.3 (1.3–5.7) |
| type error, leaf | 5.5 (2.1–7.2) | 1.6 (1.1–2.2) |

## Where the time goes

These conclusions come from the same runs. Time per stage inside the worker was not measured.

A new file changes what the project consists of, and the build plan is requested from MSBuild again. On eShop at N = 1 a new file in the leaf project takes 8.6 s and a method body edit in the same project 0.35 s. Plans are made for one worktree at a time. At N = 8, checking a single project, answers came one after another, every 3.5 s, and the last agent waited 29 s.

After an API edit the wait is for the compiler: projects that depend on the changed one are checked again in the daemon's 2 slots.

In `dotnet build` through Software Factory at Home the time goes to MSBuild itself. At N = 1 a build without edits takes 3.2 s and one with a method body edit 3.7 s.

## What the worker holds

eShop, `sfah check`:

| N | total after the first check, MB | of it .NET heap | total at the end of the run | of it .NET heap |
|---|--:|--:|--:|--:|
| 1 | 698 | 224 | 1095 | 523 |
| 2 | 916 | 339 | 1508 | 755 |
| 4 | 815 | 348 | 1774 | 1252 |
| 8 | 864 | 433 | 1757 | 872 |
| 16 | 1286 | 432 | 2339 | 1294 |
| 30 | 973 | 458 | 3170 | 2483 |

Thirty identical worktrees are almost free. Memory grows with edits: each worktree gets its own versions of projects. What the heap holds by type was not measured.

## What would improve the result most

Each size is an upper estimate from the difference between measured steps on eShop.

1. Do not ask MSBuild for the whole plan after a new file: up to 8.2 s at N = 1, 22 s at N = 4 and 108 s at N = 30.
2. Check fewer dependent projects again after an API edit: up to 1.8 s at N = 1 and 16 s at N = 30.
3. Do not run MSBuild for unchanged projects in `dotnet build` through Software Factory at Home: up to 3.2 s at N = 1 and 13 s at N = 4.

## Repeating this

`mise run bench:roi -- --measure` builds the code, measures what this machine lacks and rebuilds this document. `mise run bench:roi -- --check` fails if the document does not match the data. Next to each data file in `bench/results` lies its passport, `.run.json`: machine, code, project commits, SDK. Passports marked `reconstructed` were written after the measurement from what the files and git prove.

Both compilers were measured on one virtual machine, with the same steps and memory limit. The number of edit rounds in a run is 3 at N = 1, 2 at N = 4 and 1 from N = 8.

How far a repeat may differ, from runs that were made twice: the median time of the same step differed by 11% in the middle case and 70% at most (79 steps of 1 s and longer), and by at most 0.22 s for the 21 shorter steps. Peak memory of the same step differed by up to 56%. Single answers differ more, as the ranges in the tables show. A repeat on the same machine type outside these bounds is a contradiction.

Another machine was not compared: seconds measured on it neither confirm nor refute these. Compare it with stock measured there; the command above does that by itself. NuGet packages come from the projects' own version files and are not locked by the bench.
