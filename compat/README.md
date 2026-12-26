# Compatibility of the patched Roslyn with the stock one

`mise run compat` checks that the patches in `roslyn/patches` do not change how the compiler behaves, and fails if it finds a difference. A full run takes hours. An interrupted run continues where it stopped; after a change to a patch or to the check itself, the parts that depend on it are measured again. The latest results are in [RESULTS.md](RESULTS.md).

It needs `git` and network access to GitHub, nuget.org and pkgs.dev.azure.com. Everything downloaded or built goes to `~/.cache/sfah-compat`; set `SFAH_COMPAT_DIR` to use another folder. The projects and the Roslyn tests are deleted as soon as their part is finished, because together they do not fit on a small disk.

The data goes to `compat/results`, each file with a passport. `mise run compat:report` builds `RESULTS.md` from it, and `-- --check` compares the two.

`mise run compat -- --runs 60` is a trial with fewer comparisons. It writes nothing to `compat/results`.

## What is checked

[Variants.cs](src/Variants.cs) prepares the compilers for each SDK. `stock` comes from the SDK. `patched` is built by `scripts/build.cs`. `clean` is built the same way without the patches, which separates the effect of the patches from the effect of the build. In `traced`, `CheckTrace` recording is on for every compilation. Two more have a bug planted in a patch, and the check has to find each of them.

[Projects.cs](src/Projects.cs) builds the projects listed in `projects.txt` with plain `dotnet build` and records the `csc` command lines. [Differ.cs](src/Differ.cs) runs them through the variants, first unedited, then with random edits to the code and the options. It compares the bytes of the DLL, PDB, reference assembly and XML, all output and the exit code. The stock `VBCSCompiler` does the stock compilation, as in a real build. Third-party analyzers are on in every fourth run, generators always.

[PublicApi.cs](src/PublicApi.cs) compares assembly identity, public API, references and resources. [Depth.cs](src/Depth.cs) looks for the limit of nested expressions. [Suites.cs](src/Suites.cs) builds Roslyn's own tests from sources without and with the patches and compares the outcome of every test. [Perf.cs](src/Perf.cs) measures the cost of the patches.

## If a difference is found

The inputs and both results are in `~/.cache/sfah-compat/diffs/<SDK>-<number>-<variant>`, and the projects are kept. First find out whether the stock compiler repeats itself:

```shell
mise run compat -- replay ~/.cache/sfah-compat/diffs/<difference>
```

It needs the project of the difference. The projects stay on disk when a run finds one and are deleted when it does not.

A run marked `unstable` proves nothing: in new processes the stock `csc` gives different results for the same inputs. Generators that walk sets in hash order behave this way. Such runs are not counted as matching.
