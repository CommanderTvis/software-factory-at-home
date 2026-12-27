# NativeAOT publish from a store

`dotnet restore` and `dotnet publish` take the finished result from a store when nothing they depend on has changed. The user's script, projects and options stay as they are. How it works and how to turn it on is in [publish/README.md](../publish/README.md). This file is generated from the data; do not edit it.

## Result

The whole command, from typing it to the running program, takes 0.97 s when nothing has changed; stock takes 17.2 s. In a new worktree with the same sources it takes 4.01 s, stock 320 s. The slowest of all repeats took 4.33 s; the target is 5 s.

An edit is a miss: the first publish after it runs the stock build in full. Only a repeat is fast.

### The stand-in

135 projects, 236365 lines of C#, 114 XAML files.

| Case | stock | Software Factory at Home | runs |
|---|--:|--:|--:|
| same worktree, nothing changed | 17.2 s (16.2–17.8) | 0.97 s (0.9–1.0) | 5 / 5 |
| output folder deleted | 17.2 s (16.5–17.6) | 1.10 s (1.1–1.3) | 5 / 5 |
| all `obj` and `bin` deleted | 355 s | 1.02 s (1.0–1.4) | 1 / 5 |
| new worktree with the same sources | 320 s | 4.01 s (3.7–4.3) | 1 / 5 |
| switched to another branch and back | 293 s | 0.99 s (1.0–1.6) | 1 / 5 |
| new commit in the version stamp, same sources | 261 s | 1.86 s (1.7–2.0) | 1 / 5 |
| nothing changed, file cache of the system empty | 14.9 s (13.5–18.9) | 1.82 s (1.8–1.9) | 5 / 5 |
| first build, empty store | 308 s | 492 s | 1 / 1 |

### SourceGit

5 projects, 117062 lines of C#, 184 XAML files.

| Case | stock | Software Factory at Home | runs |
|---|--:|--:|--:|
| same worktree, nothing changed | 3.27 s (3.3–3.6) | 0.47 s (0.5–0.5) | 5 / 5 |
| output folder deleted | 3.30 s (3.2–3.4) | 0.53 s (0.5–0.7) | 5 / 5 |
| all `obj` and `bin` deleted | 111 s | 0.48 s (0.5–0.6) | 1 / 5 |
| new worktree with the same sources | 114 s | 2.22 s (2.2–2.4) | 1 / 5 |
| switched to another branch and back | 109 s | 0.47 s (0.5–0.8) | 1 / 5 |
| new commit in the version stamp, same sources | 108 s | 0.99 s (1.0–1.0) | 1 / 5 |
| nothing changed, file cache of the system empty | 3.82 s (3.8–4.0) | 0.92 s (0.9–1.0) | 5 / 5 |
| first build, empty store | 115 s | 155 s | 1 / 1 |

Median and range of the time from the command `dotnet run --file run.cs` to the first words of the running program. The packages are already downloaded.

## What stays above the target

No repeat of either program. What still runs the stock build in full:

- The first build on a machine and the first build after an edit: 492 s for the stand-in. See below.
- The first commit after a tag in a project that writes `git describe` into the program, as SourceGit does. The answer grows from `v2026.26` to `v2026.26-1-1a870305`, and text of another length does not fit into a finished program. The same happens when the number of commits after the tag gets one more digit. Every other commit without edits is a hit.

## Step by step

The stand-in with nothing changed, medians.

| Step | stock | Software Factory at Home |
|---|--:|--:|
| `dotnet restore` | 5.51 s | 0.22 s |
| `dotnet publish` | 11.2 s | 0.22 s |
| start of the script, start of the program | 0.45 s | 0.52 s |

## Is it the same result

All 147 files of the output folder are byte for byte those of the full build that filled the store, in the same worktree and in a new one. Two things differ from a clean stock build made at that moment in that folder:

- With a new version stamp or a new commit the program carries the new text, but the module ids, the build id and the checksum of its `.dbg` file stay those of the build that made the code. This is intended: only the stamp changed, the code is the same, and by these ids a debugger finds the debug files of exactly this code. A `.pdb` file may contain the source of the attributes, and it keeps the old text there.
- In another worktree the debug files name the sources of the worktree that was built. A clean build there also writes the methods in another order, because the module id depends on that path.

Advice for projects that want the second difference gone: `<PathMap>$(MSBuildThisFileDirectory)=/_/</PathMap>` in `Directory.Build.props`. Then a hit in a new worktree equals a clean build there to the byte. It is not needed for speed, and Software Factory at Home does not change any project by itself.

`mise run publish:check` compares answers with clean stock builds of a small program with C# and C code: files, permissions, messages, exit code and what the program prints. 31 cases pass. `mise run publish:prove` plants 26 bugs, one in each rule, and the checks find all of them. Then 25 random edits in a row: 16 answers came from the store and 9 from a build, all equal to a clean one.

| Planted bug | Found by |
|---|---|
| `bound` | path-in-program |
| `branch` | branch-name |
| `commit` | commit |
| `commit-use` | commit-changed-by-project |
| `damaged` | damaged-store |
| `environment` | environment |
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
