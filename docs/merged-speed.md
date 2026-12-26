# Speed of the merged version

Two versions of Software Factory at Home on the same solutions, SDK 11.0.100. "Before" is the commit named above each table, "after" is the code of the passport. Times are seconds of the whole command: the median, the smallest and the largest in parentheses. Every run makes 20 edits in a body and 5 of the other kind, and all of them count. The versions take turns; every round starts with an empty cache and a new daemon, and the packages are already restored.

## nopCommerce

https://github.com/nopSolutions/nopCommerce, commit `3df6794`, src/NopCommerce.sln. Before: `6ced16e`. Runs: 3.

| Step | Before | After | Change |
|---|---|---|---|
| First check, empty cache | 36.0 (33.7–39.7) | 34.5 (34.5–35.0) | −4 % |
| The same code in a second worktree | 0.2 (0.1–0.2) | 0.2 (0.1–0.3) | −17 % |
| Check after an edit in a method body | 0.4 (0.3–0.6) | 0.4 (0.3–0.6) | −5 % |
| Check after a new public method in a project others depend on | 5.2 (4.7–5.6) | 4.9 (4.6–5.4) | −5 % |
| `dotnet build` after `sfah link`, first worktree | 54.0 (50.2–60.0) | 56.8 (54.1–56.9) | +5 % |
| `dotnet build` after `sfah link`, second worktree | 53.1 (50.4–59.7) | 30.6 (29.5–30.9) | −42 % |

Machine: Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64, 2026-12-26. Data and passport: `profiling/results/versions`.

```shell
mise run profile:versions -- --before 6ced16e --runs 3
```

## OrchardCore

https://github.com/OrchardCMS/OrchardCore, commit `61ed016`, OrchardCore.slnx. Before: `a7fa3bc`. Runs: 3.

| Step | Before | After | Change |
|---|---|---|---|
| First check, empty cache | 109.0 (107.3–114.2) | 90.2 (84.6–91.4) | −17 % |
| Check after a new public method in a project others depend on | 25.6 (23.7–28.3) | 24.8 (22.4–28.2) | −3 % |

Machine: Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64, 2026-12-26. Data and passport: `profiling/results/versions`.

```shell
mise run profile:versions -- --before a7fa3bc --project orchardcore --runs 3
```

This page is checked with `mise run profile:versions:report -- --check`.
