# Bench: what moving to Software Factory at Home gives

`mise run bench` prepares N worktrees of an open source project, runs the same step in all of them at once and writes a row to `bench/results`: stock to `stock.tsv`, Software Factory at Home to `sfah-<version>.tsv`. `mise run bench:report` prints the tables. The conclusions for users are in `docs/ROI.md`.

```shell
mise run bench                                          # the stock compiler, everything in turn, several hours
mise run bench -- --repos eshop --variants shared --n 1 --rounds 1 --out /tmp/try.tsv   # a short trial
mise run build && mise run bench -- --compiler sfah     # the Software Factory at Home column
```

It needs Linux with cgroup v1 (the `memory` and `cpuacct` controllers), root, and network access on the first run. The working folder is `~/.cache/sfah-bench`; `BENCH_WORK` sets another one. Disk space: N × (sources + `bin` and `obj`).

## Updating docs/ROI.md

```shell
mise run bench:roi -- --measure     # from a clean clone to the data and the document, several hours
mise run bench:roi                  # rebuild the document from the recorded data, no measuring
mise run bench:roi -- --check       # fail if the document does not match the data
```

The first command builds Software Factory at Home, measures it on eShop and Quartz.NET, measures stock if this machine has no stock numbers yet, and rebuilds the document. The same command continues an interrupted measurement: it skips finished runs. `--repos eshop --max-n 8` makes it shorter. Commit your code first: a measurement of uncommitted code is refused.

The document is built from `bench/roi.template.md`. No measured number is typed there: an expression such as `{{wait eshop check 1 leaf-file}}` is replaced by the value from the data. The list of expressions is in `bench/lib/Roi.cs`.

The version is the last commit that changed `src`, `worker`, `roslyn` or `Cargo.lock`. Numbers of different versions live in different files and never mix. Words such as "faster" do not update by themselves. When the data is of another version than the text, the document says so: reread the template and set `WrittenFor` in `bench/lib/Roi.cs`.

`mise run bench:agent` records the memory of the agent process that runs it, for the section on how many agents fit. That section is calculated in `bench/lib/Capacity.cs`; its assumptions are listed in the document.

## Passports

Next to each data file lies `<data>.run.json`. The bench writes it together with the rows: the command, date, machine, hashes of the code and the bench, project commits, SDK, number of runs and SHA-256 of the data. Rows reach the file one whole run at a time, so an interrupted measurement loses only the current run. The reports skip a file without a passport and refuse a file that has changed since it was measured.

`"reconstructed": "yes"` marks data measured before passports existed; `evidence` lists what proves its origin. `stock.tsv` was measured by an earlier version of this bench, written in Python, which is no longer in the repository. The steps it has in common with the current bench are the same.

`sfah-<version>.worker.tsv` holds the memory of the daemon's worker after each step.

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
| stock | `no-analyzers` | same as `shared` with `-p:RunAnalyzers=false`: the measured version of `sfah check` did not run analyzers yet, and this variant separates their cost from the gain of Software Factory at Home |
| stock | `per-worktree` | the same with `-p:SharedCompilationId=<own>`: a server for each worktree |
| stock | `no-server` | the same with `-p:UseSharedCompilation=false` |
| stock | `project` | `dotnet build <changed project>`: projects that depend on it are not checked |
| sfah | `check` | `sfah check <solution>` |
| sfah | `build` | `dotnet build <solution>` after `sfah link` |
| sfah | `project` | `sfah check <changed project>`, the pair of stock `project` |

MSBuild nodes work with their defaults in all variants. `sfah link` writes to the bench folder; user settings do not change. The daemon runs with default settings and does not receive `SFAH_*` variables. The budget it chose is recorded in the results file on a line starting with `#`.

Every run of Software Factory at Home starts with an empty cache and a new daemon.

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
- `cache_mb`: size of the Software Factory at Home folder on disk, one for all worktrees.
- `steal_pct`: share of time the hypervisor took from the VM. A large share spoils the measurement.
- `status`: `oom` means the kernel killed a process at the memory limit, `timeout` that the step did not fit in `--limit`, `disk` that N trees do not fit on the disk. After that the variant is not run with a larger N.

Numbers from different VMs are not compared: the .NET garbage collector picks its heap size by the CPU cache. That is why the report prints a table per machine, and `stock-control.tsv` repeats stock on the VM where Software Factory at Home was measured.

The bench is built before it runs, without a compiler server or MSBuild nodes: otherwise its own would live next to the measured ones (`bench/tool.sh`).

## The stock compiler's output cache

`mise run bench:cache` measures the file cache that the stock compiler has but leaves off (`ROSLYN_CACHE_PATH`), with and without `PathMap`, in two worktrees one after the other. It takes about three hours; `-- --repos eshop:1 --out /tmp/try.tsv` is a short trial. The data go to `bench/results/stock-cache/`. `mise run bench:cache:report` builds [docs/stock-cache.md](../docs/stock-cache.md) from them, and `-- --check` compares the document with the data.
