# Precompiled Roslyn: measured, not shipped

The .NET SDK ships its compiler precompiled to machine code (crossgen2, ReadyToRun). We tried the same for our Roslyn and the worker. It is not in the build: with TieredPGO on, a cold check gets no faster, and the archive triples.

Measured on 2026-12-25, Linux x64, 4 cores, 16 GB, SDK 11.0.100, Quartz.NET `12c8a259` (49 projects), project plans already cached. Each number is the median of three runs.

| seconds | IL, PGO on (today) | precompiled, PGO on | IL, PGO off | precompiled, PGO off |
|---|---|---|---|---|
| cold check of the solution, new daemon | 85.1 | 96.4 | 52.4 | 53.2 |
| the same check again | 0.1 | 0.5 | 0.1 | 0.1 |
| then an edit in `Quartz` | 8.2 | 12.9 | 5.7 | 5.7 |
| new daemon, results cached, edit in `Quartz` | 29.6 | 21.3 | 18.7 | 17.4 |
| second edit, 5 s later | 3.0 | 8.3 | 1.8 | 2.0 |
| worker peak after the cold check, MB | 2072 | 2060 | 2099 | 2034 |

The PGO on and PGO off runs of the first three rows and the memory row were separate batches. In the edit rows, "IL, PGO off" was also a separate batch.

With PGO on, a precompiled method that becomes hot is first replaced with an instrumented version. That cost lands on the edits right after the first check. Lowering `TC_CallCountingDelayMs` or `TieredPGO_ScalableCountThreshold`, or setting `TieredPGO_InstrumentedTierAlwaysOptimized`, did not remove it.

In one run of 40 edits in a row, the last 20 took a median of 1.29 s with IL and 1.21 s precompiled, both with PGO on, and 1.45 s precompiled with PGO off. So PGO does pay off in a long-lived worker, but the whole run was shorter without it: 78 s against 91 s and 89 s. IL with PGO off was not measured over 40 edits.

Archives, MB (10^6 bytes), without and with precompiled code:

| platform | IL | precompiled |
|---|---|---|
| linux-x64 | 8.3 | 25.3 |
| linux-arm64 | 8.2 | 23.9 |
| windows-x64 | 8.3 | 25.0 |
| windows-arm64 | 8.2 | 23.8 |

A working implementation is in the git history, commit "Roslyn и воркер в машинном коде, свой для каждой платформы", reverted by the next one. It cross-compiles for all five platforms with crossgen2 pinned by SHA-256. With it, a newer runtime patch (10.0.16, 11.0.1) keeps using the machine code. On another major version the runtime sends more methods to the JIT, and the answers were still right on our sample.
