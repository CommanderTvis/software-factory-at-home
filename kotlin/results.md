# Kotlin in many worktrees: every measured row

Built by `mise run kotlin:report` from `kotlin/results/`, do not edit. Medians, the fastest and the slowest run in brackets. Memory is the peak of the sum of PSS over all processes: a page shared by several processes counts once. "Before" is the time until the first task: starting Gradle and configuring the build, or the plan for the prototype. Analysis and code generation are summed over modules that compile in parallel, so they can exceed the elapsed time; the prototype does not report them. The conclusions are in [docs/kotlinc-worktrees.md](../docs/kotlinc-worktrees.md).

## Spring service

[ministryofjustice/hmpps-approved-premises-api](https://github.com/ministryofjustice/hmpps-approved-premises-api/tree/86570b99f3f0b082d08cd2e979f29668c6aef363), 1 module, 1,272 files, 80,000 lines without tests. Command: `compileKotlin -x generateCas1Roles`.

| Case | Setup | Runs | Time | CPU time | Peak memory | Before | Analysis | Code generation | Modules compiled | Warnings shown |
|---|---|---|---|---|---|---|---|---|---|---|
| First worktree, from zero | Gradle, no caches | 5 | 52 s (47 s–60 s) | 160 s (147 s–183 s) | 3.0 GB (3.0 GB–3.1 GB) | 7.8 s | 22 s | 16 s | 1 | 648 |
| First worktree, from zero | Gradle, build and configuration cache | 5 | 53 s (49 s–56 s) | 162 s (150 s–173 s) | 3.0 GB (2.9 GB–3.2 GB) | 8.9 s | 21 s | 15 s | 1 | 648 |
| First worktree, from zero | the same, compiler inside Gradle | 5 | 53 s (50 s–56 s) | 165 s (156 s–174 s) | 2.1 GB (2.0 GB–2.9 GB) | 9.0 s | 22 s | 15 s | 1 | 648 |
| First worktree, from zero | the same, isolated projects | 5 | 51 s (48 s–58 s) | 157 s (147 s–177 s) | 3.1 GB (3.0 GB–3.2 GB) | 8.4 s | 21 s | 14 s | 1 | 648 |
| First worktree, from zero | Prototype | 5 | 56 s (52 s–61 s) | 177 s (163 s–195 s) | 1.5 GB (1.5 GB–1.6 GB) | 9.2 s |  |  | 1 | 648 |
| New worktree, one line changed | Gradle, no caches | 5 | 24 s (21 s–26 s) | 70 s (63 s–76 s) | 3.4 GB (3.2 GB–3.5 GB) | 1.8 s | 12 s | 7.7 s | 1 | 648 |
| New worktree, one line changed | Gradle, build and configuration cache | 5 | 25 s (22 s–27 s) | 74 s (64 s–80 s) | 3.5 GB (3.4 GB–3.6 GB) | 2.0 s | 12 s | 7.7 s | 1 | 648 |
| New worktree, one line changed | the same, compiler inside Gradle | 5 | 25 s (24 s–30 s) | 79 s (71 s–98 s) | 2.3 GB (2.2 GB–3.2 GB) | 2.3 s | 12 s | 8.1 s | 1 | 648 |
| New worktree, one line changed | the same, isolated projects | 5 | 24 s (21 s–27 s) | 70 s (63 s–79 s) | 3.5 GB (3.4 GB–3.6 GB) | 1.8 s | 11 s | 7.6 s | 1 | 648 |
| New worktree, one line changed | Prototype | 5 | 1.4 s (1.2 s–1.5 s) | 4.4 s (3.8 s–5.3 s) | 1.7 GB (1.5 GB–1.8 GB) | 0.03 s |  |  | 1 | 648 |
| Next edit inside a function | Gradle, no caches | 5 | 2.6 s (2.3 s–2.8 s) | 7.3 s (6.3 s–7.9 s) | 3.5 GB (3.3 GB–3.8 GB) | 1.5 s | 0.23 s | 0.08 s | 1 | 9 |
| Next edit inside a function | Gradle, build and configuration cache | 5 | 3.4 s (2.9 s–3.7 s) | 8.6 s (7.6 s–9.8 s) | 3.6 GB (3.5 GB–4.0 GB) | 1.8 s | 0.22 s | 0.09 s | 1 | 9 |
| Next edit inside a function | the same, compiler inside Gradle | 5 | 3.0 s (2.9 s–4.4 s) | 8.7 s (7.5 s–14 s) | 2.4 GB (2.3 GB–3.2 GB) | 1.7 s | 0.23 s | 0.10 s | 1 | 9 |
| Next edit inside a function | the same, isolated projects | 5 | 3.2 s (2.8 s–3.6 s) | 8.1 s (7.2 s–9.9 s) | 3.6 GB (3.5 GB–3.7 GB) | 1.7 s | 0.19 s | 0.08 s | 1 | 9 |
| Next edit inside a function | Prototype | 5 | 0.91 s (0.87 s–1.1 s) | 2.9 s (2.7 s–3.5 s) | 1.8 GB (1.5 GB–1.8 GB) | 0.01 s |  |  | 1 | 648 |
| Edit of a function signature | Gradle, no caches | 5 | 2.8 s (2.5 s–3.2 s) | 7.4 s (6.9 s–9.2 s) | 3.6 GB (3.6 GB–3.8 GB) | 1.4 s | 0.49 s | 0.18 s | 1 | 32 |
| Edit of a function signature | Gradle, build and configuration cache | 5 | 2.5 s (2.2 s–2.7 s) | 6.1 s (5.0 s–7.0 s) | 3.7 GB (3.5 GB–4.1 GB) | 0.66 s | 0.48 s | 0.20 s | 1 | 32 |
| Edit of a function signature | the same, compiler inside Gradle | 5 | 2.2 s (2.1 s–3.4 s) | 5.7 s (5.0 s–11 s) | 2.4 GB (2.3 GB–3.2 GB) | 0.59 s | 0.49 s | 0.18 s | 1 | 32 |
| Edit of a function signature | the same, isolated projects | 5 | 2.4 s (2.2 s–2.6 s) | 5.6 s (5.0 s–7.0 s) | 3.7 GB (3.6 GB–3.7 GB) | 0.60 s | 0.43 s | 0.18 s | 1 | 32 |
| Edit of a function signature | Prototype | 5 | 1.5 s (1.3 s–1.8 s) | 4.6 s (4.0 s–6.3 s) | 1.8 GB (1.5 GB–1.9 GB) | 0.01 s |  |  | 1 | 648 |
| Edit with an error in the same file | Gradle, no caches | 5 | 2.0 s (1.8 s–2.2 s) | 5.9 s (4.8 s–6.3 s) | 3.7 GB (3.6 GB–3.8 GB) | 1.3 s | 0.16 s | 0.00 s | 1 | 1 |
| Edit with an error in the same file | Gradle, build and configuration cache | 5 | 1.3 s (1.2 s–1.5 s) | 3.4 s (2.9 s–3.8 s) | 3.7 GB (3.6 GB–4.1 GB) | 0.66 s | 0.19 s | 0.00 s | 1 | 1 |
| Edit with an error in the same file | the same, compiler inside Gradle | 5 | 1.2 s (1.1 s–1.4 s) | 3.6 s (2.8 s–4.0 s) | 2.4 GB (2.3 GB–3.2 GB) | 0.59 s | 0.20 s | 0.00 s | 1 | 1 |
| Edit with an error in the same file | the same, isolated projects | 5 | 1.2 s (1.1 s–1.4 s) | 2.8 s (2.6 s–3.1 s) | 3.7 GB (3.6 GB–3.7 GB) | 0.57 s | 0.16 s | 0.00 s | 1 | 1 |
| Edit with an error in the same file | Prototype | 5 | 0.63 s (0.55 s–0.80 s) | 1.6 s (1.5 s–2.7 s) | 1.6 GB (1.5 GB–1.9 GB) | 0.01 s |  |  | 1 | 1 |
| Edit that breaks other files | Gradle, no caches | 5 | 2.5 s (2.4 s–2.9 s) | 7.1 s (7.0 s–8.4 s) | 3.7 GB (3.7 GB–3.9 GB) | 1.3 s | 0.45 s | 0.06 s | 1 | 10 |
| Edit that breaks other files | Gradle, build and configuration cache | 5 | 1.9 s (1.6 s–2.0 s) | 4.9 s (4.4 s–5.4 s) | 3.7 GB (3.7 GB–4.1 GB) | 0.64 s | 0.47 s | 0.06 s | 1 | 10 |
| Edit that breaks other files | the same, compiler inside Gradle | 5 | 1.6 s (1.5 s–1.9 s) | 4.4 s (4.0 s–5.4 s) | 2.4 GB (2.3 GB–3.2 GB) | 0.57 s | 0.46 s | 0.07 s | 1 | 10 |
| Edit that breaks other files | the same, isolated projects | 5 | 1.7 s (1.6 s–2.0 s) | 4.7 s (4.0 s–5.3 s) | 3.7 GB (3.7 GB–3.8 GB) | 0.57 s | 0.43 s | 0.06 s | 1 | 10 |
| Edit that breaks other files | Prototype | 5 | 11 s (11 s–13 s) | 35 s (33 s–42 s) | 1.9 GB (1.6 GB–1.9 GB) | 0.01 s |  |  | 1 | 1 |
| New worktree, nothing changed | Gradle, no caches | 5 | 19 s (17 s–20 s) | 49 s (43 s–51 s) | 4.2 GB (4.2 GB–4.5 GB) | 1.3 s | 8.5 s | 7.1 s | 1 | 648 |
| New worktree, nothing changed | Gradle, build and configuration cache | 5 | 2.4 s (2.2 s–2.8 s) | 6.1 s (5.4 s–7.3 s) | 3.8 GB (3.7 GB–4.1 GB) | 1.7 s | 0.00 s | 0.00 s | 0 | 0 |
| New worktree, nothing changed | the same, compiler inside Gradle | 5 | 2.2 s (2.1 s–2.7 s) | 5.7 s (5.3 s–7.1 s) | 2.4 GB (2.3 GB–3.3 GB) | 1.6 s | 0.00 s | 0.00 s | 0 | 0 |
| New worktree, nothing changed | the same, isolated projects | 5 | 2.3 s (2.1 s–2.6 s) | 6.1 s (5.4 s–7.0 s) | 3.8 GB (3.7 GB–3.8 GB) | 1.6 s | 0.00 s | 0.00 s | 0 | 0 |
| New worktree, nothing changed | Prototype | 5 | 0.06 s (0.06 s–0.07 s) | 0.07 s (0.06 s–0.17 s) | 1.7 GB (1.3 GB–1.9 GB) | 0.02 s |  |  | 0 | 648 |
| First edit after that | Gradle, no caches | 5 | 2.1 s (1.9 s–2.2 s) | 5.0 s (4.6 s–5.6 s) | 4.3 GB (4.2 GB–4.5 GB) | 1.3 s | 0.17 s | 0.08 s | 1 | 9 |
| First edit after that | Gradle, build and configuration cache | 5 | 3.1 s (2.9 s–3.4 s) | 7.4 s (6.7 s–8.3 s) | 3.8 GB (3.7 GB–4.0 GB) | 1.6 s | 0.20 s | 0.10 s | 1 | 9 |
| First edit after that | the same, compiler inside Gradle | 5 | 2.9 s (2.7 s–3.4 s) | 6.8 s (6.0 s–8.3 s) | 2.4 GB (2.4 GB–3.3 GB) | 1.6 s | 0.16 s | 0.07 s | 1 | 9 |
| First edit after that | the same, isolated projects | 5 | 2.9 s (2.8 s–3.2 s) | 6.7 s (6.1 s–8.3 s) | 3.8 GB (3.7 GB–3.9 GB) | 1.4 s | 0.16 s | 0.06 s | 1 | 9 |
| First edit after that | Prototype | 5 | 0.93 s (0.84 s–1.0 s) | 2.6 s (2.2 s–3.0 s) | 1.7 GB (1.3 GB–1.9 GB) | 0.02 s |  |  | 1 | 648 |
| Two agents at once, each in a new worktree | Gradle, no caches | 5 | 30 s (27 s–31 s) | 90 s (82 s–92 s) | 5.8 GB (5.7 GB–6.1 GB) | 13 s | 6.2 s | 5.9 s | 1 | 648 |
| Two agents at once, each in a new worktree | Gradle, build and configuration cache | 5 | 35 s (32 s–37 s) | 115 s (102 s–117 s) | 5.1 GB (4.8 GB–5.4 GB) | 16 s | 7.5 s | 6.8 s | 1 | 648 |
| Two agents at once, each in a new worktree | the same, compiler inside Gradle | 5 | 61 s (57 s–74 s) | 212 s (197 s–259 s) | 5.0 GB (4.5 GB–5.4 GB) | 1.8 s | 11 s | 9.8 s | 1 | 648 |
| Two agents at once, each in a new worktree | the same, isolated projects | 5 | 34 s (31 s–37 s) | 107 s (100 s–119 s) | 5.1 GB (4.8 GB–5.3 GB) | 1.9 s | 8.7 s | 7.5 s | 1 | 648 |
| Two agents at once, each in a new worktree | Prototype | 5 | 1.1 s (1.1 s–1.2 s) | 3.7 s (3.6 s–4.4 s) | 1.7 GB (1.5 GB–1.9 GB) | 0.02 s |  |  | 1 | 648 |

## detekt

[detekt/detekt](https://github.com/detekt/detekt/tree/d8ea649f0970a2b0b2ecdfd5e95d17a700220550), 39 modules, 658 files, 44,000 lines without tests. Command: `compileKotlin`.

the same, isolated projects: the project does not build.

| Case | Setup | Runs | Time | CPU time | Peak memory | Before | Analysis | Code generation | Modules compiled | Warnings shown |
|---|---|---|---|---|---|---|---|---|---|---|
| First worktree, from zero | Gradle, no caches | 5 | 67 s (64 s–73 s) | 215 s (205 s–236 s) | 4.6 GB (4.5 GB–5.0 GB) | 24 s | 52 s | 34 s | 34 | 0 |
| First worktree, from zero | Gradle, build and configuration cache | 5 | 69 s (66 s–70 s) | 221 s (212 s–226 s) | 4.7 GB (4.6 GB–4.8 GB) | 24 s | 53 s | 33 s | 34 | 0 |
| First worktree, from zero | the same, compiler inside Gradle | 5 | 70 s (69 s–71 s) | 222 s (220 s–226 s) | 2.7 GB (2.6 GB–2.8 GB) | 25 s | 58 s | 34 s | 34 | 0 |
| First worktree, from zero | Prototype | 5 | 69 s (67 s–71 s) | 224 s (218 s–230 s) | 2.6 GB (2.6 GB–2.6 GB) | 36 s |  |  | 34 | 0 |
| New worktree, one line changed | Gradle, no caches | 5 | 28 s (26 s–29 s) | 94 s (87 s–97 s) | 5.6 GB (5.4 GB–5.9 GB) | 7.5 s | 24 s | 15 s | 34 | 0 |
| New worktree, one line changed | Gradle, build and configuration cache | 5 | 5.6 s (5.4 s–5.8 s) | 16 s (16 s–16 s) | 4.8 GB (4.7 GB–4.9 GB) | 2.0 s | 0.43 s | 0.21 s | 1 | 0 |
| New worktree, one line changed | the same, compiler inside Gradle | 5 | 6.2 s (6.1 s–6.5 s) | 20 s (19 s–21 s) | 2.7 GB (2.7 GB–2.8 GB) | 2.3 s | 0.50 s | 0.25 s | 1 | 0 |
| New worktree, one line changed | Prototype | 5 | 0.71 s (0.65 s–0.92 s) | 2.2 s (2.0 s–3.2 s) | 1.8 GB (1.6 GB–2.3 GB) | 0.04 s |  |  | 1 | 0 |
| Next edit inside a function | Gradle, no caches | 5 | 3.5 s (3.3 s–3.9 s) | 8.8 s (8.3 s–11 s) | 4.7 GB (4.6 GB–5.2 GB) | 1.1 s | 0.21 s | 0.10 s | 1 | 0 |
| Next edit inside a function | Gradle, build and configuration cache | 5 | 1.7 s (1.6 s–1.9 s) | 4.9 s (4.4 s–5.8 s) | 4.9 GB (4.8 GB–4.9 GB) | 0.69 s | 0.22 s | 0.13 s | 1 | 0 |
| Next edit inside a function | the same, compiler inside Gradle | 5 | 1.6 s (1.6 s–1.7 s) | 4.6 s (4.4 s–5.2 s) | 2.8 GB (2.7 GB–2.9 GB) | 0.69 s | 0.30 s | 0.14 s | 1 | 0 |
| Next edit inside a function | Prototype | 5 | 0.53 s (0.51 s–0.56 s) | 1.6 s (1.6 s–1.7 s) | 1.8 GB (1.7 GB–1.9 GB) | 0.02 s |  |  | 1 | 0 |
| Edit of a function signature | Gradle, no caches | 5 | 4.4 s (4.4 s–4.8 s) | 12 s (12 s–13 s) | 4.9 GB (4.7 GB–5.2 GB) | 1.1 s | 0.51 s | 0.30 s | 28 | 0 |
| Edit of a function signature | Gradle, build and configuration cache | 5 | 3.5 s (3.3 s–3.6 s) | 11 s (10 s–12 s) | 4.9 GB (4.8 GB–5.0 GB) | 0.64 s | 0.64 s | 0.37 s | 28 | 0 |
| Edit of a function signature | the same, compiler inside Gradle | 5 | 3.2 s (3.0 s–3.3 s) | 10 s (9.5 s–11 s) | 2.8 GB (2.8 GB–2.9 GB) | 0.66 s | 0.65 s | 0.36 s | 28 | 0 |
| Edit of a function signature | Prototype | 5 | 1.7 s (1.7 s–1.8 s) | 5.6 s (5.6 s–5.9 s) | 1.9 GB (1.8 GB–1.9 GB) | 0.02 s |  |  | 28 | 0 |
| Edit with an error in the same file | Gradle, no caches | 5 | 3.1 s (2.9 s–3.5 s) | 8.0 s (6.6 s–8.7 s) | 4.9 GB (4.8 GB–5.3 GB) | 1.1 s | 0.16 s | 0.00 s | 1 | 0 |
| Edit with an error in the same file | Gradle, build and configuration cache | 5 | 1.3 s (1.3 s–1.4 s) | 3.4 s (3.2 s–3.6 s) | 4.9 GB (4.8 GB–5.0 GB) | 0.62 s | 0.19 s | 0.00 s | 1 | 0 |
| Edit with an error in the same file | the same, compiler inside Gradle | 5 | 1.3 s (1.3 s–1.4 s) | 3.6 s (3.3 s–3.8 s) | 2.8 GB (2.8 GB–2.9 GB) | 0.62 s | 0.21 s | 0.00 s | 1 | 0 |
| Edit with an error in the same file | Prototype | 5 | 0.34 s (0.33 s–0.38 s) | 0.98 s (0.96 s–1.1 s) | 1.9 GB (1.8 GB–1.9 GB) | 0.02 s |  |  | 1 | 0 |
| Edit that breaks other files | Gradle, no caches | 5 | 3.4 s (3.3 s–3.7 s) | 8.7 s (8.2 s–9.8 s) | 5.0 GB (4.8 GB–5.3 GB) | 1.1 s | 0.34 s | 0.10 s | 1 | 0 |
| Edit that breaks other files | Gradle, build and configuration cache | 5 | 1.6 s (1.6 s–1.7 s) | 4.3 s (4.2 s–4.5 s) | 5.0 GB (4.9 GB–5.0 GB) | 0.59 s | 0.41 s | 0.11 s | 1 | 0 |
| Edit that breaks other files | the same, compiler inside Gradle | 5 | 1.6 s (1.5 s–1.7 s) | 4.6 s (4.2 s–4.8 s) | 2.8 GB (2.8 GB–2.9 GB) | 0.64 s | 0.44 s | 0.13 s | 1 | 0 |
| Edit that breaks other files | Prototype | 5 | 1.1 s (1.1 s–1.2 s) | 3.4 s (3.4 s–3.7 s) | 1.9 GB (1.8 GB–2.0 GB) | 0.02 s |  |  | 1 | 0 |
| New worktree, nothing changed | Gradle, no caches | 5 | 22 s (21 s–23 s) | 70 s (67 s–74 s) | 6.4 GB (6.2 GB–6.8 GB) | 6.2 s | 16 s | 13 s | 34 | 0 |
| New worktree, nothing changed | Gradle, build and configuration cache | 5 | 4.2 s (4.2 s–4.5 s) | 11 s (11 s–11 s) | 5.0 GB (4.9 GB–5.1 GB) | 1.9 s | 0.00 s | 0.00 s | 0 | 0 |
| New worktree, nothing changed | the same, compiler inside Gradle | 5 | 4.2 s (4.1 s–4.4 s) | 12 s (11 s–12 s) | 2.8 GB (2.8 GB–3.0 GB) | 1.9 s | 0.00 s | 0.00 s | 0 | 0 |
| New worktree, nothing changed | Prototype | 5 | 0.06 s (0.05 s–0.06 s) | 0.08 s (0.07 s–0.09 s) | 1.9 GB (1.8 GB–2.0 GB) | 0.03 s |  |  | 0 | 0 |
| First edit after that | Gradle, no caches | 5 | 2.9 s (2.6 s–2.9 s) | 6.5 s (5.7 s–7.0 s) | 5.7 GB (5.4 GB–6.0 GB) | 0.99 s | 0.13 s | 0.10 s | 1 | 0 |
| First edit after that | Gradle, build and configuration cache | 5 | 1.5 s (1.3 s–1.6 s) | 3.7 s (3.2 s–3.8 s) | 5.1 GB (4.9 GB–5.1 GB) | 0.60 s | 0.18 s | 0.11 s | 1 | 0 |
| First edit after that | the same, compiler inside Gradle | 5 | 1.4 s (1.3 s–1.6 s) | 3.9 s (3.1 s–4.5 s) | 2.8 GB (2.8 GB–3.0 GB) | 0.61 s | 0.20 s | 0.13 s | 1 | 0 |
| First edit after that | Prototype | 5 | 0.43 s (0.43 s–0.52 s) | 1.3 s (1.2 s–1.5 s) | 1.9 GB (1.8 GB–2.0 GB) | 0.02 s |  |  | 1 | 0 |
| Two agents at once, each in a new worktree | Gradle, no caches | 5 | 45 s (44 s–45 s) | 158 s (154 s–158 s) | 8.0 GB (7.9 GB–8.2 GB) | 7.4 s | 23 s | 18 s | 34 | 0 |
| Two agents at once, each in a new worktree | Gradle, build and configuration cache | 5 | 19 s (19 s–22 s) | 55 s (53 s–61 s) | 5.9 GB (5.8 GB–6.0 GB) | 2.3 s | 0.37 s | 0.23 s | 1 | 0 |
| Two agents at once, each in a new worktree | the same, compiler inside Gradle | 5 | 24 s (24 s–25 s) | 66 s (65 s–67 s) | 3.8 GB (3.7 GB–3.9 GB) | 2.0 s | 0.48 s | 0.35 s | 1 | 0 |
| Two agents at once, each in a new worktree | Prototype | 5 | 0.53 s (0.48 s–0.60 s) | 1.9 s (1.7 s–2.2 s) | 1.9 GB (1.8 GB–2.0 GB) | 0.02 s |  |  | 1 | 0 |
