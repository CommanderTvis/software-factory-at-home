# Speed of the merged version

Two versions of Software Factory at Home on nopCommerce (https://github.com/nopSolutions/nopCommerce, commit `3df6794`, src/NopCommerce.sln), SDK 11.0.100. "Before" is commit `6ced16e`, the last one without relocated builds. "After" is the code of the passport. Times are seconds of the whole command: the median of 3 runs, the smallest and the largest in parentheses. The versions take turns; every round starts with an empty cache and a new daemon, and the packages are already restored.

| Step | Before | After | Change |
|---|---|---|---|
| First check, empty cache | 35.8 (33.7–37.5) | 34.5 (34.4–37.9) | −4 % |
| The same code in a second worktree | 0.2 (0.1–0.2) | 0.2 (0.2–0.2) | −21 % |
| Check after an edit in a method body | 0.6 (0.5–0.6) | 0.5 (0.5–0.5) | −16 % |
| Check after a new public method in `Nop.Services` | 5.0 (4.9–5.7) | 5.5 (5.0–5.6) | +11 % |
| `dotnet build` after `sfah link`, first worktree | 52.4 (52.3–60.3) | 56.4 (54.1–58.3) | +8 % |
| `dotnet build` after `sfah link`, second worktree | 49.6 (49.4–60.0) | 27.6 (25.3–28.4) | −44 % |

Machine: Intel(R) Xeon(R) Processor @ 2.10GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64, 2026-12-26. Data and passport: `profiling/results/versions`.

```shell
mise run profile:versions -- --before 6ced16e --runs 3
mise run profile:versions:report -- --check
```
