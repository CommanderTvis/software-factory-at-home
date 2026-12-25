# Compatibility check results

Measured on 25 December 2026 on Linux x64 (4 cores, 16 GB) for SDKs 10.0.404 and 11.0.100. [README.md](README.md) explains how to run the check.

The patches changed the result of no comparable run. There is one real difference, and it comes from the build, not from the patches: our DLLs contain no precompiled machine code (ReadyToRun). Because of that the patched compiler crashes on deeply nested expressions that the stock one compiles, and it starts more slowly.

## Command lines of real projects

Each run is one `csc` command line executed by the stock compiler, the patched one (`patched`) and the patched one with `CheckTrace` recording on (`traced`).

| | 10.0.404 | 11.0.100 |
|---|---:|---:|
| runs | 1600 | 1600 |
| projects | 26 | 28 |
| unedited / edited | 639 / 961 | 727 / 873 |
| compiled successfully / with errors | 883 / 717 | 960 / 640 |
| identical to the byte | 1544 | 1488 |
| identical except for the order of output lines | 40 | 57 |
| different | 0 | 0 |
| the stock `csc` itself is unstable | 16 | 55 |

There are 3129 comparable runs and 0 differences. If the runs are treated as independent, the share of differing runs is at most 0.1% with 95% confidence. They are not fully independent: the edits are applied to the same commands, and many commands are one project built for several platforms.

The order of output lines is random in the stock `csc` too, because it checks method bodies in parallel. In four such runs, repeated on the stock compiler alone, the order kept changing (numbers 222, 640, 726 and 799 on 10.0.404).

Unstable runs prove nothing and are not counted as matching. For these, the stock `csc` itself gives different results in new processes.

| project | 10.0.404 | 11.0.100 |
|---|---:|---:|
| serilog | 0 | 27 |
| orleans | 5 | 7 |
| jint | 5 | 6 |
| YamlDotNet | 3 | 4 |
| scriban | 2 | 3 |
| quartznet | not in the set | 5 |
| MessagePack | 0 | 2 |
| CommunityToolkit | 1 | 1 |

The cause is known for serilog, from one of its commands: the PolySharp generator. The contents of its files are the same, but the assembly differs every time; without the generator all repeats give the same bytes. For the other projects it is only established that the stock `csc` does not repeat itself.

## Roslyn tests

The same tests were built in Debug with Roslyn sources without and with the patches. The outcome of every test is compared.

| | 10.0.404 | 11.0.100 |
|---|---:|---:|
| suites | 11 | 11 |
| tests | 106,941 | 107,458 |
| failed | 0 | 0 |
| differences | 0 | 0 |

The suites are Syntax, Symbol, Semantic, IOperation, Emit, Emit2, Emit3, EndToEnd, CSharp15, CommandLine and the common Microsoft.CodeAnalysis one. The WinRT suite needs .NET Framework and does not run on Linux. `CheckTrace` is off in these tests.

## Public API and loading of analyzers

Assembly name, version and key, references, public API and resources are the same for both SDKs. The `compat/analyzers` project uses StyleCop, Roslynator, Sonar, Meziantou, the VS Threading and xunit analyzers and six generators. It gives the same files and the same diagnostics; only the order of output lines differs.

Differences found in the assemblies:

- the patches add the internal `CheckTrace` and `SourceAssemblySymbol.LimitUnusedFields`;
- the build does not set `AssemblyCopyright`, `NeutralResourcesLanguage` and `RepositoryUrl`, and writes another `AssemblyCompany` value and another key in `InternalsVisibleTo` for `DynamicProxyGenAssembly2`;
- the code is IL only, without ReadyToRun.

## Nesting limit

Code compiled by the JIT at run time without optimization probably uses more stack, so a build without ReadyToRun runs out of stack earlier. `clean` is built without the patches and crashes at about the same depth as `patched`, so the patches are not the cause. In `r2r`, the same patched DLLs were processed by crossgen2 of the same major version as the runtime.

| 10.0.404 | stock | clean | patched | r2r |
|---|---:|---:|---:|---:|
| parentheses | ≥16000 | 9250 | 9250 | ≥16000 |
| negations | ≥16000 | 8375 | 8375 | ≥16000 |
| conditional expressions | 11625, CS8078 | 6187 | 6187 | 11625, CS8078 |
| nested `if` | 10625 | 5937 | 6375 | 10625 |
| calls | ≥16000 | ≥16000 | ≥16000 | ≥16000 |

