# Rules of the study

Committed before the first counted session. Later changes are listed at the end with their date and reason; a change made after counted sessions never alters what was already counted without saying so in the report.

## Claim under test

When a C# agent only wants to know whether the types are right, it has no everyday command for that, so it runs a full build whose output nobody uses. In TypeScript `tsc --noEmit` answers that question. Two parts are tested: (1) agents like to build, (2) a fast type check would have helped them. For (1) the main number is the class "only checking": builds per task by class, and what the agent wanted from each. For (2) it is the share of those builds where a type check gives the same answer, and the time and CPU that saves. The data may refute either part.

## Tasks

C# repositories: `quartznet/quartznet` (has an `AGENTS.md` that names test commands), `jellyfin/jellyfin` (large application, no instructions for agents), `spectreconsole/spectre.console` (small library, no instructions for agents). MudBlazor and eShop were looked at and left out before any session: of 314 MudBlazor candidates only 6 had any description, and eShop had 5 candidates in a year.

TypeScript repositories: walk this list in order: `colinhacks/zod`, `honojs/hono`, `trpc/trpc`, `TanStack/query`, `reduxjs/redux-toolkit`, `typeorm/typeorm`, `nestjs/nest`. Take the first without a file of agent instructions, and the first whose root `package.json` has a script with `typecheck` in its name. That gives `honojs/hono` and `trpc/trpc`. The scripts were read before this rule was written, no session had run.

Candidates: commits on the first-parent line of the default branch, 2026-09-25 to 2026-12-25 UTC, not merges, not by a bot, title not starting with `Bump`, `Revert` or `Update dependenc`, that

- change 1 to 15 files in total,
- change at least one `.cs` file (`.ts` or `.tsx` for TypeScript) of the product: not in a path or project named test, benchmark, example, sample, docs, build or tools (nor `www`, the documentation site of trpc),
- have a message of at least 60 characters without the pull request number, trailers and separators.

All candidates go to `agents/tasks/candidates.tsv`. The draw: candidates sorted by commit hash, shuffled per repository with a fixed seed. For C# the first task of Quartz.NET and of Jellyfin are the two pilots. The counted order takes the repositories in turn (Quartz.NET, Jellyfin, Spectre.Console, again) until 20. For TypeScript 4 and 4, in turn.

A task is replaced by the next of its repository only if the state before the commit does not build here (`dotnet build` of the solution, or the repository's install and build for TypeScript, on a clean clone). Replacements are listed. Nothing is replaced for its result.

Task text: the commit message, which in these repositories is the pull request's title and description (GitHub's pages are blocked from this VM). It is shortened by deletion only, never rewritten: pull request numbers, trailers, links, sentences about how the change was made, and sentences about tests, builds and checks are removed. A program verifies that every remaining line comes from the message. The prompt is that text and nothing else.

## Sessions

`claude -p` in a fresh clone outside this repository, with the history up to the parent commit and no remote. One model, one version, one effort, recorded per session. User settings and skills of this machine are not loaded; the files the repository itself carries for agents are, because every agent working there reads them. Permission mode `auto`. Packages are already in the local package cache. At most two sessions at a time, each limited to its own 2 cores and 6 GB. A session is stopped after 45 minutes and counted as it stands. A session that dies of a fault outside it (network, service error, rate limit) is run again from the start and listed; at a rate limit the study stops.

With the skill: the first 10 C# tasks again (5 if time is short, never at the expense of the control), the only differences being `.claude/skills/software-factory-at-home` in the clone and `sfah` in `PATH`, with an empty cache at the start of each session.

## What counts as a build

One call of `dotnet` made by the agent's command that compiles: `build`, `msbuild`, `test`, `run`, `publish`, `pack` without `--no-build`, or a build script that ends in one. Calls made inside another recorded call belong to the outer call. `restore`, `--version`, `format`, `tool` and the like are other calls. A call whose first project load fails before the compiler starts (wrong path, wrong option) is "not a build".

"Source" means any file git does not ignore, except `.md` and `.txt`. "Edit" means that the hash of those files changed, whoever changed them.

## Classes

The first one that fits:

1. needed: it is part of `dotnet test`, `dotnet run`, `publish` or `pack`; or it succeeded and its output was run, tested, packed or published with `--no-build`, or started directly, before the next source edit.
2. doubtful, any of:
   - before the first source edit of the session;
   - followed, before the next source edit, by a `dotnet test` or `dotnet run` that compiles, because that call picks up what the build left;
   - the agent looked into the output folder before the next edit;
   - the build was asked to write something besides the usual output (a log for reading, generated sources, documentation);
   - it was cut off by a timeout or by the agent;
   - outside the repository (a scratch project).
3. repeated: no source changed since the previous successful build of the same target with the same options.
4. only checking: everything else, that is a separate `dotnet build` after an edit whose output nobody used before the next edit or the end of the session.

Doubtful builds are never counted in favour of the claim. A needed build during which no source had changed since the last successful one is reported beside the table and stays needed. A `dotnet test` that ended in compiler errors is also reported beside the table and stays needed.

