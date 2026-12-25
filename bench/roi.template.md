# Is it worth moving to Software Factory at Home

<!-- Built by `mise run bench:roi` from bench/roi.template.md and bench/results. Edit the template, not this file. -->

`sfah check` answers "does it compile"; `dotnet build` also produces the program. Measured below: how long one agent waits when N agents edit their own worktrees of one project and check them at the same time.

{{table conditions}}

## In short

- An edit in an existing file: `sfah check` saves {{saved eshop stock check 1 leaf-body root-body root-api}} s at N = 1 and {{saved eshop stock check 4 leaf-body root-body root-api}} s at N = 4 on eShop.
- A new file: at N = 1 `sfah check` takes {{wait eshop check 1 leaf-file}} s in a leaf project against {{wait eshop stock 1 leaf-file}} s for `dotnet build`. At N = 30 the median wait is {{wait eshop check 30 leaf-file}} s and the longest {{longest eshop check 30 leaf-file}} s.
- `dotnet build` through Software Factory at Home takes about as long after an edit as without it, and longer after an API edit at N = 4: {{wait eshop build 4 root-api}} s against {{wait eshop stock 4 root-api}}. It is faster only in a fresh worktree with code the daemon has seen, and after an edit is undone.
- With stock, {{largest eshop stock}} eShop worktrees fit in {{ram}} GB; at {{stopped eshop stock}} a build did not finish in {{limit}} s. With `sfah check` all {{largest eshop check}} completed, with a memory peak of {{peak eshop check 30}} GB.
- `sfah check` does not run analyzers. On eShop that hardly matters after an edit. On Quartz.NET, switching analyzers off alone brings an API edit from {{wait quartz stock 1 root-api}} s to {{wait quartz bare 1 root-api}} s, without Software Factory at Home.
- If your CI fails on analyzer warnings, you still need `dotnet build` before you push.

It is worth moving if you run several agents and they often ask "does it compile". If you need the built programs, for tests for example, this version of Software Factory at Home gives almost nothing.

## Time after an edit

Brackets show the range over all repeats and worktrees. A minus in the "saved" column means Software Factory at Home is slower. "Within spread" means that repeats of the two overlap. The leaf is a project nothing depends on, the root is the project most others depend on.

{{table edits}}

"Warm servers" means a fresh worktree whose code the daemon has already checked in another one. All worktrees here start from one commit. This is the best case for a shared cache: the further the branches diverge, the smaller the gain. Diverged branches were not measured.

## How much of this comes from analyzers

`dotnet build` runs analyzers and `sfah check` does not, so part of the gain does not come from Software Factory at Home. The "stock without analyzers" column is `dotnet build -p:RunAnalyzers=false`: you can have that saving without moving. Source generators run in all three cases.

{{table analyzers}}

On eShop analyzers matter mainly in the first build. At N = 1 a cold `sfah check` is no faster than stock without analyzers: its whole gain there comes from analyzers. After edits they cost little, and the gain comes from Software Factory at Home.

Quartz.NET is the opposite case: the compiler and analyzers take most of its build. There, analyzers alone cost {{saved quartz stock bare 1 root-body root-api}} s after an edit in the root project at N = 1 and {{saved quartz stock bare 4 root-body root-api}} s at N = 4. This version of Software Factory at Home was not measured on Quartz.NET, so its own share there is unknown.

There is one run without analyzers for each N, so treat small differences in these tables as noise.

## How time grows with the number of worktrees

{{table growth}}

A dash means there is no measurement.

## Memory and disk

{{table memory}}

The bench limit is {{cap}} GB: that is what a {{ram}} GB machine leaves for builds. Building through Software Factory at Home at N = 8 and above was not measured. Quartz.NET is heavier: stock already peaks at {{peak quartz stock 4}} GB at N = 4.

`bin` and `obj` of one eShop worktree take {{disk eshop stock}} MB. `sfah check` does not create them; it has one cache for all worktrees: {{cache eshop check 1}} MB at N = 1 and {{cache eshop check 30}} MB at N = 30.

## Building only the changed project

This way neither compiler sees errors in the projects that depend on it.

{{table project}}

## Where the time goes

These conclusions come from the same runs. Time per stage inside the worker was not measured.

A new file changes what the project consists of, and the build plan is requested from MSBuild again. On eShop at N = 1 a new file in the leaf project takes {{wait eshop check 1 leaf-file}} s and a method body edit in the same project {{wait eshop check 1 leaf-body}} s. Plans are made for one worktree at a time. At N = 8, checking a single project, answers came one after another, every {{queue eshop project 8 leaf-file}} s, and the last agent waited {{longest eshop project 8 leaf-file}} s.

After an API edit the wait is for the compiler: projects that depend on the changed one are checked again in the daemon's {{slots}} slots.

In `dotnet build` through Software Factory at Home the time goes to MSBuild itself. At N = 1 a build without edits takes {{wait eshop build 1 noop}} s and one with a method body edit {{wait eshop build 1 leaf-body}} s.

## What the worker holds

eShop, `sfah check`:

{{table worker}}

Thirty identical worktrees are almost free. Memory grows with edits: each worktree gets its own versions of projects. What the heap holds by type was not measured.

## What would improve the result most

Each size is an upper estimate from the difference between measured steps on eShop.

1. Do not ask MSBuild for the whole plan after a new file: up to {{gap eshop check 1 leaf-file leaf-body}} s at N = 1, {{gap eshop check 4 leaf-file leaf-body}} s at N = 4 and {{gap eshop check 30 leaf-file leaf-body}} s at N = 30.
2. Check fewer dependent projects again after an API edit: up to {{gap eshop check 1 root-api root-body}} s at N = 1 and {{gap eshop check 30 root-api root-body}} s at N = 30.
3. Do not run MSBuild for unchanged projects in `dotnet build` through Software Factory at Home: up to {{wait eshop build 1 noop}} s at N = 1 and {{wait eshop build 4 noop}} s at N = 4.

## Repeating this

`mise run bench:roi -- --measure` builds the code, measures what this machine lacks and rebuilds this document. `mise run bench:roi -- --check` fails if the document does not match the data. Next to each data file in `bench/results` lies its passport, `.run.json`: machine, code, project commits, SDK. Passports marked `reconstructed` were written after the measurement from what the files and git prove.

Both compilers were measured on one virtual machine, with the same steps and memory limit. The number of edit rounds in a run is {{rounds eshop check 1}} at N = 1, {{rounds eshop check 4}} at N = 4 and {{rounds eshop check 8}} from N = 8.

How far a repeat may differ, from runs that were made twice: the median time of the same step differed by {{repeat eshop}}. Peak memory of the same step differed by up to {{repeat-memory eshop}}. Single answers differ more, as the ranges in the tables show. Two runs give only a rough bound: if a repeat on the same machine type differs more, measure once more before calling it a contradiction.

Another machine was not compared: seconds measured on it neither confirm nor refute these. Compare it with stock measured there; the command above does that by itself. NuGet packages come from the projects' own version files and are not locked by the bench.
