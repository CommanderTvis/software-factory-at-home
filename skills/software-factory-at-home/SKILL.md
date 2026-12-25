---
name: software-factory-at-home
description: >-
  Type-check C# / .NET with `sfah check` after every edit instead of running
  `dotnet build`. A full build is only for running tests or the program and for
  producing an artifact. Use it before you build, type-check or test a C#
  project, including in a new git worktree, and before you split C# work across
  subagents.
---

# Software factory at home

`sfah check` answers "does this C# compile?" without building. It runs the
project's own compiler in a daemon whose cache is shared by all git worktrees.

## Check instead of build

Only type-check while you work. Do not run `dotnet build` to see whether the
code is correct. Build only when you need the result: to run tests or the
program, or to publish an artifact.

After each edit that touches C# or project files, run from the repository root:

    sfah check

It restores packages and takes the nearest solution or project by itself; you
do not need to build first. `sfah check App/App.csproj` checks that project and
what it references, not what depends on it, so after changing an API check the
whole solution.

Adding or deleting a file, or editing a project file, makes the next check run
MSBuild, which is slow in a large solution. Create all the new files first, then
check.

Diagnostics are ordinary `csc` lines, errors first, at most 30 (`--limit 0`
shows all). The last line is a summary in Russian; rely on the exit code, or
use `--json`.

| Exit | Meaning | Do |
|---|---|---|
| 0 | compiles | go on; no `dotnet build` to confirm it |
| 1 | compile errors | fix what is printed |
| 2 | the check could not run; says nothing about the code | do what it prints (restore packages, name the solution); if that is not possible, use `dotnet build` |

In a git worktree, do not use `git stash` to compare with the old code: all
worktrees share one stash, and another agent can take your changes. Make a
second worktree of `HEAD` instead.

## When you still need a full build

- To run the code or tests. `dotnet test` and `dotnet run` build by
  themselves, so do not run `dotnet build` before them.
- To produce an artifact that goes somewhere: `dotnet publish`, `dotnet pack`.
- `check` does not run analyzers or code after compilation (custom MSBuild
  targets, publish, pack). If your change can break those, or the project fails
  CI on analyzer warnings, run `dotnet build` once at the end.

## If sfah is missing or not linked

- `command -v sfah` finds nothing: work with `dotnet build` as usual. Do not
  install anything; tell the user in one line.
- Not linked: `sfah check` works anyway. `sfah link` makes every `dotnet build`
  of this user compile through Software Factory at Home, so run it only if the user asks.
  `sfah doctor` shows the state (exit 1 also means just "not linked").

## Trust

Do not clean caches. If a result looks wrong, run `sfah check --no-cache`; if
it still does, `sfah verify` compares with the stock compiler (slow), exit 1
means they differ. Report that to the user.

## Tests

Run the tests your change can affect. Run the full suite once before merging
into the main branch.

## Parallel work

Give each piece that touches different files its own git worktree and
subagent, and tell each to use this skill. Do not queue their checks. Merge one
piece at a time, run `sfah check` after each merge, then remove the worktrees.
