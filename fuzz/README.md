# Fuzzer

Looks for false greens and false reds. It makes several git worktrees from a C# solution, edits them at the same time with long random sequences, and after every step compares `sfah check` with `sfah check --no-cache`. Some steps are also compared with `dotnet build` on the stock `csc`. The exit code and the sorted diagnostics are compared.

```shell
mise run fuzz --short              # for the test suite: 6 steps in three worktrees on each SDK
mise run fuzz                      # 60 steps on each SDK
mise run fuzz --time 8h            # run until the time is up
mise run fuzz --self-check --time 1h --steps 120   # the edit path only, many times more steps
mise run fuzz --seed 42 --sdk 11.0.100
mise run fuzz --solution fuzz/patterns/Patterns.slnx
mise run fuzz --solution ~/src/app/App.slnx --root ~/src/app
mise run fuzz replay artifacts/fuzz/cases/<case>   # several cases or a whole folder of them are fine too
mise run fuzz shrink artifacts/fuzz/cases/<case> --shrink-time 20m   # keep shrinking
mise run fuzz public --self-check --time 30m   # a public solution with NuGet packages, pinned to a commit
mise run fuzz repro fuzz/found fuzz/fixed   # write every repro.cs again from its case.json
mise run fuzz builds --time 1h     # builds after `sfah link` against the stock csc, byte for byte
mise run fuzz:prove                # test the fuzzer itself
```

It needs a built `artifacts/dist` (`mise run build`); `--sfah` selects another sfah. `mise run fuzz -- --help` prints all options. Exit code 1 means a difference was found, 2 means the run proved nothing.

## Solutions

`solution` is six ordinary projects with warnings, generics and indirect dependencies. `patterns` is two projects where the compiler looks for members by itself: `foreach`, `await`, `using`, deconstruction, ranges, interpolated strings, collection expressions. There a new member changes the meaning of a file that never mentions its name.

## How a run works

All worktrees share one daemon and one cache, and a round edits all of them at once. Edits know the syntax but not the types, so some of them break the code. After a few red steps a worktree goes back to its last green state. Otherwise parse errors would hide everything else.

Half of the edits go to projects that others depend on. The "breaks dependents only" kind («только для зависимых» in the output) changes something the project itself does not use: the project stays intact, and the error must appear in its direct dependents or only in the transitive ones. The summary says how often that happened.

The reference answer is computed in a separate copy of the worktree with its own daemon. `--no-cache` refreshes the project plan and the files in `obj`, so in a shared folder it would repair stale data before anyone noticed it. The reference answer depends only on the content, so it is not computed again for a state already seen.

Exit code 2 means the check could not be done. If both sides return it, they agree; if only one does, that is a difference.

Before some rounds (`--restarts`) the daemon is stopped: three seconds after the answers, or right away, while the worker is still writing to disk what has to survive a restart.

The stock build does not compile projects that depend on broken ones, and it runs analyzers, which `sfah check` does not. Only `CS` diagnostics are compared, and only in the projects the build reached.

After `dotnet build` a worktree holds built assemblies, and MSBuild behaves differently. `--builds` sets the share of such steps. Unless `--builds` is 0, there is always one build in the middle of a sequence, with `--short` too.

## The edit path

The answer at risk is the one the worker got by rechecking only the changed files. The fuzzer reads from `sfah check --json --verbose` how each project was checked: from the cache, as an edit, or in full. The summary gives the share of edit checks among the checks that really ran. If it is below `--min-incremental`, the run is invalid: exit code 2.

With `--self-check` the worker gets `SFAH_VERIFY_INCREMENTAL=1` and compares every edit check with a full one by itself: diagnostics, exit code and reference assembly. The separate reference answer with MSBuild is then needed only now and then; `--full-rate` sets its share. The commit hash in the assembly version is turned off in this mode: the edit path ignores it on purpose.

The seed determines the edits, the branches and the steps chosen for the stock build. It does not determine the order of threads within a round: a case that did not repeat in three attempts is saved whole and marked as a probable race.

