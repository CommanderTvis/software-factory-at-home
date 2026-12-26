# How often do agents build for nothing

A study with real Claude Code sessions. The result is one page: [docs/agent-builds.md](../docs/agent-builds.md). The rules were written before the sessions: [RULES.md](RULES.md).

Rebuild the page and the tables from the committed data, then check that they match it:

    mise run agents:report
    mise run agents:report -- --check

Measure everything again. This takes many hours, needs Linux with cgroups, root, 4 cores, 16 GB and a signed-in `claude`, and spends its limits. Build `sfah` first with `mise run build`, and remove `agents/results/replay.tsv` and `agents/results/solved.tsv`:

    dotnet run --file agents/run.cs -- all

It runs these steps, and each can be run alone:

| Program | What it does |
|---|---|
| `draw.cs` | mirrors the repositories, lists the candidates, draws the tasks |
| `run.cs` | runs the sessions, two at a time |
| `reduce.cs` | reduces the raw logs to `results/sessions.tsv` and `events.tsv` |
| `classify.cs` | puts every build into a class, `results/builds.tsv`. It is calculated from `events.tsv`, not measured, so it has no passport; `mise run agents:report -- --check` calculates it again and compares |
| `replay.cs` | repeats the separate builds and the type check on the same code, `results/replay.tsv` |
| `solve.cs` | runs the tests of the real commits on the result of every session, `results/solved.tsv` |
| `report.cs` | writes `results/builds.tsv`, `results/tables.md` and the page |

The second pass, `results/second.tsv`, was done by a separate agent. `classify.cs -- second FOLDER` writes what it was given. `selftest.cs` checks the rules of the classes on made-up sessions. `shim.cs` is the wrapper that records every call of `dotnet`.

Raw logs and clones stay outside the repository, in `/srv/ws` or `AGENT_STUDY_WORK`. The tasks, with links to the commits and the seed, are in [tasks/tasks.json](tasks/tasks.json).
