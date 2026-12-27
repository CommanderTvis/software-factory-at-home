# NativeAOT publish from a store

`dotnet restore` and `dotnet publish` take the finished result from a store when nothing they depend on has changed. The user's script, projects and options stay as they are. How it works and how to turn it on is in [publish/README.md](../publish/README.md). This file is generated from the data; do not edit it.

## Result

The whole command, from typing it to the running program, takes 0.97 s when nothing has changed; stock takes 17.2 s. In a new worktree with the same sources it takes 3.77 s, stock 320 s. The slowest of all repeats took 3.86 s; the target is 5 s.

An edit is a miss: the first publish after it runs the stock build in full. Only a repeat is fast.

### The stand-in

135 projects, 236365 lines of C#, 114 XAML files.

| Case | stock | Software Factory at Home | runs |
|---|--:|--:|--:|
| same worktree, nothing changed | 17.2 s (16.2–17.8) | 0.97 s (0.9–1.0) | 5 / 5 |
| output folder deleted | 17.2 s (16.5–17.6) | 1.08 s (1.0–1.3) | 5 / 5 |
| all `obj` and `bin` deleted | 355 s | 0.98 s (0.9–1.4) | 1 / 5 |
| new worktree with the same sources | 320 s | 3.77 s (3.6–3.9) | 1 / 5 |
| switched to another branch and back | 293 s | 0.96 s (0.9–1.6) | 1 / 5 |
| new commit in the version stamp, same sources | 261 s | 2.46 s (2.3–2.5) | 1 / 5 |
| nothing changed, file cache of the system empty | 14.9 s (13.5–18.9) | 1.73 s (1.7–1.8) | 5 / 5 |
| first build, empty store | 308 s | 475 s | 1 / 1 |

### SourceGit

5 projects, 117062 lines of C#, 184 XAML files.

| Case | stock | Software Factory at Home | runs |
|---|--:|--:|--:|
| same worktree, nothing changed | 3.27 s (3.3–3.6) | 0.45 s (0.4–0.5) | 5 / 5 |
| output folder deleted | 3.30 s (3.2–3.4) | 0.50 s (0.5–0.6) | 5 / 5 |
| all `obj` and `bin` deleted | 111 s | 0.45 s (0.4–0.7) | 1 / 5 |
| new worktree with the same sources | 114 s | 2.13 s (2.1–2.2) | 1 / 5 |
| switched to another branch and back | 109 s | 0.45 s (0.4–0.8) | 1 / 5 |
| new commit in the version stamp, same sources | 108 s | 2.77 s (2.6–2.9) | 1 / 5 |
| nothing changed, file cache of the system empty | 3.82 s (3.8–4.0) | 0.88 s (0.8–0.9) | 5 / 5 |
| first build, empty store | 115 s | 122 s | 1 / 1 |

Median and range of the time from the command `dotnet run --file run.cs` to the first words of the running program. The packages are already downloaded.

## What stays above the target

No repeat of either program. What still runs the stock build in full:

- The first build on a machine and the first build after an edit: 475 s for the stand-in. See below.
- The first commit after a tag in a project that writes `git describe` into the program, as SourceGit does. The answer grows from `v2026.26` to `v2026.26-1-1a870305`, and text of another length does not fit into a finished program. The same happens when the number of commits after the tag gets one more digit.

Why longer text cannot be put in: a release program is compiled as a whole. The text of an attribute lies in one block with all other reflection data, records there are found by their position, and the tables that hold these positions are spread over the program. One more character moves everything behind it. So the compiler for native code (ILC) has to run again over the whole program, and that is most of the build. The stock build already compiles only the assemblies whose text changed, if `obj` is still there.

Separate object files do not help a release. In that mode a changed assembly is compiled alone, but only because nothing is optimised or removed across assemblies: the program is another one, larger and slower. Its own description says that release builds stay as they are. What could help is an ILC that keeps its analysis from the last build and writes only the reflection data and the object file again. The research on an incremental ILC has a prototype like that. It takes a clean build for a changed attribute today, so this is a large piece of work and is not done here.

## Step by step

The stand-in with nothing changed, medians.

| Step | stock | Software Factory at Home |
|---|--:|--:|
| `dotnet restore` | 5.51 s | 0.22 s |
| `dotnet publish` | 11.2 s | 0.21 s |
| start of the script, start of the program | 0.45 s | 0.52 s |

## Is it the same result

All 147 files of the output folder are byte for byte those of the full build that filled the store, in the same worktree and in a new one. Two things differ from a clean stock build made at that moment in that folder:

