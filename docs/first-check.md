# The first check, and every check an agent waits for

How long `sfah check` takes next to the standard compiler doing the same work, where the time goes, and which checks cannot be finished within five seconds.

Everything on this page except the table marked "calculated" was measured on a Linux VM with four cores. Nothing was measured on a Mac. Every cell is the median, with the smallest and the largest run in brackets.

## Repeating it

```shell
mise run build
mise run profile:firstcheck -- prepare         # downloads the projects, builds the other side and the variants
mise run profile:firstcheck -- measure         # all tables, about five hours
mise run profile:firstcheck:report             # rebuilds the tables on this page; --check only compares
```

Subjects: `Microsoft.CodeAnalysis.CSharp` as a single project, eShop.Web and OrchardCore; the table by phase uses OrchardCore, nopCommerce and Wasabi Wallet. In the first one, references to neighbours are replaced with a finished assembly, and in two comments the word `<include` is broken up, because with it the worker kept no root when this was measured (`profiling/firstcheck/roslyn.patch`).

"Stock" is the compiler of SDK 11.0.100 as shipped, with its own runtime settings. It gets the same arguments, checks four projects at once in one process, shares metadata between them like the compiler server, and stops at the same point: diagnostics and reference assemblies, no IL. It does not start MSBuild. Neither do we in the comparison: the project plan is known to both sides. "Before" is the worker of commit `156a1d6`.

## A cold start against the standard compiler

A new process on both sides, nothing about this code in any cache. Seconds.

<!-- table cold -->
|  | stock, wall | before, wall | now, wall | stock, CPU | before, CPU | now, CPU | now, CPU with work after the answer | runs |
|---|---|---|---|---|---|---|---|---|
| Microsoft.CodeAnalysis.CSharp, 1 project, green | 16 (15–19) | 15 (14–16) | 11 (9.9–12) | 53 (46–62) | 48 (46–51) | 39 (34–40) | 45 (40–47) | 5 |
| Microsoft.CodeAnalysis.CSharp, 1 project, one error | 17 (16–18) | 23 (21–24) | 12 (11–13) | 56 (51–57) | 77 (71–82) | 40 (36–46) | 48 (44–54) | 5 |
| eShop.Web, 25 projects, green | 4.4 (4.1–4.5) | 7.5 (7.4–8.1) | 4.1 (4.1–4.4) | 14 (13–14) | 25 (25–27) | 13 (13–14) | 18 (14–19) | 5 |
| eShop.Web, 25 projects, one error | 4.5 (4.1–5.2) | 7.8 (7.5–8.5) | 4.3 (4.0–5.0) | 15 (14–17) | 26 (25–29) | 13 (12–16) | 19 (13–21) | 5 |
| OrchardCore, 260 projects, green | 83 (79–85) | 67 (61–77) | 49 (49–51) | 259 (248–267) | 220 (201–258) | 162 (158–164) | 171 (165–171) | 5 |
| OrchardCore, 260 projects, one error | 82 (76–86) | 69 (63–73) | 48 (46–62) | 251 (237–275) | 226 (210–245) | 158 (150–210) | 168 (157–213) | 5 |

Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64; 2026-12-26. Data: `profiling/results/firstcheck/cold.tsv`, passport next to it.
<!-- end -->

On eShop.Web the difference from stock is within the spread of the runs: read it as "no slower", not as "faster".

CPU time after the answer is mostly .NET recompiling hot methods on a background thread. The stock process exits and never pays for it. Counted with it, a green first check of eShop.Web takes more CPU than stock.

## A warm process against the standard compiler

The worker was warmed with `sfah check --no-cache`, which leaves no results, no roots and no shared metadata, and then checked the code for the first time. Stock repeated the same work in one process and dropped its metadata before the last repeat, which is the one compared. Three runs for OrchardCore. Seconds.

