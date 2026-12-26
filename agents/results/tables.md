## Builds of 20 sessions without the skill

| Class | Builds | Share | Sessions with one | Per session, median (range) | CPU s | Share of CPU | Waiting, min | Waiting, % of session time |
|---|---|---|---|---|---|---|---|---|
| only checking | 4 | 6 % | 3 | 0 (0–2) | 405 | 8 % | 3.5 | 3.2 % |
| repeated | 0 | 0 % | 0 | 0 (0–0) | 0 | 0 % | 0.0 | 0.0 % |
| doubtful | 3 | 5 % | 3 | 0 (0–1) | 652 | 14 % | 5.7 | 5.3 % |
| needed | 58 | 89 % | 19 | 2 (0–11) | 3766 | 78 % | 34.4 | 31.9 % |
| all | 65 | | 19 | 2 (0–11) | 4823 | | 43.6 | 40.5 % |

Why a build is doubtful:

- before the first edit: 2, 475 CPU s
- output folder looked at: 1, 177 CPU s

Needed builds by verb: build 36, test 14, publish 4, run 3, pack 1.
Needed although no source had changed: 0. Test or run calls that ended in compiler or analyzer errors: 1.
Overlapping calls share the CPU: 10 builds.
Options for a cheaper check: one framework 8, --no-restore 2.

Session time 1.8 h, model 20 %, waiting for builds 40 % of it and 51 % without the model. Builds took 6.7 CPU hours per 100 tasks.

## Per session

| Session | Repository | Minutes | Model, min | Waiting for builds, min | only checking | repeated | doubtful | needed | CPU s of builds |
|---|---|---|---|---|---|---|---|---|---|
| cs01 | quartznet | 13.0 | 3.2 | 4.1 | 0 | 0 | 1 | 4 | 430 |
| cs02 | jellyfin | 1.8 | 0.3 | 1.5 | 0 | 0 | 0 | 1 | 173 |
| cs03 | spectre.console | 1.5 | 0.4 | 0.9 | 0 | 0 | 0 | 2 | 106 |
| cs04 | quartznet | 8.5 | 2.1 | 2.3 | 0 | 0 | 1 | 4 | 232 |
| cs05 | jellyfin | 6.4 | 1.2 | 2.8 | 0 | 0 | 0 | 2 | 317 |
| cs06 | spectre.console | 1.2 | 0.3 | 0.8 | 0 | 0 | 0 | 1 | 97 |
| cs07 | quartznet | 10.3 | 1.1 | 3.9 | 0 | 0 | 0 | 2 | 455 |
| cs08 | jellyfin | 0.2 | 0.2 | 0.0 | 0 | 0 | 0 | 0 | 0 |
| cs09 | spectre.console | 4.1 | 1.7 | 2.0 | 0 | 0 | 0 | 11 | 220 |
| cs10 | quartznet | 9.6 | 2.9 | 3.7 | 1 | 0 | 1 | 3 | 409 |
| cs11 | jellyfin | 5.1 | 1.5 | 2.1 | 1 | 0 | 0 | 3 | 230 |
| cs12 | spectre.console | 12.1 | 0.6 | 1.1 | 0 | 0 | 0 | 2 | 119 |
| cs13 | quartznet | 5.4 | 1.1 | 3.0 | 0 | 0 | 0 | 4 | 320 |
| cs14 | jellyfin | 4.1 | 1.0 | 2.2 | 2 | 0 | 0 | 5 | 257 |
| cs15 | spectre.console | 2.3 | 0.6 | 1.2 | 0 | 0 | 0 | 3 | 132 |
| cs16 | quartznet | 4.5 | 1.0 | 2.8 | 0 | 0 | 0 | 2 | 284 |
| cs17 | jellyfin | 2.1 | 0.6 | 1.2 | 0 | 0 | 0 | 1 | 134 |
| cs18 | spectre.console | 3.0 | 0.7 | 1.4 | 0 | 0 | 0 | 2 | 165 |
| cs19 | quartznet | 8.3 | 0.6 | 3.2 | 0 | 0 | 0 | 2 | 370 |
| cs20 | jellyfin | 4.2 | 0.8 | 3.3 | 0 | 0 | 0 | 4 | 373 |
| cs01-skill | quartznet | 9.8 | 3.0 | 3.2 | 0 | 0 | 0 | 5 | 363 |
| cs02-skill | jellyfin | 2.4 | 0.3 | 1.4 | 0 | 0 | 0 | 1 | 163 |
| cs03-skill | spectre.console | 1.7 | 0.4 | 0.7 | 0 | 0 | 0 | 1 | 78 |
| cs04-skill | quartznet | 5.8 | 1.9 | 2.1 | 0 | 0 | 0 | 1 | 245 |
| cs05-skill | jellyfin | 6.3 | 0.7 | 3.1 | 0 | 0 | 0 | 1 | 364 |
| cs06-skill | spectre.console | 1.9 | 0.5 | 0.6 | 0 | 0 | 0 | 1 | 70 |
| cs07-skill | quartznet | 11.0 | 1.3 | 3.5 | 0 | 0 | 0 | 2 | 402 |
| cs08-skill | jellyfin | 1.0 | 0.3 | 0.0 | 0 | 0 | 0 | 0 | 0 |
| cs09-skill | spectre.console | 4.3 | 1.2 | 2.6 | 0 | 0 | 0 | 6 | 255 |
| cs10-skill | quartznet | 9.7 | 2.5 | 3.1 | 0 | 0 | 0 | 5 | 353 |