- With a new version stamp or a new commit the program carries the new text, but the module ids, the build id and the checksum of its `.dbg` file stay those of the build that made the code. This is intended: only the stamp changed, the code is the same, and by these ids a debugger finds the debug files of exactly this code. A `.pdb` file may contain the source of the attributes, and it keeps the old text there. If source generators from outside the SDK see the stamp, they are run again with the new text first, and the finished program is used only if they produce the same.
- In another worktree the debug files name the sources of the worktree that was built. A clean build there also writes the methods in another order, because the module id depends on that path.

Advice for projects that want the second difference gone: `<PathMap>$(MSBuildThisFileDirectory)=/_/</PathMap>` in `Directory.Build.props`. Then a hit in a new worktree equals a clean build there to the byte. It is not needed for speed, and Software Factory at Home does not change any project by itself.

`mise run publish:check` compares answers with clean stock builds of a small program with C# and C code: files, permissions, messages, exit code and what the program prints. 38 cases pass. `mise run publish:prove` plants 32 bugs, one in each rule, and the checks find all of them. Then 25 random edits in a row: 5 answers came from the store and 20 from a build, all equal to a clean one.

| Planted bug | Found by |
|---|---|
| `bound` | path-in-program |
| `branch` | branch-name |
| `capture` | output-spoiled |
| `commit` | commit |
| `commit-use` | commit-changed-by-project |
| `damaged` | damaged-store |
| `environment` | environment |
| `front` | generator-of-stamp |
| `front-analyzers` | analyzer-of-stamp |
| `front-references` | generator-of-reference |
| `front-skipped` | generator-not-run |
| `ignored` | ignored-source |
| `leftover` | branch |
| `mode` | output-deleted |
| `native` | native-source |
| `nested` | commit-inside-stamp |
| `options` | options |
| `packages` | package-content |
| `present` | same |
| `processor` | processor |
| `products` | product-among-sources |
| `race` | edit-during-build |
| `refresh` | older-source |
| `restore` | package-version |
| `root` | worktree |
| `signature` | commit-in-attributes |
| `stamp-old` | stamp |
| `stamp-use` | stamp-in-code |
| `time` | same-size-and-time |
| `warnings` | obj-deleted |
| `weaver` | program-of-stamp |
| `yesterday` | day-old-restore |

## What filling the store costs

First builds in pairs, stock and with an empty store, in changing order. Clocks inside show how long the command waited for the store and not for `dotnet`.

| Program | Pairs | stock | with an empty store | difference in a pair | waited for the store | share |
|---|--:|--:|--:|--:|--:|--:|
| SourceGit | 5 | 105 s (103–107) | 107 s (97–109) | +1.4 s (-9.6 to +3.8) | 0.18 s | 0.2 % |
| the stand-in | 2 | 483 s (479–487) | 472 s (457–486) | -11.4 s (-22.0 to -0.9) | 0.83 s | 0.2 % |

The limit is 2 %. While the command waits, the output is copied aside, because a script may move or sign it right away. Hashing and storing come after the answer, in a process with low priority.

In the tables above, the stock rows of the stand-in come from an earlier session in which the same machine was faster. Only the pairs compare first builds fairly.

## The first build

With an empty store the stock build runs in full. The limit for it is 5 minutes. The table shows the stand-in at 3 sizes, one run each, restore and publish together.

| Projects | Lines of C# | Whole | Restore | C# and XAML | ILC | Link | ILC, cores used | ILC memory |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 74 | 114,426 | 186 s | 4 s | 62 s | 110 s | 10 s | 2.0 | 3.5 GB |
| 104 | 174,396 | 275 s | 6 s | 83 s | 169 s | 17 s | 1.9 | 4.8 GB |
| 135 | 236,365 | 393 s | 8 s | 99 s | 268 s | 18 s | 1.7 | 5.2 GB |

A straight line through the smallest and the largest size crosses 5 minutes at about 180,000 lines in 110 projects. The stand-in itself needs 393 s: it is over the limit by 93 s, and the store does not change that.

Both numbers are rough. The 6 full stock builds of the stand-in on this page took from 261 to 393 s, and only this table starts each build with a new compiler server. So the stand-in is near the limit, not clearly on one side of it.

What stands in the way at the largest size, longest first. The parts of ILC come from a second run of it with clocks inside; its object file was the same to the byte.

| Part | Time |
|---|--:|
| C# compiler, XAML, copying and the rest of MSBuild | 99 s |
| ILC: write the object file | 96 s |
| ILC: find the code that the program can reach | 61 s |
| ILC: walk the graph of what needs what, sort it | 35 s |
| ILC: machine code of the methods | 32 s |
| link and split off debug data | 18 s |
| restore | 8 s |

ILC uses 1.7 cores of 4 on average.
