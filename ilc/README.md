# Incremental NativeAOT compiler

ILC is the compiler that turns a .NET program into a native file. This folder builds it from the sources of the SDK with our patches and measures it. What came out of it is in [docs/incremental-ilc.md](../docs/incremental-ilc.md).

Nothing of the .NET runtime is stored here. The build downloads the pinned commit from `roslyn/versions.txt`, applies `patches/` and compiles only the managed part. The JIT and the runtime libraries come from the published compiler package of the same version. Without the environment variables that the patches add, our build writes the same object files as the published one.

| Command | What it does |
|---|---|
| `mise run ilc:build` | Builds the patched compiler into `artifacts/ilc/bin` |
| `mise run ilc:build -- fetch` | Only prepares the sources in `artifacts/ilc/src` |
| `mise run ilc:build -- patch` | Writes the commits made there back to `patches/`, one patch per commit |
| `mise run ilc:measure` | Repeats the measurements of the document, about an hour |
| `mise run ilc:report` | Builds the document, `-- --check` compares it with the data |

Everything needs Linux x64 with clang and lld. The measured programs are described in [subjects/README.md](subjects/README.md).

To use the compiler in a project, publish with `-p:IlcToolsPath=<repository>/artifacts/ilc/bin/`.
