# Intent

Written down on 2026-12-24 from a conversation with Claude. There is no code yet. Unless stated otherwise, the ideas belong to Rick and are retold in other words. The full log, correspondence with people and the list of buyers are in `private/` and never enter git.

## What it is

One compile daemon per machine for the fat compilers: kotlinc, Roslyn, rustc, possibly Swift. Its cache is shared by all git worktrees. It comes with a short skill that any agent loads. The command is called `sfah`.

The idea: in a couple of days of work, the fat compilers (rustc, kotlinc, Roslyn) can be made light, taught to reuse a cache between worktrees and put on a common daemon.

The product layer replaces the compiler binary with its own interface to this daemon.

## Where it hurts

Working with worktrees has become awkward: twenty compilers either wear out the SSD with swap or queue up, and development slows down for no good reason. In the end everything has to move to the cloud, with 30 VMs started to compile the same file 30 times.

People move to the cloud exactly where there is no modern compile daemon.

Gradle daemons are light; the heavy ones here are Roslyn and kotlinc.

## Thesis

A cloud agent factory is needed because compilers do the same work many times. Fix the compiler and a laptop is enough.

The thesis for the public: you do not have to pay for the cloud, this is a tooling problem, and twenty agents can work on your own machine instead of a rented one at 20 dollars an hour.

It is a snarky and loud counter-narrative to the mainstream: everyone moves to cloud factories and pays AWS bills where an ordinary MacBook would do for 30 agents.

A factory larger than one VM is a consequence of shortcomings in developer tools.

## Why this will matter more, not less

When R&D gets cut, the main costs will be GPUs for inference and CPUs for verification.

Tokens get cheaper, there is more code, and every line has to be checked. Today the CPU is almost invisible in money next to inference, so what sells now is time: the agent thinks for seconds and waits for the build for minutes.

Sooner or later the code has to be compiled anyway, and if that is put off until deployment, the agent's feedback loop stretches to about an hour.

An agent already writes code without running it well enough, probably better than a human. Compilation could be left to CI alone, but the thought only arises because compilation is expensive. For TypeScript this is solved; for Kotlin, C# and Rust it is not.

Speed decides how often an agent checks itself. If a check takes a second, it runs after every edit, and the error is always in what was just written.

## Type checking first

An AI agent often needs only the front end, but many compilers have no way to run just that. TypeScript has one: `tsc --noEmit`.

Hence the main way into the product: `tsc --noEmit` for Kotlin and C#. It is useful from the first agent, not the thirtieth. A mistake in such a check does not reach production, because the final build is done by ordinary code generation.

Rust has the button, `cargo check`. The complaint there is different: every worktree checks the same code again.

## Why not LSP

In Rick's own eval LSP gave nothing. The gain, if there is one, shows at most on closed mega-projects that were not in the training data, and projects are not only like that.

Take the type checker away from an agent, and for several popular languages it will write its own right in `/tmp`.

LSP helps to search, and a model can search with grep. It has nothing to replace checking with: without it, it writes its own, a bad one. Here the very same compiler answers, just quickly.

## Decided

- Surgery, not a rewrite. The code of checks, lowerings and passes does not change, so compiler plugins work unmodified.
- All languages are done at the same time.
- The compiler is replaced, not the build system. Gradle and MSBuild run as usual.
- Only latest and/or LTS are supported.
- The agent itself decides which tests are affected; there is no separate command for that.
- There is no agent or orchestrator of our own, only a skill. Its description works as the trigger.
- There is a queue, but it is a safety fuse. Without a shared cache it trades swap for waiting.

To all lowerings a tree behaves as before, but inside it holds a reference to the root and a diff.

There is no reason to change the checks, lowerings and passes themselves: in the target scenario that saves almost no RAM. The expensive part of the work is running the compilers' tests after the changes.

Many languages already have everything for incremental builds and caches (addressing, serialisation of caches and trees); only reuse between worktrees is missing.

