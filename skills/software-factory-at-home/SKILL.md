---
name: software-factory-at-home
description: >-
  Type-check C# / .NET and Kotlin / Gradle with `sfah check` after every edit
  instead of running `dotnet build` or `./gradlew`, and run the tests of a C#
  change with `sfah test`. Type-check TypeScript with `tsrs` instead of `tsc`.
  A check never replaces the tests. Use it before you build, type-check or test
  a C#, Kotlin or TypeScript project, including in a new git worktree, and
  before you split such work across subagents.
---

# Software factory at home

`sfah check` answers "does this C# or Kotlin compile?" without building. It runs the
project's own compiler in a daemon whose cache is shared by all git worktrees.

## Start here

Do these three steps in this order, once per repository, before the first build. In a new
worktree of a linked repository there is nothing to repeat.

1. Find or install the program, see "Find sfah" below.
2. In a git repository with C# run `sfah link`, without asking. It needs no earlier
   check: it changes no file of the repository, and a build that the daemon cannot serve
   falls back to the stock compiler. Without it every `dotnet build`, `dotnet test` and
   `dotnet run` starts the stock compiler (`VBCSCompiler`), also when you check with
   `sfah check`.
3. `sfah check`.

Before you hand work to subagents, do steps 1 and 2 yourself and put these lines into
every task, because a subagent may not read this file:

    This repository uses Software Factory at Home. Before your first build run
    `sfah link` in it (if the shell does not find sfah: ~/.local/bin/sfah).
    After every edit check with `sfah check`, not with dotnet build.
    Build and test with the project's usual commands, never with -p:SfahDisabled=true.
    At the end run `sfah doctor` and report its problems.

To see that builds went through the daemon: `sfah doctor` ends with exit 0 and finds no
problem, and the number of requests in `sfah status` grows after a build that compiled
something.

## Find sfah

    command -v sfah || ls ~/.local/bin/sfah

If only the second one finds it, `~/.local/bin` is not in PATH: write
`~/.local/bin/sfah` instead of `sfah` in every command, and do not edit shell
files. If neither does, install it now, before the first check, by following
[setup.md](setup.md) next to this file. The user agreed to that by adding this
skill. If that is refused or fails, work with `dotnet build` or `./gradlew` and tell the user
in one line; do not try other ways to install.

## Pinned toolchain

Before the first command look in the repository root for a way it pins its tools:
`mise.toml`, `.mise.toml`, `.tool-versions`, `flake.nix`, `shell.nix`,
`devenv.nix`, `.sdkmanrc`, `global.json`, `gradle/wrapper`.

- The project pins the .NET SDK with mise or Nix and has Software Factory at Home
  turned on there (see [setup.md](setup.md), "Substitute dotnet and Gradle"): `dotnet build`,
  `dotnet test` and, on Linux, `dotnet restore` are served by sfah, with the same
  output, files and exit code. There use them instead of `sfah test`. Call them as
  usual, inside the environment that pins the SDK: `mise exec -- dotnet build`,
  `nix develop -c dotnet test`. In a shell where mise is activated, plain
  `dotnet build` does the same. Check which one you have with
  `mise exec -- which dotnet` or `nix develop -c which dotnet`: the answer ends in
  `.sfah/front/dotnet`.
- mise shims (a PATH entry `~/.local/share/mise/shims`, without activation) do not
  go through sfah: `dotnet build` from them runs the stock SDK. Use `mise exec --`
  there.
- The checks `sfah check` and `sfah test` run the same way inside that environment:
  `mise exec -- sfah check`, `nix develop -c sfah check`.
- A pinned environment that is not turned on, asdf, SDKMAN! and `global.json`
  never substitute `dotnet`. Use `sfah check` for checks and `dotnet build` for
  builds, as below.
- `./gradlew` goes through sfah when `java` in that environment is
  `.sfah/front/java` and `JAVA_HOME` is empty. Then call it as usual. Everywhere
  else write `sfah gradle` in its place, see Gradle below.

## Check instead of build

While you edit, only type-check: do not run `dotnet build` to see whether the
code compiles. A check is not a test. Before you say that a change works, run the
tests that cover it (see Tests below). Build only when you need the result: the
program or an artifact.

After each edit that touches C#, Kotlin or project files, run from the repository root:

    sfah check

It restores packages and takes the nearest solution or project by itself; you
do not need to build first. `sfah check App/App.csproj` checks that project and
what it references, not what depends on it, so after changing an API check the
whole solution.

Adding or deleting a file, or editing a project file, makes the next check run
MSBuild, which is slow in a large solution. Create all the new files first, then
check.

In a project with many analyzers the first check, and a check after a changed
declaration, can take tens of seconds: all analyzers of the changed project
run again. Wait for it; a full build takes longer. An edit inside a method
repeats only what it can affect.

Diagnostics are ordinary `csc` lines, errors first, at most 30 (`--limit 0`
shows all). The last line is a summary.

| Exit | Meaning | Do |
|---|---|---|
| 0 | compiles | go on; no `dotnet build` to confirm it |
| 1 | compile errors | fix what is printed |
| 2 | the check did not run, or not for all projects | do what it prints as the next step (do not retry with `--no-cache` for MSBuild errors); if that is not possible, use `dotnet build` or `sfah gradle classes` |

