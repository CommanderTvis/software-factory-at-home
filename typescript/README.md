# Measuring TypeScript checkers

What this answers: how much memory and time it takes to check 30 worktrees of one TypeScript project with the checkers that exist today. The answer is in [docs/typescript.md](../docs/typescript.md), every row is in [results.md](results.md), and the limits were fixed beforehand in [threshold.md](threshold.md).

```shell
mise run typescript:measure                       # measure again: Linux x64 with cgroup v1, root, 16 GB, several hours
mise run typescript:measure -- --csharp           # count the lines of the C# project used for comparison
mise run typescript:report                        # rebuild both documents
mise run typescript:report -- --check             # check that they match the data
```

A short trial: `mise run typescript:measure -- --subject hono --runs 1 --out /tmp/try`. It writes no passport, so the report does not accept its data.

## What is run

The checkers come from npm at the exact versions in `tools/package-lock.json`, without install scripts. The projects and the edits are in `subjects.json`; packages are installed with pnpm from the project's own lockfile, also without install scripts. VS Code also needs the declarations of Electron, which its own install script would download: the harness downloads the same file and compares it with the checksum from the VS Code repository. Two git worktrees are made of each project. Everything lives in `~/.cache/sfah-typescript`, another place is set by `SFAH_TYPESCRIPT_WORK`.

The programs are started directly. The `tsc` and `tsrs` commands from npm are small Node scripts that replace themselves with the same programs.

One round goes through all tools and cases, then the next round starts, so a slow minute of the machine does not hit one tool only. A round before the first warms the disk cache and is not recorded.

| Case | What happens |
|---|---|
| `scratch` | a check of the first worktree, nothing saved from before |
| `second` | the same in the second worktree right after it |
| `pair` | both worktrees at the same moment |
| `checkers1`, `single` | one checker thread; one thread for everything (`--checkers 1`, `--singleThreaded`, in bun `--threads 1`) |
| `body`, `type` | a check without saved state after an edit inside one function, and after a new optional member of a central interface |
| `breaking` | the same with a required member, which causes errors in other files |
| `incremental-first` | a check with `--incremental` that saves its state for the first time |
| `incremental-copied` | the second worktree, never checked with `--incremental`, starts from a copy of the state file of the first |
| `incremental-same` | the first worktree again, nothing changed |
| `incremental-body`, `incremental-body-again` | the first and the second edit inside the same function |
| `incremental-type`, `incremental-breaking` | the edits above with `--incremental` |

`watch`, `lsp` and `tsserver` are the modes that stay in memory: the watcher, the language server, and the server of TypeScript 6. A language server is asked for the errors of one file, not of the project. At the end each of them gets a file with a type error and has to report it, otherwise the run stops.

## What the columns mean

- `seconds`: until the last process of the case ends. `cpu_s`: processor time of the whole cgroup.
- `peak_rss_mb`: the kernel's own peak (`VmHWM`), for a pair the sum of two. `peak_pss_mb`: for the pair, the largest sum of PSS at one moment, where shared pages count once.
- `left`: processes that remain after the command.
- `errors`, `errors_sha`: the number of errors, and a hash of their files, positions and codes. Texts are not compared.
- `kept_*` is taken 5 s after the first answer, `rested_*` after 15 more seconds without work. `own` is private memory, `files` is the program itself, which all copies share.
- `status`: `oom` means the 14 GB limit of the cgroup was reached, `heap` that Node ran out of its 12 GB heap.
