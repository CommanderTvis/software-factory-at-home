# software-factory-at-home

> **Mom, can we have a software factory?**
> We have a software factory at home.
>
> *The software factory at home:* 30 agents, 30 worktrees, one MacBook, one compiler daemon. AWS bill: $0.

**Status: early.** C# works from source. Kotlin and Rust are still waiting. There is no published build yet, and numbers in [brackets] are blanks to fill from real runs.

TypeScript got its 10x compiler. Kotlin, C# and Rust are still waiting.

30 agents in 30 worktrees of one repo differ by a few files. The toolchain compiles the whole thing 30 times, the laptop swaps to death, and someone sells you a VM per agent. This project fixes the compiler instead.

It's a compiler daemon and a short skill. The factory is whatever agent you already have.

## What works today

- `sfah check`: a type check for C#, which never had a convenient one. No build first. An agent hears about a type error after the edit that caused it, not an hour later from CI.
- One daemon, with a cache shared between worktrees. A project you didn't touch is not compiled again, in the second worktree or the thirtieth.
- `sfah link`: ordinary `dotnet build` compiles through the same daemon. If the daemon can't, stock `csc` does.
- `sfah verify`: compiles with stock `csc` and with Software Factory at Home and compares. [0] mismatches in [N] edit sequences.
- After an edit, only the changed files and the files that use a changed name are checked again, across projects too. If that finds an error, the project is checked again without the cache before you hear about it.
- `sfah doctor`, `status`, `stop`, `unlink`, `install-skill`.
- A skill that tells agents to only type-check while they work, and to build only to run tests or to ship an artifact. [How it was tested](docs/skill-evaluation.md). [How the daemon works](docs/architecture.md) (in Russian, like the CLI messages).

## What does not

- Kotlin and Rust. Planned. Maybe Swift.
- SDKs other than .NET 10.0.404 and 11.0.100. Others build with stock `csc` as before, and `sfah check` says it can't (exit 2).
- Analyzers. `check` runs source generators and the compiler's own diagnostics, not analyzers, so a build that treats their warnings as errors can still fail.
- Edits to the set of files. After you add or delete a file, or change a project file, MSBuild has to plan the whole solution again. On OrchardCore (224 projects, 4 cores) that took 40 to 50 seconds.
- A published build. The nightly workflow and the one-line installer below are ready but have no address yet, and the Homebrew formula is a draft.
- Windows and macOS are targets. This README was tried on Linux x64 only.
- Speed and memory numbers: [seconds for a check after an edit], [MB per extra worktree].

TypeScript is not here because its checkers are already light enough.

## Install

Not published yet. Once the nightly build runs, on macOS (Apple Silicon) and Linux:

```
curl -fsSL <this repo>/releases/download/nightly/install.sh | sh
```

It needs no sudo. The program goes to `~/.local/share/sfah`, a link to it to `~/.local/bin/sfah`; the archive is checked against its SHA-256. The same command updates it. On Windows it will come through winget, from the [commandertvis source](https://github.com/CommanderTvis/winget), which takes the zip files of the same nightly. Your shell files and your builds are left alone until you run `sfah link`. You bring your own .NET SDK.

To remove it, do the steps in [Undo](#undo), then `rm -r ~/.local/share/sfah ~/.local/bin/sfah`.

## Build from source

You need git, and nothing else has to be installed first: `scripts/mise` downloads a pinned [mise](https://mise.jdx.dev), checks its SHA-256, and mise brings Rust and both .NET SDKs. It all stays in mise's own folder.

```
git clone <this repo> software-factory-at-home
cd software-factory-at-home
scripts/mise trust
scripts/mise install
scripts/mise run build
```

On Windows type `scripts\mise` instead, from cmd or PowerShell. Rust there also needs the linker from Visual Studio Build Tools (the C++ workload). If you already have mise, use it as usual.

The result is `artifacts/dist/bin/sfah`, with its workers next door in `artifacts/dist/libexec`. Keep them together.

## Try it in five minutes

From the checkout of Software Factory at Home, then in a C# repo of yours that uses one of the SDKs above:

```
export PATH="$PWD/artifacts/dist/bin:$PATH"
cd ~/code/your-repo

sfah doctor                  # SDK supported? (exit 1 until you link, that's fine)
sfah check                   # first time: MSBuild restores and plans, then the compiler runs
git worktree add ../second
cd ../second
sfah check                   # same code, so it comes from the cache
sfah status                  # the daemon, its memory, its cache hits
```

Now break a type and run `sfah check` again. Exit codes: 0 compiles, 1 errors, 2 the check couldn't run and says why (two solutions in one folder: name one).

Give your agent the skill (Claude Code and Codex):

```
sfah install-skill
```

And if you want `dotnet build` and `dotnet test` to use the daemon too:

```
sfah link
```

It changes builds for your user account, not your repo. `-p:SfahDisabled=true` skips it for one build.

If you don't trust our compiler, keep the stock one in CI. We would save you little there anyway: a CI run usually starts on a clean machine, so there is nothing to reuse.

## Undo

```
sfah unlink                  # stock csc is back
sfah stop
rm -rf ~/.sfah               # cache, logs, the csc stand-in
rm -rf ~/.claude/skills/software-factory-at-home ~/.agents/skills/software-factory-at-home
```

Then delete the checkout or the installed program. Your repos were never edited: it only fills `obj/`, like any build.
