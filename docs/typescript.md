# TypeScript with 30 worktrees: is there anything left to win?

**Up to about 290,000 lines, no: with TypeScript 7 one check takes under a second and 448 MB, and 30 worktrees, each checked once in 5 minutes, need 38 MB on average. For a project the size of VS Code, 4.7 million lines, it is not little: one check takes 7.1 GB and 18 s, and two at once did not fit in 14 GB.**

A type checker reads the whole project and reports type errors without producing any output files. An agent runs it after its edits. Thirty agents in thirty git worktrees, which are almost identical copies of one project, each run their own.

| Project | Checker | One check | Peak memory | 30 worktrees, average | 4 at once | 8 at once | By our threshold |
|---|---|---|---|---|---|---|---|
| Hono, 86,000 lines | TypeScript 7 | 0.75 s | 445 MB | 33 MB | 1.6 GB | 3.1 GB | little |
| Hono, 86,000 lines | bun check | 0.47 s | 179 MB | 8 MB | 628 MB | 1.2 GB | little |
| TypeORM, 290,000 lines | TypeScript 7 | 0.84 s | 448 MB | 38 MB | 1.7 GB | 3.4 GB | little |
| TypeORM, 290,000 lines | bun check | 0.42 s | 154 MB | 6 MB | 534 MB | 1.0 GB | little |
| VS Code, 4.7 million lines | TypeScript 7 | 18 s | 7.1 GB | 12 GB | 28 GB | 57 GB | a lot to save |
| VS Code, 4.7 million lines | bun check | 8.8 s | 1.6 GB | 1.4 GB | 6.0 GB | 12 GB | a lot to save |

The second row of a project is the checker that does best there by the same threshold. The time and the peak are measured, the rest is calculated. The average assumes that each worktree is checked once in 5 minutes: `30 x peak x seconds / 300`. [The threshold](../typescript/threshold.md) was committed before the first measurement: "little" is under 1 GB on average, under 5 s per check and under 4 GB for four checks at once; "a lot to save" means that eight at once do not fit in 16 GB with 4 GB left for the system, or that a check after a small edit takes 5 s or more.

`bun check` on VS Code is right at the border of "a lot": eight checks need 12,317 MB against a limit of 12,288 MB, which is less than the spread of the measurement. It is not little by any of the three conditions.

## What this means for us

There is no point in our doing TypeScript for projects like the first two. A straight line between TypeORM and VS Code puts the end of "little" for TypeScript 7 at roughly 670,000 lines. That is an estimate from two points; nothing in between was measured.

For very large projects sharing would save a lot compared with TypeScript 7. But much of that can be had today without us, by changing the checker: `bun check --incremental` rechecks VS Code after an edit inside a function in 0.14 s with 155 MB, and a new worktree can start from a copy of the first one's state file (0.97 s, 1.3 GB). What stays expensive even there is a change of a widely used type: 4.6 s, 1.2 GB, or 9.2 s, 1.5 GB when it breaks many files. Watchers and language servers cost far more, see below.

## After an edit

With `--incremental` a checker saves its results to a file and next time rechecks only what the edit can affect. VS Code, time and peak memory:

| Checker | Without saved state | First edit in a function | Next edit there | New member in a widely used type | Second worktree with a copied state file |
|---|---|---|---|---|---|
| TypeScript 7 | 17 s, 7.4 GB | 23 s, 7.9 GB | 5.0 s, 4.4 GB | 22 s, 8.0 GB | 4.7 s, 4.1 GB |
| tsrs | 6.9 s, 2.6 GB | 7.7 s, 2.7 GB | 1.2 s, 1.9 GB | 7.0 s, 2.7 GB | 1.0 s, 1.8 GB |
| tsrs --fast | 5.5 s, 2.5 GB | 8.5 s, 3.2 GB | 4.6 s, 2.5 GB | 8.7 s, 3.2 GB | 1.1 s, 1.8 GB |
| bun check | 7.8 s, 1.6 GB | 0.14 s, 155 MB | 0.13 s, 155 MB | 4.6 s, 1.2 GB | 0.97 s, 1.3 GB |

In the two smaller projects no edit takes longer than 1.3 s with any of these checkers. With TypeScript 7 and tsrs the first edit after a fresh state file costs as much as a full check, the next ones are cheaper.

Nothing is reused between worktrees by itself: a check of the second worktree right after the first takes the same time and memory. A copied state file does carry over with all of these checkers, but only if someone copies it.

## Many checks at once

Multiplying is right: two checks at the same moment took 91–99% of twice the memory of one. They share only the program file, and their peaks do not always coincide. Everything in this table is calculated from one check and the pair.

| Project | Checker | 30 at once | Fit in 16 GB | Fit in 24 GB | Last of 8 done, 8 cores | 14 cores | Last of 30 done, 8 cores | 14 cores |
|---|---|---|---|---|---|---|---|---|
| TypeORM | TypeScript 7 | 13 GB | 28 | 46 | 3.0 s | 1.7 s | 11 s | 6.4 s |
| TypeORM | bun check | 3.7 GB | 96 | 161 | 1.5 s | 0.87 s | 5.7 s | 3.3 s |
| VS Code | TypeScript 7 | 212 GB | 1 | 2 | 64 s | 37 s | 240 s | 137 s |
| VS Code | tsrs | 75 GB | 4 | 7 | 22 s | 13 s | 83 s | 47 s |
| VS Code | tsrs --fast | 73 GB | 4 | 8 | 21 s | 12 s | 79 s | 45 s |
| VS Code | bun check | 45 GB | 7 | 13 | 34 s | 20 s | 129 s | 74 s |