<!-- table warm -->
|  | stock, wall | now, wall | now with PGO on, wall | stock, CPU | now, CPU | now with PGO on, CPU | runs |
|---|---|---|---|---|---|---|---|
| Microsoft.CodeAnalysis.CSharp, 1 project, full check without the cache, cold | 16 (16–17) | 13 (12–17) | 13 (12–14) | 52 (50–57) | 44 (41–58) | 45 (44–47) | 5 |
| Microsoft.CodeAnalysis.CSharp, 1 project, full check without the cache, warm | 15 (10–22) | 5.6 (5.1–7.5) | 17 (8.6–21) | 52 (35–81) | 22 (21–29) | 67 (33–81) | 5 |
| Microsoft.CodeAnalysis.CSharp, 1 project, first check, warm process | 8.7 (8.3–16) | 5.5 (5.2–5.7) | 8.2 (7.9–9.0) | 30 (29–52) | 20 (19–21) | 30 (29–33) | 5 |
| eShop.Web, 25 projects, full check without the cache, cold | 4.3 (4.1–4.8) | 5.4 (5.3–5.9) | 6.2 (5.9–6.4) | 14 (14–15) | 18 (18–20) | 21 (20–22) | 5 |
| eShop.Web, 25 projects, full check without the cache, warm | 3.7 (2.9–3.9) | 2.9 (2.3–4.0) | 6.5 (3.1–8.0) | 14 (11–15) | 14 (11–16) | 28 (15–34) | 5 |
| eShop.Web, 25 projects, first check, warm process | 4.1 (3.9–4.3) | 2.0 (1.9–2.2) | 2.7 (2.6–4.6) | 16 (15–17) | 6.2 (6.1–6.7) | 9.0 (8.7–16) | 5 |
| OrchardCore, 260 projects, full check without the cache, cold | 73 (73–85) | 63 (57–64) | 96 (96–99) | 226 (221–255) | 195 (176–202) | 312 (307–314) | 3 |
| OrchardCore, 260 projects, full check without the cache, warm | 31 (26–36) | 49 (45–55) | 44 (41–46) | 99 (74–115) | 140 (129–153) | 125 (116–153) | 3 |
| OrchardCore, 260 projects, first check, warm process | 27 (26–30) | 35 (32–40) | 29 (29–32) | 76 (74–83) | 106 (100–120) | 90 (89–101) | 3 |

Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64; 2026-12-26. Data: `profiling/results/firstcheck/warm.tsv`, passport next to it.
<!-- end -->

This table was measured before bodies were bound ahead of generators. The next section has the newer numbers for OrchardCore and looks for the cause.

`--no-cache` gives every project its own copy of all metadata on purpose, so that it depends on nothing shared. On a large solution this costs more than stock with shared metadata. It is the command for doubts, not the first check.

## Where a warm first check spends its time

Two things made OrchardCore slower than stock.

The first is one generator. `ShapeFactoryGenerator`, from OrchardCore itself, asks what every call in a project means, so it binds every method body that contains a call. Roslyn runs generators on one thread, and `OrchardCore.Tests`, the largest project, comes last, when little else is left to run. Stock pays the same price. Now the worker binds the bodies of the next files on free cores while the generator works ([architecture.md](architecture.md)). The column "bodies bound on one thread" is the same worker without that.

The second is dynamic PGO. Stock uses it and we do not, because it makes the first checks of a new worker much slower. A process that has compiled a large solution several times gets faster code from it. The last two columns swap the setting on both sides. So on OrchardCore and nopCommerce a warm first check as shipped is still slower than stock, and with the same PGO setting on both sides it is not. Wasabi Wallet is the opposite case: after three repeats stock is still running instrumented code.

nopCommerce has the same shape with another cause. Razor turns the 791 views of `Nop.Web` into code one by one, and all plugins wait for that project. The time is spent in Razor's own code, in stock too, and running a generator's own code on several threads would no longer be what `csc` does, so we left it. Binding ahead changes nothing there, nor in Wasabi Wallet, where no generator runs for long.

