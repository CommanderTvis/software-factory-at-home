# Compatibility check results

Built by `mise run compat:report` from `compat/results/`, do not edit. Measured by `mise run compat`, finished on 2026-12-26, on Linux 6.18.44-fc-v5705 X64 (4 cores, 16 GB) for SDKs 10.0.404 and 11.0.100. [README.md](README.md) explains the check.

All four patches were on. They changed the result of none of the 3,129 comparable compilations and of none of the 214,399 Roslyn tests. One difference from the stock compiler is real, and it comes from the build, not from the patches: our DLLs contain no precompiled machine code (ReadyToRun). Because of that a separate `csc` process starts more slowly and crashes on deeply nested expressions that the stock one compiles.

## Command lines of real projects

Each run is one `csc` command line executed by the stock compiler, by the patched one (`patched`) and by the patched one with `CheckTrace` recording on (`traced`). A run is identical only if both match the stock compiler.

|  | 10.0.404 | 11.0.100 |
|---|---:|---:|
| runs | 1,600 | 1,600 |
| projects | 26 | 28 |
| unedited | 635 | 723 |
| with random edits | 965 | 877 |
| compiled successfully | 877 | 964 |
| with errors | 723 | 636 |
| identical to the byte | 1,544 | 1,499 |
| identical except for the order of output lines | 42 | 44 |
| different | 0 | 0 |
| the stock `csc` does not repeat itself | 14 | 57 |
| runs where only suppressors are left of the analyzers (patch 0004) | 964 | 957 |
| runs that write the default manifest (patch 0003) | 398 | 425 |

If the runs are treated as independent, the share of differing runs is at most 0.1% with 95% confidence. They are not fully independent: the edits are applied to the same commands, and many commands are one project built for several platforms.

The order of output lines is random in the stock `csc` too, because it checks method bodies in parallel.

Runs where the stock `csc` gives different results for the same inputs in new processes prove nothing and are not counted as matching. They come from these projects:

| project | 10.0.404 | 11.0.100 | why |
|---|---:|---:|---|
| serilog | 0 | 30 | the PolySharp generator emits its files in a random order |
| jint | 5 | 5 | the PolySharp generator emits its files in a random order |
| YamlDotNet | 4 | 5 | its own source generator puts random GUIDs into names |
| orleans | 3 | 5 | the logging generator of Microsoft.Extensions orders classes at random |
| quartznet | not in the set | 5 | the logging generator, and PolySharp in `Quartz.Analyzers` |
| scriban | 2 | 3 | the PolySharp generator emits its files in a random order |
| MessagePack | 0 | 4 | the PolySharp generator emits its files in a random order |

## Planted bugs

To see that the check can find something, two bugs were planted in the patches, each in its own copy. The runs go from the last one, which has edits, until the first difference.

| bug | SDK | found on run | project | edit | what differed |
|---|---|---:|---|---|---|
| 0002 skips the check of `using` directives when there is no overlay | 10.0.404 | 192 | orleans | Extensions.cs: line repeated | exit code 1 and 0, diagnostics, DurableJobsJournaling.ServiceDefaults.dll, ref/DurableJobsJournaling.ServiceDefaults.dll |
| 0003 writes the default manifest with the line endings of Windows | 10.0.404 | 20 | Polly | TestCancellation.cs: comment added | Polly.Testing.Tests.dll, ref/Polly.Testing.Tests.dll |
| 0002 skips the check of `using` directives when there is no overlay | 11.0.100 | 241 | akka.net | AssemblyInfo.cs: line repeated+token deleted | diagnostics |
| 0003 writes the default manifest with the line endings of Windows | 11.0.100 | 5 | CommunityToolkit | /preferreduilang:ru | CommunityToolkit.Mvvm.DisableINotifyPropertyChanging.UnitTests.dll, ref/CommunityToolkit.Mvvm.DisableINotifyPropertyChanging.UnitTests.dll |

## Roslyn tests

The same tests were built in Debug from Roslyn sources without and with the patches. The outcome of every test is compared.

| suite | 10.0.404: tests | failed in both | skipped | differences | 11.0.100: tests | failed in both | skipped | differences |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Syntax | 10,495 | 0 | 25 | 0 | 10,806 | 0 | 25 | 0 |
| Symbol | 14,015 | 0 | 130 | 0 | 14,039 | 0 | 130 | 0 |
| Semantic | 19,855 | 0 | 104 | 0 | 19,871 | 0 | 104 | 0 |
| Emit | 7,276 | 0 | 151 | 0 | 7,291 | 0 | 154 | 0 |
| Emit2 | 2,193 | 0 | 64 | 0 | 2,196 | 0 | 64 | 0 |
| Emit3 | 27,892 | 0 | 74 | 0 | 27,973 | 0 | 74 | 0 |
| CSharp15 | 2,772 | 0 | 2 | 0 | 2,857 | 0 | 1 | 0 |
| IOperation | 2,508 | 0 | 7 | 0 | 2,517 | 0 | 7 | 0 |
| CommandLine | 831 | 0 | 109 | 0 | 838 | 0 | 109 | 0 |
| EndToEnd | 25 | 0 | 2 | 0 | 28 | 0 | 2 | 0 |
| Core | 19,079 | 0 | 99 | 0 | 19,042 | 0 | 110 | 0 |
| all | 106,941 | 0 | 767 | 0 | 107,458 | 0 | 780 | 0 |

