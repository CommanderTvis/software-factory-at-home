# Separate object files on macOS: results

Built by `mise run ilc:mac-report` from `ilc/results/mac-*.tsv`, do not edit. Times are medians. The design is in [mac/README.md](mac/README.md).

The mode works for `osx-arm64`: a console program and an ASP.NET Core API build, run and equal a clean build after every tested edit, on Linux and on a real Mac.

## On a Mac

Measured by the maintainer with `mise run ilc:mac-check` on an Apple M4 Pro with 24 GB, macOS 26.7.3, Apple ld-27200. The numbers were sent in a message and typed in here.

| Program | First build, empty cache: ILC | Link | Edit: ILC and link | New base | Wrong addresses | `codesign` |
|---|--:|--:|--:|--:|--:|---|
| Console program | 24.0 s | 2.1 s | 265–284 ms | 0.8 s | 0 | valid |
| ASP.NET Core API | 49.7 s | 4.3 s | 570 ms | 1.6 s | 0 | valid |

All edits equal a clean build. Building the compiler took 37 s; the check used 3.0 GB at most.

An `.app` bundle: sealing takes 228 ms, sealing again after an edit 120 ms. With the new program and the old seal `codesign` says "code has no resources but signature indicates they must be present", but the program still starts. The first run failed in this step because of a mistake in the check, which the maintainer fixed; the bundle numbers come from a second run.

## What was checked

Each edit was built from the cache and from nothing, the two files were compared, every address in the result was checked against the object files, and the program ran next to the published build.

| Program | Edits | Same as clean | Contents right | Runs like the published build |
|---|--:|--:|--:|--:|
| Console program | 5 | 5 | 5 | 5 |
| ASP.NET Core API | 8 | 8 | 8 | 8 |
| Test program, three projects | 54 | 54 | 54 | 54 |

In the API that is 10.9 million addresses and 594 thousand stack frame descriptions per build. Nothing fell back to a whole build.

To test the check itself, 11 mistakes were planted in the driver. It found all of them.

| Planted mistake | Found as |
|---|---|
| A branch that does not reach its target is cut short | relocation |
| A far branch goes through the stub of another function | relocation |
| The added number of an address is dropped | relocation |
| Pointers of the libraries on the same page fall out of the chain | missed pointer |
| A pointer is not in the chain of its page | relocation |
| ADRP counts pages from the instruction, not from its page | relocation |
| The offset of a load is not divided by the operand size | relocation |
| A page that changed keeps its old hash | page hash |
| A DWARF frame describes another place | frame |
| A method gets exception data at another place | exception data |
| A method gets the frame of another method | unwind |

## Time after an edit, on this Linux VM

Four cores, `ld64.lld`. A new method in the program's own file, five runs.

| Program | Size | ILC | Link | Together | of it our driver | New base |
|---|--:|--:|--:|--:|--:|--:|
| Console program | 126 MB | 250 ms | 128 ms | 378 ms | 62 ms | 2.2 s |
| ASP.NET Core API | 225 MB | 806 ms | 221 ms | 1.0 s | 84 ms | 3.9 s |

"New base" is the link step when the base has to be made again: after a package changes or own code outgrows its place. In the API, `ld64.lld` takes 445 ms of it for the .NET libraries and the empty places; the rest is our driver. Apple's `ld` gets the same small job.

## The large app, calculated

Calculated, not measured: a desktop app with about 135 projects and a 115 MB program.

- The API edit above, with its small own code: 1.0 s. The large app has more assemblies to look through, so this part grows somewhat.
- Placing own code: the driver places all of it on every edit. For the packages of the API (225 MB) that takes 1.5 s, so 115 MB of own code would take about 765 ms. Real own code is less, because the 115 MB include packages.
- Compiling one unit of about 256 KB: 2.9 s for a typical package of that size, up to 4.7 s, with four compilers at once.

Sum for an edit that reaches one unit: about 4.7 s on this VM. Two seconds need the Mac to be faster than this VM, or smaller units: compiling is the largest part. An edit in a type that many projects use compiles many units and takes longer.

## Limits and open points

- The size of the program. All packages stay in the file, used or not: 126 MB for the console program, 225 MB for the API. Copying is a clone on APFS, so it costs disk space once, not time on every edit.
- The large app itself. It was not built here. Its packages and its own code may each have up to 128 MB of machine code; above that every build is a whole one. Longer branches were tested by lowering the limit, because no program here is that large. Avalonia brings native libraries and COM interfaces for macOS that no test covers yet, no cryptography has been run, and the cost of its 135 projects is only calculated.
- One failure without a known cause. In the first rehearsal of the Mac check a clean rebuild of the console program failed in the link step. It did not happen again in later rehearsals or in repeated rebuilds, and its message was cut off. The check now keeps full errors in `artifacts/ilc/mac-check-errors.log`.
- Debugging. The program has no names of managed methods, so a native debugger and crash reports show addresses. `ILC_OBJECTS_MAP=<file>` writes the list of names. .NET stack traces have names, except for a few framework methods such as static constructors, which appear as addresses.

## The Mac check

`mise run ilc:mac-check` needs the Xcode command line tools and network access for the compiler sources and packages. It refuses to start with less than 6 GB of free memory, stops its own processes above 4 GB, starts nothing new after 12 minutes, installs nothing, and writes `artifacts/ilc/mac-check.md` to send back.

A rehearsal on this VM, without Apple's tools:

| Step | Time | Peak memory |
|---|--:|--:|
| Compiler | 38 s | 1.9 GB |
| Console program | 121 s | 2.4 GB |
| API program | 260 s | 2.9 GB |

Together 7.0 minutes. The bundle step runs only on a Mac.

## Decisions taken

- The development `.app` is sealed again after every edit.
- Work on the large app goes on without waiting for more from the Mac.