A stage also counts the time it waits for a free thread. Small plugins of nopCommerce spend up to 3 seconds in "declare" because they start while the bodies of `Nop.Web` are still being checked. Stock starts them later.

Both sides get the same arguments, generators and four cores, run no analyzers and write no IL. The worker is warmed with three full checks without the cache, stock with three repeats. Rows of stages are sums over projects that ran side by side, so they do not add up to the wall time. Projects and generators are listed if some side spent 3 seconds on them. Memory is the peak over the whole life of the worker, warm-up included.

<!-- table phases -->
OrchardCore, 260 projects, 3 runs:

| s | stock | now | now, bodies bound on one thread | now with PGO on | stock with PGO off |
|---|---|---|---|---|---|
| whole check, wall | 28 (27–29) | 31 (30–32) | 32 (31–33) | 27 (27–28) | 32 (31–33) |
| whole check, CPU | 82 (77–84) | 104 (102–107) | 100 (96–101) | 92 (90–94) | 88 (85–89) |
| worker peak, MB |  | 3491 (3277–3555) | 3359 (3264–3364) | 3378 (3293–3598) |  |
| all projects: read | 7.3 (7.2–8.1) | 6.9 (6.2–8.3) | 6.9 (6.5–7.1) | 6.3 (6.0–7.4) | 7.3 (6.6–7.5) |
| all projects: generate | 35 (33–36) | 25 (22–26) | 37 (35–37) | 21 (20–23) | 38 (38–40) |
| all projects: declare | 8.1 (7.6–8.3) | 7.3 (6.8–7.4) | 5.6 (5.5–6.9) | 6.2 (6.1–7.7) | 8.6 (8.5–9.4) |
| all projects: bodies | 16 (15–18) | 16 (16–17) | 16 (16–17) | 13 (12–14) | 19 (18–19) |
| all projects: reference | 2.8 (2.7–3.0) | 3.5 (2.7–3.7) | 2.6 (2.4–3.1) | 2.9 (2.4–5.1) | 3.2 (2.6–3.4) |
| generator ShapeFactoryGenerator | 23 (22–25) | 11 (10–11) | 26 (25–27) | 9.5 (8.5–9.5) | 27 (27–28) |
| OrchardCore.Tests: generate | 9.6 (9.1–9.7) | 4.5 (4.5–5.1) | 14 (14–16) | 3.7 (3.5–3.8) | 12 (12–12) |
| OrchardCore.Demo: generate |  | 3.7 (3.7–3.7) |  | 2.6 (2.6–2.6) |  |
| OrchardCore.Tests: bodies | 2.7 (2.6–2.7) | 3.7 (3.5–3.7) | 3.6 (3.5–3.6) | 3.0 (2.7–3.4) | 3.1 (3.1–3.4) |

nopCommerce, 3 runs:

