# What counts as little, fixed before the first measurement

Committed before any checker was run. Not to be changed after the results are known; a correction goes below as a dated note.

## Threshold

Checking 30 worktrees of a project is **little** if all of these hold for the same tool with its default number of threads:

- **At rest.** The memory held by all 30, averaged over time, is under 1 GB when each worktree is checked once every 5 minutes. For a one-shot command the average is `30 x peak x seconds / 300`, which is an upper bound because the peak does not last for the whole check. For a watcher or a language server it is `30 x kept memory`.
- **Speed.** One check from scratch takes under 5 s on the measuring machine.
- **Burst.** Four checks at the same moment need under 4 GB, a quarter of a 16 GB laptop.

Sharing between worktrees **would still save a lot** if eight checks at the same moment do not fit in 16 GB (12 GB usable, 4 GB stay with the system and the agents), or if a check after an edit inside one function takes 5 s or more. Everything between is **in between** and is named so.

A tool counts for a project only if it reports the same errors as TypeScript 7 there. The verdict for a project is given twice: for TypeScript 7, and for the best tool that counts. 1 GB is 1024 MB.

## Projects

Three open repositories, one per size. Size is the number of lines in the TypeScript files that the check loads, without `node_modules` and without the compiler's own library files.

| Size | Lines | Candidates in this order |
|---|---|---|
| small | under 100,000 | honojs/hono v5.0.5, date-fns/date-fns v4.4.0 |
| medium | 100,000 to 500,000 | typeorm/typeorm 1.1.4, microsoft/playwright v1.66.1 |
| large | over 1,000,000 | microsoft/vscode 1.151.1 |

The versions are the newest release tags on 25 December 2026. The first candidate is taken that falls in its size range, installs without running install scripts, and whose main `tsconfig.json` TypeScript 7 accepts without configuration errors. A skipped candidate is listed with the reason. Speed and memory are no reason to skip.

## Notes added later

Written after the results, the numbers above are unchanged. The first candidate of each size was taken, none was skipped. The main `tsconfig.json` of Hono only lists other configuration files, so `tsconfig.spec.json` is checked, the one that Hono's own `test` command checks. That choice is in the harness commit, before the measurements.