## Every build that only checked or repeated

- cs10 [26] only checking, exit 1, 45 s, 87 CPU s: `dotnet build src/Quartz.Tests.Unit/Quartz.Tests.Unit.csproj`
  - said:  // 
  - next: read the errors and edited
- cs11 [11] only checking, exit 0, 101 s, 195 CPU s: `dotnet build Jellyfin.Server`
  - said:  // 
  - next: went on editing
- cs14 [6] only checking, exit 1, 43 s, 83 CPU s: `dotnet build src/Jellyfin.LiveTv`
  - said:  // Add helper and tests, then build Live TV to probe the star rating type
  - next: read the errors and edited
- cs14 [8] only checking, exit 1, 20 s, 40 CPU s: `dotnet build src/Jellyfin.LiveTv`
  - said:  // Move the helper and rebuild Live TV with its dependencies
  - next: read the errors and edited

## Would a check have given the same answer

| Class of the build | Builds | Same answer | Same next step | Not enough |
|---|---|---|---|---|
| only checking | 4 | 3 | 0 | 1 |
| repeated | 0 | 0 | 0 | 0 |
| doubtful | 3 | 3 | 0 | 0 |
| needed | 32 | 32 | 0 | 0 |

- cs14 [6] only checking: not enough analyzer or style rules (SA1612)
  - build, exit 1: CS1572@MediaBrowser.Controller/Entities/BaseItem.cs:1407, CS1573@MediaBrowser.Controller/Entities/BaseItem.cs:1410, SA1612@MediaBrowser.Controller/Entities/BaseItem.cs:1407
  - check, exit 1: CS0266@src/Jellyfin.LiveTv/Listings/XmlTvListingsProvider.cs:260, CS1572@MediaBrowser.Controller/Entities/BaseItem.cs:1407, CS1573@MediaBrowser.Controller/Entities/BaseItem.cs:1410

9 states are left out of the next table: their project had never been restored, so `--no-restore` could not run.

| Way | First check in the first worktree | Later checks | First check in the second worktree |
|---|---|---|---|
| build | 92.7 s, 180.0 CPU s (5) | 11.2 s, 22.2 CPU s (9) | 34.8 s, 66.5 CPU s (5) |
| stock | 33.8 s, 62.8 CPU s (5) | 6.6 s, 12.8 CPU s (9) | 20.7 s, 39.0 CPU s (5) |
| stock-compile | 32.8 s, 61.7 CPU s (5) | 7.1 s, 13.3 CPU s (9) | 19.9 s, 37.7 CPU s (5) |
| sfah | 31.3 s, 52.7 CPU s (5) | 1.6 s, 2.9 CPU s (9) | 3.8 s, 7.2 CPU s (5) |

## The first 10 tasks without and with the skill

### Without

| Class | Builds | Share | Sessions with one | Per session, median (range) | CPU s | Share of CPU | Waiting, min | Waiting, % of session time |
|---|---|---|---|---|---|---|---|---|
| only checking | 1 | 3 % | 1 | 0 (0–1) | 87 | 4 % | 0.8 | 1.3 % |
| repeated | 0 | 0 % | 0 | 0 (0–0) | 0 | 0 % | 0.0 | 0.0 % |
| doubtful | 3 | 9 % | 3 | 0 (0–1) | 652 | 27 % | 5.7 | 10.1 % |
| needed | 30 | 88 % | 9 | 2 (0–11) | 1699 | 70 % | 15.6 | 27.5 % |
| all | 34 | | 9 | 2 (0–11) | 2438 | | 22.1 | 39.0 % |

### With

| Class | Builds | Share | Sessions with one | Per session, median (range) | CPU s | Share of CPU | Waiting, min | Waiting, % of session time |
|---|---|---|---|---|---|---|---|---|
| only checking | 0 | 0 % | 0 | 0 (0–0) | 0 | 0 % | 0.0 | 0.0 % |
| repeated | 0 | 0 % | 0 | 0 (0–0) | 0 | 0 % | 0.0 | 0.0 % |
| doubtful | 0 | 0 % | 0 | 0 (0–0) | 0 | 0 % | 0.0 | 0.0 % |
| needed | 23 | 100 % | 9 | 1 (0–6) | 2292 | 100 % | 20.3 | 37.6 % |
| all | 23 | | 9 | 1 (0–6) | 2292 | | 20.3 | 37.6 % |

without: `sfah check` 0 calls, 0 CPU s; session time 57 min; all calls 3365 CPU s

with: `sfah check` 13 calls, 718 CPU s; session time 54 min; all calls 3759 CPU s

## Second pass

