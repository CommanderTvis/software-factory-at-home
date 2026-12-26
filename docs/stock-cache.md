# The output cache inside the stock compiler

The compiler in SDK 10.0.404 and 11.0.100 can store finished outputs in a folder and copy them back when the same inputs come again. It is off by default: `ROSLYN_CACHE_PATH=<folder>` or the feature `use-global-cache` turns it on. This page measures what it gives a second git worktree, because it is the strongest thing the stock tools offer against Software Factory at Home. This file is generated from the data; do not edit it.

## Conclusion

- Without `PathMap` the cache does nothing between worktrees: the second worktree gets 0 hits, because the key contains source paths. It only helps when the same worktree compiles inputs it has compiled before: after an undo or in a clean rebuild.
- With `PathMap` it makes the first build of a second worktree shorter by 57% on eshop, 49% on quartz (19 of 25 compilations are hits on eshop, 43 of 50 compilations are hits on quartz). If that worktree already has an edit of its own, the projects the edit reaches miss.
- A new edit never hits, and this is what agents do most. The cache changes these builds by +12% (leaf body), -11% (root body) and +5% (root API) on eshop, 0% (leaf body), -5% (root body) and +2% (root API) on quartz, where plus means slower. Compare these with the spread below.
- An edit that another worktree has already built, for example after both take the same commit, is shorter by 25% for the root API edit on eshop, 49% for the root API edit on quartz.
- In these cases the stock cache alone removes half of the stock time or more, so it takes away most of what a faster compiler could gain there:
  - eshop, second worktree, first build, no edit: 57% with `PathMap`
  - quartz, clean rebuild of a worktree built before, with a new body edit in the leaf: 64% without `PathMap`, 65% with `PathMap`
  - quartz, clean rebuild of a worktree built before, with a new body edit in the root: 53% without `PathMap`, 51% with `PathMap`
  - quartz, the same edit in the second worktree (body edit in the root): 85% with `PathMap`
  - quartz, undo of the API edit: 90% without `PathMap`, 90% with `PathMap`
  - quartz, the same undo in the second worktree: 90% without `PathMap`, 90% with `PathMap`
- It is not safe to use as it is. A hit drops warnings and ignores severities from `.editorconfig`, so a build that must fail passes. Details are below.

Software Factory at Home is not measured here: its worker does not build in the snapshot this was run on. The column "cache + PathMap" is the time it has to beat on a repeated build, and "default" the time on a new edit.

## eshop

Wall time in seconds, median and range. Hits: compilations taken from the cache out of all that reached the compiler.

| build | default | cache | cache + PathMap | hits, cache | hits, cache + PathMap | Software Factory at Home |
|---|--:|--:|--:|--:|--:|--:|
| first worktree, first build, cache empty | 32 (30–32) | 31 (29–31) | 31 (28–32) | 0 of 25 | 0 of 25 | not measured |
| second worktree, first build, no edit | 24 (23–25) | 22 (21–23) | 11 (10–11) | 0 of 25 | 19 of 25 | not measured |
| clean rebuild of a worktree built before, with a new body edit in the leaf | 9.6 (9.5–9.7) | 7.0 (6.1–7.8) | 7.9 (7.5–8.0) | 24 of 25 | 24 of 25 | not measured |
| clean rebuild of a worktree built before, with a new body edit in the root | 9.7 (9.0–10) | 5.9 (5.6–6.2) | 6.7 (5.7–6.8) | 24 of 25 | 24 of 25 | not measured |
| clean rebuild of a worktree built before, with a new API edit in the root | 9.7 (8.7–9.9) | 7.3 (6.6–7.5) | 8.6 (7.9–8.8) | 7 of 25 | 7 of 25 | not measured |
| no-op | 3.7 (3.6–3.9) | 3.4 (3.3–3.5) | 3.7 (3.4–3.7) | nothing compiled | nothing compiled | not measured |
| body edit in the leaf, new | 4.5 (4.5–4.8) | 4.7 (4.2–5.0) | 5.1 (4.7–5.4) | 0 of 1 | 0 of 1 | not measured |
| the same edit in the second worktree | 4.4 (4.4–5.1) | 3.9 (3.9–4.2) | 3.3 (3.1–4.4) | 0 of 1 | 1 of 1 | not measured |
| body edit in the root, new | 3.7 (3.3–4.2) | 3.7 (3.4–3.9) | 3.3 (3.2–3.6) | 0 of 1 | 0 of 1 | not measured |
| the same edit in the second worktree | 2.9 (2.9–3.1) | 3.0 (3.0–3.1) | 3.4 (3.3–3.5) | 0 of 1 | 1 of 1 | not measured |
| API edit in the root, new | 6.4 (5.5–7.0) | 5.9 (5.8–6.8) | 6.7 (6.6–7.2) | 0 of 18 | 0 of 18 | not measured |
| the same edit in the second worktree | 6.3 (5.8–6.7) | 6.3 (5.7–6.4) | 4.7 (4.3–5.0) | 0 of 18 | 14 of 18 | not measured |
| undo of the API edit | 6.1 (5.5–6.4) | 4.4 (4.1–4.7) | 4.6 (4.4–4.7) | 18 of 18 | 18 of 18 | not measured |
| the same undo in the second worktree | 5.9 (5.9–6.1) | 4.3 (3.9–4.5) | 4.7 (4.7–5.1) | 18 of 18 | 18 of 18 | not measured |