| 11.0.100 | stock | clean | patched | r2r |
|---|---:|---:|---:|---:|
| parentheses | 15000, CS8078 | 9250 | 9250 | ≥16000 |
| negations | ≥16000 | 8375 | 8375 | ≥16000 |
| conditional expressions | 14500, CS8078 | 6187 | 6187 | 14500, CS8078 |
| nested `if` | 10500 | 6375 | 6375 | 10875, CS8078 |
| calls | ≥16000 | ≥16000 | ≥16000 | ≥16000 |

Beyond a number without CS8078 or ≥ the process crashes with a stack overflow. The exact limit varies a little from run to run. DLLs for 11.0.100 processed by crossgen2 10.0.15 did not restore the limit; version 11 is needed.

A small reproduction that the stock `csc` compiles and the patched one crashes on:

```shell
{ printf 'class C { static void Main() { bool q = true; int x = '
  for i in $(seq 7000); do printf 'q ? 1 : '; done
  printf '0; System.Console.Write(x); } }'; } > deep.cs
```

## Cost

The numbers are medians. "Separate process" is a cold start of `csc`; "warm server" is a compilation in a `VBCSCompiler` that is already running. There were 15 cold measurements per variant, 7 for EFCore on 11.0.100. The projects have 54, 242 and 1121 files.

| separate process, s | stock | clean | patched | traced | r2r |
|---|---:|---:|---:|---:|---:|
| Dapper, 10.0.404 | 3.19 | 4.68 | 4.71 | 4.73 | 3.23 |
| Newtonsoft.Json, 10.0.404 | 6.50 | 8.26 | 8.60 | 8.60 | 5.90 |
| EFCore, 10.0.404 | 18.18 | 25.31 | 25.73 | 25.46 | 18.17 |
| Dapper, 11.0.100 | 2.90 | 4.34 | 4.40 | 4.36 | 2.82 |
| Newtonsoft.Json, 11.0.100 | 5.74 | 6.78 | 7.74 | 7.74 | 5.79 |
| EFCore, 11.0.100 | 18.83 | 27.77 | 27.11 | 27.72 | 19.33 |

| warm server, s | stock | clean | patched | traced | r2r |
|---|---:|---:|---:|---:|---:|
| Dapper, 10.0.404 | 0.744 | 0.754 | 0.742 | 0.753 | 0.791 |
| Newtonsoft.Json, 10.0.404 | 1.956 | 1.897 | 1.965 | 1.977 | 1.947 |
| EFCore, 10.0.404 | 6.238 | 6.231 | 6.288 | 6.319 | 6.348 |
| Dapper, 11.0.100 | 0.574 | 0.596 | 0.582 | 0.552 | 0.569 |
| Newtonsoft.Json, 11.0.100 | 1.876 | 1.876 | 1.963 | 1.873 | 1.892 |
| EFCore, 11.0.100 | 7.729 | 7.560 | 7.532 | 7.751 | 7.764 |

| peak process memory, MB | stock | clean | patched | traced | r2r |
|---|---:|---:|---:|---:|---:|
| Dapper, 10.0.404 | 245 | 248 | 249 | 249 | 244 |
| Newtonsoft.Json, 10.0.404 | 372 | 380 | 377 | 381 | 391 |
| EFCore, 10.0.404 | 851 | 900 | 893 | 912 | 853 |
| Dapper, 11.0.100 | 244 | 249 | 249 | 248 | 244 |
| Newtonsoft.Json, 11.0.100 | 368 | 374 | 374 | 370 | 367 |
| EFCore, 11.0.100 | 830 | 892 | 913 | 889 | 863 |

The cost of the patches themselves is the gap between `clean` and `patched`. It is below the noise of the machine. Newtonsoft.Json on 11.0.100 first gave 6.78 and 7.74 s, but two repeats of 21 measurements gave 8.69 and 7.76, then 9.04 and 8.89 s: the sign of the gap changes. Turning `CheckTrace` on does not rise above the noise either.

Compared with the stock compiler, a cold start of the patched one takes 32–52% longer. This is the cost of missing ReadyToRun: `r2r` takes about as long as stock. On a warm server there is no clear difference.

## What the check does not prove

- Checking only some of the types in the worker (`IsPartial` and `LimitUnusedFields`) was not run. Only full compilations were checked.
- Only `0001-check-trace.patch` existed at the time. The patches added later (`0002` to `0004`) are not covered: the check has to be repeated.
- macOS and Windows were not checked.
- `r2r` was made by hand and took part only in the nesting and cost measurements. Before shipping, compare it the same way: `compat diff --variants r2r`.
- Third-party analyzers ran in every fourth run and in the `analyzers` project; generators ran in all of them.
- Every run has `/deterministic+` added. `/reportanalyzer`, which prints timings, is removed; the 10.0.404 runs and the first two thirds of the 11.0.100 runs were made before that change, and the 67 refit runs it affected were repeated.
