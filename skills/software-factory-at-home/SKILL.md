---
name: software-factory-at-home
description: >-
  Invoke this skill every time you set up, build or test a project in
  Kotlin, C# or Rust, including in a new git worktree, and before you
  split work across subagents. Invoke it before the first build command.
---

# Software factory at home

Compilers on this machine share one daemon and one cache across all worktrees.

## Setup
Run `sfah doctor`. If it reports a stock compiler, run `sfah link`.

## Builds
- Run `sfah check` after every edit. It only type-checks. Do a full build
  only before running tests.
- Use the project's normal build commands.
- Build in as many worktrees at once as you need. Do not queue builds.
- Do not clean caches. If you suspect a wrong result, run `sfah verify`:
  it rebuilds with the stock compiler and compares the output.

## Tests
- Run only the tests your change can affect. Work out which ones from the
  code you changed and what uses it.
- Run the full suite once, right before merging into the main branch.

## Parallel work
1. Split the task into pieces that touch different files.
2. Give each piece its own worktree and subagent.
3. Tell every subagent to invoke this skill first.
4. Merge one piece at a time and rebuild after each merge.
5. Remove the worktrees.
