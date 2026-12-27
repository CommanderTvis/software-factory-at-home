# Publish cache

`dotnet restore` and `dotnet publish` take the finished result from a store on this machine when nothing they depend on has changed. The user's commands, scripts and projects stay as they are. The numbers are in [docs/publish.md](../docs/publish.md).

## Use

```sh
eval "$(sfah front)"     # a folder with a program named dotnet comes first in PATH
dotnet run --file run.cs # the usual command
```

`restore` and `publish` are looked up in the store. Every other command goes to the real `dotnet` unchanged. `SFAH_PUBLISH=off` turns the store off for one command, `sfah front --remove` removes the folder.

A publish is stored when it names its output folder with `-o` and succeeds. Each miss names its reason:

```
Software Factory at Home: running dotnet publish: the sources differ: src/App/Program.cs changed
```

## What must be equal

A stored result is used only if all of this equals the state in which it was built:

- the command with its options, and the folder it runs in
- every file of the worktree except `.git`, `bin`, `obj` and the output folder: names, content, execute permission. Files that git ignores count if they lie inside a project or a project names their folder
- files that git ignores and that the build did not make itself. What it did make, for example a C library in a folder beside the sources, is remembered as its product
- what restore left in `obj`, for `--no-restore`
- the .NET SDK folder and every package folder the projects use, with the ILCompiler package: all files by content
- linker programs, system libraries (the package database of the system, `/usr/local`), user-wide NuGet and MSBuild files, and build files in the folders above the worktree
- environment variables, apart from a list of those that describe the terminal. A variable that a project names always counts
- the processor, because `IlcInstructionSet=native` depends on it
- the commit, tags and addresses of the remotes, if the build runs git, uses a SourceLink package, or if the commit id is in the result. Often a new commit can be written in, see below
- also the name of the branch, if a project uses `SourceBranchName` or `RepositoryBranch` or names a file in `.git`, or if the build runs a program or a task from a package that we do not know. Every worktree has its own branch, so such a project is built once in each
- the worktree path, if it is in the result outside of debug information

Files are compared by content. A hash is remembered with size, inode, mode and both times of the file, so an edit that puts the old time back is still seen. The sources are read again after the files are in place.

## Version stamps

A script may pass today's date and the commit as a property. No stored result would ever fit again. The new value is written into the finished program instead, if this is safe:

- no project and no imported file uses the property except as the value of `AssemblyMetadata` or `InformationalVersion`, or to compare it with an empty string
- the new value has the same length
- the old value is in the result only as the text of the attribute in a native program

Source generators and analyzers are asked too, see below. Otherwise the publish runs in full. The module id, the build id and the checksum of the `.dbg` file stay those of the build that made the code: the code is the same, and debuggers still find its symbols.

## New commits

Many projects write the commit into the program: the SDK adds it to `InformationalVersion`, others run `git describe`. After a commit without edits the same questions are asked again, and the new answers replace the old ones in the finished files. This is done only if:

- the build asked with `git describe` or `git rev-parse` and simple options, from a project file, and took the answer into one property
- the property goes only into `AssemblyMetadata` or `InformationalVersion`, at most through `Replace`, `Trim`, `Substring`, `ToLower` or `ToUpper`
- each answer is found in the files, the commit is there in no other form, and the new answer has the same length
- the files with it are native programs or assemblies with translations, which contain no code. If those are signed, they are signed again with the key of the project, and only if the same calculation gives the signature of the untouched file

Otherwise the publish runs in full. The first commit after a tag makes `git describe` longer, so it is a miss. Debug files stay as they are.

## Generators and analyzers

A source generator can compute something from the version attribute, and that lands in the code. So a new stamp or commit is not simply written in if a generator or analyzer from outside the SDK can see it: in the project, in a generated file, or in an assembly the project references.

`publish/front` runs the generators of just these projects with the new text, with the compiler of the SDK and the command line of the build. They must produce the same files as for the stored build. The comparison itself is checked once per build: what the generators give for the old text must have the checksums that the real build wrote into its debug file. Without a debug file, or if a generator gives something else each time, the publish runs in full.

Analyzers cannot change the program, they can only object, and they take longer. They are asked right after the answer. If one says something else for the new stamp, this stamp is refused from then on: the next publish runs in full and shows the message. So one publish can succeed that an analyzer would have stopped.

What belongs to the SDK is read from the SDK: its own folder, and the packs that it names with their versions. If the build ran a program or task that we do not know, a new stamp always means a full build.

## After the answer

After a full build the command waits only until the output is copied aside. Hashes, search for the stamp and storing follow in a separate process with low priority. The next publish in the same worktree waits for it, restore does not delay publish. If the result could not be kept, the next run says why. In a container that is stopped right after the command nothing is kept.

## A script with more steps

`sfah keep --from out --to App.app -- ./bundle.sh out App.app` runs a command once and later puts its result back while the `--from` folders, the program and its arguments are the same. On macOS the copy is a clone, and the signature stays valid because no byte changes. Nothing can prove that a command depends only on the named folders: whoever writes the line answers for it.

## macOS

The code for macOS compiles from the same sources but has not run on a Mac. To find out:

```sh
mise run publish:check
mise run publish:measure -- standin
```

The second command opens the stand-in window several times and writes `publish/results/standin-macos.tsv`. Only a Mac can show:

- the time that the script itself spends on `cp -R` and `codesign` for the bundle, because these run on every hit
- that a program with a new version stamp starts: its signature is made again with `codesign --force --sign -`
- that a stored bundle put back by `sfah keep` passes `codesign --verify --deep --strict`
- that a clone keeps the extended attributes in which `codesign` stores signatures of files that are not programs

If a Mac shows that the bundle step is slow, one line may replace `mkdir`, `cp` and `codesign` in the script: `sfah keep --from out --to App.app -- ./bundle.sh out App.app`.

## Limits

- An edit is a miss, and the stock build runs in full.
- `publish` without `-o`, with `UseArtifactsOutput`, or with a target of its own is not stored.
- A project that writes the time of day into the program gets the stored time back, and the answer says so. This is intended: otherwise such a project would never be reused.
- `dotnet restore` in a clean folder asks the network again when the stored answer is older than a day, unless `NuGetAudit` is off and no version is floating.
- A build step that uses a known shell program (`sed`, `grep`, `cat`, and similar) to compute something from the generated `AssemblyInfo.cs` is not treated as an unknown program for a new stamp or commit.

## Tasks

| Task | What it does |
|---|---|
| `mise run publish:standin` | creates the stand-in application |
| `mise run publish:check` | compares each reuse rule with a clean stock build of a small example |
| `mise run publish:prove` | plants a known bug in each rule and requires that a check finds it |
| `mise run publish:measure -- standin` | measures the whole chain, stock and with the store |
| `mise run publish:measure -- sourcegit --pairs 5` | measures what filling the store costs |
| `mise run publish:clean` | measures the first build at several program sizes |
| `mise run publish:report` | builds `docs/publish.md` from the data, `-- --check` verifies it |

## Files

- `src/`: the cache, a module of the `sfah` program
- `logger/`: an MSBuild logger that records which projects, programs, compiler commands and copies took part
- `front/`: runs the generators and analyzers of a project without the rest of the compilation
- `standin/`, `lib/Standin.cs`: the stand-in, with ControlCatalog from Avalonia as its real part
- `mini/`: the example for the checks
- `results/`: measured data with its passports