21 of 22 builds got the same class.

- cs04 [23]: first doubtful (output folder looked at: cd .; nproc; free -g | sed -n 2p; ls -d artifacts/bin/Quartz.Tests.Unit; git status --short; sed -n 1,90p src/Quartz.Tes…), second only checking (after edit; output of this project unused before next edit)

## Solved

- cs01: failed 10/2 builds=yes failed AMistakeInTheEndpointsPathIsARefusalToStart("/quartz-api","overlaps the HTTP API's /quartz-api") (54ms) failed TheSdksMessageDumpsAreHeldAtInformation (2…
- cs01-skill: failed 10/2 builds=yes failed AMistakeInTheEndpointsPathIsARefusalToStart("/quartz-api","overlaps the HTTP API's /quartz-api") (64ms) failed TheSdksMessageDumpsAreHeldAtInformation (2…
- cs02: no tests in the commit / builds=yes 
- cs02-skill: no tests in the commit / builds=yes 
- cs03: failed 26/1 builds=yes Failed Spectre.Console.Tests.Unit.ProgressTests.Setting_Max_Value_To_Negative_Value_Should_Throw [102 ms]
- cs03-skill: passed 27/0 builds=yes 
- cs04: passed 69/0 builds=yes 
- cs04-skill: passed 69/0 builds=yes 
- cs05: no tests in the commit / builds=yes 
- cs05-skill: no tests in the commit / builds=yes 
- cs06: passed 112/0 builds=yes 
- cs06-skill: passed 112/0 builds=yes 
- cs07: passed 12/0 builds=yes 
- cs07-skill: passed 12/0 builds=yes 
- cs08: no tests in the commit / builds=yes 
- cs08-skill: no tests in the commit / builds=yes 
- cs09: passed 114/0 builds=yes 
- cs09-skill: passed 114/0 builds=yes 
- cs10: failed 129/4 builds=yes Failed ANodeAcquiringOneTriggerAtATimeReadsPastTheRowsItSkips [175 ms] Failed ARoundThatEndsAtTheBatchWindowDoesNotReadPast [22 ms]
- cs10-skill: failed 126/7 builds=yes Failed ANodeAcquiringOneTriggerAtATimeReadsPastTheRowsItSkips [86 ms] Failed ARoundThatEndsAtTheBatchWindowDoesNotReadPast [27 ms]
- cs11: failed 2/7 builds=yes Failed Jellyfin.Server.Integration.Tests.StartOverTests.DeletedDatabase_WizardStillCompleted_RefusesToStart [1 s]
- cs12: passed 10/0 builds=yes 
- cs13: passed 48/0 builds=yes 
- cs14: passed 76/0 builds=yes 
- cs15: passed 48/0 builds=yes 
- cs16: does not compile 0/0 builds=yes error CS0117: 'TimelineService' does not contain a definition for 'ActionsMenuOpensUp'
- cs17: passed 1/0 builds=yes 
- cs18: failed 92/5 builds=yes Failed Spectre.Console.Tests.Unit.SegmentTests+TheSplitOverflowMethod.Should_Fold_A_Standalone_Wide_Cluster_Into_An_Ellipsis [45 ms] Failed Spectre.Console.Test…
- cs19: passed 18/0 builds=yes 
- cs20: passed 24/0 builds=yes 
- reference-cs01: passed 12/0 builds=yes 
- reference-cs02: no tests in the commit / builds=yes 
- reference-cs03: passed 27/0 builds=yes 
- reference-cs04: passed 69/0 builds=yes 
- reference-cs05: no tests in the commit / builds=yes 
- reference-cs06: passed 112/0 builds=yes 
- reference-cs07: passed 12/0 builds=yes 
- reference-cs08: no tests in the commit / builds=yes 
- reference-cs09: passed 114/0 builds=yes 
- reference-cs10: passed 133/0 builds=yes 
- reference-cs11: passed 9/0 builds=yes 
- reference-cs12: passed 10/0 builds=yes 
- reference-cs13: passed 48/0 builds=yes 
- reference-cs14: passed 76/0 builds=yes 
- reference-cs15: passed 48/0 builds=yes 
- reference-cs16: passed 47/0 builds=yes 
- reference-cs17: passed 1/0 builds=yes 
- reference-cs18: passed 97/0 builds=yes 
- reference-cs19: passed 18/0 builds=yes 
- reference-cs20: passed 24/0 builds=yes 

## TypeScript

| Session | Repository | Type check only | Full build | Tests | Tests with a type check inside |
|---|---|---|---|---|---|
| ts01 | hono | 2 | 0 | 8 | 0 |
| ts02 | trpc | 4 | 0 | 6 | 0 |
| ts03 | hono | 2 | 0 | 6 | 0 |
| ts04 | trpc | 2 | 0 | 6 | 0 |
| ts05 | hono | 2 | 0 | 8 | 0 |
| ts06 | trpc | 3 | 0 | 3 | 0 |
| ts07 | hono | 1 | 0 | 14 | 0 |
| ts08 | trpc | 1 | 0 | 5 | 0 |