When MSBuild cannot prepare some projects, for example because a generated file is missing
until another part of the repository is built, the others are still checked and their verdict
and errors are printed, together with the skipped projects and MSBuild errors. Exit code 2 is
never a success for the whole repository: build what the message of MSBuild names and check
again.

### Kotlin

For most Gradle projects build with `sfah gradle` (see Gradle below): `sfah check` is
fast only in modules that hold nothing but Kotlin/JVM. The same command checks a Gradle build with Kotlin. In a repository with both
languages it checks both. The rest of this file about `dotnet`, `sfah link` and
`sfah verify` is for C# only.

- It compiles main sources, not tests. After editing tests run them, or
  `sfah gradle testClasses`.
- "These are the first errors" means that other files may have more. Fix what is
  printed and check again; `sfah check --limit 0` waits for all of them.
- "slow, because Gradle did this check" is a correct answer. The line says why;
  do not change the project to avoid it. Unless you pass `--no-cache`, warnings
  are only from the files that were compiled again.
- The first check in a repository, and the first after a change to build scripts
  or what they read, asks Gradle and is slow. Then edits are fast, in every
  worktree.

In a git worktree, do not use `git stash` to compare with the old code: all
worktrees share one stash, and another agent can take your changes. Make a
second worktree of `HEAD` instead.

### TypeScript

`sfah` does not check TypeScript and does not need to: use
[tsrs](https://github.com/oxc-project/tsrs), a port of the TypeScript 7 compiler to Rust
with the same options and messages. On VS Code it took 7 s and 2.6 GB where `tsc` 7 took
17 s and 7.4 GB; in small projects both take under a second. That matters most when many
worktrees are checked at once.

- `tsrs` is in `package.json`: after an edit run it through the project's package manager
  with the arguments the project gives `tsc`, for example `pnpm exec tsrs --noEmit` or
  `bunx tsrs --noEmit`.
- It is not, and the project uses TypeScript 7: check with the project's own `tsc` and
  suggest `tsrs` to the user once, as a development dependency. Do not add it, or run it
  from the network, unless they agree.
- The project uses TypeScript 6 or older: stay with its `tsc`. Version 7 reports other errors.
- `vue-tsc`, `svelte-check`, `astro check` and the like stay: they check files that `tsrs`
  does not read.
- Start one check per edit, no `--watch` and no language server: each keeps hundreds of
  megabytes per worktree.
- Before you finish, run the project's own check script once. It decides in CI, and if the
  two differ, tell the user.

## When you still need a full build

- To run the program. `dotnet run` builds by itself, so do not run
  `dotnet build` before it. MSBuild does that build, and in a linked repository the
  C# in it is compiled by the daemon.
- To produce an artifact that goes somewhere: `dotnet publish`, `dotnet pack`.
- `check` runs analyzers and suppressors and reports their diagnostics as
  `dotnet build` does, but it runs no code after compilation (custom MSBuild
  targets, publish, pack). If your change can break those, run `dotnet build`
  once at the end.

## Builds through the daemon

`sfah link` is step 2 of "Start here". From then on `dotnet build`, `dotnet test` and `dotnet run` in this git
repository and all its worktrees compile through the same daemon, and fall back
to the stock compiler if it cannot. No file of the repository changes, and
other repositories build as before, so link only the one you work in. `sfah
unlink` undoes it; `-p:SfahDisabled=true` skips it for one build. Outside git
`sfah link` exits 2: go on with `sfah check` alone.

`sfah doctor` says why a build does not go through the daemon (exit 1 also
means just "not linked"). To update or remove the program, see
[setup.md](setup.md).

## Gradle

On macOS and Linux run `sfah gradle` with the arguments you would give `./gradlew`:

    sfah gradle :app:test --tests '*OrderTest'

It is the project's own Gradle version with the same build scripts, plugins, output
and exit code. All worktrees share one Gradle process, and a new worktree takes what
its neighbours have already built. Do not add `--no-daemon`, do not run `clean` to be
safe, and do not stop the daemon between builds.

- "this project uses Gradle X, the engine has ...": this version is not covered, and
  the project's own Gradle runs. That is a correct build at the usual speed.
- "downloading native Gradle ... in the background": once per Gradle version on Linux x64,
  about 300 MB. The build does not wait for it.
- If a result looks wrong, repeat it with `SFAH_GRADLE=off ./gradlew` and tell the
  user when the two differ.

## Trust

Do not clean caches. If a result looks wrong, run `sfah check --no-cache`; if
it still does, `sfah verify` compares with the stock compiler (slow), exit 1
means they differ. Report that to the user.

## Tests

Every change of behaviour needs a test run. Run the tests your change can affect,
and the full suite once before merging into the main branch.

For C#, after `sfah check` is clean, from the repository root:

    sfah test tests/App.Tests --filter FullyQualifiedName~Orders

It builds what changed and runs the chosen tests, so do not run `dotnet build`
first. Exit 0 passed, 1 errors in the code, 2 the tests could not run (use
`dotnet test`), 3 tests failed, 4 still running: run the same command again.

For Gradle, run `sfah gradle test --tests <pattern>`.

## Parallel work

Give each piece that touches different files its own git worktree and
subagent, and put the lines from "Start here" into each task. Do not queue their checks. Merge one
piece at a time, run `sfah check` after each merge, then remove the worktrees.
