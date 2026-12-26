<!-- Built by `dotnet run --file agents/report.cs` from agents/results. Do not edit by hand. -->
# How often do coding agents build when they only need to know whether the code compiles?

Rarely: in 20 sessions of Claude Code on real tasks from three open C# repositories, 4 of 65 builds (6 %) only checked the code, and 58 were needed, almost always to run tests.

A build turns source code into a program that can run. On the way the compiler checks that the code makes sense, for example that a number is not used as a text. If you only want that check, writing the program is wasted work. Do agents waste much of it?

| Builds | What happened next | Count | Sessions with one | CPU seconds | Agent waited, min |
|---|---|---|---|---|---|
| needed | tests or the program ran from it | 58 | 19 | 3,766 | 34.4 |
| only checking | nobody used the program, only the errors or the success | 4 | 3 | 405 | 3.5 |
| repeated | nothing had changed since the last good build | 0 | 0 | 0 | 0.0 |
| doubtful | cannot be told, not counted for either side | 3 | 3 | 652 | 5.7 |
| all | | 65 | 19 | 4,823 | 43.6 |

A session had a median of 2 builds (range 0–11). The median for builds that only checked is 0 (range 0–2). The usual session edits the code, builds the test project and runs the tests, once or twice.

We expected two things: agents build a lot for nothing, and a fast check of the types would have helped them. The first is wrong for this agent. The second is right for the few builds it applies to: the check was faster and gave the same answer for 3 of the 4. But there is little left to save.

## What the agents wanted from a build

Of the 58 needed builds, 14 were part of `dotnet test`, 36 were a separate `dotnet build` whose result was then run or tested, and 8 belonged to `dotnet publish`, `dotnet run` or `dotnet pack`. A test runs the built program, so a type check cannot replace these builds.

The 4 builds that only checked:

- cs10, 45 s: `dotnet build src/Quartz.Tests.Unit/Quartz.Tests.Unit.csproj`. It was meant for the tests in the same command. A wrong parameter name broke it, and the tests ran on the old build. The agent noticed: “those 49 passes came from the old build”.
- cs11, 101 s: `dotnet build Jellyfin.Server`. It succeeded. The agent wrote “The build is clean” and went on to the tests. Later it copied this output and ran the server from the copy, but only after its next edit, so by our rule it still counts here.
- cs14, 43 s: `dotnet build src/Jellyfin.LiveTv`. A real type question, in the agent's words: “build Live TV to probe the star rating type”. The errors gave the answer.
- cs14, 20 s: `dotnet build src/Jellyfin.LiveTv`. The same question again after moving a method.

Read strictly, only the two builds of cs14 are pure questions about types. Read generously, one doubtful build joins and the count is 5. Neither reading changes the answer. The other 2 doubtful builds ran before the first edit; they cost 475 CPU seconds, more than all builds that only checked.

## Would a fast type check have been enough?

We went back to the code as it was at every separate `dotnet build` in the repository and ran both the agent's build and the type check of Software Factory at Home, `sfah check`. 39 builds could be repeated.

| Builds | Repeated | Same errors, or both clean | Some of the errors, no false one | Not enough |
|---|---|---|---|---|
| only checking | 4 | 3 | 0 | 1 |
| doubtful | 3 | 3 | 0 | 0 |
| needed | 32 | 32 | 0 | 0 |

- cs14 [6], only checking: not enough, analyzer or style rules (SA1612). The build reported CS1572, CS1573, SA1612, the check CS0266, CS1572, CS1573.

By our rule that one is not enough, because the check missed a rule about comment style. In fact it told the agent more: it named the type error the agent was looking for, while the build stopped earlier and named that error only on the next try. Most repeated builds were clean, so the table shows mainly that the check raises no false alarms.

For the 3 builds that only checked and where the check was enough, the builds took 313 CPU seconds and 161 s of waiting, the checks 78 and 45. That saves 236 CPU seconds over 20 tasks, 5 % of what all builds cost, and 1.9 minutes of 1.8 hours of sessions. It is an upper limit. A build also warms up the next one, and that work would come back. The output of the largest of these builds, in cs11, was copied and run later, so a check would only have postponed it.

The commands compared on the same code, median per check. The stock commands are the build without analyzers and restore, and the same stopped after the compiler:

| Command | First check, first worktree | Later checks | First check, second worktree |
|---|---|---|---|
| the agent's `dotnet build` | 93 s, 180 CPU s | 11 s, 22 CPU s | 35 s, 67 CPU s |
| `--no-restore -p:RunAnalyzers=false` | 34 s, 63 CPU s | 7 s, 13 CPU s | 21 s, 39 CPU s |
| the same with `-t:Compile` | 33 s, 62 CPU s | 7 s, 13 CPU s | 20 s, 38 CPU s |
| `sfah check` | 31 s, 53 CPU s | 2 s, 3 CPU s | 4 s, 7 CPU s |

Based on 5 first, 9 later and 5 second-worktree checks, all from sessions with a build that only checked or was doubtful. The second worktree is another copy of exactly the same code while the first is still in use, which is the best case for a shared cache. Packages were already restored. For the first check in the first worktree the stock flags are nearly as fast as `sfah check`. The difference is in later checks and in the second worktree, where the stock tools start again. Like the check, they leave out the style rules. The agents hardly tried anything cheaper themselves: of all 65 builds, 8 were limited to one target framework and 2 skipped the restore.

## One session, minute by minute

Session cs14, Jellyfin: ratings that are not a number must not reach the database. Of the sessions with a build that only checked, it is the one closest to the median length (4.3 min).