| s | stock | now | now, bodies bound on one thread | now with PGO on | stock with PGO off |
|---|---|---|---|---|---|
| whole check, wall | 12 (12–12) | 14 (14–14) | 14 (14–14) | 13 (13–13) | 14 (14–15) |
| whole check, CPU | 38 (38–39) | 42 (41–43) | 43 (42–43) | 40 (40–43) | 39 (38–40) |
| worker peak, MB |  | 2736 (2442–3080) | 2623 (2353–3090) | 2687 (2640–2691) |  |
| all projects: read | 1.3 (1.1–1.4) | 1.1 (1.1–1.6) | 1.4 (1.3–2.5) | 1.2 (1.0–1.3) | 1.5 (1.3–1.6) |
| all projects: generate | 3.8 (3.7–4.6) | 4.6 (4.6–5.4) | 4.7 (4.6–5.4) | 4.6 (4.5–7.6) | 4.5 (4.3–4.5) |
| all projects: declare | 3.3 (3.0–3.5) | 6.1 (3.1–12) | 9.9 (9.2–9.9) | 2.9 (2.7–5.5) | 3.6 (3.6–3.6) |
| all projects: bodies | 7.7 (7.5–7.8) | 9.1 (8.8–9.1) | 9.2 (8.6–9.3) | 7.9 (7.6–8.2) | 9.3 (9.0–9.4) |
| all projects: reference | 1.2 (1.0–1.3) | 0.6 (0.6–0.6) | 0.6 (0.6–0.8) | 0.5 (0.5–0.7) | 0.9 (0.9–1.1) |
| Nop.Web: bodies | 3.5 (3.4–3.6) | 4.0 (3.7–4.4) | 4.1 (3.8–4.6) | 3.7 (3.5–3.9) | 4.2 (3.9–4.2) |
| Nop.Web: generate | 2.9 (2.8–3.4) | 3.6 (3.4–3.6) | 3.4 (3.4–3.5) | 3.3 (3.2–3.5) | 3.4 (3.4–3.4) |
| Nop.Plugin.Payments.PayPalCommerce: declare |  | 3.1 (3.1–3.1) | 3.3 (3.1–3.6) |  |  |
| Nop.Plugin.Misc.Zettle: declare |  |  | 3.3 (3.2–3.5) | 3.0 (3.0–3.0) |  |
| Nop.Plugin.Tax.Avalara: declare |  | 3.1 (3.1–3.1) | 3.5 (3.5–3.5) |  |  |
| Nop.Plugin.Misc.RFQ: declare |  |  | 3.5 (3.5–3.5) |  |  |
| Nop.Plugin.Payments.PayPalCommerce: generate |  |  |  | 3.2 (3.2–3.2) |  |
| Nop.Tests: declare |  | 3.2 (3.2–3.2) |  |  |  |

Wasabi Wallet, 3 runs:

| s | stock | now | now, bodies bound on one thread | now with PGO on | stock with PGO off |
|---|---|---|---|---|---|
| whole check, wall | 11 (11–11) | 3.8 (3.7–3.8) | 3.8 (3.8–4.0) | 7.0 (7.0–7.3) | 4.7 (3.9–4.7) |
| whole check, CPU | 36 (35–36) | 13 (13–13) | 13 (13–14) | 24 (24–25) | 16 (13–16) |
| worker peak, MB |  | 705 (687–833) | 708 (688–723) | 705 (680–878) |  |
| all projects: read | 0.9 (0.9–1.0) | 0.4 (0.4–0.5) | 0.5 (0.4–0.7) | 1.3 (1.3–1.5) | 0.4 (0.3–0.5) |
| all projects: generate | 1.4 (1.3–1.6) | 0.6 (0.6–0.8) | 0.6 (0.6–0.6) | 1.8 (1.8–2.0) | 0.5 (0.4–0.6) |
| all projects: declare | 1.2 (1.1–1.2) | 0.6 (0.4–0.7) | 0.6 (0.5–0.8) | 1.5 (1.2–2.1) | 0.6 (0.4–0.6) |
| all projects: bodies | 7.9 (7.9–8.0) | 3.0 (2.7–3.1) | 3.0 (2.8–3.2) | 5.9 (5.4–6.9) | 3.5 (3.1–3.5) |
| all projects: reference | 1.2 (1.2–1.2) | 0.4 (0.4–0.4) | 0.4 (0.4–0.5) | 0.7 (0.7–0.8) | 0.3 (0.3–0.5) |

Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5796 X64; 2026-12-27. Data: `profiling/results/firstcheck/phases.tsv`, passport next to it.
<!-- end -->

## Every case an agent waits for

`sfah check` as a user runs it, MSBuild included where it is needed. "Restart" means a new worker: the daemon was restarted or an idle worker was stopped. A branch switch changes one declaration and one method body; the branch is made up for the test.

