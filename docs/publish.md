# NativeAOT publish from a store

`dotnet restore` and `dotnet publish` take the finished result from a store when nothing they depend on has changed. The user's script, projects and options stay as they are. How it works and how to turn it on is in [publish/README.md](../publish/README.md). This file is generated from the data; do not edit it.

## Result

The whole command, from typing it to the running program, takes 0.88 s when nothing has changed; stock takes 17.2 s. In a new worktree with the same sources it takes 3.11 s, stock 320 s. The slowest of all repeats took 3.14 s; the target is 5 s.

An edit is a miss: the first publish after it runs the stock build in full. Only a repeat is fast.

### The stand-in

135 projects, 236365 lines of C#, 114 XAML files.

| Case | stock | Software Factory at Home | runs |
|---|--:|--:|--:|
| same worktree, nothing changed | 17.2 s (16.2–17.8) | 0.88 s (0.8–0.9) | 5 / 5 |
| output folder deleted | 17.2 s (16.5–17.6) | 0.96 s (0.9–1.1) | 5 / 5 |
| all `obj` and `bin` deleted | 355 s | 0.85 s (0.8–1.1) | 1 / 5 |
| new worktree with the same sources | 320 s | 3.11 s (3.0–3.1) | 1 / 5 |
| switched to another branch and back | 293 s | 1.04 s (0.8–1.3) | 1 / 5 |
| new commit in the version stamp, same sources | 261 s | 1.47 s (1.4–1.5) | 1 / 5 |
| nothing changed, file cache of the system empty | 14.9 s (13.5–18.9) | 1.45 s (1.4–1.5) | 5 / 5 |
| first build, empty store | 308 s | 417 s | 1 / 1 |

### SourceGit

5 projects, 117062 lines of C#, 184 XAML files.

| Case | stock | Software Factory at Home | runs |
|---|--:|--:|--:|
| same worktree, nothing changed | 2.59 s (2.5–2.6) | 0.37 s (0.4–0.4) | 5 / 5 |
| output folder deleted | 2.56 s (2.5–2.6) | 0.39 s (0.4–0.5) | 5 / 5 |
| all `obj` and `bin` deleted | 89.3 s | 0.38 s (0.3–0.5) | 1 / 5 |
| new worktree with the same sources | 98.1 s | 1.52 s (1.5–1.7) | 1 / 5 |
| switched to another branch and back | 92.5 s | 0.50 s (0.4–0.6) | 1 / 5 |
| new commit in the version stamp, same sources | 92.5 s | 89.6 s (88.0–95.8) | 1 / 5 |
| nothing changed, file cache of the system empty | 2.76 s (2.5–2.8) | 0.71 s (0.6–0.7) | 5 / 5 |
| first build, empty store | 90.6 s | 102 s | 1 / 1 |

Median and range of the time from the command `dotnet run --file run.cs` to the first words of the running program. The packages are already downloaded.

## What stays above the target

- SourceGit, new commit in the version stamp, same sources: 89.6 s (88.0–95.8). Its project runs `git describe` and writes the answer into the program, so a clean build after a new commit gives another program. This is a real change, not a false one. A value passed as a property from the script, as in the stand-in, avoids the build.
- The first build on a machine and the first build after an edit: 417 s for the stand-in. See below.

## Step by step

The stand-in with nothing changed, medians.

| Step | stock | Software Factory at Home |
|---|--:|--:|
| `dotnet restore` | 5.51 s | 0.20 s |
| `dotnet publish` | 11.2 s | 0.19 s |
| start of the script, start of the program | 0.45 s | 0.48 s |

## Is it the same result

All 147 files of the output folder are byte for byte those of the full build that filled the store, in the same worktree and in a new one. Two things differ from a clean stock build made at that moment in that folder:

- With a new version stamp the program carries the new text, but the module id, the build id and the checksum of its `.dbg` file stay those of the build that made the code. The debug file fits the program.
- In another worktree the debug files name the sources of the worktree that was built. A clean build there also writes the methods in another order, because the module id depends on that path. With `<PathMap>$(MSBuildThisFileDirectory)=/_/</PathMap>` in `Directory.Build.props` both builds are equal to the byte.

`mise run publish:check` compares answers with clean stock builds of a small program with C# and C code: files, permissions, messages, exit code and what the program prints. 28 cases pass. `mise run publish:prove` plants 23 bugs, one in each rule, and the checks find all of them. Then 25 random edits in a row: 12 answers came from the store and 13 from a build, all equal to a clean one.

| Planted bug | Found by |
|---|---|
| `bound` | path-in-program |
| `branch` | branch-name |
| `commit` | commit |
| `damaged` | damaged-store |
| `environment` | environment |
| `ignored` | ignored-source |
| `leftover` | branch |
| `mode` | output-deleted |
| `native` | native-source |
| `options` | options |
| `packages` | package-content |
| `present` | same |
| `processor` | processor |
| `products` | product-among-sources |
| `race` | edit-during-build |
| `refresh` | older-source |
| `restore` | package-version |
| `root` | worktree |
| `stamp-old` | stamp |
| `stamp-use` | stamp-in-code |
| `time` | same-size-and-time |
| `warnings` | obj-deleted |
| `yesterday` | day-old-restore |

## The first build

With an empty store the stock build runs in full. The limit for it is 5 minutes. The table shows the stand-in at 3 sizes, one run each, restore and publish together.

| Projects | Lines of C# | Whole | Restore | C# and XAML | ILC | Link | ILC, cores used | ILC memory |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 74 | 114,426 | 186 s | 4 s | 62 s | 110 s | 10 s | 2.0 | 3.5 GB |
| 104 | 174,396 | 275 s | 6 s | 83 s | 169 s | 17 s | 1.9 | 4.8 GB |
| 135 | 236,365 | 393 s | 8 s | 99 s | 268 s | 18 s | 1.7 | 5.2 GB |

A straight line through the smallest and the largest size crosses 5 minutes at about 180,000 lines in 110 projects. The stand-in itself needs 393 s: it is over the limit by 93 s, and the store does not change that.

Both numbers are rough. The 6 full stock builds of the stand-in on this page took from 261 to 393 s, and only this table starts each build with a new compiler server. So the stand-in is near the limit, not clearly on one side of it. One run also cannot show what filling the store adds to a build.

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
