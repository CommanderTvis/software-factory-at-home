# Separate object files on macOS: results

Built by `mise run ilc:mac-report` from `ilc/results/mac-*.tsv`, do not edit. Times are medians unless a range is given. The design is in [mac/README.md](mac/README.md).

The mode works for `osx-arm64`: a console program and an ASP.NET Core API build, run and equal a clean build after every tested edit, on Linux and on a real Mac. A generated desktop app with 135 projects does the same on Linux.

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

To test the check itself, 14 mistakes were planted in the driver. It found all of them.

| Planted mistake | Found as |
|---|---|
| The place for far branches between two parts of the code belongs to the method before it | unwind |
| A branch that does not reach its target is cut short | unwind |
| A far branch goes through the stub of another function | relocation |
| The added number of an address is dropped | relocation |
| Pointers of the libraries on the same page fall out of the chain | missed pointer |
| The saved index forgets which parts other files have too | relocation |
| A pointer is not in the chain of its page | relocation |
| ADRP counts pages from the instruction, not from its page | relocation |
| The offset of a load is not divided by the operand size | relocation |
| A type of a package gets a second copy in own code | relocation |
| A page that changed keeps its old hash | page hash |
| A DWARF frame describes another place | frame |
| A method gets exception data at another place | exception data |
| A method gets the frame of another method | unwind |

## Time after an edit, on this Linux VM

Four cores, `ld64.lld`. A new method in the program's own file, five runs.

| Program | Size | ILC | Link | Together | of it our driver | New base |
|---|--:|--:|--:|--:|--:|--:|
| Console program | 126 MB | 456 ms | 464 ms | 920 ms | 242 ms | 5.6 s |
| ASP.NET Core API | 231 MB | 1.6 s | 671 ms | 2.2 s | 358 ms | 10.4 s |

"New base" is the link step when the base has to be made again: after a package changes or own code outgrows its place. In the API, `ld64.lld` takes 1.8 s of it for the .NET libraries and the empty places; the rest is our driver. Apple's `ld` gets the same small job.

## The large app

The real app is not available here. A generated one stands in for it: 135 projects, about 237,000 lines of C#, a window on Avalonia, a server on ASP.NET Core. All of its code is used. `mise run ilc:mac-large` builds and checks it, on Linux or on a Mac.

On an Apple M4 Pro limited to 4 of its 12 cores, medians of 5 runs:

| Edit | Units compiled | ILC | Link | Together |
|---|--:|--:|--:|--:|
| Method body | 1 | 958 ms | 622 ms | 1.6 s |
| New method | 1 | 1.0 s | 632 ms | 1.6 s |
| New type | 1 | 942 ms | 525 ms | 1.5 s |
| New lambda | 1 | 942 ms | 509 ms | 1.5 s |
| Body in the view model | 1 | 983 ms | 705 ms | 1.7 s |
| Body in the program itself | 1 | 542 ms | 579 ms | 1.1 s |
| New field in a type that a few projects use | 1 | 4.6 s | 1.0 s | 5.7 s |
| New field in a type that every project uses | 1 | 7.7 s | 1.6 s | 9.3 s |

A changed method body takes 1.6 s, inside the target of 2 s. 74 ms of the link here is copying the program file, which is a clone on APFS.

All 9 checked builds equal a clean build, have right contents (28.5 million addresses each) and behave like the same assemblies under the .NET JIT. The JIT is the reference because `ld64.lld` does not link the published build of this app. The app ran with its window drawn in memory and a simple text shaper in place of HarfBuzz.

## Limits and open points

- The size of the program. All packages stay in the file, used or not: 126 MB for the console program, 231 MB for the API. Copying is a clone on APFS, so it costs disk space once, not time on every edit.
- The size of the large app. The stand-in is a file of 584 MB against the 115 MB of the real app, because everything is kept and the places have room to grow. `codesign` hashes the whole file, so sealing will take longer than the time above.
- What was not run. HarfBuzz, Skia, the native window and the COM interfaces of Avalonia for macOS, and cryptography were not run. The numbers of the two small programs on a Mac are from the driver before the work on the large app.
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
