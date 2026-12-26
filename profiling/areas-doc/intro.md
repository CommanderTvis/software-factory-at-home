<!-- Built by `mise run profile:areas:doc`. Edit profiling/areas-doc/*.md or profiling/areas-doc.cs, not this file. -->
# What fills the compiler's memory over time

This study records the memory of one compiler process from start to end and splits it into areas: the stock C# compiler, the stock compiler in a second worktree, and the worker of Software Factory at Home. Everything was measured on Linux. Nothing was measured on a Mac.

In scenario names `sfah` stands for Software Factory at Home, `stock` for the compiler of the SDK, `root` for the first worktree and `worktree` for the second one, which differs from the first by one edit. The command `sfah check` writes no DLL and runs no analyzers, only the suppressors, so its fair pair is `stock-*-noemit`. The fair pair of `sfah-build-*`, which writes a DLL, is `stock-root` and `stock-worktree`.