The WinRT suite needs .NET Framework and does not run on Linux. `CheckTrace` is off in these tests.

## Public API

Assembly name, version and key, references, public API and resources are the same for both SDKs. The differences are:

- the patches add internal members, 70 for 10.0.404 and 70 for 11.0.100, among them `CheckTrace` and `SymbolOverlay`;
- the build does not set `AssemblyCopyright`, `NeutralResourcesLanguage` and `RepositoryUrl`, and writes another `AssemblyCompany` and another key in `InternalsVisibleTo` for `DynamicProxyGenAssembly2`;
- the code is IL only, without ReadyToRun.

## Nesting limit

The depth up to which a separate `csc` process still compiles. `clean` is our build without the patches. `stock, IL only` is the stock compiler told to ignore its precompiled machine code: it crashes at about the same depth as our build, so the missing machine code is the cause.

| 10.0.404 | stock | stock, IL only | clean | patched |
|---|---:|---:|---:|---:|
| parentheses | ≥16000 | 9250 | 9250 | 9250 |
| negations | ≥16000 | 8375 | 8375 | 8375 |
| conditional expressions | 11625, CS8078 | 6187 | 6187 | 6187 |
| calls | ≥16000 | ≥16000 | ≥16000 | ≥16000 |
| nested if | 10625 | 6375 | 6375 | 6375 |

| 11.0.100 | stock | stock, IL only | clean | patched |
|---|---:|---:|---:|---:|
| parentheses | 15000, CS8078 | 9250 | 9250 | 9250 |
| negations | ≥16000 | 8375 | 8375 | 8375 |
| conditional expressions | 14500, CS8078 | 6187 | 6187 | 6187 |
| calls | ≥16000 | ≥16000 | ≥16000 | ≥16000 |
| nested if | 10500 | 6375 | 6375 | 6375 |

Beyond a number without CS8078 or ≥ the process crashes with a stack overflow.

## Cost

Medians of 15 compilations, with the lowest and highest in brackets. `clean` is our build without the patches, so the last two columns are the cost of the patches themselves, without and with `CheckTrace` recording. Every median time of the patched build lies within the range of `clean`, and the signs vary: the differences are noise, and a cost of a few percent would not be visible here. A separate process is a cold start of `csc`; a warm server is a `VBCSCompiler` that has already compiled the project eight times.

| Separate process, s | stock | clean | patched | traced | patched to clean | traced to clean |
|---|---:|---:|---:|---:|---:|---:|
| Dapper, 54 files, 10.0.404 | 4.66 (4.10–5.17) | 6.81 (6.13–7.88) | 6.91 (6.12–8.42) | 6.93 (6.08–7.97) | +1.4% | +1.8% |
| Newtonsoft.Json, 242 files, 10.0.404 | 8.23 (6.81–8.90) | 11.18 (9.86–13.26) | 11.45 (9.08–12.08) | 10.61 (9.02–13.03) | +2.4% | −5.1% |
| EFCore, 1121 files, 10.0.404 | 21.79 (20.13–27.54) | 29.23 (26.29–33.99) | 29.34 (26.35–33.76) | 30.53 (28.80–33.55) | +0.4% | +4.5% |
| Dapper, 54 files, 11.0.100 | 3.81 (3.61–4.62) | 5.96 (5.42–6.63) | 5.89 (5.60–6.56) | 5.91 (5.57–6.83) | −1.1% | −0.8% |
| Newtonsoft.Json, 242 files, 11.0.100 | 6.87 (5.34–7.54) | 9.25 (7.54–11.06) | 9.36 (7.63–11.65) | 9.28 (7.37–11.77) | +1.2% | +0.4% |
| EFCore, 1121 files, 11.0.100 | 20.15 (17.72–24.10) | 28.44 (25.94–33.35) | 27.80 (25.73–31.02) | 28.57 (24.26–31.77) | −2.3% | +0.4% |

| Separate process, CPU s | stock | clean | patched | traced | patched to clean | traced to clean |
|---|---:|---:|---:|---:|---:|---:|
| Dapper, 54 files, 10.0.404 | 7.37 (6.60–8.51) | 11.64 (10.37–13.42) | 11.48 (10.72–13.88) | 12.03 (10.69–13.59) | −1.4% | +3.4% |
| Newtonsoft.Json, 242 files, 10.0.404 | 23.78 (19.18–26.07) | 30.07 (26.50–38.23) | 31.84 (23.24–33.54) | 30.18 (24.47–36.73) | +5.9% | +0.4% |
| EFCore, 1121 files, 10.0.404 | 72.58 (66.25–91.34) | 97.51 (86.65–114.89) | 98.42 (84.06–111.67) | 103.20 (96.83–112.42) | +0.9% | +5.8% |
| Dapper, 54 files, 11.0.100 | 6.01 (5.86–7.24) | 10.09 (8.98–11.14) | 9.83 (9.60–11.26) | 9.90 (9.40–11.26) | −2.6% | −1.9% |
| Newtonsoft.Json, 242 files, 11.0.100 | 19.46 (14.50–22.13) | 25.31 (20.22–30.44) | 26.11 (20.50–32.81) | 25.88 (19.90–31.09) | +3.2% | +2.3% |
| EFCore, 1121 files, 11.0.100 | 64.79 (57.21–79.48) | 95.15 (83.58–112.24) | 90.44 (83.40–104.03) | 95.88 (78.74–104.74) | −5.0% | +0.8% |

