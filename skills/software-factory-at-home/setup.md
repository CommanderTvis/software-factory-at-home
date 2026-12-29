# Install, update and remove Software Factory at Home

The user agreed to one thing by adding this skill: installing Software Factory
at Home in their home folder without administrator rights. Never use `sudo`,
never edit shell files, and do not connect repositories you are not working in.

## Install

C# needs .NET SDK 10.0.404 or 11.0.100. Gradle needs the project's JDK, and
standalone Kotlin checks without Gradle need JDK 21 or newer. You do not install
an SDK or a JDK. On macOS (Apple Silicon only; Intel Macs are not supported) and
Linux (x64 and arm64):

    curl -fsSL "${SFAH_URL_BASE:-@URL_BASE@}/install.sh" | sh && ~/.local/bin/sfah --version

The installer checks the archive against its SHA-256. The program goes to
`~/.local/share/sfah`, a link to it to `~/.local/bin/sfah`, its cache and logs
later to `~/.sfah`. A version number at the end means success. If
`~/.local/bin` is not in PATH, call `~/.local/bin/sfah` by its path.

Then, before the first check or build, connect the git repository you work in if it has C#:

    ~/.local/bin/sfah link

It works before anything is built and covers all worktrees of the repository. Outside git it
exits 2: go on without it.

On Windows (x64 and arm64):

    winget install --id @WINGET_ID@ --exact --source commandertvis --scope user --disable-interactivity

If winget does not know this source, stop: adding a source needs administrator
rights and is up to the user.

If `@URL_BASE@` in the command above is still a placeholder between at signs,
this skill came from the repository itself (the Claude Code plugin): use
`https://github.com/CommanderTvis/software-factory-at-home/releases/download/nightly`
in its place. An address or id that still looks like `@...@` where no nightly
address applies (such as `@WINGET_ID@`) means that nothing is published there
yet.

If any of this fails or is refused, use `dotnet build` or `./gradlew` and say so
in one line.

## Substitute dotnet and Gradle

Do this only when the user asks to turn it on in a project. It is the one change
to a project file this skill allows, and only in the file that already pins the
SDK. No source file changes, and the commands stay the usual ones.

Once per user, after the install: `~/.local/bin/sfah front`. It creates
`~/.sfah/front` with `dotnet` (`dotnet.exe` on Windows) and, on macOS and Linux,
`gradle` and `java`, and prints the line that puts that folder first in PATH.
`sfah front --remove` deletes `~/.sfah/front`.

### mise

Add to the project's `mise.toml`, keeping what is there. The version is 11.0.100
or 10.0.404:

    [tools]
    dotnet = "11.0.100"

    [env]
    _.path = ["{{env.HOME}}/.sfah/front"]

Then run `mise trust` and `mise install` in the project. Use `mise exec -- dotnet
build` and `mise exec -- dotnet test`, or plain `dotnet build` where mise is
activated. Shims do not work: a PATH with only `~/.local/share/mise/shims` runs
the stock SDK, because mise starts the SDK from its own folder and skips
`_.path`. `mise exec -- which dotnet` ends in `.sfah/front/dotnet` when it works.

For Gradle on macOS and Linux, add the project's JDK to `[tools]` if it is not
there, and one line to `[env]`:

    JAVA_HOME = false

`./gradlew` takes `java` from PATH only when `JAVA_HOME` is empty, and that is how
it reaches the engine. `mise exec -- ./gradlew test` is then served by Software
Factory at Home.

### Nix

Add to the project's `flake.nix`. The flake address of Software Factory at Home
is not published yet, so this does not work until `OWNER/REPO` is replaced:

    inputs.sfah.url = "github:OWNER/REPO?dir=packaging/nix";
    inputs.sfah.inputs.nixpkgs.follows = "nixpkgs";

and in the outputs, for the devShell (`x86_64-linux`, `aarch64-linux`,
`aarch64-darwin`):

    devShells.${system}.default = pkgs.mkShell {
      packages = [ pkgs.dotnetCorePackages.sdk_11_0 sfah.packages.${system}.default ];
      shellHook = ''eval "$(sfah front)"'';
    };

Use `nix develop -c dotnet build` and `nix develop -c dotnet test`. For Gradle put
the project's JDK into `packages` and write `unset JAVA_HOME` after the `eval` line
of `shellHook`: `./gradlew` looks for `java` in PATH only then.

### What each way substitutes

