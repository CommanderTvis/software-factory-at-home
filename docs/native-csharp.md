# The C# compiler and the build engine in native code

Software Factory at Home compiles its C# worker (the patched Roslyn) and its build engine (MSBuild and the tasks of the SDK) ahead of time
with NativeAOT. This page compares them with the same code on the .NET runtime, which is still used for analyzers, generators and tasks that
do not come from the SDK. How it works: [architecture.md](architecture.md).

`mise run profile:native` repeats the measurement, `mise run profile:native:report` rebuilds this page. Every cell is the median of
5 rounds, with the lowest and highest in brackets. Each round starts with an empty cache and new processes.

- `native`: as shipped on Linux x64.
- `helper`: the native worker, told to treat the analyzers of the SDK as foreign. It hands every project to a worker on the runtime.
  The difference from `runtime` is the price of the process boundary and of the second process.
- `runtime`: the same worker and engine on the .NET runtime, precompiled with crossgen2.

The ASP.NET project shows the usual case and the price of the boundary: its project has the analyzers and generators of the SDK.
CsvHelper shows a larger compilation: for netstandard2.1 the library has no analyzers, so `native` and `helper` do the same work for it.
Its small second project has an analyzer from a package, so the first check starts the helper in both columns.

## New ASP.NET project (`dotnet new webapp`), SDK 10.0.404

| | native | helper | runtime |
|---|--:|--:|--:|
| worker start, ms | 42 (42–42) | 42 (32–42) | 118 (114–124) |
| first check, ms | 269 (260–289) | 2184 (2135–2421) | 2318 (2191–2352) |
| check after an edit, 1st to 10th, ms | 43 (42–45) | 83 (81–103) | 75 (69–83) |
| check after an edit, 21st to 30th, ms | 39 (39–42) | 70 (63–75) | 65 (60–69) |
| first check of a new worker with a filled cache, ms | 116 (106–124) | 115 (113–117) | 269 (258–291) |
| worker memory after its first check, MB | 144 (142–148) | 244 (241–246) | 168 (164–170) |
| highest worker memory, MB | 235 (232–246) | 390 (380–400) | 292 (278–294) |
| first build of the project, ms | 1090 (1082–1132) | 3079 (2938–3180) | 4569 (4469–4679) |
| build after a change of the project file, ms | 688 (668–704) | 700 (663–750) | 1034 (983–1087) |
| build engine memory after a build, MB | 297 (297–297) | 297 (297–297) | 284 (284–285) |

## CsvHelper for netstandard2.1, about 22,000 lines, SDK 10.0.404

| | native | helper | runtime |
|---|--:|--:|--:|
| worker start, ms | 32 (32–42) | 42 (32–42) | 127 (123–135) |
| first check, ms | 1870 (1807–2033) | 1943 (1934–1961) | 1927 (1848–1958) |
| check after an edit, 1st to 10th, ms | 135 (131–144) | 137 (130–143) | 270 (263–303) |
| check after an edit, 21st to 30th, ms | 130 (129–137) | 132 (127–138) | 185 (175–199) |
| first check of a new worker with a filled cache, ms | 101 (98–109) | 100 (96–102) | 262 (243–268) |
| worker memory after its first check, MB | 328 (309–341) | 334 (320–353) | 208 (205–220) |
| highest worker memory, MB | 497 (493–513) | 508 (483–516) | 366 (358–379) |
| first build of the project, ms | 2568 (2415–2636) | 2625 (2494–2650) | 5050 (4915–5324) |
| build after a change of the project file, ms | 628 (604–635) | 660 (612–704) | 948 (927–1042) |
| build engine memory after a build, MB | 312 (309–313) | 311 (310–312) | 318 (318–318) |

## New ASP.NET project (`dotnet new webapp`), SDK 11.0.100

| | native | helper | runtime |
|---|--:|--:|--:|
| worker start, ms | 42 (32–43) | 42 (31–42) | 117 (108–130) |
| first check, ms | 289 (284–310) | 2060 (1869–2321) | 2127 (1899–2536) |
| check after an edit, 1st to 10th, ms | 47 (44–50) | 80 (69–112) | 85 (71–90) |
| check after an edit, 21st to 30th, ms | 43 (39–47) | 72 (68–88) | 72 (65–76) |
| first check of a new worker with a filled cache, ms | 126 (120–142) | 117 (109–133) | 259 (245–266) |
| worker memory after its first check, MB | 146 (143–149) | 234 (233–236) | 162 (159–165) |
| highest worker memory, MB | 239 (230–251) | 368 (366–390) | 284 (277–294) |
| first build of the project, ms | 1252 (972–1394) | 3183 (2559–3221) | 3688 (3634–3856) |
| build after a change of the project file, ms | 355 (260–398) | 374 (362–452) | 688 (619–750) |
| build engine memory after a build, MB | 253 (252–258) | 252 (251–252) | 228 (226–237) |

## CsvHelper for netstandard2.1, about 22,000 lines, SDK 11.0.100

| | native | helper | runtime |
|---|--:|--:|--:|
| worker start, ms | 43 (33–43) | 42 (33–42) | 113 (103–139) |
| first check, ms | 1920 (1840–2479) | 1857 (1827–1933) | 1842 (1779–2051) |
| check after an edit, 1st to 10th, ms | 146 (132–168) | 140 (131–153) | 282 (277–286) |
| check after an edit, 21st to 30th, ms | 140 (129–143) | 135 (126–147) | 195 (181–222) |
| first check of a new worker with a filled cache, ms | 101 (90–104) | 99 (89–110) | 241 (236–267) |
| worker memory after its first check, MB | 343 (302–355) | 342 (330–346) | 210 (199–217) |
| highest worker memory, MB | 517 (472–531) | 509 (501–520) | 375 (357–395) |
| first build of the project, ms | 2404 (2229–2498) | 2384 (2231–2496) | 3655 (3589–4358) |
| build after a change of the project file, ms | 233 (211–258) | 238 (237–257) | 554 (486–593) |
| build engine memory after a build, MB | 195 (194–195) | 195 (195–195) | 204 (203–218) |

## Size on disk, MB

| | worker | build engine | the same on the runtime, both |
|---|--:|--:|--:|
| SDK 10.0.404 | 77.6 | 91.7 | 32.6 |
| SDK 11.0.100 | 75.5 | 96.3 | 32.9 |

The last column does not include the .NET runtime itself, which comes with the SDK. The files on the runtime are still shipped: they serve foreign code.