## Builds

`builds` checks the files that a build writes. It creates real git worktrees whose paths differ in length, contain one another, have spaces or letters outside ASCII, or are long enough to move a length in the metadata over 128 or 16384 bytes. All of them build the same code at once after `sfah link`, so most results are relocated from a neighbour. The solution gets random settings and code that bring the path into the files: embedded PDB and sources, documentation, signing, `PathMap`, resources, `CallerFilePath`, `#line`, a generator that writes the path in different places, Razor pages, and paths written by the author.

The first build of a sequence is a real `dotnet build`, once with `sfah link` and once without. It also records the arguments of `csc`. The later steps start the compiler with these arguments directly, which is many times faster. Every step compares the assembly, the PDB, the reference assembly, the documentation, the messages and the exit code. Some worktrees run `sfah check` during the build, and its colour must be the same.

The summary says how many results were relocated, copied and compiled, and why some were not relocated. If too few were relocated, or some builds went past the worker, the run is invalid: exit code 2.

A difference is repeated with two builds on an empty cache and shrunk by files. The case holds `build.json`, `start` and both versions of the files in `files`. It has no `repro.cs`; `mise run fuzz replay` repeats it. The code of a case may have a compile error in one project: the fast steps compile project by project, so a difference in another one still counts. The replay then compares the projects that were built and says so.

## A case

A sequence that shows a difference is shrunk: first the steps, then projects, files, members and expressions. A quick compilation inside the fuzzer filters the candidates, and the real sfah with an empty cache accepts them. The result is in `artifacts/fuzz/cases`:

- `README.md` — what differs and which steps lead to it;
- `start` and `steps` — the initial state and the files of each step;
- `repro.cs` — reproduces the case without the fuzzer, with nothing but the .NET SDK 11: `dotnet run --file repro.cs -- path/to/sfah`.

A case found in the real sfah and not fixed yet goes to `found`. Once fixed, it moves to `fixed`, and `mise run test` replays it every time.

## Testing the fuzzer itself

`mise run fuzz:prove` builds a copy of the worker with a bug from `bugs`. The fuzzer must find the bug, and the recorded case must reproduce on the broken sfah and not on the correct one.

- `stale-size` — a file of the same size counts as unchanged;
- `stale-lines` — blank lines are not in the key, and a cached warning points to the old line;
- `missed-dependent` — project assemblies are not in the key, dependents do not notice edits;
- `missed-transitive` — a project sees the old assembly of something it depends on indirectly;
- `lost-record` — a root read from disk loses the diagnostics of method bodies: after a daemon restart an error in an untouched file disappears;
- `lost-warning` — the check loses warning CS0618 even without the cache, only the stock `csc` can show it;
- `unrecorded-names` — the edit path does not remember which names a file looked up (searched for in `patterns`);
- `unrecorded-fields` — the edit path does not remember which fields a file reads and writes;
- `lost-project-boundary` — an edit in one project does not reach the files of another;
- `stale-base` — a new root remembers the files of the previous one, so after a branch switch an edit is compared with an old state;
- `moved-author-path` — a relocated build replaces a path that the author wrote in the source;
- `moved-long-blob` — a relocated build reads blobs of 128 to 255 bytes at a wrong offset, as if their length took one byte;
- `moved-column` — in a relocated PDB the end of a statement stays in the old column;
- `no-incremental` — the edit path is not used at all, the run must become invalid.

Every solution of `builds` has a project `Lengths` with the worktree path and texts of three lengths in its assembly attributes. It depends on nothing, so it relocates whatever else the seed chose, and `moved-long-blob` shows up in the first build.

Bugs in `worker/src/Reuse/` and `Roots.cs` are searched for with `--self-check`, bugs in `worker/src/Relocation/` with `builds`. `mise run fuzz:prove <name>` tests one bug, `--jobs` sets how many are tested at once, `--time` how long one search may take and `--tries` how many seeds are tried.

If the worker sources changed and a patch no longer applies, it has to be made again.