CPU time of all processes in seconds and peak memory in MB, medians.

| build | CPU, default | CPU, cache | CPU, cache + PathMap | memory, default | memory, cache | memory, cache + PathMap |
|---|--:|--:|--:|--:|--:|--:|
| first worktree, first build, cache empty | 109 | 112 | 111 | 1684 | 1609 | 1639 |
| second worktree, first build, no edit | 83 | 83 | 39 | 2015 | 2096 | 2101 |
| clean rebuild of a worktree built before, with a new body edit in the leaf | 32 | 22 | 29 | 2638 | 2409 | 2182 |
| clean rebuild of a worktree built before, with a new body edit in the root | 34 | 18 | 24 | 2401 | 2450 | 2403 |
| clean rebuild of a worktree built before, with a new API edit in the root | 33 | 22 | 28 | 2625 | 2541 | 2414 |
| no-op | 15 | 13 | 15 | 2316 | 2275 | 2302 |
| body edit in the leaf, new | 17 | 18 | 19 | 2397 | 2356 | 2315 |
| the same edit in the second worktree | 16 | 14 | 13 | 2362 | 2384 | 2304 |
| body edit in the root, new | 14 | 13 | 12 | 2341 | 2392 | 2287 |
| the same edit in the second worktree | 11 | 11 | 12 | 2338 | 2402 | 2206 |
| API edit in the root, new | 19 | 19 | 23 | 2436 | 2421 | 2232 |
| the same edit in the second worktree | 19 | 19 | 16 | 2513 | 2434 | 2246 |
| undo of the API edit | 20 | 14 | 17 | 2527 | 2422 | 2231 |
| the same undo in the second worktree | 20 | 15 | 18 | 2552 | 2379 | 2025 |

Disk size of the cache with `PathMap`: 14 MB after the first worktree, 17 MB after the second, 40 MB after all builds in the table. Without `PathMap`: 14, 28 and 58 MB. Nothing is deleted automatically.

With `PathMap` these assemblies of the unedited second worktree still miss: `Basket.FunctionalTests.dll`, `Catalog.FunctionalTests.dll`, `Ordering.FunctionalTests.dll`, `Webhooks.FunctionalTests.dll`, `eShop.AppHost.UnitTests.dll`, `eShop.AppHost.dll`.

## quartz

Wall time in seconds, median and range. Hits: compilations taken from the cache out of all that reached the compiler.