| Time | What the agent did | Class |
|---|---|---|
| 0:00–0:25 | reads the code |  |
| 0:37–0:50 | edits five parsers and `BaseItem`, writes tests |  |
| 0:50–1:33 | `dotnet build src/Jellyfin.LiveTv`: fails, 83 CPU s | only checking |
| 1:38 | moves a method |  |
| 1:38–1:59 | `dotnet build src/Jellyfin.LiveTv`: fails, 40 CPU s. The rating turns out to be a `decimal`, which is always finite | only checking |
| 2:03 | takes that edit back |  |
| 2:03–3:13 | builds 5 test projects, 134 CPU s | needed |
| 3:13–4:02 | runs the 5 test projects with `--no-build`: all pass |  |
| 4:07 | reports and stops |  |

## What the builds cost

Agents do wait for builds: 40 % of the session time, and 51 % if the time spent waiting for the language model is left out (the model took 20 %). Builds that only checked are 3.2 % of the session time, or 4.1 % without the model. Per session the share for all builds is 48 (0–83) %, median and range.

All builds come to 6.7 CPU hours per 100 tasks, those that only checked to 0.6. As an example in money: a GitHub-hosted Linux machine with 2 cores costs $0.006 a minute ([price read on 2026-12-25](https://docs.github.com/en/billing/reference/actions-runner-pricing)). The waiting for all builds of 100 tasks is then $1.31, for those that only checked $0.10.

## The first 10 tasks again, with the skill of Software Factory at Home

The skill tells the agent to run `sfah check` after every edit and to build only for tests, for running the program or for publishing it.

| | Without | With |
|---|---|---|
| builds | 34 | 23 |
| builds that only checked | 1 | 0 |
| `sfah check` | 0 | 13 |
| CPU seconds of builds | 2,438 | 2,292 |
| CPU seconds of `sfah check` | 0 | 718 |
| CPU seconds of all `dotnet` and `sfah` calls | 3,365 | 3,759 |
| session time, min | 57 | 54 |
| tests of the real commit pass, of 7 tasks that can be judged | 4 | 5 |

With the skill the agents built less often, and only when tests or a run needed it. But they still needed that build, so the check mostly came on top of it: builds cost 146 CPU seconds less, everything together 395 more (12 %). About as many tasks were solved. These are 10 single runs on each side, and the same task varies from run to run, so small differences here mean nothing.

“Tests of the real commit” is a strict measure. In 6 of the 17 sessions without the skill that can be judged they do not all pass, sometimes because they expect a name or a message the task never mentioned. The other 3 commits came without tests. In all 30 sessions the whole solution still built at the end.

## The same agent in TypeScript

TypeScript has an everyday command that only checks types, `tsc --noEmit`. The repositories were picked by a rule fixed beforehand.

| Repository | Sessions | Commands that only check types | Full builds | Test runs | What the repository offers |
|---|---|---|---|---|---|
| [honojs/hono](https://github.com/honojs/hono) | 4 | 7, in 4 sessions | 0 | 36 | no script called typecheck and no guide for agents; its `test` script starts with a type check |
| [trpc/trpc](https://github.com/trpc/trpc) | 4 | 10, in 4 sessions | 0 | 20 | a script `typecheck-packages` and an `AGENTS.md` |

In all 8 sessions the agent checked types on their own, and never made a full build. So it does ask the type question where a command for it exists. In C# it mostly asked it together with the tests. 8 sessions are too few for a percentage, and tests in these repositories run without a build, which C# tests cannot.

## How it was done

The tasks are merged commits of the last three months from [Quartz.NET](https://github.com/quartznet/quartznet) (7), [Jellyfin](https://github.com/jellyfin/jellyfin) (7) and [Spectre.Console](https://github.com/spectreconsole/spectre.console) (6). They touch the product's C# code, change 1 to 15 files and have a real description. A fixed seed drew them from all 453 candidates. Three Jellyfin commits were replaced because the code before them did not build. The agent got the code before the commit and the commit's description, shortened by deletion only, without a word about building or testing.

Every session was a real `claude -p` (version 2.1.358, claude-opus-5-6, effort medium) in a fresh clone with 2 cores and 6 GB. A wrapper around `dotnet` recorded each call, its time, its CPU including build servers, and the state of the source. The rules for the classes were committed before the first counted session, and a program applies them. A separate agent sorted a random third of the builds again without seeing the first result: it agreed on 21 of 22. The one difference is a build we call doubtful and it calls only checking.

[Rules and their changes](../agents/RULES.md), [tasks with links and seed](../agents/tasks/tasks.json), [every number](../agents/results/tables.md). [How to repeat it](../agents/README.md): the whole study with `dotnet run --file agents/run.cs -- all`, this page with `dotnet run --file agents/report.cs` and its check with `-- --check` added.

## What this does not show

- One agent, one model, one effort setting. Another agent may build after every edit.
- One main language. In C# a test needs a build; the result does not carry over to languages where it does not.
- 20 tasks are few. With 4 builds that only checked, the exact share is uncertain: one more session like cs14 would raise it to 8 %.
- All tasks have an exact description and are finished in one go. Long sessions, large refactorings and work with a person in the loop may look different.
- Quartz.NET tells agents in its `AGENTS.md` how to build and test. Jellyfin and Spectre.Console say nothing.
- The packages were already downloaded, and the machine had 2 cores per session. A faster computer waits less.
- A commit message is not the issue its author started from; it may tell more about the solution.
