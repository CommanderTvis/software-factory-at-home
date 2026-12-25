# How sfah checks types

Described from the code. The contract is `BLUEPRINT.md`.
## Who is who

On every call the `sfah` CLI sends one request to the daemon and starts it if necessary. There is one daemon per user and sfah build. It starts a worker for each SDK version, watches the common memory budget and knows nothing about C#. A worker is a .NET process with the Roslyn of the SDK that `dotnet` selected in this folder. All worktrees with that SDK end up in one worker.

The worker gets the `csc` arguments from MSBuild (a design-time build) and stores them as the plan of the solution. When project files or the set of files in a worktree change, the plan is updated only for the affected projects; the next section covers this. Assembly attributes are stored in the plan without the commit hash and without foreign paths, and the check does not touch the file in `obj`. Assemblies that an MSBuild target put into `obj` and added to the references are stored in the shared cache: a new worktree does not have them yet. Projects are checked in dependency order: instead of a built DLL, a dependent project gets a reference assembly computed on the spot. That is why `sfah check` needs no build.

## How the plan is updated

While MSBuild plans a project, the `CollectInputs` task records next to the arguments how it selects files: `Compile` items and other globs with properties already expanded, imported files, paths from `Exists` conditions, globs inside targets. From this record the worker repeats the selection of sources itself and compares it with the arguments MSBuild reported. The model is trusted only if everything matched.

After files change, the worker takes the most similar plan of the same solution from the cache and decides for every project:

- A `.cs` file was added, deleted or moved, and the model is certain whose source it becomes. The arguments change without MSBuild.
- The change does not concern the project. It stays as it was.
- In all other cases MSBuild plans the project: the solution gets a temporary `.slnf` filter with only such projects. Projects that depend on them are planned afterwards only if what they see has changed: outputs, references or the description for NuGet.

There is no certainty if a name differs from a glob only in case, a source is added twice, `Compile` is defined by transforming another list, the file is named in the project file, there is an `.editorconfig` next to it that has not been taken into account yet, or the project creates code in MSBuild targets. A `Directory.Build.*` or `Directory.Packages.props` file affects the projects that import it, and a new one affects all projects below its folder. A change of the solution, `global.json`, `nuget.config` or `.rsp` requires planning everything, as does an edit that affects more than two thirds of the projects.

MSBuild does not promise an order of files within a glob, and every worktree has its own. In the plan they are sorted alphabetically, so an updated plan equals a new one. A plan with MSBuild errors must not be updated, and the result of a partial run with an error is not saved. Neither is a plan if files changed while MSBuild was running.

Folders whose name starts with a dot are not in the file list, nor is `node_modules` in projects with a web SDK: by default MSBuild does not compile them. If a project does take sources from there, a new file in such a folder goes unnoticed until `sfah check --no-cache`.

`sfah check -v` says where the plan came from and which projects MSBuild was asked about. With `SFAH_VERIFY_INCREMENTAL=1` every updated plan is compared with a full one that MSBuild makes anew. `scripts/test-plans.sh` uses this to check random file operations on a pinned open solution.

## What is shared

| What | Where | Key |
|---|---|---|
| MSBuild plans | disk | project files, the list of files relative to the root and the content of code generation inputs. Projects inside a plan are stored by content, so similar plans take almost no space |
| project results and reference assemblies | disk | all inputs of the compilation and the compiler version |
| framework and package metadata | worker memory | content of the DLL |
| syntax trees | worker memory | content of the file and parse options |
| roots: projects checked in full | worker memory | the project, and among its roots the one with the fewest differences |

In keys the worktree root is replaced with a mark, so identical files in two worktrees give one key. An untouched project in a new worktree is taken from disk without compiling. Only green results go to disk.

## Root and differences

A root is a project after a full check: the Roslyn compilation, the diagnostics before filtering, and a list of what the method bodies of each file looked up (recorded by a Roslyn patch). A worktree is described as the root plus differences, always relative to the root and not to another worktree. How the overlay works and what it cannot share is described in `docs/reuse.md`.

When a project has no ready result, the worker compares the hashes of its files, its references and options with the roots of this project and takes the closest one. Configuration, preprocessor symbols, `NoWarn` and dependency versions do not prevent a match. The assembly name, signing key, base library, language version, nullable and overflow checking must be equal, otherwise almost nothing would be shared. The check runs in the paths of the root: arguments and analyzer configuration are translated into them, sources are read from the worktree, and the answer is translated back. After the answer nothing of the worktree stays in memory except trees in the shared cache, so the next edit is again computed from the root.

The first worktree creates the root while the others wait. A new root appears when the previous one is too far away (more than half of the files) or when repeated work caused by accumulated differences has cost more than a full check. Each worktree is served by one root. A root disappears when no folder uses it any more. It can outlive the folder in which it was checked. When memory is short, the roots with the fewest worktrees go first.