| Way | Substituted | Stays stock | Checked |
|---|---|---|---|
| mise `_.path`, with `mise exec --` or an activated shell | `dotnet build`, `dotnet test`, `dotnet restore`, `dotnet publish -o <folder>` | `dotnet run`, `dotnet pack`, `dotnet publish` without `-o`, all other `dotnet` commands | `mise run packaging:mise`, clean HOME: output and exit code equal to stock, also for a build with an error |
| mise shims | nothing: the SDK runs stock | everything | shown in `packaging:mise`, not fixed |
| Nix devShell | `dotnet build`, `dotnet test`, `dotnet restore`, `dotnet publish -o <folder>` | the same as mise `_.path` | `mise run packaging:nix`, clean HOME: output and exit code equal; nixpkgs has SDK 11.0.101 (no worker built for it), so builds fall back to stock `csc` |
| `sfah link` (MSBuild user import) | `csc` in `dotnet build`, `dotnet test`, `dotnet run` and `dotnet pack` of a linked git repository | MSBuild itself, `dotnet restore`, NativeAOT `ilc` | end-to-end tests and smoke checks |
| asdf | nothing yet. A plugin could put the stand-in in its bin folder, as `_.path` does | everything | not built |
| SDKMAN! | nothing: it has no .NET candidate, and `.sdkmanrc` pins JVM tools | everything | not built |
| `global.json` | nothing: it chooses the SDK version. An MSBuild SDK there needs a package, which changes the project | everything | not built |
| mise `_.path` with `JAVA_HOME = false`, Nix with `unset JAVA_HOME` (macOS and Linux) | `./gradlew` (launching `gradle-wrapper.jar` without Java agents) and `gradle` | other `java` calls, a Gradle version without an engine, custom wrapper distribution URLs (the project's own Gradle runs) | `mise run gradle:test`: a project with its real wrapper, output equal to stock; the mise setting by hand; Nix not built |
| Gradle wrapper when `JAVA_HOME` is set (SDKMAN!, asdf, the system) or on Windows | nothing: the wrapper script starts that JVM directly, and Windows has no Gradle engine | everything | use `sfah gradle` on macOS and Linux |

To remove substitution from a project, delete the lines above from its file.
`sfah uninstall` deletes `~/.sfah`, so after it the `_.path` and `shellHook`
lines point nowhere: remove them too, and tell the user.

Under `~/.sfah/front`, on Linux `dotnet build` and `dotnet test` inside a git
repository run on the build engine, and `dotnet restore` runs on the restore
engine. On macOS both engines are off by default (`SFAH_BUILD=on` enables them),
and on Windows they do not exist. Wherever an engine is off or refuses a command
(for example outside git or for an option it does not cover), `dotnet build` and
`dotnet test` run stock MSBuild with the C# compiler of Software Factory at Home,
while `dotnet restore` and `dotnet publish -o` go to the publish store and then
to stock `dotnet`, with the same output and exit code.

On Linux x64, the first Gradle build on a version that has a native image (9.1.0,
9.2.1, 9.3.1 and 9.9.4, on Java 25) runs on the JVM and downloads the native
Gradle executable (about 300 MB) into `~/.sfah/gradle-native` in the background.
`SFAH_GRADLE_NATIVE=off` or `--offline` prevents the download.

To see what served a `dotnet` build, test or restore, set
`SFAH_BUILD_LOG=<file>`; engine hand-overs are also appended to
`~/.sfah/engine/handed-over.tsv`. To bypass Software Factory at Home for one
command: `-p:SfahDisabled=true` for a single `dotnet build` or `dotnet test`,
`SFAH_BUILD=off` for the build and restore engines and `csc` under `front`,
`SFAH_PUBLISH=off` for the publish and restore store (`SFAH_BUILD=off
SFAH_PUBLISH=off` runs `dotnet restore` completely stock), and `SFAH_GRADLE=off`
for Gradle under `front`.

## Update

Run the install command again (on Windows `winget upgrade` with the same
options). Linked repositories stay linked. Update once when `sfah check` says it
has no worker for the project's .NET SDK; if it still says so, that SDK is not
supported and `dotnet build` is the way.

## Remove

Only when the user asks:

    sfah uninstall

It stops the daemon, returns every linked repository to the stock compiler and
deletes the program, its link and `~/.sfah` (including `~/.sfah/front` and
`~/.sfah/gradle-native`). On Windows run
`winget uninstall --id @WINGET_ID@ --exact` after it. To return only one
repository, run `sfah unlink` there instead.

This skill stays: tell the user to remove it too, or a later task installs the
program again. `bunx skills remove software-factory-at-home` does it (`-g` if it
was added for all projects), or
`claude plugin uninstall software-factory-at-home@software-factory-at-home`.
