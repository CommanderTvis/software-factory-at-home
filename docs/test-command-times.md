# What an edit followed by one test costs

This page is built by `mise run profile:tests:doc` from `profiling/results/tests`; do not edit it. `mise run profile:tests` repeats the measurement and `mise run profile:tests:survey` the survey. How the command works is in [test-command.md](test-command.md).

nopCommerce, one test of `src/Tests/Nop.Tests/Nop.Tests.csproj`, SDK 11.0.100, cpu Intel(R) Xeon(R) Processor @ 2.10GHz, cores 4, memory_gb 15.7, system Linux 6.18.44-fc-v5705 X64. Packages are restored before every series. Medians of 5 runs, in brackets the fastest and the slowest. With two worktrees at once the time is that of the slower one.

## A full cache hit: at most 5 seconds

The whole command with restore, a few fast tests, medians of 3 runs, in brackets the fastest and the slowest. `mise run profile:tests:bars` repeats this measurement. The last column is `sfah test` without the time its tests took, and the verdict is about that column: the run time of tests is no part of the bar.

nopCommerce: 6 projects, 305,157 lines of C#, 791 Razor files.

| Seconds | `dotnet test` | `dotnet test` after `sfah link` | `sfah test` | Without the tests | |
|---|---:|---:|---:|---:|---|
| Same worktree, nothing changed | 21.2 (20.2–21.7) | 20.7 (20.0–23.1) | 13.2 (12.9–14.2) | 0.3 (0.2–0.3) | met |
| The same after the daemon was restarted |  | 21.3 (19.1–22.1) | 14.3 (13.6–16.6) | 1.2 (1.2–1.3) | met |
| `bin` and `obj` deleted | 56.8 (54.7–64.7) | 24.5 (23.1–26.8) | 15.0 (14.4–16.1) | 1.4 (1.2–1.4) | met |
| Another worktree with equal content | 53.5 (49.5–56.4) | 30.6 (30.4–33.7) | 23.9 (22.7–24.4) | 9.8 (8.9–10.6) | not met |

Orchard Core: 199 projects, 295,366 lines of C#, 1490 Razor files.

| Seconds | `dotnet test` | `dotnet test` after `sfah link` | `sfah test` | Without the tests | |
|---|---:|---:|---:|---:|---|
| Same worktree, nothing changed | 50.1 (47.4–56.0) | 52.0 (50.8–56.9) | 2.7 (2.4–2.9) | 1.0 (0.8–1.1) | met |
| The same after the daemon was restarted |  | 50.3 (43.6–52.8) | 3.6 (3.3–4.1) | 1.9 (1.8–2.3) | met |
| `bin` and `obj` deleted | 87.1 (84.0–93.3) | 58.3 (53.4–58.9) | 5.3 (4.6–5.7) | 3.4 (3.1–4.0) | met |
| Another worktree with equal content | 91.0 (87.5–98.1) | 110.3 (101.9–120.9) | 94.2 (88.2–114.4) | 91.4 (85.3–111.4) | not met |

## A clean build: at most 5 minutes

An empty cache and a fresh clone, with restore and the same tests; the packages are already downloaded. The last column assumes that time grows in proportion to the lines of C# and shows how many would take 5 minutes with `sfah test`.

| Seconds | `dotnet test` | `dotnet test` after `sfah link` | `sfah test` | CPU seconds, `sfah test` | Lines for 5 minutes |
|---|---:|---:|---:|---:|---:|
| nopCommerce | 106.4 (100.5–106.6) | 69.0 (68.1–82.8) | 78.2 (70.2–78.5) | 205 | 1410 thousand |
| Orchard Core | 165.3 (161.7–170.7) | 146.6 (144.1–152.4) | 172.9 (151.9–176.9) | 533 | 518 thousand |

## An edit and one test

| Seconds | `dotnet test` | `dotnet build`, then `dotnet test --no-build` | `dotnet test` after `sfah link` | `sfah test` |
|---|---:|---:|---:|---:|
| First worktree, nothing built | 92.5 (86.6–104.5) | 95.7 (87.8–100.7) | 63.6 (60.7–65.4) | 70.8 (68.4–74.0) |
| Second worktree, one line different | 50.0 (48.0–55.5) | 48.5 (45.5–52.0) | 32.2 (31.4–36.0) | 24.4 (23.3–26.3) |
| Edit of a method body | 22.6 (21.4–28.0) | 20.7 (19.4–21.6) | 23.6 (22.2–25.0) | 15.6 (15.0–18.6) |
| New public method in the lowest project | 44.9 (43.4–51.7) | 41.5 (39.1–46.2) | 48.7 (48.0–52.6) | 38.4 (35.7–39.0) |
| Two worktrees at once, nothing built | 129.9 (123.0–135.1) | 123.1 (119.4–131.9) | 86.4 (79.2–87.5) | 88.0 (86.4–90.1) |
| Two worktrees at once, an edit in each | 32.9 (30.5–35.3) | 27.9 (27.0–29.2) | 31.7 (30.1–33.8) | 20.1 (19.4–20.4) |