If the differences cannot be applied to the root, the project is checked in full. The user sees only the time; `sfah status` shows the reason. Common reasons: errors in the declarations of the root, changed global usings or assembly attributes, differences that affect more than half of the files.

## What an edit costs

When bodies change, the changed files and the other parts of their `partial` types are bound again. The reference assembly is the same, so dependent projects come from the cache. When members, types, constants, the set of files or a dependency version change, files that mention the changed names and derived types are bound as well. In that case a temporary compilation builds the reference assembly, and dependent projects get a new key. `NoWarn` and warning levels require no binding.

Generators run on every check, and the files they changed are part of the differences too. Generators and suppressors see trees with the parse options of their own worktree. A file with interceptors and the file whose call it intercepts are checked together. If an analyzer failed to load, the root remembers it, and every worktree gets the message with its own paths. A generator that reads the disk by itself through the path of a source sees the files of the root.

## Red result

A false error is worse than a missed one: the agent will go and repair correct code. Therefore a full check that found errors with the shared cache is repeated without it. If there are no errors without the cache, the green result is returned, the in-memory caches are dropped and the mismatch is counted in `sfah status`. A project with errors only in method bodies can become a root after confirmation. Red results are not written to disk.

An answer from a root follows the same rule. A green one is returned at once. A red one is confirmed by a full check of that project without the cache, so an edit with an error costs more than one without. If the answers differ, the full one is returned and the in-memory caches are dropped. When files changed during the check itself, a difference does not count as a mismatch.

Sometimes the compiler refuses without naming a reason (CS7038). One process serves thousands of compilations, and such an error can be the trace of a corrupted state of Roslyn or a generator rather than of the code. The daemon repeats the request once in a new worker. If the error remains, it is genuine, and workers are not replaced because of it in this worktree until the next green answer.

Projects that depend on a project with errors are not checked if it has no reference assembly: the output marks them as skipped.

## Queue, memory and cancellation

Two parties limit the work. The daemon decides whose request starts: builds get `SFAH_PARALLEL` slots (by default a third of the cores, at least two), checks get four times as many, because a check spends almost all its time waiting for its projects. While a check is running, builds give up one slot to it if there is more than one. The worker decides how many projects are compiled at once: no more than the same `SFAH_PARALLEL` for all requests together, and these slots are also divided evenly between worktrees: a check of one file does not wait for a hundred projects of a neighbour. Only the compilation itself occupies a slot in the worker. Waiting for another project or for MSBuild while holding a slot is not allowed, so the two limits do not block each other.

The daemon keeps the memory of all workers within the budget: it evicts caches, then stops an idle worker, and if that is not enough, admits requests one at a time. MSBuild and the stock `csc` are not part of the budget, and the worker runs them one at a time. `sfah status` and `sfah doctor` do not wait in the queue.

An idle worker does not hold on to memory. After 30 seconds without requests it collects garbage and returns free pages to the system; the caches stay. When the system reports memory pressure, an idle worker drops its caches after 5 seconds. Under critical pressure it exits, and requests run one at a time. Memory is counted the way the system counts it: footprint on macOS, resident pages on Linux. While there are no requests, the daemon wakes up once every 10 seconds.

If the path to `SFAH_HOME` is too long for a socket (104 bytes on macOS, 108 on Linux), the sockets live in `/tmp/sfah-<hash of the path>`, accessible only to the owner. macOS specifics and the check to run on a Mac are in `docs/macos.md`.

When a client has gone, the daemon frees its slot at once and asks the worker to abort the request. An aborted compilation enters neither the disk cache nor the roots, while projects of the same request that are already finished stay. `sfah stop` ends the workers together with their MSBuild: a check answers that the daemon has been stopped (code 2), and a build in progress continues with the stock `csc`.

After the program is updated, new requests go to the new daemon. The old one finishes what it started and exits. They share the disk cache, but each has its own memory budget during that time.

## Ordinary build

After `sfah link` MSBuild runs `sfah` instead of `csc`. The compilation happens in the same worker with the same trees, metadata and result cache, but without roots. If the daemon cannot serve the request, the stock `csc` runs.

Roslyn keeps bound method bodies until the end of a compilation if at least one analyzer is attached. The SDK always attaches suppressors, which do not need finished bodies, so patch `0004` does not keep them in that case. When building `Microsoft.CodeAnalysis.CSharp` the worker's peak fell from 1256–1289 to 882–890 MB, with the same time and the same bytes of the assembly. The patch does not affect `sfah check`: a check attaches suppressors after binding the bodies, and only if there is something to suppress.