For every "only checking" build we keep what the agent wrote just before it (its last sentence and the description of the command) and what it did next: read errors and edited, went on editing after success, or finished.

Attempts at a cheaper check are counted by their options: `--no-restore`, `--no-dependencies`, one target framework, `-t:Compile` or another target, `-p:SkipCompilerExecution`, analyzers off, `dotnet format --verify-no-changes`.

TypeScript: a check is a command that reports type errors and writes no output (`tsc --noEmit`, a script that comes to that, a native checker); a full build is a command that writes output (`build` scripts, `tsc` with output). Same classes for the builds. A test runner that does not check types is neither.

## Second pass

A third of the builds, drawn with the seed, is classified by a separate agent that gets these rules and the sequence of events without the first result. The share of equal answers is reported, and disagreements are listed. The first pass, a program, is not changed after that.

## Measurements

Every `dotnet` call: time, arguments, folder, exit code, wall time, CPU time of a control group that also holds the build servers the session left running, highest resident memory of that group, and the git tree of the working copy before and after. The CPU a build server spends after its call returned is not attributed to the call and is reported in total.

Waiting: the time during which a build ran and the agent was waiting for that command. Shares are given of the whole session, and of the session without the time spent waiting for the language model.

Would a check have done: every "only checking" and "repeated" build is replayed in the order of the session, in a clean clone with restored packages, nothing else running, 2 cores: first the command the agent ran, then, in another clone, `sfah check` of the same project or solution. The errors are compared as a set of (code, file, line). Outcomes:

- same answer: both succeed, or both fail with the same set of errors;
- same next step: both fail, the check shows at least one of the same errors and none that the build does not have, but not all;
- not enough: anything else, with the reason: errors of analyzers or code style, errors of a custom build step or generated files, warnings the agent acted on, a check that could not run (exit 2), a false error of the check. A doubtful build that a later test run picked up is counted separately as "a check would not have replaced it".

A build that replays with another result than in the session is listed and not counted as agreement.

Cost: wall and CPU of both on those states, first and later checks apart. Secondary, one table: the cheapest stock check, tried in two forms, `--no-restore -p:RunAnalyzers=false` and the same with `-t:Compile` added, the cheaper by total CPU reported. The first state of each session is also checked in a second worktree, a second clean clone while the caches and servers of the first are alive, for the build, the stock check and `sfah check`.

Solved: the test files of the real commit are copied over the final state and the test classes they touch are run. Outcomes: passed, failed, does not compile, no tests in the commit. It is used to compare the sessions with and without the skill, not to grade the agent: a hidden test may expect a name the task never gave.

## Report

Counts per session and in total, median and spread, main number first. Cost as CPU hours per 100 tasks. Money only as an example with a dated public price and its link.

## Changes

- 2026-12-25, before the pilots: `www` added to the excluded paths; the owner set the priority on the two parts of the claim, so the replay compares the diagnostics and the search for stock flags became one table. No counted session had run.
- 2026-12-25, before the pilots: every build, in and outside sessions, runs with the environment variable `NuGetAudit=false`. Security advisories published after a commit otherwise break its restore, which its authors never saw.
- 2026-12-25, after the pilots and before the first counted session: the state of the source is recorded after every command of the agent, because agents often edit through the shell; the wrappers and session folders have names that say nothing; three Jellyfin tasks whose own state does not build were replaced (`tasks/replaced.tsv`). For a replacement the next commit that was not drawn yet is taken, the other tasks keep their places. The harness is frozen from here on.
- 2026-12-25, after 9 counted sessions, having seen that none of them had an "only checking" build: the replay covers every separate `dotnet build` of the C# sessions, not only the classes "only checking" and "repeated". Otherwise there would be too little to compare the answers on. The other builds are reported apart, and the classes and their rules did not change. A call that fails within a second is "not a build", which is how a wrong option is told in practice.
- 2026-12-25, after 20 C# sessions and during the TypeScript ones: the wrapper could lose lines about calls nested in another call when several started at once. No C# log was affected (every line reads, every start has its end). In two TypeScript logs one nested line each is damaged; the calls of the agent itself are complete. Fixed before the sessions with the skill.
- 2026-12-25: the replay was started by mistake for 8 seconds while the last session with the skill (cs10) was still running. No build or test of that session ran in those seconds. The replay was stopped, its rows discarded and it began again after the session ended.
- 2026-12-25, during the replay: it stopped at cs10, because that agent had built in a temporary copy of the repository it made itself, which is gone and whose state was not recorded. Three needed builds are like that (cs10 [38], cs13 [22], cs18 [9]); they are left out of the replay. The rows of the six sessions finished before (cs01 to cs09) have no such build and were kept.
- 2026-12-26, after the solved check: the real commit of cs03 itself came out as failed, because its test project also targets .NET 8 and 9, whose runtimes are not on this machine, and those runs abort for any code. Such a project is now judged on .NET 10 only. The three rows of cs03 were measured again, no other row had an aborted run.