"Fit" leaves 4 GB to the system and the agents. For TypeScript 7 on VS Code there is no measured pair, so its memory is simply multiplied. The wait is an estimate: checks times processor seconds, divided by the cores, and never less than one check alone. It ignores memory limits and assumes that a laptop core is as fast as ours. Real pairs on our 4 cores took from 3% less to 34% more than the formula says, so with many checks expect longer waits.

Fewer threads save little memory and cost much time: with one checker thread TypeScript 7 takes 42 s, 6.7 GB on VS Code instead of 18 s, 7.1 GB.

## What stays in memory

After a one-shot command nothing: no process is left. A watcher (`--watch`) and a language server stay. A language server loads the project but checks only the files that are open, so it does not answer "does the project still compile". Bun's checker has neither mode. Memory of one is measured after 20 s without work, 30 are calculated:

| Project | Checker | Watcher | 30 watchers | Language server | 30 language servers |
|---|---|---|---|---|---|
| Hono | TypeScript 7 | 457 MB | 13 GB | 158 MB | 4.1 GB |
| Hono | tsrs | 233 MB | 6.2 GB | 68 MB | 1.4 GB |
| TypeORM | TypeScript 7 | 500 MB | 14 GB | 246 MB | 6.6 GB |
| TypeORM | tsrs | 241 MB | 6.4 GB | 176 MB | 4.6 GB |
| VS Code | TypeScript 7 | 7.4 GB | 222 GB | 3.4 GB | 102 GB |
| VS Code | tsrs | 3.4 GB | 100 GB | 2.1 GB | 63 GB |

Thirty of either are above our 1 GB limit in every project, even the small one. Agents should run the one-shot command.

## Next to C#

| What | Time | Memory | Time per 100,000 lines | Memory per 100,000 lines |
|---|---|---|---|---|
| C#, standard compiler, one worktree | 21 s | 729 MB | 3.8 s | 133 MB |
| C#, Software Factory at Home, first worktree | 11 s | 706 MB | 2.1 s | 129 MB |
| C#, Software Factory at Home, second worktree | 0.37 s | 852 MB | 0.07 s | 155 MB |
| TypeScript 7, Hono | 0.75 s | 445 MB | 0.87 s | 517 MB |
| TypeScript 7, TypeORM | 0.84 s | 448 MB | 0.29 s | 155 MB |
| TypeScript 7, VS Code | 18 s | 7.1 GB | 0.37 s | 153 MB |

The C# rows come from [profiling/results/areas/roslyn-body.summary.tsv](../profiling/results/areas/roslyn-body.summary.tsv): the C# compiler project, 548,000 lines, errors only, on a 4-core cloud machine of the same kind, but in another run and maybe on another processor (see its passport). They are not like for like: other projects, another language, and memory taken from the cgroup instead of the process. The last C# row is the memory of the daemon with both worktrees, and the time of the second one only. For 30 worktrees of Quartz.NET the worker of Software Factory at Home held 334 MB of live heap ([reuse.md](reuse.md)).

## How it was measured

Intel(R) Xeon(R) Processor @ 2.30GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64, with a 14 GB limit for the checkers. 5 runs per row, medians here, the spread is in [results.md](../typescript/results.md). Memory of one check is the kernel's peak RSS; for the pair it is PSS, where shared pages count once. The disk cache is warm. The projects were chosen [by a rule fixed beforehand](../typescript/threshold.md): [Hono](https://github.com/honojs/hono/tree/v5.0.5), [TypeORM](https://github.com/typeorm/typeorm/tree/1.1.4), [VS Code](https://github.com/microsoft/vscode/tree/1.151.1).

TypeScript 7.1.2 is Microsoft's compiler in Go. [tsrs](https://github.com/oxc-project/tsrs) 7.1.0 is a port of it to Rust; `--fast` is its own preset that its README recommends. `bun check` in Bun 1.5.0 is also a port of the Go compiler, made by the Bun team and built into Bun ([its license file](https://github.com/oven-sh/bun/blob/bun-v1.5.0/LICENSE.md) says so); it does not run or contain tsc or tsrs.

All of them reported the same errors as TypeScript 7 in every project, also after an edit that breaks other files (53 errors in Hono, 64 errors in TypeORM, 1015 errors in VS Code), with `--incremental` and without. TypeScript 6, the last version in JavaScript, is what people had before: 8.2 s, 1.0 GB for Hono, 8.3 s, 943 MB for TypeORM, and VS Code did not fit in a 12 GB heap. It does not count for Hono, where it misses the 4 errors that version 7 reports.

To repeat: `mise run typescript:measure`, then `mise run typescript:report`. Details are in [typescript/README.md](../typescript/README.md).

## What it does not show

Three projects are three points, and the time depends on how a project uses types, not only on its lines. Each is checked as one program; repositories split into many `tsconfig.json` files were not measured. Nothing was measured on a Mac. How often agents really check is assumed. More than two checks at once were never run. The edits are artificial: one body, one interface.
