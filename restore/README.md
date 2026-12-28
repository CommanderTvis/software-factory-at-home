# Checks and measurements of `sfah restore`

The engine is in `src/restore/`. The result of the work here is one page: [docs/restore.md](../docs/restore.md). It is built from `results/`, never by hand:

    mise run restore:report
    mise run restore:report -- --check

| Program | Task | What it does |
|---|---|---|
| `verify.cs` | `restore:verify` | compares all written files and packages with `dotnet restore` on the repositories of `subjects.tsv` |
| `mutate.cs` | `restore:mutate` | the same on random changes of generated solutions; `-- --planted` tests the check itself with the bugs of `planted/` |
| `together.cs` | `restore:together` | many worktrees at once, killed restores |
| `private.cs` | `restore:private` | a feed that wants a password, with `provider.cs` as the credential provider |
| `measure.cs` | `restore:measure` | the four cases, on the solutions and version changes of `changes.tsv` |
| `rivals.cs` | `restore:rivals` | the same cases for uv and Bun, on the package lists of `rivals/` |
| `bytes.cs` | `restore:bytes` | which part of the downloaded packages a build needs |
| `report.cs` | `restore:report` | writes the page |

`mirror.cs` is the local proxy that keeps the answers of the feeds, and `trace.cs` records the steps of `dotnet restore`. With parameters a program is a trial and writes no table; without them it writes its table and a passport, and refuses if the code is not committed.

Clones, packages and answers go to `artifacts/restore`, or to the folder in `SFAH_RESTORE_LAB`. That needs about 60 GB.
