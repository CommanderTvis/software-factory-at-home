# Incremental NativeAOT compiler

ILC is the compiler that turns a .NET program into a native file. This folder builds it from the sources of the SDK with our patches and measures it. What came out of it is in [docs/incremental-ilc.md](../docs/incremental-ilc.md).

Nothing of the .NET runtime is stored here. The build downloads the pinned commit from `roslyn/versions.txt`, applies `patches/` and compiles only the managed part. The JIT and the runtime libraries come from the published compiler package of the same version. Without the environment variables that the patches add, our build writes the same object files as the published one.

| Command | What it does |
|---|---|
| `mise run ilc:build` | Builds the patched compiler into `artifacts/ilc/bin` |
| `mise run ilc:build -- fetch` | Only prepares the sources in `artifacts/ilc/src` |
| `mise run ilc:build -- patch` | Writes the commits made there back to `patches/`, one patch per commit |
| `mise run ilc:measure` | Repeats the measurements of the document, about an hour |
| `mise run ilc:warm` | Measures the prototype against the published compiler, about half an hour |
| `mise run ilc:check` | Compares both compilers after a series of edits, `-- --planted` checks that the comparison finds planted bugs |
| `mise run ilc:report` | Builds the document, `-- --check` compares it with the data |

Everything needs Linux x64 with clang and lld. Only the [separate mode for macOS](mac/README.md) also runs on a Mac with Apple silicon; its results are in [mac-report.md](mac-report.md). The measured programs are described in [subjects/README.md](subjects/README.md).

To use the compiler in a project, publish with `-p:IlcToolsPath=<repository>/artifacts/ilc/bin/`.

## The incremental mode

Set `ILC_WARM=1` for the publish. The first one starts a process that stays in memory, later ones with the same arguments ask it to repeat only what changed. It stops after 15 idle minutes, or when it cannot answer: then the build is a clean one. Without the variable nothing stays in memory.

| Variable | What it does |
|---|---|
| `ILC_WARM=1` | Turns the mode on |
| `ILC_WARM_LOG=<file>` | Adds a line for every build after the first: `warm` and milliseconds, or `clean` and the reason |
| `ILC_PHASES=<file>` | Writes the time of every phase |
| `ILC_NODES=<file>` | Writes every piece of the object file with its hash |

The code is `patches/0002-warm-process.patch`; start reading at `WarmSession.cs`. `lab/` is the program that the check edits, `warm/Edits.cs` lists the edits, `planted/` holds the bugs.
