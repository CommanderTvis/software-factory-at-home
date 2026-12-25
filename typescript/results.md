# TypeScript: every measured row

Built by `mise run typescript:report` from `typescript/results/`, do not edit. Medians, the fastest and the slowest run in brackets. Memory is the peak of the whole process tree: RSS, and PSS for the pair, where a page shared by both processes counts once. What the cases mean is explained in [README.md](README.md), the conclusions are in [docs/typescript.md](../docs/typescript.md).

## Hono

[honojs/hono v5.0.5](https://github.com/honojs/hono/tree/v5.0.5): 269 files, 86,025 lines of its own, 112,454 lines of declarations from packages. Errors reported by TypeScript 7: 4, after the breaking edit 53.

| Tool | Case | Runs | Time | CPU time | Peak memory | Errors |
|---|---|---|---|---|---|---|
| TypeScript 7 | scratch | 5 | 0.75 s (0.73 s–0.78 s) | 2.3 s (2.2 s–2.3 s) | 445 MB (440 MB–448 MB) | same |
| TypeScript 7 | second | 5 | 0.75 s (0.71 s–0.79 s) | 2.3 s (2.3 s–2.4 s) | 444 MB (436 MB–451 MB) | same |
| TypeScript 7 | pair | 5 | 1.3 s (1.2 s–1.3 s) | 4.6 s (4.4 s–4.7 s) | 830 MB (798 MB–869 MB) | same |
| TypeScript 7 | checkers1 | 5 | 1.2 s (1.2 s–1.3 s) | 1.8 s (1.7 s–1.9 s) | 348 MB (341 MB–355 MB) | same |
| TypeScript 7 | single | 5 | 1.3 s (1.2 s–1.3 s) | 1.6 s (1.5 s–1.8 s) | 353 MB (337 MB–355 MB) | same |
| TypeScript 7 | incremental-first | 5 | 0.78 s (0.77 s–0.82 s) | 2.3 s (2.3 s–2.4 s) | 458 MB (454 MB–467 MB) | same |
| TypeScript 7 | incremental-copied | 5 | 0.16 s (0.14 s–0.16 s) | 0.45 s (0.43 s–0.46 s) | 160 MB (158 MB–166 MB) | same |
| TypeScript 7 | incremental-same | 5 | 0.14 s (0.14 s–0.15 s) | 0.44 s (0.41 s–0.45 s) | 158 MB (153 MB–159 MB) | same |
| TypeScript 7 | body | 5 | 0.73 s (0.71 s–0.75 s) | 2.3 s (2.1 s–2.4 s) | 446 MB (433 MB–455 MB) | same |
| TypeScript 7 | incremental-body | 5 | 0.75 s (0.72 s–0.80 s) | 2.1 s (2.0 s–2.2 s) | 417 MB (407 MB–433 MB) | same |
| TypeScript 7 | incremental-body-again | 5 | 0.17 s (0.16 s–0.18 s) | 0.48 s (0.44 s–0.53 s) | 165 MB (163 MB–168 MB) | same |
| TypeScript 7 | type | 5 | 0.78 s (0.72 s–0.79 s) | 2.4 s (2.2 s–2.4 s) | 446 MB (444 MB–452 MB) | same |
| TypeScript 7 | incremental-type | 5 | 0.72 s (0.72 s–0.76 s) | 2.1 s (2.0 s–2.3 s) | 421 MB (419 MB–425 MB) | same |
| TypeScript 7 | breaking | 5 | 0.77 s (0.70 s–0.86 s) | 2.4 s (2.1 s–2.8 s) | 446 MB (434 MB–454 MB) | same |
| TypeScript 7 | incremental-breaking | 5 | 0.75 s (0.70 s–0.87 s) | 2.1 s (2.0 s–2.5 s) | 426 MB (414 MB–429 MB) | same |
| tsrs | scratch | 5 | 0.26 s (0.24 s–0.33 s) | 0.67 s (0.63 s–0.89 s) | 216 MB (215 MB–216 MB) | same |
| tsrs | second | 5 | 0.26 s (0.23 s–0.35 s) | 0.67 s (0.62 s–0.94 s) | 216 MB (214 MB–217 MB) | same |
| tsrs | pair | 5 | 0.45 s (0.39 s–0.53 s) | 1.4 s (1.3 s–1.7 s) | 396 MB (376 MB–403 MB) | same |
| tsrs | checkers1 | 5 | 0.51 s (0.49 s–0.55 s) | 0.57 s (0.55 s–0.61 s) | 176 MB (174 MB–176 MB) | same |
| tsrs | single | 5 | 0.57 s (0.54 s–0.64 s) | 0.57 s (0.53 s–0.62 s) | 169 MB (169 MB–169 MB) | same |
| tsrs | incremental-first | 5 | 0.28 s (0.25 s–0.34 s) | 0.67 s (0.63 s–0.87 s) | 220 MB (219 MB–222 MB) | same |
| tsrs | incremental-copied | 5 | 0.06 s (0.06 s–0.07 s) | 0.13 s (0.12 s–0.14 s) | 89 MB (87 MB–91 MB) | same |
| tsrs | incremental-same | 5 | 0.06 s (0.05 s–0.07 s) | 0.12 s (0.12 s–0.13 s) | 89 MB (88 MB–90 MB) | same |
| tsrs | body | 5 | 0.26 s (0.24 s–0.28 s) | 0.66 s (0.63 s–0.70 s) | 216 MB (214 MB–216 MB) | same |
| tsrs | incremental-body | 5 | 0.27 s (0.26 s–0.28 s) | 0.61 s (0.58 s–0.63 s) | 213 MB (213 MB–213 MB) | same |
| tsrs | incremental-body-again | 5 | 0.07 s (0.06 s–0.08 s) | 0.13 s (0.12 s–0.14 s) | 94 MB (93 MB–96 MB) | same |
| tsrs | type | 5 | 0.25 s (0.24 s–0.31 s) | 0.67 s (0.63 s–0.80 s) | 214 MB (213 MB–216 MB) | same |
| tsrs | incremental-type | 5 | 0.24 s (0.23 s–0.25 s) | 0.57 s (0.55 s–0.60 s) | 210 MB (209 MB–212 MB) | same |
| tsrs | breaking | 5 | 0.26 s (0.24 s–0.27 s) | 0.66 s (0.63 s–0.80 s) | 216 MB (215 MB–217 MB) | same |
| tsrs | incremental-breaking | 5 | 0.26 s (0.24 s–0.29 s) | 0.60 s (0.57 s–0.67 s) | 211 MB (208 MB–211 MB) | same |
| tsrs --fast | scratch | 5 | 0.19 s (0.18 s–0.27 s) | 0.64 s (0.62 s–0.95 s) | 212 MB (210 MB–213 MB) | same |
| tsrs --fast | second | 5 | 0.21 s (0.18 s–0.23 s) | 0.70 s (0.62 s–0.79 s) | 213 MB (209 MB–215 MB) | same |
| tsrs --fast | pair | 5 | 0.37 s (0.35 s–0.38 s) | 1.4 s (1.3 s–1.4 s) | 391 MB (319 MB–399 MB) | same |
| tsrs --fast | checkers1 | 5 | 0.51 s (0.48 s–0.54 s) | 0.56 s (0.52 s–0.60 s) | 168 MB (166 MB–169 MB) | same |
| tsrs --fast | single | 5 | 0.56 s (0.53 s–0.59 s) | 0.55 s (0.51 s–0.58 s) | 163 MB (163 MB–163 MB) | same |
| tsrs --fast | incremental-first | 5 | 0.24 s (0.24 s–0.24 s) | 0.67 s (0.65 s–0.67 s) | 215 MB (214 MB–216 MB) | same |
| tsrs --fast | incremental-copied | 5 | 0.06 s (0.06 s–0.07 s) | 0.14 s (0.12 s–0.16 s) | 88 MB (86 MB–90 MB) | same |
| tsrs --fast | incremental-same | 5 | 0.06 s (0.05 s–0.07 s) | 0.13 s (0.12 s–0.14 s) | 87 MB (87 MB–89 MB) | same |
| tsrs --fast | body | 5 | 0.21 s (0.19 s–0.23 s) | 0.65 s (0.62 s–0.75 s) | 211 MB (207 MB–213 MB) | same |
| tsrs --fast | incremental-body | 5 | 0.23 s (0.22 s–0.23 s) | 0.59 s (0.56 s–0.59 s) | 205 MB (204 MB–206 MB) | same |
| tsrs --fast | incremental-body-again | 5 | 0.07 s (0.07 s–0.08 s) | 0.14 s (0.13 s–0.15 s) | 93 MB (92 MB–95 MB) | same |
| tsrs --fast | type | 5 | 0.18 s (0.18 s–0.19 s) | 0.63 s (0.62 s–0.66 s) | 213 MB (211 MB–218 MB) | same |
| tsrs --fast | incremental-type | 5 | 0.22 s (0.21 s–0.24 s) | 0.59 s (0.56 s–0.63 s) | 207 MB (207 MB–211 MB) | same |
| tsrs --fast | breaking | 5 | 0.19 s (0.18 s–0.20 s) | 0.67 s (0.62 s–0.69 s) | 212 MB (211 MB–217 MB) | same |
| tsrs --fast | incremental-breaking | 5 | 0.23 s (0.20 s–0.24 s) | 0.59 s (0.55 s–0.67 s) | 208 MB (207 MB–212 MB) | same |
| bun check | scratch | 5 | 0.47 s (0.44 s–0.51 s) | 1.3 s (1.2 s–1.5 s) | 179 MB (176 MB–180 MB) | same |
| bun check | second | 5 | 0.47 s (0.44 s–0.52 s) | 1.3 s (1.3 s–1.3 s) | 177 MB (176 MB–178 MB) | same |
| bun check | pair | 5 | 0.75 s (0.67 s–0.86 s) | 2.5 s (2.3 s–2.8 s) | 328 MB (327 MB–339 MB) | same |
| bun check | single | 5 | 1.0 s (0.95 s–1.0 s) | 1.0 s (0.94 s–1.1 s) | 151 MB (151 MB–153 MB) | same |
| bun check | incremental-first | 5 | 0.50 s (0.45 s–0.53 s) | 1.3 s (1.3 s–1.4 s) | 180 MB (179 MB–182 MB) | same |
| bun check | incremental-copied | 5 | 0.26 s (0.25 s–0.30 s) | 0.40 s (0.39 s–0.47 s) | 125 MB (124 MB–126 MB) | same |
| bun check | incremental-same | 5 | 0.02 s (0.01 s–0.02 s) | 0.01 s (0.01 s–0.01 s) | 13 MB (13 MB–13 MB) | same |
| bun check | body | 5 | 0.47 s (0.44 s–0.51 s) | 1.3 s (1.3 s–1.5 s) | 178 MB (175 MB–180 MB) | same |
| bun check | incremental-body | 5 | 0.04 s (0.04 s–0.05 s) | 0.09 s (0.09 s–0.10 s) | 77 MB (74 MB–79 MB) | same |
| bun check | incremental-body-again | 5 | 0.05 s (0.05 s–0.07 s) | 0.09 s (0.08 s–0.10 s) | 75 MB (73 MB–76 MB) | same |
| bun check | type | 5 | 0.45 s (0.42 s–0.50 s) | 1.3 s (1.2 s–1.3 s) | 176 MB (173 MB–180 MB) | same |
| bun check | incremental-type | 5 | 0.49 s (0.44 s–0.55 s) | 1.3 s (1.3 s–1.6 s) | 182 MB (181 MB–183 MB) | same |
| bun check | breaking | 5 | 0.45 s (0.44 s–0.48 s) | 1.3 s (1.2 s–1.4 s) | 178 MB (174 MB–179 MB) | same |
| bun check | incremental-breaking | 5 | 0.46 s (0.43 s–0.53 s) | 1.3 s (1.3 s–1.5 s) | 182 MB (179 MB–182 MB) | same |
| TypeScript 6 | scratch | 5 | 8.2 s (7.8 s–8.9 s) | 14 s (13 s–15 s) | 1.0 GB (1.0 GB–1.0 GB) | differ |
| TypeScript 6 | second | 5 | 8.3 s (7.8 s–8.9 s) | 14 s (13 s–15 s) | 1.0 GB (1.0 GB–1.0 GB) | differ |
| TypeScript 6 | pair | 5 | 9.3 s (9.1 s–10 s) | 27 s (26 s–30 s) | 2.0 GB (1.9 GB–2.2 GB) | differ |
| TypeScript 6 | incremental-first | 5 | 8.2 s (7.8 s–8.5 s) | 14 s (13 s–14 s) | 1.0 GB (1.0 GB–1.0 GB) | differ |
| TypeScript 6 | incremental-copied | 5 | 1.2 s (1.1 s–1.2 s) | 2.5 s (2.4 s–2.7 s) | 431 MB (426 MB–432 MB) | differ |
| TypeScript 6 | incremental-same | 5 | 1.2 s (1.2 s–1.2 s) | 2.6 s (2.5 s–2.7 s) | 431 MB (427 MB–434 MB) | differ |
| TypeScript 6 | body | 5 | 8.1 s (7.7 s–8.3 s) | 13 s (13 s–14 s) | 1.0 GB (1.0 GB–1.0 GB) | differ |
| TypeScript 6 | incremental-body | 5 | 6.5 s (6.3 s–6.7 s) | 12 s (11 s–12 s) | 929 MB (925 MB–929 MB) | differ |
| TypeScript 6 | incremental-body-again | 5 | 1.3 s (1.3 s–1.4 s) | 2.8 s (2.6 s–2.8 s) | 433 MB (430 MB–434 MB) | differ |
| TypeScript 6 | type | 5 | 8.2 s (7.8 s–8.4 s) | 14 s (13 s–14 s) | 1.0 GB (1.0 GB–1.0 GB) | differ |
| TypeScript 6 | incremental-type | 5 | 6.5 s (6.3 s–6.8 s) | 12 s (11 s–12 s) | 956 MB (945 MB–959 MB) | differ |
| TypeScript 6 | breaking | 5 | 8.0 s (7.7 s–8.2 s) | 13 s (13 s–14 s) | 1.0 GB (1.0 GB–1.0 GB) | differ |
| TypeScript 6 | incremental-breaking | 5 | 6.4 s (6.2 s–6.5 s) | 11 s (11 s–11 s) | 957 MB (953 MB–958 MB) | differ |

| Tool | Stays in memory | Ready after | Peak memory | Kept after 5 s | Kept after 20 s | of it private | First edit | Next edit | Cores when idle |
|---|---|---|---|---|---|---|---|---|---|
| TypeScript 7 | watch | 0.79 s (0.71 s–0.90 s) | 651 MB (508 MB–683 MB) | 457 MB (442 MB–465 MB) | 457 MB (442 MB–465 MB) | 438 MB | 0.58 s (0.55 s–0.59 s) | 0.03 s (0.02 s–0.04 s) | 0.00 |
| TypeScript 7 | lsp | 0.17 s (0.16 s–0.18 s) | 166 MB (164 MB–171 MB) | 158 MB (157 MB–167 MB) | 158 MB (157 MB–167 MB) | 138 MB | 0.01 s (0.01 s–0.01 s) | 0.01 s (0.01 s–0.01 s) | 0.00 |
| tsrs | watch | 0.29 s (0.27 s–0.29 s) | 235 MB (235 MB–238 MB) | 233 MB (233 MB–237 MB) | 233 MB (233 MB–237 MB) | 211 MB | 0.01 s (0.01 s–0.01 s) | 0.06 s (0.06 s–0.06 s) | 0.00 |
| tsrs | lsp | 0.06 s (0.05 s–0.07 s) | 75 MB (75 MB–76 MB) | 68 MB (68 MB–69 MB) | 68 MB (68 MB–69 MB) | 48 MB | 0.01 s (0.01 s–0.01 s) | 0.00 s (0.00 s–0.00 s) | 0.00 |
| tsrs --fast | watch | 0.27 s (0.26 s–0.28 s) | 231 MB (230 MB–232 MB) | 229 MB (228 MB–230 MB) | 229 MB (228 MB–230 MB) | 207 MB | 0.01 s (0.01 s–0.01 s) | 0.06 s (0.06 s–0.06 s) | 0.00 |
| tsrs --fast | lsp | 0.05 s (0.05 s–0.06 s) | 76 MB (76 MB–76 MB) | 69 MB (68 MB–69 MB) | 69 MB (68 MB–69 MB) | 48 MB | 0.01 s (0.00 s–0.01 s) | 0.00 s (0.00 s–0.00 s) | 0.00 |
| TypeScript 6 | watch | 8.6 s (7.9 s–8.8 s) | 1.4 GB (1.4 GB–1.6 GB) | 1.0 GB (1.0 GB–1.1 GB) | 850 MB (848 MB–850 MB) | 798 MB | 6.9 s (6.1 s–7.7 s) | 0.29 s (0.29 s–0.29 s) | 0.16 |
| TypeScript 6 | tsserver | 1.0 s (0.96 s–1.2 s) | 371 MB (366 MB–380 MB) | 365 MB (360 MB–371 MB) | 238 MB (235 MB–243 MB) | 191 MB | 0.05 s (0.04 s–0.05 s) | 0.03 s (0.03 s–0.04 s) | 0.03 |

Errors that differ from TypeScript 7 in a check from scratch:

- TypeScript 6, missing: `src/hono.test.ts(3334,3) TS2578`
- TypeScript 6, missing: `src/hono.test.ts(3337,5) TS2769`
- TypeScript 6, missing: `src/hono.test.ts(3465,3) TS2578`
- TypeScript 6, missing: `src/hono.test.ts(3468,5) TS2769`

## TypeORM

[typeorm/typeorm 1.1.4](https://github.com/typeorm/typeorm/tree/1.1.4): 3,296 files, 289,742 lines of its own, 83,541 lines of declarations from packages. Errors reported by TypeScript 7: 0, after the breaking edit 64.

| Tool | Case | Runs | Time | CPU time | Peak memory | Errors |
|---|---|---|---|---|---|---|
| TypeScript 7 | scratch | 5 | 0.84 s (0.80 s–0.91 s) | 3.0 s (2.8 s–3.1 s) | 448 MB (432 MB–494 MB) | same |
| TypeScript 7 | second | 5 | 0.83 s (0.80 s–0.86 s) | 3.0 s (2.9 s–3.1 s) | 449 MB (431 MB–465 MB) | same |
| TypeScript 7 | pair | 5 | 1.6 s (1.6 s–1.8 s) | 6.1 s (5.8 s–6.8 s) | 886 MB (792 MB–957 MB) | same |
| TypeScript 7 | checkers1 | 5 | 1.8 s (1.7 s–1.9 s) | 2.8 s (2.7 s–2.9 s) | 409 MB (400 MB–422 MB) | same |
| TypeScript 7 | single | 5 | 1.8 s (1.7 s–1.9 s) | 2.1 s (2.0 s–2.4 s) | 381 MB (370 MB–386 MB) | same |
| TypeScript 7 | incremental-first | 5 | 1.0 s (0.95 s–1.1 s) | 3.3 s (3.1 s–3.4 s) | 497 MB (484 MB–508 MB) | same |
| TypeScript 7 | incremental-copied | 5 | 0.40 s (0.37 s–0.40 s) | 1.1 s (1.0 s–1.2 s) | 333 MB (281 MB–334 MB) | same |
| TypeScript 7 | incremental-same | 5 | 0.39 s (0.36 s–0.42 s) | 1.1 s (1.1 s–1.2 s) | 320 MB (290 MB–322 MB) | same |
| TypeScript 7 | body | 5 | 0.90 s (0.79 s–0.92 s) | 3.2 s (2.8 s–3.3 s) | 448 MB (431 MB–481 MB) | same |
| TypeScript 7 | incremental-body | 5 | 1.3 s (1.2 s–1.3 s) | 3.7 s (3.5 s–4.0 s) | 485 MB (482 MB–503 MB) | same |
| TypeScript 7 | incremental-body-again | 5 | 0.47 s (0.43 s–0.50 s) | 1.2 s (1.1 s–1.3 s) | 343 MB (314 MB–348 MB) | same |
| TypeScript 7 | type | 5 | 0.86 s (0.78 s–1.0 s) | 3.0 s (2.8 s–3.4 s) | 457 MB (439 MB–487 MB) | same |
| TypeScript 7 | incremental-type | 5 | 1.1 s (1.0 s–1.1 s) | 3.2 s (3.2 s–3.5 s) | 506 MB (490 MB–535 MB) | same |
| TypeScript 7 | breaking | 5 | 0.76 s (0.70 s–0.81 s) | 2.7 s (2.4 s–2.9 s) | 396 MB (387 MB–411 MB) | same |
| TypeScript 7 | incremental-breaking | 5 | 0.99 s (0.89 s–1.0 s) | 3.1 s (2.6 s–3.1 s) | 459 MB (452 MB–471 MB) | same |
| tsrs | scratch | 5 | 0.32 s (0.30 s–0.32 s) | 0.96 s (0.88 s–0.98 s) | 208 MB (207 MB–210 MB) | same |
| tsrs | second | 5 | 0.31 s (0.29 s–0.33 s) | 0.95 s (0.86 s–0.97 s) | 207 MB (207 MB–210 MB) | same |
| tsrs | pair | 5 | 0.56 s (0.51 s–0.58 s) | 1.9 s (1.8 s–2.0 s) | 389 MB (379 MB–393 MB) | same |
| tsrs | checkers1 | 5 | 0.75 s (0.67 s–0.76 s) | 0.90 s (0.82 s–0.92 s) | 189 MB (187 MB–192 MB) | same |
| tsrs | single | 5 | 0.87 s (0.79 s–0.92 s) | 0.87 s (0.79 s–0.90 s) | 184 MB (184 MB–184 MB) | same |
| tsrs | incremental-first | 5 | 0.34 s (0.32 s–0.39 s) | 1.0 s (0.91 s–1.0 s) | 222 MB (221 MB–224 MB) | same |
| tsrs | incremental-copied | 5 | 0.14 s (0.12 s–0.14 s) | 0.33 s (0.30 s–0.35 s) | 148 MB (145 MB–149 MB) | same |
| tsrs | incremental-same | 5 | 0.14 s (0.12 s–0.14 s) | 0.33 s (0.30 s–0.35 s) | 147 MB (147 MB–148 MB) | same |
| tsrs | body | 5 | 0.31 s (0.28 s–0.33 s) | 0.94 s (0.85 s–0.98 s) | 210 MB (207 MB–212 MB) | same |
| tsrs | incremental-body | 5 | 0.44 s (0.39 s–0.47 s) | 1.2 s (1.1 s–1.3 s) | 232 MB (227 MB–238 MB) | same |
| tsrs | incremental-body-again | 5 | 0.16 s (0.14 s–0.17 s) | 0.36 s (0.33 s–0.37 s) | 157 MB (155 MB–159 MB) | same |
| tsrs | type | 5 | 0.31 s (0.28 s–0.33 s) | 0.94 s (0.85 s–0.97 s) | 209 MB (207 MB–214 MB) | same |
| tsrs | incremental-type | 5 | 0.38 s (0.33 s–0.40 s) | 1.0 s (0.93 s–1.1 s) | 229 MB (226 MB–233 MB) | same |
| tsrs | breaking | 5 | 0.28 s (0.25 s–0.30 s) | 0.83 s (0.77 s–0.86 s) | 202 MB (202 MB–204 MB) | same |
| tsrs | incremental-breaking | 5 | 0.34 s (0.31 s–0.34 s) | 0.92 s (0.84 s–0.98 s) | 223 MB (222 MB–224 MB) | same |
| tsrs --fast | scratch | 5 | 0.30 s (0.27 s–0.31 s) | 0.95 s (0.86 s–0.97 s) | 202 MB (201 MB–204 MB) | same |
| tsrs --fast | second | 5 | 0.29 s (0.26 s–0.32 s) | 0.93 s (0.85 s–0.97 s) | 202 MB (201 MB–205 MB) | same |
| tsrs --fast | pair | 5 | 0.54 s (0.49 s–0.57 s) | 1.9 s (1.7 s–2.0 s) | 378 MB (369 MB–382 MB) | same |
| tsrs --fast | checkers1 | 5 | 0.74 s (0.65 s–0.78 s) | 0.88 s (0.80 s–0.95 s) | 188 MB (186 MB–190 MB) | same |
| tsrs --fast | single | 5 | 0.86 s (0.78 s–0.92 s) | 0.86 s (0.78 s–0.90 s) | 182 MB (182 MB–182 MB) | same |
| tsrs --fast | incremental-first | 5 | 0.36 s (0.33 s–0.41 s) | 1.0 s (0.95 s–1.1 s) | 217 MB (214 MB–218 MB) | same |
| tsrs --fast | incremental-copied | 5 | 0.14 s (0.13 s–0.17 s) | 0.34 s (0.32 s–0.36 s) | 148 MB (147 MB–154 MB) | same |
| tsrs --fast | incremental-same | 5 | 0.15 s (0.13 s–0.15 s) | 0.35 s (0.32 s–0.36 s) | 147 MB (147 MB–153 MB) | same |
| tsrs --fast | body | 5 | 0.30 s (0.26 s–0.33 s) | 0.95 s (0.86 s–0.96 s) | 202 MB (201 MB–203 MB) | same |
| tsrs --fast | incremental-body | 5 | 0.41 s (0.39 s–0.43 s) | 1.2 s (1.1 s–1.2 s) | 229 MB (227 MB–230 MB) | same |
| tsrs --fast | incremental-body-again | 5 | 0.16 s (0.15 s–0.17 s) | 0.37 s (0.33 s–0.38 s) | 155 MB (154 MB–161 MB) | same |
| tsrs --fast | type | 5 | 0.31 s (0.28 s–0.34 s) | 0.94 s (0.88 s–0.99 s) | 202 MB (202 MB–205 MB) | same |
| tsrs --fast | incremental-type | 5 | 0.39 s (0.35 s–0.40 s) | 1.0 s (0.95 s–1.1 s) | 227 MB (225 MB–230 MB) | same |
| tsrs --fast | breaking | 5 | 0.26 s (0.24 s–0.26 s) | 0.82 s (0.75 s–0.84 s) | 197 MB (197 MB–200 MB) | same |
| tsrs --fast | incremental-breaking | 5 | 0.35 s (0.30 s–0.36 s) | 0.93 s (0.85 s–0.95 s) | 222 MB (219 MB–223 MB) | same |
| bun check | scratch | 5 | 0.42 s (0.41 s–0.43 s) | 1.5 s (1.5 s–1.6 s) | 154 MB (153 MB–154 MB) | same |
| bun check | second | 5 | 0.41 s (0.40 s–0.42 s) | 1.5 s (1.5 s–1.5 s) | 154 MB (153 MB–155 MB) | same |
| bun check | pair | 5 | 0.79 s (0.73 s–0.81 s) | 3.0 s (2.7 s–3.0 s) | 280 MB (277 MB–283 MB) | same |
| bun check | single | 5 | 1.3 s (1.2 s–1.3 s) | 1.3 s (1.2 s–1.3 s) | 133 MB (133 MB–133 MB) | same |
| bun check | incremental-first | 5 | 0.45 s (0.44 s–0.47 s) | 1.6 s (1.6 s–1.7 s) | 164 MB (164 MB–165 MB) | same |
| bun check | incremental-copied | 5 | 0.14 s (0.14 s–0.15 s) | 0.39 s (0.39 s–0.40 s) | 154 MB (153 MB–157 MB) | same |
| bun check | incremental-same | 5 | 0.03 s (0.03 s–0.04 s) | 0.05 s (0.05 s–0.05 s) | 22 MB (21 MB–22 MB) | same |
| bun check | body | 5 | 0.43 s (0.41 s–0.44 s) | 1.5 s (1.5 s–1.6 s) | 154 MB (154 MB–155 MB) | same |
| bun check | incremental-body | 5 | 0.07 s (0.07 s–0.07 s) | 0.14 s (0.14 s–0.15 s) | 76 MB (75 MB–78 MB) | same |
| bun check | incremental-body-again | 5 | 0.08 s (0.08 s–0.10 s) | 0.14 s (0.14 s–0.15 s) | 75 MB (75 MB–77 MB) | same |
| bun check | type | 5 | 0.41 s (0.40 s–0.43 s) | 1.5 s (1.5 s–1.6 s) | 154 MB (152 MB–155 MB) | same |
| bun check | incremental-type | 5 | 0.39 s (0.38 s–0.39 s) | 1.4 s (1.3 s–1.4 s) | 165 MB (163 MB–165 MB) | same |
| bun check | breaking | 5 | 0.42 s (0.42 s–0.43 s) | 1.5 s (1.5 s–1.6 s) | 154 MB (153 MB–155 MB) | same |
| bun check | incremental-breaking | 5 | 0.39 s (0.37 s–0.40 s) | 1.4 s (1.3 s–1.4 s) | 164 MB (163 MB–165 MB) | same |
| TypeScript 6 | scratch | 5 | 8.3 s (8.0 s–8.5 s) | 14 s (14 s–14 s) | 943 MB (936 MB–944 MB) | same |
| TypeScript 6 | second | 5 | 8.3 s (8.2 s–8.5 s) | 14 s (14 s–14 s) | 943 MB (935 MB–943 MB) | same |
| TypeScript 6 | pair | 5 | 9.6 s (9.3 s–10 s) | 28 s (27 s–29 s) | 1.7 GB (1.7 GB–1.8 GB) | same |
| TypeScript 6 | incremental-first | 5 | 9.1 s (8.8 s–9.2 s) | 15 s (14 s–16 s) | 977 MB (975 MB–1001 MB) | same |
| TypeScript 6 | incremental-copied | 5 | 1.9 s (1.9 s–2.0 s) | 3.8 s (3.6 s–3.8 s) | 599 MB (587 MB–600 MB) | same |
| TypeScript 6 | incremental-same | 5 | 1.9 s (1.9 s–2.0 s) | 3.8 s (3.6 s–3.8 s) | 587 MB (586 MB–592 MB) | same |
| TypeScript 6 | body | 5 | 8.3 s (7.9 s–8.5 s) | 14 s (13 s–14 s) | 944 MB (938 MB–944 MB) | same |
| TypeScript 6 | incremental-body | 5 | 9.9 s (9.5 s–10 s) | 17 s (16 s–17 s) | 1.0 GB (1007 MB–1.0 GB) | same |
| TypeScript 6 | incremental-body-again | 5 | 2.2 s (2.1 s–2.3 s) | 4.2 s (4.0 s–4.3 s) | 611 MB (610 MB–612 MB) | same |
| TypeScript 6 | type | 5 | 8.3 s (8.1 s–8.6 s) | 14 s (14 s–14 s) | 943 MB (936 MB–944 MB) | same |
| TypeScript 6 | incremental-type | 5 | 9.4 s (9.2 s–9.5 s) | 16 s (16 s–16 s) | 922 MB (915 MB–941 MB) | same |
| TypeScript 6 | breaking | 5 | 8.0 s (7.6 s–8.3 s) | 13 s (13 s–14 s) | 896 MB (896 MB–902 MB) | differ |
| TypeScript 6 | incremental-breaking | 5 | 8.2 s (7.7 s–8.5 s) | 14 s (13 s–14 s) | 892 MB (889 MB–894 MB) | differ |

| Tool | Stays in memory | Ready after | Peak memory | Kept after 5 s | Kept after 20 s | of it private | First edit | Next edit | Cores when idle |
|---|---|---|---|---|---|---|---|---|---|
| TypeScript 7 | watch | 0.98 s (0.93 s–1.0 s) | 690 MB (644 MB–710 MB) | 500 MB (476 MB–529 MB) | 500 MB (476 MB–529 MB) | 481 MB | 0.89 s (0.86 s–0.94 s) | 0.09 s (0.09 s–0.10 s) | 0.00 |
| TypeScript 7 | lsp | 0.29 s (0.27 s–0.31 s) | 327 MB (320 MB–337 MB) | 246 MB (243 MB–251 MB) | 246 MB (243 MB–251 MB) | 226 MB | 0.03 s (0.02 s–0.03 s) | 0.05 s (0.02 s–0.08 s) | 0.00 |
| tsrs | watch | 0.39 s (0.38 s–0.42 s) | 244 MB (243 MB–245 MB) | 241 MB (241 MB–242 MB) | 241 MB (241 MB–242 MB) | 219 MB | 0.03 s (0.02 s–0.03 s) | 0.07 s (0.07 s–0.08 s) | 0.00 |
| tsrs | lsp | 0.17 s (0.15 s–0.18 s) | 231 MB (229 MB–234 MB) | 176 MB (176 MB–176 MB) | 176 MB (176 MB–176 MB) | 156 MB | 0.02 s (0.02 s–0.02 s) | 0.01 s (0.01 s–0.02 s) | 0.00 |
| tsrs --fast | watch | 0.39 s (0.38 s–0.40 s) | 237 MB (236 MB–239 MB) | 234 MB (233 MB–235 MB) | 234 MB (233 MB–235 MB) | 212 MB | 0.02 s (0.02 s–0.02 s) | 0.07 s (0.07 s–0.07 s) | 0.00 |
| tsrs --fast | lsp | 0.15 s (0.14 s–0.16 s) | 232 MB (231 MB–232 MB) | 176 MB (175 MB–176 MB) | 176 MB (175 MB–176 MB) | 155 MB | 0.02 s (0.02 s–0.02 s) | 0.01 s (0.01 s–0.01 s) | 0.00 |
| TypeScript 6 | watch | 9.6 s (9.5 s–9.7 s) | 1.3 GB (1.3 GB–1.3 GB) | 1.0 GB (1.0 GB–1.0 GB) | 763 MB (762 MB–767 MB) | 711 MB | 8.8 s (8.5 s–8.9 s) | 0.40 s (0.39 s–0.41 s) | 0.15 |
| TypeScript 6 | tsserver | 3.2 s (3.2 s–3.4 s) | 692 MB (686 MB–692 MB) | 691 MB (686 MB–692 MB) | 526 MB (525 MB–528 MB) | 479 MB | 0.16 s (0.16 s–0.17 s) | 0.12 s (0.11 s–0.12 s) | 0.09 |

## VS Code

[microsoft/vscode 1.151.1](https://github.com/microsoft/vscode/tree/1.151.1): 12,821 files, 4,719,611 lines of its own, 309,311 lines of declarations from packages. Errors reported by TypeScript 7: 0, after the breaking edit 1015.

| Tool | Case | Runs | Time | CPU time | Peak memory | Errors |
|---|---|---|---|---|---|---|
| TypeScript 7 | scratch | 5 | 18 s (17 s–19 s) | 64 s (60 s–67 s) | 7.1 GB (7.1 GB–7.5 GB) | same |
| TypeScript 7 | second | 5 | 17 s (16 s–19 s) | 64 s (60 s–72 s) | 7.4 GB (7.0 GB–7.5 GB) | same |
| TypeScript 7 | pair | 0 | did not fit in the 14 GB limit |  |  |  |
| TypeScript 7 | checkers1 | 5 | 42 s (41 s–47 s) | 59 s (58 s–63 s) | 6.7 GB (6.2 GB–6.7 GB) | same |
| TypeScript 7 | single | 5 | 44 s (42 s–48 s) | 53 s (47 s–57 s) | 6.4 GB (6.3 GB–6.7 GB) | same |
| TypeScript 7 | incremental-first | 5 | 19 s (18 s–20 s) | 68 s (61 s–73 s) | 7.9 GB (7.7 GB–8.0 GB) | same |
| TypeScript 7 | incremental-copied | 5 | 4.7 s (4.4 s–5.7 s) | 15 s (14 s–19 s) | 4.1 GB (4.0 GB–4.2 GB) | same |
| TypeScript 7 | incremental-same | 5 | 4.3 s (4.1 s–4.7 s) | 14 s (12 s–16 s) | 4.0 GB (3.9 GB–4.3 GB) | same |
| TypeScript 7 | body | 5 | 17 s (16 s–21 s) | 63 s (57 s–76 s) | 7.4 GB (7.1 GB–7.6 GB) | same |
| TypeScript 7 | incremental-body | 5 | 23 s (22 s–24 s) | 72 s (70 s–79 s) | 7.9 GB (7.8 GB–8.0 GB) | same |
| TypeScript 7 | incremental-body-again | 5 | 5.0 s (4.8 s–5.5 s) | 14 s (14 s–16 s) | 4.4 GB (4.4 GB–4.4 GB) | same |
| TypeScript 7 | type | 5 | 19 s (16 s–21 s) | 70 s (57 s–76 s) | 7.4 GB (7.2 GB–7.5 GB) | same |
| TypeScript 7 | incremental-type | 5 | 22 s (20 s–26 s) | 72 s (65 s–89 s) | 8.0 GB (8.0 GB–8.2 GB) | same |
| TypeScript 7 | breaking | 5 | 17 s (17 s–22 s) | 65 s (61 s–82 s) | 7.5 GB (7.1 GB–7.6 GB) | same |
| TypeScript 7 | incremental-breaking | 5 | 21 s (19 s–25 s) | 72 s (64 s–84 s) | 8.0 GB (7.9 GB–8.3 GB) | same |
| tsrs | scratch | 5 | 6.4 s (5.9 s–8.0 s) | 22 s (21 s–28 s) | 2.6 GB (2.5 GB–2.6 GB) | same |
| tsrs | second | 5 | 6.3 s (5.6 s–8.9 s) | 23 s (21 s–31 s) | 2.5 GB (2.5 GB–2.6 GB) | same |
| tsrs | pair | 5 | 14 s (12 s–19 s) | 54 s (47 s–73 s) | 5.1 GB (5.0 GB–5.1 GB) | same |
| tsrs | checkers1 | 5 | 20 s (18 s–23 s) | 23 s (21 s–25 s) | 2.3 GB (2.3 GB–2.3 GB) | same |
| tsrs | single | 5 | 23 s (21 s–24 s) | 23 s (21 s–24 s) | 2.3 GB (2.3 GB–2.3 GB) | same |
| tsrs | incremental-first | 5 | 6.3 s (6.0 s–7.5 s) | 23 s (22 s–26 s) | 2.6 GB (2.6 GB–2.6 GB) | same |
| tsrs | incremental-copied | 5 | 1.0 s (1.0 s–1.1 s) | 3.6 s (3.6 s–3.9 s) | 1.8 GB (1.8 GB–1.8 GB) | same |
| tsrs | incremental-same | 5 | 1.1 s (1.0 s–1.2 s) | 3.8 s (3.7 s–4.0 s) | 1.8 GB (1.8 GB–1.8 GB) | same |
| tsrs | body | 5 | 6.9 s (5.7 s–8.1 s) | 23 s (21 s–31 s) | 2.6 GB (2.5 GB–2.6 GB) | same |
| tsrs | incremental-body | 5 | 7.7 s (6.8 s–10 s) | 25 s (24 s–33 s) | 2.7 GB (2.7 GB–2.7 GB) | same |
| tsrs | incremental-body-again | 5 | 1.2 s (1.2 s–1.5 s) | 3.9 s (3.8 s–4.9 s) | 1.9 GB (1.9 GB–1.9 GB) | same |
| tsrs | type | 5 | 6.3 s (5.8 s–8.6 s) | 24 s (21 s–28 s) | 2.5 GB (2.5 GB–2.6 GB) | same |
| tsrs | incremental-type | 5 | 7.0 s (6.8 s–8.2 s) | 24 s (23 s–28 s) | 2.7 GB (2.7 GB–2.7 GB) | same |
| tsrs | breaking | 5 | 6.2 s (5.6 s–7.8 s) | 23 s (21 s–27 s) | 2.6 GB (2.6 GB–2.6 GB) | same |
| tsrs | incremental-breaking | 5 | 6.8 s (6.6 s–8.8 s) | 24 s (22 s–31 s) | 2.7 GB (2.7 GB–2.7 GB) | same |
| tsrs --fast | scratch | 5 | 5.4 s (5.3 s–6.2 s) | 21 s (21 s–24 s) | 2.5 GB (2.4 GB–2.5 GB) | same |
| tsrs --fast | second | 5 | 5.4 s (5.1 s–6.0 s) | 21 s (20 s–23 s) | 2.5 GB (2.4 GB–2.5 GB) | same |
| tsrs --fast | pair | 5 | 12 s (11 s–13 s) | 48 s (44 s–49 s) | 4.9 GB (4.9 GB–4.9 GB) | same |
| tsrs --fast | checkers1 | 5 | 19 s (17 s–20 s) | 22 s (20 s–22 s) | 2.3 GB (2.3 GB–2.3 GB) | same |
| tsrs --fast | single | 5 | 22 s (20 s–23 s) | 22 s (20 s–23 s) | 2.3 GB (2.3 GB–2.3 GB) | same |
| tsrs --fast | incremental-first | 5 | 6.8 s (6.6 s–7.9 s) | 22 s (22 s–25 s) | 3.2 GB (3.2 GB–3.2 GB) | same |
| tsrs --fast | incremental-copied | 5 | 1.1 s (1.0 s–1.2 s) | 3.6 s (3.5 s–4.0 s) | 1.8 GB (1.8 GB–1.8 GB) | same |
| tsrs --fast | incremental-same | 5 | 1.1 s (1.1 s–1.3 s) | 3.7 s (3.5 s–4.1 s) | 1.8 GB (1.8 GB–1.8 GB) | same |
| tsrs --fast | body | 5 | 5.5 s (5.3 s–6.0 s) | 22 s (21 s–24 s) | 2.5 GB (2.4 GB–2.5 GB) | same |
| tsrs --fast | incremental-body | 5 | 8.5 s (7.3 s–8.9 s) | 27 s (23 s–27 s) | 3.2 GB (3.2 GB–3.3 GB) | same |
| tsrs --fast | incremental-body-again | 5 | 4.6 s (4.0 s–5.3 s) | 14 s (12 s–15 s) | 2.5 GB (2.5 GB–2.5 GB) | same |
| tsrs --fast | type | 5 | 6.0 s (5.1 s–6.8 s) | 23 s (20 s–27 s) | 2.5 GB (2.5 GB–2.5 GB) | same |
| tsrs --fast | incremental-type | 5 | 8.7 s (7.1 s–10 s) | 25 s (22 s–32 s) | 3.2 GB (3.2 GB–3.2 GB) | same |
| tsrs --fast | breaking | 5 | 6.1 s (5.4 s–7.7 s) | 24 s (21 s–30 s) | 2.5 GB (2.5 GB–2.5 GB) | same |
| tsrs --fast | incremental-breaking | 5 | 8.4 s (7.0 s–11 s) | 28 s (22 s–33 s) | 3.2 GB (3.2 GB–3.2 GB) | same |
| bun check | scratch | 5 | 8.8 s (7.9 s–9.3 s) | 34 s (31 s–36 s) | 1.6 GB (1.5 GB–1.6 GB) | same |
| bun check | second | 5 | 8.3 s (8.0 s–9.5 s) | 32 s (31 s–37 s) | 1.6 GB (1.6 GB–1.6 GB) | same |
| bun check | pair | 5 | 17 s (15 s–20 s) | 65 s (59 s–78 s) | 3.1 GB (3.0 GB–3.1 GB) | same |
| bun check | single | 5 | 27 s (26 s–36 s) | 28 s (26 s–36 s) | 1.5 GB (1.5 GB–1.5 GB) | same |
| bun check | incremental-first | 5 | 8.8 s (7.8 s–10 s) | 34 s (31 s–41 s) | 1.6 GB (1.6 GB–1.6 GB) | same |
| bun check | incremental-copied | 5 | 0.97 s (0.95 s–1.2 s) | 3.4 s (3.3 s–4.3 s) | 1.3 GB (1.3 GB–1.3 GB) | same |
| bun check | incremental-same | 5 | 0.05 s (0.05 s–0.08 s) | 0.10 s (0.09 s–0.13 s) | 39 MB (39 MB–39 MB) | same |
| bun check | body | 5 | 7.8 s (7.6 s–10 s) | 31 s (30 s–40 s) | 1.6 GB (1.5 GB–1.6 GB) | same |
| bun check | incremental-body | 5 | 0.14 s (0.13 s–0.15 s) | 0.35 s (0.33 s–0.36 s) | 155 MB (150 MB–155 MB) | same |
| bun check | incremental-body-again | 5 | 0.13 s (0.13 s–0.15 s) | 0.34 s (0.33 s–0.36 s) | 155 MB (152 MB–155 MB) | same |
| bun check | type | 5 | 7.9 s (7.5 s–9.0 s) | 31 s (29 s–35 s) | 1.6 GB (1.5 GB–1.6 GB) | same |
| bun check | incremental-type | 5 | 4.6 s (4.3 s–4.6 s) | 18 s (17 s–18 s) | 1.2 GB (1.2 GB–1.2 GB) | same |
| bun check | breaking | 5 | 8.0 s (7.8 s–11 s) | 31 s (31 s–42 s) | 1.6 GB (1.6 GB–1.6 GB) | same |
| bun check | incremental-breaking | 5 | 9.2 s (8.9 s–11 s) | 35 s (34 s–42 s) | 1.5 GB (1.5 GB–1.5 GB) | same |
| TypeScript 6 | scratch | 0 | did not fit in a 12 GB heap |  |  |  |

| Tool | Stays in memory | Ready after | Peak memory | Kept after 5 s | Kept after 20 s | of it private | First edit | Next edit | Cores when idle |
|---|---|---|---|---|---|---|---|---|---|
| TypeScript 7 | watch | 17 s (16 s–21 s) | 10 GB (8.4 GB–11 GB) | 7.4 GB (7.3 GB–7.6 GB) | 7.4 GB (7.3 GB–7.6 GB) | 7.4 GB | 17 s (17 s–19 s) | 0.81 s (0.80 s–0.84 s) | 0.00 |
| TypeScript 7 | lsp | 3.2 s (3.1 s–3.5 s) | 3.5 GB (3.5 GB–3.6 GB) | 3.4 GB (3.4 GB–3.5 GB) | 3.4 GB (3.4 GB–3.5 GB) | 3.4 GB | 0.07 s (0.07 s–0.08 s) | 0.09 s (0.07 s–0.10 s) | 0.00 |
| tsrs | watch | 6.1 s (6.0 s–6.8 s) | 3.4 GB (3.4 GB–3.4 GB) | 3.4 GB (3.3 GB–3.4 GB) | 3.4 GB (3.3 GB–3.4 GB) | 3.3 GB | 0.08 s (0.08 s–0.09 s) | 0.14 s (0.13 s–0.16 s) | 0.00 |
| tsrs | lsp | 1.0 s (1.0 s–1.1 s) | 2.2 GB (2.2 GB–2.2 GB) | 2.1 GB (2.1 GB–2.1 GB) | 2.1 GB (2.1 GB–2.1 GB) | 2.1 GB | 0.04 s (0.04 s–0.05 s) | 0.04 s (0.03 s–0.04 s) | 0.00 |
| tsrs --fast | watch | 6.7 s (6.4 s–7.2 s) | 4.0 GB (4.0 GB–4.0 GB) | 3.2 GB (3.2 GB–3.3 GB) | 3.2 GB (3.2 GB–3.3 GB) | 3.2 GB | 3.1 s (2.9 s–3.6 s) | 3.1 s (3.0 s–4.1 s) | 0.00 |
| tsrs --fast | lsp | 1.0 s (0.99 s–1.2 s) | 2.2 GB (2.2 GB–2.2 GB) | 2.1 GB (2.1 GB–2.1 GB) | 2.1 GB (2.1 GB–2.1 GB) | 2.1 GB | 0.04 s (0.04 s–0.05 s) | 0.04 s (0.03 s–0.04 s) | 0.00 |
| TypeScript 6 | tsserver | 28 s (27 s–29 s) | 7.4 GB (7.4 GB–7.4 GB) | 7.4 GB (7.4 GB–7.4 GB) | 7.3 GB (7.3 GB–7.3 GB) | 7.2 GB | 0.42 s (0.40 s–0.51 s) | 0.30 s (0.29 s–0.33 s) | 0.69 |
