# The first check, and every check an agent waits for

How long `sfah check` takes next to the standard compiler doing the same work, where the time goes, and which checks cannot be finished within five seconds.

Everything on this page except the table marked "calculated" was measured on a Linux VM with four cores. Nothing was measured on a Mac. Every cell is the median, with the smallest and the largest run in brackets.

## Repeating it

```shell
mise run build
dotnet run --file profiling/firstcheck/run.cs -- prepare    # downloads the projects, builds the other side and the variants
dotnet run --file profiling/firstcheck/run.cs -- measure    # all tables, about three hours
dotnet run --file profiling/firstcheck/report.cs            # rebuilds the tables on this page; --check only compares
```

Subjects: `Microsoft.CodeAnalysis.CSharp` as a single project, eShop.Web and OrchardCore. In the first one, references to neighbours are replaced with a finished assembly, and in two comments the word `<include` is broken up, because with it the worker keeps no root (`profiling/firstcheck/roslyn.patch`).

"Stock" is the compiler of SDK 11.0.100 as shipped, with its own runtime settings. It gets the same arguments, checks four projects at once in one process, shares metadata between them like the compiler server, and stops at the same point: diagnostics and reference assemblies, no IL. It does not start MSBuild. Neither do we in the comparison: the project plan is known to both sides. "Before" is the worker of commit `156a1d6`.

## A cold start against the standard compiler

A new process on both sides, nothing about this code in any cache. Seconds.

<!-- table cold -->
<!-- end -->

On eShop.Web the difference from stock is within the spread of the runs: read it as "no slower", not as "faster".

CPU time after the answer is mostly .NET recompiling hot methods on a background thread. The stock process exits and never pays for it. Counted with it, a green first check of eShop.Web takes more CPU than stock. The work we postpone ourselves costs about half a second there.

## A warm process against the standard compiler

The worker was warmed with `sfah check --no-cache`, which leaves no results, no roots and no shared metadata, and then checked the code for the first time. Stock repeated the same work in one process. Seconds.

<!-- table warm -->
<!-- end -->

`--no-cache` gives every project its own copy of all metadata on purpose, so that it depends on nothing shared. On a large solution this costs more than stock with shared metadata. It is the command for doubts, not the first check.

## Every case an agent waits for

`sfah check` as a user runs it, MSBuild included where it is needed. "Restart" means a new worker: the daemon was restarted or an idle worker was stopped. A branch switch changes one declaration and one method body; the branch is made up for the test.

<!-- table cases -->
<!-- end -->

Over five seconds on this machine:

- The first check ever. MSBuild has to describe the projects, and everything has to be bound once. The next section has the shares.
- An API edit in the base project of a large solution. Almost every project has to be looked at again, and generators run again in each of them.
- The Roslyn project after a restart with an edit in `Binder`, a type spread over more than a hundred files, or in `Symbol`, which most files mention.

## Where the time goes

Projects one at a time, so that CPU time belongs to its stage. The last column runs on one thread and is a floor for the whole check on any number of cores.

<!-- table stages -->
<!-- end -->

In OrchardCore the generators of `OrchardCore.Tests` alone take longer than the five seconds we want, and they need the assemblies of almost all other projects first. With a live root the same edit runs them twice: once before the root turns out to be unsuitable and once in the full check. Removing the second run would help, but five seconds need generators that keep their results between checks.

## One change at a time

A cold check, everything else as shipped. "2 cores" and "1 core" limit the process with `taskset`; for the single project this shows how well one project uses several cores.

<!-- table factors -->
<!-- end -->

What we took from this:

- Dynamic PGO stays off and the worker is shipped as machine code.
- Early optimization helps a large project and does nothing for a small solution. The daemon turns it on when the saved roots contain a large project. The first check ever does not have it yet.
- Server GC pays off. The size of thread stacks and the recording of dependencies cost nothing that can be measured.

The three largest savings are not in the table, because they are changes of the code: identical analyzers of different projects are loaded once, a red answer is confirmed by binding again only the places with errors, and work that only later checks need is done after the answer.

## Other machines, calculated

Not measured. `profiling/schedule.py` replays the recorded stages on a different number of cores. It knows nothing about garbage collection, shared caches and clock speed, and on four cores it is optimistic by up to a third ([scheduling.md](scheduling.md)). A slow core is assumed to do 0.4 of the work of a fast one. Without MSBuild.

<!-- table calculated -->
<!-- end -->
