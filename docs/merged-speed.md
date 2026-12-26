# Speed of the merged version

Two versions of Software Factory at Home on the same solutions, SDK 11.0.100. "Before" is the commit named above each table, "after" is the code of the passport. Times are seconds of the whole command: the median, the smallest and the largest in parentheses. Every run makes 20 edits in a body and 5 of the other kind, and all of them count. The versions take turns; every round starts with an empty cache and a new daemon, and the packages are already restored.

## nopCommerce

https://github.com/nopSolutions/nopCommerce, commit `3df6794`, src/NopCommerce.sln. Before: `a7fa3bc`. Runs: 3.

| Step | Before | After | Change |
|---|---|---|---|
| First check, empty cache | 34.5 (32.7–35.8) | 30.0 (29.1–30.5) | −13 % |
| The same code in a second worktree | 0.1 (0.1–0.3) | 0.1 (0.1–0.2) | 0 % |
| Check after an edit in a method body | 0.3 (0.3–0.5) | 0.3 (0.3–0.5) | −3 % |
| Check after a new public method in a project others depend on | 4.9 (4.5–6.2) | 4.6 (4.4–5.7) | −7 % |
| `dotnet build` after `sfah link`, first worktree | 51.3 (51.1–53.3) | 52.4 (52.2–53.8) | +2 % |
| `dotnet build` after `sfah link`, second worktree | 28.1 (27.2–28.4) | 28.3 (27.2–29.1) | +1 % |

Machine: Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64, 2026-12-26. Data and passport: `profiling/results/versions`.

```shell
mise run profile:versions -- --before a7fa3bc --project nopcommerce --runs 3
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
