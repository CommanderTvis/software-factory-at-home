# Compatibility of the patched Roslyn with the stock one

`mise run compat` checks that the patches in `roslyn/patches` do not change how the compiler behaves, and fails if it finds a difference. A full run takes hours and about 60 GB of disk. An interrupted run continues where it stopped. The latest measured results are in [RESULTS.md](RESULTS.md).

It needs `git`, `jq`, `perl`, `shasum` and network access to GitHub, nuget.org and pkgs.dev.azure.com. Everything downloaded or built goes to `~/.cache/sfah-compat`; set `SFAH_COMPAT_DIR` to use another folder.

## What is checked

`compilers.sh` prepares four variants of the compiler for each SDK. `stock` comes from the SDK. `patched` is built by `scripts/build-roslyn.sh`. `clean` is built by the same script without the patches, which separates the effect of the patches from the effect of the build. In `traced`, `CheckTrace` recording is on for every compilation.

`projects.sh` builds the projects listed in `projects.txt` with plain `dotnet build` and records the `csc` command lines. `compat diff` then runs them through the variants, first unedited, then with random edits to the code and the options. It compares the bytes of the DLL, PDB, reference assembly and XML, all output and the exit code. The stock `VBCSCompiler` does the stock compilation, as in a real build. Third-party analyzers are on in every fourth run, generators always.

`compat api` compares assembly identity, public API, references and resources. `compat depth` looks for the limit of nested expressions. `suites.sh` builds Roslyn's own tests from sources without and with the patches and compares the outcome of every test. `compat perf` measures the cost of the patches.

## If a difference is found

The inputs and both results are in `~/.cache/sfah-compat/diffs/<SDK>-<seed>-<number>`. First find out whether the stock compiler repeats itself:

```shell
dotnet artifacts/compat/compat.dll replay ~/.cache/sfah-compat ~/.cache/sfah-compat/diffs/<difference>
dotnet artifacts/compat/compat.dll diff ~/.cache/sfah-compat <SDK> --number <number>
```

A run marked `unstable` proves nothing: in new processes the stock `csc` gives different results for the same inputs. Generators that walk sets in hash order behave this way. Such runs are not counted as matching.