<!-- table cases -->
| wall, s | Microsoft.CodeAnalysis.CSharp, 1 project | eShop.Web, 25 projects | OrchardCore, 260 projects |
|---|---|---|---|
| first ever, with MSBuild | 13 (12–15) | 9.3 (8.9–10) | 84 (80–101) |
| restart, unchanged | 0.3 (0.3–0.3) | 0.4 (0.4–0.5) | 1.9 (1.9–2.1) |
| restart, body edit | 2.9 (2.7–3.1) | 1.3 (1.1–1.3) | 3.3 (3.2–3.5) |
| body edit | 0.3 (0.2–0.3) | 0.1 (0.1–0.1) | 0.9 (0.8–0.9) |
| restart, body edit in a big type | 5.9 (5.8–6.1) | 2.3 (2.1–2.4) | 3.3 (3.3–3.8) |
| body edit in a big type | 2.4 (2.2–2.5) | 0.5 (0.5–0.6) | 0.9 (0.9–1.1) |
| restart, API edit in a base project | 9.9 (9.2–11) | 3.0 (2.8–3.1) | 58 (57–64) |
| API edit in a base project | 4.9 (4.3–5.2) | 0.9 (0.8–1.0) | 51 (49–54) |
| new worktree | 0.1 (0.1–0.1) | 0.1 (0.1–0.2) | 0.6 (0.5–0.6) |
| new worktree, body edit | 0.2 (0.1–0.2) | 0.0 (0.0–0.1) | 0.6 (0.6–0.7) |
| branch switch | 4.8 (4.5–5.3) | 0.5 (0.4–0.5) | 53 (49–53) |
| branch switch back | 0.0 (0.0–0.0) | 0.0 (0.0–0.1) | 0.4 (0.4–0.5) |

5 runs or more in every cell. Worker memory after the last case, idle: Microsoft.CodeAnalysis.CSharp 967 MB, eShop.Web 500 MB, OrchardCore 3880 MB.

Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64; 2026-12-26. Data: `profiling/results/firstcheck/cases.tsv`, passport next to it.
<!-- end -->

Over five seconds on this machine:

- The first check ever. MSBuild has to describe the projects, and everything has to be bound once. The next section has the shares.
- An API edit in the base project of a large solution. Almost every project has to be looked at again, and generators run again in each of them.
- The Roslyn project after a restart with an edit in `Binder`, a type spread over more than a hundred files, or in `Symbol`, which most files mention.

## Where the time goes

Projects one at a time, so that CPU time belongs to its stage. The last column runs on one thread and is a floor for the whole check on any number of cores.

<!-- table stages -->
| CPU, s | read | restore | generate | declare | bodies | reference | the slowest generators, wall |
|---|---|---|---|---|---|---|---|
| Microsoft.CodeAnalysis.CSharp, 1 project, first check | 1.9 |  | 0.5 | 3.5 | 27 | 0.0 | Microsoft.CodeAnalysis.CSharp, 1 runs: 0.5 |
| Microsoft.CodeAnalysis.CSharp, 1 project, restart, body edit in a big type | 0.2 | 2.4 | 0.6 | 1.2 | 5.1 | 0.0 | Microsoft.CodeAnalysis.CSharp, 1 runs: 0.5 |
| Microsoft.CodeAnalysis.CSharp, 1 project, restart, API edit in a base project | 0.1 | 2.2 | 0.5 | 4.3 | 15 | 0.0 | Microsoft.CodeAnalysis.CSharp, 1 runs: 0.5 |
| eShop.Web, 25 projects, first check | 1.1 |  | 2.8 | 1.3 | 4.6 | 0.3 | Identity.API, 1 runs: 0.5 |
| eShop.Web, 25 projects, restart, body edit in a big type | 0.3 |  | 1.0 | 0.1 | 0.7 | 0.1 | Catalog.API, 1 runs: 0.9 |
| eShop.Web, 25 projects, restart, API edit in a base project | 0.7 | 0.2 | 1.8 | 1.0 | 2.1 | 0.2 | WebApp, 1 runs: 0.5 |
| OrchardCore, 260 projects, first check | 9.4 |  | 51 | 11 | 48 | 2.9 | OrchardCore.Tests, 1 runs: 12 |
| OrchardCore, 260 projects, restart, body edit in a big type | 0.1 | 0.1 | 1.0 | 0.0 | 0.2 | 0.0 | OrchardCore.Abstractions, 1 runs: 1.0 |
| OrchardCore, 260 projects, restart, API edit in a base project | 6.1 | 8.0 | 46 | 22 | 23 | 7.9 | OrchardCore.Tests, 1 runs: 12 |

Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64; 2026-12-26. Data: `profiling/results/firstcheck/calculated.tsv`, passport next to it.
<!-- end -->