There is no need to pick one language first; everything is done at the same time.

Fast replacements are not released for every compiler version, only for latest and/or LTS.

There is no point in contributing to the compilers themselves: it is easier to make our own versions and prove 99.9% compatibility.

## Trust

It is impossible to prove formally that the behaviour of a whole compiler is preserved. What remains is keeping the changes surgical and regression tests that add nines.

If the checks are untouched, one property has to be proven: a result with the cache equals the result without it. What breaks it is a forgotten dependency in the cache key, mutable state leaking between worktrees, and races.

What to test with:

- the compilers' own tests (in Kotlin, according to Rick, on the order of 100K cases);
- every commit from the history of large open projects: the stock compiler against the daemon;
- random sequences of edits and reverts from many worktrees at once, compared after every step.

Zero mismatches in N independent runs give, with 95% confidence, an error rate below 3/N: 99.9% takes about 3 thousand runs, 99.99% about 30 thousand. This holds only for code similar to the tested code, so the projects have to be diverse.

## Suggested by Claude, not confirmed by Rick

- Return a green result at once, and check a red one obtained with the cache again without it. A false error is more dangerous than a missed one: the agent will go and repair correct code.
- Share the standard library and dependencies first. They are the same in all worktrees and do not change with edits, so this is the safest piece.
- In Kotlin, start with the Analysis API rather than batch kotlinc.
- The commands `sfah doctor`, `link`, `check`, `verify`, `install-skill`. All are invented, none exists.

## Languages left out

TypeScript: `tsgo` and other checkers are so light that they need neither good incrementality nor object reuse.

There are languages for which the idea is hopeless: those with macros, such as Perl and Lisp.

A possible continuation is to do the same for the now fashionable languages with formal verification: Lean, Dafny, Verus and others.

## Objections already raised

It is unclear what this is for: two or three agents are already hard to manage, and few people have thirty worktrees so far. Today only those who review very little work with that much parallelism, Rick included. But in a year it may become the norm for most projects.

That is why the pitch leads with fast type checking, and thirty agents remain the video and the meme.

Type systems have a great many edge cases, and they are Turing complete. The daemon does not decide types itself; it runs the same checker and remembers the result.

Maintenance and backports can wear you out. Only latest and LTS, and the amount of surgery is small.

Tests remain. The daemon does not speed them up. It filters out broken code before the tests, and the skill says to run only the affected ones.

## What makes each compiler heavy (from Claude's memory, to be verified)

- kotlinc: JVM warm-up and the heap. The K2 tree is mutable and is resolved in phases, so it cannot simply be shared. The Gradle plugin already hands work to a separate daemon.
- Roslyn: mostly the heap. Syntax trees are immutable, a compile server already exists, MSBuild lets you set your own path to `csc`, and there is `PathMap` for paths.
- rustc: LLVM and monomorphisation. The gain from a daemon is probably the smallest here. Procedural macros can read files and the environment, and such results must not be cached.

## Lines for a post

- TypeScript got its 10x compiler. Kotlin, C# and Rust are still waiting.
- You don't need a cloud agent factory. You need a compiler that isn't stupid.
- Your cloud bill is a skill issue.
- Same compiler. Same errors. One process instead of thirty.
- Thirty worktrees, thirty copies of the same standard library in RAM. Why?
- Take away an agent's type checker and it will write its own in /tmp. Thirty agents, thirty type checkers, all wrong. Or run the real one, once.
- LSP tries to make the agent smarter. I just stop it from waiting.
- We rented a datacenter to avoid fixing a compiler.

Video: an ordinary MacBook, 30 agents, a flat memory graph, next to it a cost counter for thirty cloud machines. The agents in the video run tests too.

## Name

Rick likes the name software-factory-at-home: long, but a good meme.

As of 2026-12-24 GitHub has no repositories with this name, and both it and `sfah` are free in Homebrew, npm and crates.io. Nothing has been reserved. `skill-issue` is taken.
