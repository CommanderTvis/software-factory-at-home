# Quality of the generated code

One set of programs, built by the published NativeAOT and by the compiler under test, and the ratio of their run time. The code is good enough when the geometric mean is within 1.2x of stock and no single benchmark is beyond 2x.

```
mise run direct:bench                                   # artifacts/direct/bin against stock
mise run direct:bench -- --quick --filter dict          # part of it, quickly
mise run direct:bench -- profile dict_int_get           # perf on both sides: hot functions, hot instructions
mise run direct:bench -- disasm Collections.DictGet     # machine code of a method on both sides
mise run direct:bench -- disasm Http1Connection.ParseRequest --program api
mise run direct:bench -- --same                         # stock against itself: how exact the measurement is
mise run direct:bench -- --plain                        # stock without -O: how slow unoptimised code is
mise run direct:bench -- --save --label round-3         # into direct/results/bench.tsv
mise run direct:bench -- table                          # the saved data as Markdown
```

`--ilc folder` names another compiler, `--set NAME=value` and `--arg option` pass it variables and options. By default it gets `SFAH_DIRECT_JIT=1`.

## What runs

- `micro`: about a hundred small benchmarks in one program: collections, strings, LINQ, JSON, async, allocation, numerics, vectors, calls. Every call returns a checksum, and it has to be the same in every call and on both sides.
- `ilc/subjects/api` and `json` (JSON POST) under load from `load`, a client that is always built by the stock compiler. Every response is compared with the first.
- `files`: a gzip log of JSON lines, read, counted and written.
- The start of a console program and of the web program up to its first answer, sizes without symbols, and peak memory.

A program that does not build, crashes or answers differently is listed, and the exit code is 1.

## How it is built

`dotnet publish` runs once per program and gives the IL, the ILC response file and the link command. Each compiler then gets the same response file and the same link command. The stock build made this way must equal the published program byte for byte. If the compiler writes a finished executable instead of an object file, linking is skipped.

## How it is measured

- Each benchmark runs in a new process per round, the two sides in turn, on one core.
- The measure is processor time in cycles, not seconds. The clock of a shared machine moves by tens of percent, so every sample is divided by the length of a cycle, taken next to it on the same core from a chain of multiplications whose machine code is fixed.
- A process gives the lower tenth of its samples, because interference only adds time. The ratio is the median of the ratios of the rounds, so slow minutes of the machine cancel out. `noise` means that the 95 % interval of that median (sign test) contains 1.
- The youngest generation is 4 MB in `micro`. By default its size follows the L3 cache, and on a server the collector would hardly run.
- The geometric mean covers the rows in cycles, without start-up. Requests per second and latency depend on the client's cores too and are less exact.
- A measurement does not start on a busy machine and is not saved if other work took more than about half a core during it. The passport has the load average at the start and the end.

`--quick` has only five rounds. Its geometric mean is usable, a single row is not: it finds large losses, and a fix has to be confirmed by a full run, for example with `--filter`.

A full run can be saved in pieces, for example when the machine is shared: `--save --filter collections`, then `strings`, `linq`, `json`, `async`, `gc`, `numerics`, `vectors`, `calls`, `api`, `files`, `start`, `size`. Each piece replaces only the rows it measured. A filter matches a part of a benchmark or group name, so `json` also takes the JSON server.

`perf` has no hardware counters in a virtual machine, so `profile` samples with a timer. The percentage often stands one instruction below the one that took the time.