| build | default | cache | cache + PathMap | hits, cache | hits, cache + PathMap | Software Factory at Home |
|---|--:|--:|--:|--:|--:|--:|
| first worktree, first build, cache empty | 161 (161–161) | 171 (166–175) | 170 (169–171) | 0 of 50 | 0 of 50 | not measured |
| second worktree, first build, no edit | 86 (83–90) | 82 (82–83) | 44 (43–46) | 0 of 50 | 43 of 50 | not measured |
| clean rebuild of a worktree built before, with a new body edit in the leaf | 63 (61–65) | 23 (21–25) | 22 (21–23) | 49 of 50 | 49 of 50 | not measured |
| clean rebuild of a worktree built before, with a new body edit in the root | 59 (58–61) | 28 (26–30) | 29 (27–31) | 48 of 50 | 48 of 50 | not measured |
| clean rebuild of a worktree built before, with a new API edit in the root | 57 (57–57) | 64 (60–68) | 65 (63–67) | 6 of 50 | 6 of 50 | not measured |
| no-op | 5.3 (5.0–5.6) | 5.2 (5.1–5.4) | 5.4 (5.2–5.7) | nothing compiled | nothing compiled | not measured |
| body edit in the leaf, new | 20 (19–20) | 21 (19–23) | 20 (20–20) | 0 of 1 | 0 of 1 | not measured |
| the same edit in the second worktree | 19 (19–19) | 20 (17–22) | 18 (17–19) | 0 of 1 | 0 of 1 | not measured |
| body edit in the root, new | 29 (28–30) | 27 (25–28) | 27 (25–29) | 0 of 2 | 0 of 2 | not measured |
| the same edit in the second worktree | 27 (27–28) | 26 (26–27) | 4.2 (4.0–4.3) | 0 of 2 | 2 of 2 | not measured |
| API edit in the root, new | 66 (62–69) | 62 (59–65) | 67 (66–69) | 0 of 44 | 0 of 44 | not measured |
| the same edit in the second worktree | 64 (62–67) | 61 (59–63) | 33 (32–33) | 0 of 44 | 39 of 45 | not measured |
| undo of the API edit | 61 (61–62) | 6.3 (6.2–6.5) | 6.4 (6.1–6.7) | 43 of 43 | 44 of 44 | not measured |
| the same undo in the second worktree | 59 (59–60) | 6.2 (5.7–6.6) | 6.2 (5.8–6.6) | 44 of 44 | 44 of 44 | not measured |

CPU time of all processes in seconds and peak memory in MB, medians.

| build | CPU, default | CPU, cache | CPU, cache + PathMap | memory, default | memory, cache | memory, cache + PathMap |
|---|--:|--:|--:|--:|--:|--:|
| first worktree, first build, cache empty | 576 | 624 | 630 | 3280 | 3278 | 3186 |
| second worktree, first build, no edit | 313 | 303 | 160 | 4173 | 3980 | 4028 |
| clean rebuild of a worktree built before, with a new body edit in the leaf | 224 | 76 | 72 | 4687 | 4422 | 4399 |
| clean rebuild of a worktree built before, with a new body edit in the root | 205 | 94 | 100 | 4484 | 4647 | 4596 |
| clean rebuild of a worktree built before, with a new API edit in the root | 204 | 218 | 224 | 4686 | 4494 | 4649 |
| no-op | 20 | 20 | 21 | 4010 | 4064 | 3829 |
| body edit in the leaf, new | 67 | 73 | 70 | 4292 | 4220 | 4157 |
| the same edit in the second worktree | 63 | 68 | 60 | 4382 | 4367 | 4174 |
| body edit in the root, new | 100 | 93 | 94 | 3826 | 4201 | 4044 |
| the same edit in the second worktree | 94 | 91 | 13 | 3932 | 3837 | 3718 |
| API edit in the root, new | 233 | 220 | 239 | 4167 | 4066 | 4011 |
| the same edit in the second worktree | 226 | 219 | 110 | 4268 | 4314 | 4222 |
| undo of the API edit | 218 | 20 | 19 | 4402 | 4122 | 4309 |
| the same undo in the second worktree | 206 | 20 | 18 | 4445 | 4230 | 4478 |

Disk size of the cache with `PathMap`: 84 MB after the first worktree, 116 MB after the second, 416 MB after all builds in the table. Without `PathMap`: 84, 167 and 542 MB. Nothing is deleted automatically.

With `PathMap` these assemblies of the unedited second worktree still miss: `Quartz.Analyzers.Tests.dll`, `Quartz.Examples.Aspire.AppHost.dll`, `Quartz.Tests.AspNetCore.dll`, `Quartz.Tests.Aspire.dll`, `Quartz.Tests.Integration.dll`, `Quartz.Tests.Interceptors.dll`, `Quartz.Tests.Unit.dll`.

## Is the result the same

| check | project | default | cache | cache + PathMap |
|---|---|---|---|---|
| type error, first worktree | eshop | fails, error CS0029 | fails, error CS0029 | fails, error CS0029 |
| type error, first worktree | quartz | fails, error CS0029 | fails, error CS0029 | fails, error CS0029 |
| the same error, second worktree | eshop | fails, error CS0029 | fails, error CS0029 | fails, error CS0029 |
| the same error, second worktree | quartz | fails, error CS0029 | fails, error CS0029 | fails, error CS0029 |
| compiler warning, first worktree | eshop | passes, warning CS0219 | passes, warning CS0219 | passes, warning CS0219 |
| compiler warning, first worktree | quartz | passes, warning CS0219 | passes, warning CS0219 | passes, warning CS0219 |
| the same warning, second worktree | eshop | passes, warning CS0219 | passes, warning CS0219 | passes, **prints nothing** |
| the same warning, second worktree | quartz | passes, warning CS0219 | passes, warning CS0219 | passes, warning CS0219 |
| `.editorconfig` then turns this warning into an error, first worktree | eshop | fails, error CS0219 | passes, **prints nothing** | passes, **prints nothing** |
| `.editorconfig` then turns this warning into an error, first worktree | quartz | fails, error CS0219 | passes, **prints nothing** | passes, **prints nothing** |