| CPU seconds | `dotnet test` | `dotnet build`, then `dotnet test --no-build` | `dotnet test` after `sfah link` | `sfah test` |
|---|---:|---:|---:|---:|
| First worktree, nothing built | 256 | 267 | 169 | 185 |
| Second worktree, one line different | 128 | 118 | 70 | 40 |
| Edit of a method body | 51 | 40 | 53 | 26 |
| New public method in the lowest project | 114 | 98 | 122 | 95 |
| Two worktrees at once, nothing built | 457 | 428 | 264 | 276 |
| Two worktrees at once, an edit in each | 111 | 87 | 106 | 54 |

| Peak memory, MB | `dotnet test` | `dotnet build`, then `dotnet test --no-build` | `dotnet test` after `sfah link` | `sfah test` |
|---|---:|---:|---:|---:|
| First worktree, nothing built | 3449 | 3113 | 3372 | 3696 |
| Second worktree, one line different | 3281 | 3409 | 3709 | 3339 |
| Edit of a method body | 3511 | 3396 | 3699 | 2730 |
| New public method in the lowest project | 3369 | 3517 | 3413 | 3450 |
| Two worktrees at once, nothing built | 5116 | 4916 | 4459 | 4574 |
| Two worktrees at once, an edit in each | 4442 | 4671 | 4492 | 3392 |

## The build and the test host

The test host installs a shop into a database before the first test, and that takes most of a short run. The build part and the test part of the two ways that separate them:

| Seconds | `dotnet build` | `dotnet test --no-build` | `sfah test`, build | `sfah test`, tests | `sfah test`, all but the tests |
|---|---:|---:|---:|---:|---:|
| First worktree, nothing built | 84.5 | 12.5 | 59.2 | 11.6 | 59.2 |
| Second worktree, one line different | 35.7 | 12.8 | 12.1 | 12.1 | 12.1 |
| Edit of a method body | 8.1 | 12.7 | 3.9 | 11.7 | 4.0 |
| New public method in the lowest project | 29.1 | 12.3 | 26.3 | 12.0 | 26.3 |
| Two worktrees at once, nothing built | 110.0 | 12.9 | 73.3 | 12.0 | 73.4 |
| Two worktrees at once, an edit in each | 14.1 | 13.1 | 7.2 | 12.1 | 7.4 |

## The targets

| Case | Target | Measured | |
|---|---|---:|---|
| Edit of a method body, one test | at most 1.5 s on top of the tests | 4.0 s | not met |
| New public method in a low project, one test | at most a third of the stock time | 86 % | not met |
| The same without the test host, against `dotnet build` | | 90 % | |
| First run in a second worktree | at most 5 s on top of the tests | 12.1 s | not met |

## Which projects need MSBuild

Every project with tests of six repositories was run twice without an edit. The first run is always an ordinary build, which is recorded; the second one should do without MSBuild.

| Repository | Projects with tests | Second run without MSBuild | With `dotnet build` | Do not build with the stock SDK here |
|---|---:|---:|---:|---:|
| nopcommerce | 1 | 1 | 0 | 0 |
| jellyfin | 17 | 17 | 0 | 0 |
| quartznet | 6 | 5 | 1 | 0 |
| spectre.console | 2 | 2 | 0 | 0 |
| osu | 20 | 9 | 1 | 10 |
| wasabi | 2 | 2 | 0 | 0 |
| All | 48 | 36 | 2 | 10 |

| Reason | Projects |
|---|---:|
| NETSDK1147: To build this project, the following workloads must be installed: android | 5 |
| NETSDK1147: To build this project, the following workloads must be installed: wasm-tools | 5 |
| osu.Game/FodyWeavers.xsd was written while the build ran | 1 |
| target CoreCompile compiles artifacts/obj/Quartz.Tests.Integration.MixedVersionNode.4.9.2/debug/Quartz.Tests.Integration.MixedVersionNode.dll in a way of its own | 1 |
