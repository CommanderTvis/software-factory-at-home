# software-factory-at-home

> **Mom, can we have a software factory?**
> We have a software factory at home.
>
> *The software factory at home:* 30 agents, 30 worktrees, one MacBook, one compiler daemon. AWS bill: $0.

**Status: nothing is built yet.** This README is the target. Numbers in [brackets] are blanks to fill from real runs.

TypeScript got its 10x compiler. Kotlin, C# and Rust are still waiting.

30 agents in 30 worktrees of one repo differ by a few files. The toolchain compiles the whole thing 30 times, the laptop swaps to death, and someone sells you a VM per agent. This project fixes the compiler instead.

It's a compiler daemon and a short skill. The factory is whatever agent you already have.

## What you get

- A type-check command for languages that don't have a convenient one. An agent hears about a type error after the edit that caused it, not an hour later from CI.
- One daemon for the whole machine, with a cache shared between worktrees. The second worktree is almost free. So is the thirtieth.
- The same compiler and the same errors. Gradle, MSBuild and Cargo run as usual, and compiler plugins load unmodified.
- [0] mismatches against the stock compilers in [N] edit sequences. Diff it yourself with `sfah verify`.

## Languages

Kotlin, C# and Rust. Maybe Swift. Latest and LTS compiler versions only.

TypeScript is not here because its checkers are already light enough.

## Install (planned)

```
brew install software-factory-at-home
sfah link
sfah install-skill
```