Errors are the same because a failed compilation is never stored. Warnings are lost on every hit, because an entry holds only the output files, and a hit returns success without running analyzers. The key holds the type of the `.editorconfig` options but not their values, so a changed severity does not cause a miss.

After every hit the harness compared the assembly in `obj` with the cache entry, and they were equal, except for the two builds of `Quartz.Benchmark`: there `BenchmarkDotNet.Weaver` rewrites the assembly after the compiler, with or without the cache.

- eshop: compared with a compilation of the same worktree with the same `PathMap` but without the cache, 79 of 83 `.dll` and `.pdb` files are identical; different: `Identity.API.dll`, `WebApp.dll`, `WebAppComponents.dll`, `WebhookClient.dll`.
- quartz: compared with a compilation of the same worktree with the same `PathMap` but without the cache, 188 of 198 `.dll` and `.pdb` files are identical; different: `Quartz.Dashboard.dll`, `Quartz.Dashboard.pdb`, `Quartz.Examples.AspNetCore.dll`, `Quartz.Examples.AspNetCore.pdb`, `Quartz.Jobs.dll`, `Quartz.Jobs.pdb`, `Quartz.Plugins.dll`, `Quartz.Plugins.pdb`, `Quartz.dll`, `Quartz.pdb`.

Both kinds of difference in eShop come from absolute paths that `PathMap` does not reach. Aspire writes the project path into the generated sources of `eShop.AppHost`, so it misses, and so does everything that references it. The Razor generator receives paths through options that are not in the key, so the restored Razor assemblies hit but their debug information points to the files of the first worktree.

In Quartz the misses have the same reason: a generated file contains the path of the worktree, for example an `AssemblyMetadata` attribute with a folder in the test projects. The different files are not caused by the cache: these assemblies are not reproducible, and two compilations of one worktree without the cache differ in the same files. This was checked by hand on the same commit, and the two assemblies looked at had the same size and differed only in about as many bytes as identifiers, checksums and the signature take; the rest is in the debug information.

## How it was measured

Two worktrees of the same commit share one compiler server. Every session starts with clean worktrees, an empty cache and no servers, and runs the builds in this order: first build in both worktrees, no-op, then each edit in the first worktree and the same edit in the second, then three clean rebuilds of the second worktree, each with a new edit. In these rebuilds the hits come mostly from what this worktree has compiled before, so they also happen without `PathMap`. Settings, edits, memory cap and memory metric are those of `bench/README.md`. `PathMap` maps the worktree to `/_/`, and Source Link is off in that mode, as in `eng/targets/CachingCompiler.props` of Roslyn. Hits come from the server log of one extra session per mode; its times are not used, because the log itself costs time. The server writes this log without a lock and sometimes loses or repeats a line, so a count can be wrong by one.

- eshop: SDK 11.0.100, https://github.com/dotnet/eShop@f75cb1d7f56b6a65dbe0eb578a3e8317a542d6bd, 3 timed sessions. The slowest run of a step is longer than the fastest by 11% in the median step and by 44% in the worst one.
- quartz: SDK 11.0.100, https://github.com/quartznet/quartznet@12c8a2598aa9c7862061d31b4658cba970853526, 2 timed sessions. The slowest run of a step is longer than the fastest by 7% in the median step and by 27% in the worst one.

Machine: Intel(R) Xeon(R) Processor @ 2.30GHz, 4 cores, 15.7 GB, Linux 6.18.44-fc-v5705 X64. On this machine a repeated run should land inside or near the ranges above; a difference between modes smaller than the range of a step is noise. Another machine changes all times, but the hit counts (give or take one line of the log) and the table of checks must stay the same: if they differ, that is a contradiction, not a spread.

```shell
mise run bench:cache -- --repos eshop:3,quartz:2   # measure, needs Linux with cgroup v1 and root
mise run bench:cache:report               # build this document from the data
mise run bench:cache:report -- --check    # compare it with the data
```