In OrchardCore the generators of `OrchardCore.Tests` alone take longer than the five seconds we want, and they need the assemblies of almost all other projects first. With a live root the same edit runs them twice: once before the root turns out to be unsuitable and once in the full check. Removing the second run would help, but five seconds need generators that keep their results between checks.

## One change at a time

A cold check, everything else as shipped. "2 cores" and "1 core" limit the process with `taskset`; for the single project this shows how well one project uses several cores.

<!-- table factors -->
Microsoft.CodeAnalysis.CSharp, 1 project:

|  | wall | CPU | JIT time | methods compiled | GC pauses |
|---|---|---|---|---|---|
| shipped | 10 (9.5–11) | 36 (33–39) | 1.3 | 13.1 k | 0.5 |
| IL instead of machine code | 12 (12–14) | 41 (41–47) | 4.3 | 34.9 k | 0.5 |
| early tiering: no delay, 30 calls | 9.3 (8.9–9.6) | 33 (31–35) | 9.3 | 26.3 k | 0.5 |
| early tiering: no delay, 3000 calls | 8.3 (8.1–8.7) | 29 (28–30) | 6.6 | 20.9 k | 0.5 |
| dynamic PGO on | 14 (13–15) | 49 (47–52) | 2.3 | 13.8 k | 0.5 |
| tiered compilation off | 11 (10–11) | 35 (33–36) | 2.5 | 6.2 k | 0.5 |
| quick JIT for loops off | 10 (10–11) | 35 (33–35) | 2.0 | 11.3 k | 0.5 |
| workstation GC | 14 (13–14) | 42 (39–46) | 2.2 | 13.0 k | 1.9 |
| non-concurrent GC | 11 (10–11) | 37 (34–38) | 1.5 | 13.0 k | 0.5 |
| thread stacks of 1.5 MB, not 8 MB | 11 (10–12) | 37 (35–40) | 1.5 | 13.1 k | 0.5 |
| nothing recorded for reuse | 10 (9.5–11) | 36 (33–39) | 1.5 | 13.2 k | 0.5 |
| 2 cores | 17 (17–20) | 33 (32–38) | 2.7 | 13.6 k | 0.9 |
| 1 core | 33 (33–35) | 33 (33–35) | 1.7 | 12.6 k | 1.7 |

eShop.Web, 25 projects:

