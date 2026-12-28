# Performance guarantees

A guarantee is one line in `guarantees.toml`, checked by `mise run perf` on the baseline computer. The baseline computer is the Claude cloud VM: 4 CPUs of one Intel model, 16 GB, Linux 6.18, ext4, no swap, no network during a run. Its rules are in `baseline.toml`. `docs/guarantees.md` is generated from the data and says what holds.

## Commands

| command | what it does |
|---|---|
| `mise run perf` | every guarantee, in rounds, up to four hours; repeat the same command to continue |
| `mise run perf -- --only check-body@small` | some guarantees; a name or `scenario@size` |
| `mise run perf -- --quick` | three rounds each; checks that everything works, promises nothing |
| `mise run perf -- --pilot --rounds 10` | pilot data for choosing bounds; the verdict does not read it |
| `mise run perf:calibrate -- --sets 10 --write` | reference calibration of a new baseline computer |
| `mise run perf:selftest` | the statistics and the planted slowdowns must be found |
| `mise run perf:merge -- <folder>` | take another VM's data, checked by passports |
| `mise run perf:report` | write `docs/guarantees.md`; `-- --check` compares it with the data |

## How a measurement works

Each run starts from a state the harness prepares and checks: a warm daemon must carry the measurement's label in its environment, a cold start needs an empty home folder. Before a measured run the machine must be quiet: no other busy process, no swap, stolen time under the limit. Calibration (five fixed workloads, three repetitions each, median) runs before the first round, before every round and after the last. A calibration outside its tolerance is retried after 30 s, up to five times; every attempt is recorded, and a round never runs without a passing calibration. The time is taken from the start of the command to its end. The answer is checked: exit code, message and project count. A wrong answer is a miss.

Within a round every guarantee runs once, in random order with a printed seed. Every attempt is written to `runs.tsv`, with its reason if it is invalid.

## Statistics

A promise is `share` of runs within `bound` with 95 % confidence. The check is an exact binomial bound: the share of runs within the bound is at least `share` when the lower bound of the observed share is at least `share`. With no misses that needs `ceil(ln 0.05 / ln share)` runs: 59 for 95 %, 29 for 90 %, 10 for 74 %. A plan stops early only when it can no longer pass. Nothing is assumed about how times are spread.

Regression between two versions compares pairs of runs from the same round, with the one-sided 95 % bound of the mean log ratio. The smallest slowdown the runs can see with 80 % power is printed with each result.

## Adding a pipeline

1. Write a scenario in `lib/Scenarios.cs`: how the state is prepared and verified, the command, and how its answer is checked. Use `lib/Generated.cs` for a fixture if the pipeline needs a project.
2. Add one `[[guarantee]]` per state and size to `guarantees.toml`, with `status = "target"` until the bound is set from a pilot.
3. Run the pilot, set bounds, then run the confirmation. The verdict reads only the confirmation data.

The bound rule, fixed in advance: 1.5 times the slowest pilot run, rounded up to a step: 0.01 s below 0.1 s, 0.05 s below 1 s, 0.5 s below 10 s, 5 s below 100 s, 10 s above. Memory and bytes: 1.5 times the largest pilot value, rounded up to 50 MB or 1 MB. The margin covers the spread of the baseline computer itself (calibration: all-core speed moves by about 20 % between sets) and the rare slow run the pilot did not show. A larger margin needs a reason in the note.

No other change is needed, and the release gate picks the new guarantee up.

## Promotion

A guarantee becomes `guaranteed` when the confirmation run passes on at least three baseline computers, separately, with data from the code of the release. Fresh confirmation rounds are required after a bound changes: pilot data never decides a verdict.

## Other computers

A guarantee holds when three baseline computers pass it separately. Each of them, with the same commit:

1. `mise install` and `mise run build`, so that the product is the same code.
2. `mise run perf:calibrate -- --sets 10 --write`: its own calibration, checked against the references in `baseline.toml`. A computer outside the baseline rules is refused by `perf` and does not count.
3. `mise run perf -- --time 3.9`: the whole file, about 1.5 hours on the reference VM. It can be stopped and repeated; the data goes on where it stopped.
4. Returns `perf/results/<id>/` and `perf/calibration/<id>.tsv` with their passports, as a folder with `results/` and `calibration/`.

On the reference VM: `mise run perf:merge -- <folder>`, then `mise run perf:report`. Merge refuses data whose passport does not match its files and a computer without a calibration file. Data of a computer that is not a baseline one can be shown with `--other`, but never counts as a guarantee.
