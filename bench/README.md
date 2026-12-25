# Bench: what moving to sfah gives

`mise run bench` prepares N worktrees of an open source project, runs the same step in all of them at once and writes a row to `bench/results`: stock to `stock.tsv`, sfah to `sfah-<version>.tsv`. `mise run bench:report` prints the tables. The conclusions for users are in `docs/ROI.md`.

```shell
mise run bench                                          # the stock compiler, everything in turn, several hours
mise run bench -- --repos eshop --variants shared --n 1 --rounds 1 --out /tmp/try.tsv   # a short trial
mise run build && mise run bench -- --compiler sfah     # the sfah column
```

It needs Linux with cgroup v1 (the `memory` and `cpuacct` controllers), root, and network access on the first run. The working folder is `~/.cache/sfah-bench`; `BENCH_WORK` sets another one. Disk space: N × (sources + `bin` and `obj`).

## Updating docs/ROI.md for a new version of sfah

```shell
mise run build && mise run bench:roi -- --measure
```

The command measures sfah on eShop and Quartz.NET, measures stock if this machine has no stock numbers yet, and rewrites the tables in `docs/ROI.md`. All of it takes several hours. The same command continues an interrupted measurement: it skips finished runs. `--repos eshop --max-n 8` makes it shorter; without `--measure` the tables are built from what is already recorded.

The sfah version is the last commit that changed `src`, `worker`, `roslyn` or `Cargo.lock`. Numbers of different versions live in different files and never mix. The command does not touch the text around the tables. If that text was written for another version, a warning appears above the tables: reread the conclusions and correct the line `<!-- conclusions for version … -->`.

## Steps

Every run starts with clean worktrees and no build servers. The servers live until the end of the run, as they do for people.

| step | what happens |
|---|---|
| `first` | the first build of a fresh worktree including restore; the servers are only starting. NuGet packages are already downloaded |
| `first-warm` | the same again: the worktree is clean again, but the servers are warm from the previous build |
| `noop` | a build without edits |
| `leaf-body` | a method body edit in a project nothing depends on |
| `root-body` | a method body edit in the project most others depend on |
| `root-api` | a new public method in the same place |
| `undo` | that method is removed: the compiler has already seen this file content |
| `leaf-file` | a new file with a class in the leaf project |
| `root-file` | a new file with a public class in the root project |
| `leaf-red` | an edit with a type error in the leaf project. The right answer here is code 1 and CS0029 |

The last three steps run after all rounds of the others, so earlier numbers stay comparable.

Every worktree and round has its own edits. Projects, commits and edit locations are set in `repos.toml`.

## Variants

| compiler | variant | command |
|---|---|---|
| stock | `shared` | `dotnet build <solution>`: one compiler server for all worktrees, which is the default |
| stock | `no-analyzers` | same as `shared` with `-p:RunAnalyzers=false`: `sfah check` does not run analyzers, and this variant separates their cost from the gain of sfah |
| stock | `per-worktree` | the same with `-p:SharedCompilationId=<own>`: a server for each worktree |
| stock | `no-server` | the same with `-p:UseSharedCompilation=false` |
| stock | `project` | `dotnet build <changed project>`: projects that depend on it are not checked |
| sfah | `check` | `sfah check <solution>` |
| sfah | `build` | `dotnet build <solution>` after `sfah link` |
| sfah | `project` | `sfah check <changed project>`, the pair of stock `project` |

MSBuild nodes work with their defaults in all variants. `sfah link` writes to the bench folder; user settings do not change. The daemon runs with default settings and does not receive `SFAH_*` variables. The budget it chose is recorded in the results file on a line starting with `#`.

Every sfah run starts with an empty cache and a new daemon.

## When a run does not count

The bench stops with a nonzero code if a step returned the wrong exit code, a check saw zero projects or fewer than before, an edit was answered entirely from the cache, or a build after `sfah link` went to the stock `csc`. The row of such a step gets the status `failed` and stays out of the tables.

## Numbers

- `wall_s`: time of the slowest worktree. `walls_s`: time of each one.
- `cpu_s`: CPU time of the whole cgroup during the step, servers included.
- `mem_peak_mb`: peak of anonymous and mapped memory of the cgroup, sampled every 0.1 s. A shared page is counted once.
- `total_peak_mb`: the peak including the page cache. The kernel gives it back on demand, so this is an upper bound.
- `mem_after_mb`: memory of the servers that remain after the step.
- `disk_mb`: how much space `bin` and `obj` of one worktree took.
- `projects`, `cached`: how many projects all worktrees checked together and how many of them came from the cache. For `build` these are compiler calls.
- `cache_mb`: size of the sfah folder on disk, one for all worktrees.
- `steal_pct`: share of time the hypervisor took from the VM. A large share spoils the measurement.
- `status`: `oom` means the kernel killed a process at the memory limit, `timeout` that the step did not fit in `--limit`, `disk` that N trees do not fit on the disk. After that the variant is not run with a larger N.

Numbers from different VMs are not compared: the .NET garbage collector picks its heap size by the CPU cache. That is why `report.py` prints a table per machine, and `stock-control.tsv` repeats stock on the VM where sfah was measured.
