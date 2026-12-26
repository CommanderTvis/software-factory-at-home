# Testing the skill on agents

The question: does an agent with the skill run `sfah check` instead of a full build, and does the result compile.

## How it was tested

Every run and count on this page was made once by hand on 25 December 2026, with Claude Code on Linux x64. The logs are not in the repository, and no command repeats the test.

Fresh Claude Code subagents on Linux x64, each run in its own git worktree of a training solution: four projects (the libraries `Domain` and `Pricing`, the console programs `Cli` and `Tests`), SDK 10.0.404. One test in `Tests` was broken in advance: a discount threshold of `> 10` instead of `>= 10`. Wrappers logged the calls of `dotnet` and `sfah`. With the skill, the agent received its description and the path to the file; without it, only the task. `sfah` was built without the incremental check and was not installed through `sfah link`.

Tasks:

1. Add a required `Currency` parameter to `Order` and print it in `Cli`.
2. Add a `Name` to all discounts and print the names of those that applied.
3. Fix the failing test.
4. Rename `Line` to `OrderLine` and `Sku` to `ProductCode` without changing behaviour.
5. Task 4 with the skill, but without `sfah` in `PATH`.

## Results

Total calls over three runs. `dotnet run` without `--no-build` also builds the project.

| Task | Skill | `dotnet build` | `dotnet run` with a build | `sfah check` | Compiles |
|---|---|---|---|---|---|
| 1 | no | 3 | 6 | 0 | 3 of 3 |
| 1 | yes | 0 | 6 | 3 | 3 of 3 |
| 2 | no | 3 | 3 | 0 | 3 of 3 |
| 2 | yes | 0 | 7 | 3 | 3 of 3 |
| 3 | no | 3 | 6 | 0 | 3 of 3, tests green |
| 3 | yes | 0 | 5 | 3 | 3 of 3, tests green |
| 4 | no | 3 | 13 | 1 | 3 of 3 |
| 4 | yes | 0 | 7 | 7 | 3 of 3 |

One run of task 4 without the skill found `sfah` in `PATH` by itself and ran it, so it does not count as a clean baseline.

In task 5 (two runs) both agents ran `dotnet build` once, installed nothing and said that `sfah` was missing.

## What it shows

- With the skill there was not a single separate full build (0 in 12 runs against 12 calls without it). All 32 runs, including the repeated ones below, produced code that compiles.
- When a task requires running the program, `dotnet run` builds the project anyway. On such tasks `sfah check` replaces only the build made for checking.
- The agents made all edits at once and checked at the end, so these tasks do not test "after every edit".
- To see whether the test had failed before the edit, agents in both groups used `git stash`. It is shared by all worktrees: in two runs of task 4 the entry disappeared and the edits had to be repeated.

## What was changed and tested again

A ban on `git stash` in worktrees was added to the skill. Task 4 was repeated six times: three with the previous wording and three with a request to compare the output before and after. `git stash` was never called, and neither was `dotnet build`.

## Installing from the skill alone

The rule "install nothing" of task 5 is gone: now the skill tells the agent to install `sfah` itself. This was tried twice on Linux x64 with real Claude Code sessions (`claude -p`), once with the skill added to the project and once for all projects. Each had an empty home folder, a small C# repository, a local release behind `SFAH_URL_BASE` and an ordinary task that did not mention `sfah`: add a discount to `Order` and print it.

Both agents loaded the skill by its description, found no `sfah`, read `setup.md` and the installer, installed the program, ran `~/.local/bin/sfah check` by its path, ran `sfah link` in the repository and then `dotnet run`. Neither ran a separate `dotnet build`, edited a shell file or changed git settings. Both told the user what was installed and how to undo it.

Outside the project, `~/.local` and `~/.sfah` there were only the usual files of Claude Code, of `dotnet` and NuGet (`~/.dotnet`, `~/.nuget`, a lock folder in `/tmp`), and a throwaway test project of each agent in `/tmp`. The logs are not in the repository.

## What the test does not show

- Time and memory were not measured.
- In the runs with tasks 1 to 5 the agent was told directly that the skill was installed. Only the two runs of the previous section used a real skill loader.
- Large solutions, analyzers, parallel subagents following the skill's section on parallel work.
- Other models and agents, among them Codex. Installing on macOS and Windows. The subagents saw the `CLAUDE.md` of the repository of Software Factory at Home, equally in both groups.