|  | wall | CPU | JIT time | methods compiled | GC pauses |
|---|---|---|---|---|---|
| shipped | 4.4 (4.0–4.9) | 14 (12–15) | 2.6 | 19.8 k | 0.3 |
| IL instead of machine code | 5.3 (5.3–7.3) | 17 (17–23) | 6.6 | 42.2 k | 0.3 |
| early tiering: no delay, 30 calls | 4.6 (4.6–5.5) | 15 (15–19) | 7.2 | 28.0 k | 0.3 |
| early tiering: no delay, 3000 calls | 4.9 (4.6–5.1) | 16 (15–17) | 6.6 | 26.7 k | 0.3 |
| dynamic PGO on | 4.6 (4.4–4.8) | 15 (14–15) | 2.7 | 19.8 k | 0.3 |
| tiered compilation off | 4.8 (4.3–5.3) | 15 (13–17) | 5.2 | 9.9 k | 0.3 |
| quick JIT for loops off | 4.5 (4.2–4.6) | 14 (13–14) | 3.9 | 17.1 k | 0.3 |
| workstation GC | 5.4 (5.0–5.5) | 16 (15–16) | 2.7 | 19.8 k | 0.9 |
| non-concurrent GC | 4.2 (3.9–4.2) | 13 (12–13) | 2.4 | 19.8 k | 0.3 |
| thread stacks of 1.5 MB, not 8 MB | 4.2 (3.9–4.7) | 13 (12–15) | 2.4 | 19.9 k | 0.3 |
| nothing recorded for reuse | 4.2 (4.0–4.5) | 13 (12–14) | 2.6 | 19.8 k | 0.3 |
| 2 cores | 7.3 (7.1–7.7) | 12 (12–12) | 2.1 | 19.9 k | 0.5 |
| 1 core | 10 (10–11) | 10 (10–11) | 1.6 | 19.8 k | 0.7 |

Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64; 2026-12-26. Data: `profiling/results/firstcheck/factors.tsv`, passport next to it.
<!-- end -->

What we took from this:

- Dynamic PGO stays off and the worker is shipped as machine code.
- Early optimization helps a large project and slows down a small solution a little. The daemon turns it on when the saved roots contain a large project. The first check ever does not have it yet.
- Server GC pays off. The size of thread stacks and the recording of dependencies cost nothing that can be measured.

Three more savings are not in the table, because they are changes of the code and are part of the difference from "before": identical analyzers of different projects are loaded once, a red answer is confirmed by binding again only the places with errors, and work that only later checks need is done after the answer.

## Other machines, calculated

Not measured. `profiling/schedule.cs` replays the recorded stages on a different number of cores. It knows nothing about garbage collection, shared caches and clock speed, and on four cores it is optimistic by up to a third ([scheduling.md](scheduling.md)). A slow core is assumed to do 0.4 of the work of a fast one. Without MSBuild.

<!-- table calculated -->
| calculated, s | 1 cores | 2 cores | 4 cores | 8 cores | 12 cores | 8 fast and 4 slow |
|---|---|---|---|---|---|---|
| Microsoft.CodeAnalysis.CSharp, 1 project, first check | 33 | 17 | 9.4 | 5.4 | 4.1 | 4.8 |
| Microsoft.CodeAnalysis.CSharp, 1 project, restart, body edit in a big type | 7.1 | 5.2 | 4.2 | 3.7 | 3.6 | 3.6 |
| Microsoft.CodeAnalysis.CSharp, 1 project, restart, API edit in a base project | 20 | 12 | 7.3 | 5.2 | 4.5 | 4.9 |
| eShop.Web, 25 projects, first check | 11 | 5.5 | 2.7 | 1.6 | 1.4 | 1.5 |
| eShop.Web, 25 projects, restart, body edit in a big type | 3.7 | 2.4 | 1.8 | 1.6 | 1.5 | 1.5 |
| eShop.Web, 25 projects, restart, API edit in a base project | 7.0 | 3.8 | 2.2 | 1.7 | 1.6 | 1.6 |
| OrchardCore, 260 projects, first check | 126 | 63 | 33 | 22 | 20 | 23 |
| OrchardCore, 260 projects, restart, body edit in a big type | 8.7 | 4.8 | 2.9 | 2.0 | 1.7 | 1.9 |
| OrchardCore, 260 projects, restart, API edit in a base project | 114 | 58 | 35 | 25 | 22 | 24 |

Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64; 2026-12-26. Data: `profiling/results/firstcheck/calculated.tsv`, passport next to it.
<!-- end -->
