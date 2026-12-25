# Cores and memory: calculation and measurements

How long `sfah check` takes when projects do not wait for each other's method bodies and share one core budget, and how much memory the worker of Software Factory at Home holds while it works and when it is idle. How it works is described in [architecture.md](architecture.md).

The tables below are generated from [profiling/results/scheduling](../profiling/results/scheduling). Every file there has a passport with the machine, the code and the command. Nothing was measured on a Mac.

<!-- begin origin -->
Machine: Intel(R) Xeon(R) Processor @ 2.30GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64. SDK 11.0.100. Sources: [OrchardCore](https://github.com/OrchardCMS/OrchardCore/tree/61ed01683a5fa7d5ac9f9bc60cdba3acda0aef84), [eShop](https://github.com/dotnet/eShop/tree/f75cb1d7f56b6a65dbe0eb578a3e8317a542d6bd).
<!-- end origin -->

## Repeating it

```shell
mise run build
dotnet run --file profiling/scheduling.cs -- prepare          # clones the projects and caches their MSBuild plans
dotnet run --file profiling/scheduling.cs -- measure          # several hours; needs Linux, root and cgroup v1
dotnet run --file profiling/scheduling.cs -- report           # rebuilds the tables, report --check only compares
```

`measure` takes the names of single measurements too: `trace`, `headline`, `wakeups`, `real`, `memory`. A cold check here means a new daemon and an empty result cache. The project plan is cached, so MSBuild time is not included.

To calculate a schedule for your own solution, record a trace and pass the number of cores of that machine:

```shell
SFAH_TRACE=trace.tsv SFAH_PARALLEL=1 sfah check App.slnx      # new daemon, empty result cache
dotnet run --file profiling/schedule.cs -- trace.tsv --cores 4 --stages
```

## Edits and memory

OrchardCore on 4 cores with a 6000 MB budget, measured. Three runs: the median, and the lowest and highest in brackets.

<!-- begin headline -->
|  | Seconds | Peak worker memory, GB |
|---|---|---|
| Cold check | 64.4 (62.4–65.4) | 2.51 (2.50–2.56) |
| Body edit in a leaf project | 0.6 (0.6–1.0) | 2.53 (2.49–2.57) |
| Body edit in a base project | 0.7 (0.7–0.8) | 2.53 (2.52–2.55) |
| API edit in a base project | 46.5 (45.6–48.2) | 2.87 (2.87–2.89) |
<!-- end headline -->

Memory here and below is the worker's own pages, without files mapped into it. The budget is a target for the managed heap, and the process can exceed it. MSBuild nodes are not in the budget and are not measured here.

## Server GC and an idle worker

The worker ships with the server GC. It gives up almost nothing of what an idle worker returns after 30 seconds: with the budget at 4000 MB or more, the idle worker is a few dozen megabytes larger than with the workstation GC, with 4 cores and with 12. The cold check and the edits are faster. So the shipped settings stay, without a heap count, `GCConserveMemory` or a region size of our own.

What an idle worker still holds is its caches, not garbage. A budget of 2500 MB makes it drop part of them, and then the idle size depends on when the last eviction happened, more than on the GC. Those rows are single runs and should not be compared closely.

One worker, OrchardCore, gigabytes. A full collection runs when the worker becomes idle; the wait was cut to 5 seconds for these runs. Rows with 12 cores ran on the same 4 real cores: the runtime and the scheduler were told there were 12. They show memory on a bigger machine, not speed. Where there are several runs the number is their median.

<!-- begin memory -->
| GC | Cores | Budget, MB | Runs | Cold check, s | Peak | After the check | Idle | After ten edits | Idle after edits | Edit, s |
|---|---|---|---|---|---|---|---|---|---|---|
| Workstation | 4 | 4000 | 3 | 80 | 2.46 | 2.46 | 1.50 | 2.30 | 1.56 | 1.0 |
| Server (shipped) | 4 | 4000 | 3 | 71 | 2.52 | 2.50 | 1.55 | 2.36 | 1.60 | 0.8 |
| Workstation | 4 | 2500 | 1 | 79 | 1.98 | 1.61 | 1.21 | 1.24 | 0.62 | 1.0 |
| Server (shipped) | 4 | 2500 | 1 | 74 | 1.99 | 1.66 | 1.23 | 1.23 | 0.63 | 0.8 |
| Workstation | 4 | 6000 | 1 | 72 | 2.38 | 2.38 | 1.51 | 2.28 | 1.57 | 0.7 |
| Server (shipped) | 4 | 6000 | 1 | 59 | 2.47 | 2.47 | 1.55 | 2.33 | 1.61 | 0.6 |
| Workstation | 12 | 4000 | 3 | 91 | 2.50 | 2.50 | 1.42 | 2.19 | 1.50 | 0.8 |
| Server (shipped) | 12 | 4000 | 3 | 79 | 2.46 | 2.46 | 1.46 | 2.21 | 1.54 | 0.6 |
| Workstation | 12 | 2500 | 1 | 89 | 2.01 | 1.56 | 0.93 | 1.82 | 1.12 | 0.9 |
| Server (shipped) | 12 | 2500 | 1 | 69 | 2.01 | 1.84 | 1.38 | 1.66 | 1.06 | 0.7 |
| Workstation | 12 | 6000 | 1 | 88 | 2.37 | 2.37 | 1.40 | 2.15 | 1.49 | 0.7 |
| Server (shipped) | 12 | 6000 | 1 | 73 | 2.49 | 2.49 | 1.47 | 2.22 | 1.53 | 0.6 |
<!-- end memory -->

Then three more worktrees of the same solution join, and each gets its own edits, all four at once:

<!-- begin growth -->
| GC | Cores | Budget, MB | After they join | Idle | After ten edits in each | Idle after edits | Peak during edits | Round of four edits, s |
|---|---|---|---|---|---|---|---|---|
| Workstation | 4 | 4000 | 1.89 | 1.58 | 2.99 | 1.65 | 3.09 | 1.9 |
| Server (shipped) | 4 | 4000 | 1.96 | 1.62 | 3.05 | 1.69 | 3.05 | 1.5 |
| Workstation | 4 | 2500 | 0.94 | 0.66 | 0.73 | 0.46 | 1.86 | 2.2 |
| Server (shipped) | 4 | 2500 | 0.98 | 0.67 | 1.74 | 1.15 | 1.83 | 1.4 |
| Workstation | 4 | 6000 | 1.89 | 1.58 | 3.11 | 1.64 | 3.21 | 1.8 |
| Server (shipped) | 4 | 6000 | 1.96 | 1.62 | 3.04 | 1.69 | 3.04 | 1.2 |
| Workstation | 12 | 4000 | 1.82 | 1.52 | 2.91 | 1.56 | 2.99 | 2.0 |
| Server (shipped) | 12 | 4000 | 1.89 | 1.56 | 2.96 | 1.62 | 2.96 | 1.5 |
| Workstation | 12 | 2500 | 1.46 | 1.16 | 1.79 | 1.13 | 1.86 | 1.9 |
| Server (shipped) | 12 | 2500 | 1.43 | 1.09 | 1.62 | 1.04 | 1.88 | 1.4 |
| Workstation | 12 | 6000 | 1.81 | 1.50 | 2.91 | 1.57 | 2.98 | 1.8 |
| Server (shipped) | 12 | 6000 | 1.89 | 1.55 | 2.93 | 1.60 | 2.94 | 1.4 |
<!-- end growth -->

With the real 30 seconds, 4 cores and a 4000 MB budget, followed by one minute of counting wakeups:

<!-- begin idle -->
| GC | Before, GB | After, GB | Returned after, s | Daemon, wakeups/s | Worker, wakeups/s | Together |
|---|---|---|---|---|---|---|
| Workstation | 2.44 | 1.50 | 38 | 0.32 | 1.03 | 1.35 |
| Server (shipped) | 2.46 | 1.55 | 35 | 0.32 | 1.05 | 1.37 |
<!-- end idle -->

## Calculation against real runs

Cold check with a 6000 MB budget, 4-core trace. Runs on 1 and 2 cores use `taskset`.

<!-- begin real -->
| Solution | Cores | Calculated, s | Measured, s | Measured / calculated |
|---|---|---|---|---|
| OrchardCore, 263 projects | 1 | 177.4 | 186.6 (180.2–194.6) | 1.05 |
| OrchardCore, 263 projects | 2 | 88.8 | 105.6 (89.0–108.9) | 1.19 |
| OrchardCore, 263 projects | 4 | 45.5 | 67.3 (66.2–68.6) | 1.48 |
| eShop.Web, 25 projects | 1 | 20.3 | 17.1 (16.7–18.0) | 0.84 |
| eShop.Web, 25 projects | 2 | 10.1 | 13.0 (12.7–13.4) | 1.28 |
| eShop.Web, 25 projects | 4 | 5.1 | 7.2 (6.8–7.5) | 1.41 |
<!-- end real -->

The calculation knows nothing about garbage collection, shared caches and clock speed. It is too optimistic, and the gap grows with the number of cores.

## Expected on a laptop

Calculated only, OrchardCore, cold, seconds. A slow core is assumed to do 0.4 of the work of a fast one. Real times will be longer, at least by the gap above.

<!-- begin laptop -->
|  | 8 cores | 12 cores | 8 fast and 4 slow |
|---|---|---|---|
| Fixed places (a third of the cores), dependents wait for bodies | 53 | 35 | 37 |
| and dependents do not wait for bodies | 52 | 33 | 36 |
| and projects start while cores are idle | 34 | 28 | 31 |
| and the longest path goes first | 33 | 27 | 30 |
| and bodies go after declarations (current) | 30 | 26 | 29 |
<!-- end laptop -->

<!-- begin work -->
The trace holds 178 s of work and its critical path is 20 s (21 s if dependents wait for bodies). The heaviest projects: `OrchardCore.Tests` 38 s, `OrchardCore.Users` 7 s, `OrchardCore.Contents` 6 s.
<!-- end work -->