| Warm server, s | stock | clean | patched | traced | patched to clean | traced to clean |
|---|---:|---:|---:|---:|---:|---:|
| Dapper, 54 files, 10.0.404 | 0.975 (0.876–1.152) | 0.992 (0.689–1.167) | 1.011 (0.822–1.210) | 1.003 (0.855–1.227) | +1.9% | +1.1% |
| Newtonsoft.Json, 242 files, 10.0.404 | 2.315 (2.023–2.650) | 2.343 (2.080–2.625) | 2.333 (2.091–2.450) | 2.332 (2.028–2.594) | −0.4% | −0.5% |
| EFCore, 1121 files, 10.0.404 | 8.218 (7.266–9.920) | 7.887 (7.232–9.047) | 8.014 (7.489–9.001) | 8.060 (7.591–9.050) | +1.6% | +2.2% |
| Dapper, 54 files, 11.0.100 | 0.837 (0.722–0.924) | 0.832 (0.654–0.966) | 0.823 (0.686–0.900) | 0.837 (0.675–0.988) | −1.1% | +0.6% |
| Newtonsoft.Json, 242 files, 11.0.100 | 2.265 (1.950–2.483) | 2.195 (1.952–2.371) | 2.205 (1.891–2.669) | 2.201 (2.044–2.661) | +0.5% | +0.3% |
| EFCore, 1121 files, 11.0.100 | 8.048 (7.038–8.980) | 8.323 (6.830–9.267) | 8.091 (7.280–9.429) | 8.153 (7.162–8.947) | −2.8% | −2.0% |

| Separate process, peak memory, MB | stock | clean | patched | traced | patched to clean | traced to clean |
|---|---:|---:|---:|---:|---:|---:|
| Dapper, 54 files, 10.0.404 | 246 (243–247) | 250 (249–254) | 251 (249–254) | 251 (250–252) | +0.2% | +0.3% |
| Newtonsoft.Json, 242 files, 10.0.404 | 378 (362–446) | 374 (333–449) | 378 (336–436) | 379 (332–440) | +0.9% | +1.1% |
| EFCore, 1121 files, 10.0.404 | 840 (796–878) | 893 (843–931) | 915 (864–931) | 914 (875–933) | +2.5% | +2.4% |
| Dapper, 54 files, 11.0.100 | 245 (244–246) | 250 (248–251) | 250 (249–251) | 250 (248–251) | 0.0% | −0.1% |
| Newtonsoft.Json, 242 files, 11.0.100 | 370 (353–431) | 369 (362–417) | 377 (334–438) | 375 (360–444) | +2.1% | +1.6% |
| EFCore, 1121 files, 11.0.100 | 839 (786–873) | 893 (881–919) | 907 (880–929) | 905 (864–955) | +1.6% | +1.3% |

| Server, peak memory, MB | stock | clean | patched | traced | patched to clean | traced to clean |
|---|---:|---:|---:|---:|---:|---:|
| Dapper, 54 files, 10.0.404 | 464 | 476 | 469 | 468 | −1.4% | −1.7% |
| Newtonsoft.Json, 242 files, 10.0.404 | 657 | 685 | 643 | 670 | −6.1% | −2.2% |
| EFCore, 1121 files, 10.0.404 | 1231 | 1356 | 1321 | 1322 | −2.6% | −2.5% |
| Dapper, 54 files, 11.0.100 | 471 | 479 | 469 | 464 | −2.0% | −3.2% |
| Newtonsoft.Json, 242 files, 11.0.100 | 668 | 641 | 664 | 650 | +3.7% | +1.4% |
| EFCore, 1121 files, 11.0.100 | 1272 | 1281 | 1270 | 1324 | −0.8% | +3.3% |

The last table shows one server per variant and project, so it has no range: the peak only grows.

## What the check does not prove

- The incremental mode of the worker, which uses `CheckTrace` and `SymbolOverlay`, was not run: here every compilation is complete and without an overlay. The [fuzzer](../fuzz) covers that mode.
- macOS and Windows were not checked. Patch 0003 changes the manifest only on Windows, so its effect was not seen here.
- Some projects build only in part on Linux. Only the commands that ran are in the set.
- Third-party analyzers ran in every fourth run and in the `analyzers` project; generators and suppressors ran in all of them.
- Every run has `/deterministic+` added. `/reportanalyzer`, which prints timings, is removed.
