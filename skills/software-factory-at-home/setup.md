# Install, update and remove sfah

The user agreed to one thing by adding this skill: installing this program in
their home folder without administrator rights. Never use `sudo`, never edit
shell files, and do not connect repositories you are not working in.

## Install

It needs a .NET SDK for C# or a JDK 21 or newer for Kotlin, which you do not
install. On macOS (Apple Silicon) and
Linux:

    curl -fsSL "${SFAH_URL_BASE:-@URL_BASE@}/install.sh" | sh && ~/.local/bin/sfah --version

The installer checks the archive against its SHA-256. The program goes to
`~/.local/share/sfah`, a link to it to `~/.local/bin/sfah`, its cache and logs
later to `~/.sfah`. A version number at the end means success. If
`~/.local/bin` is not in PATH, call `~/.local/bin/sfah` by its path.

On Windows:

    winget install --id @WINGET_ID@ --exact --source commandertvis --scope user --disable-interactivity

If winget does not know this source, stop: adding a source needs administrator
rights and is up to the user.

If the address in the command above is still a placeholder between at signs, this
skill came from the repository itself (the Claude Code plugin): use
`https://github.com/CommanderTvis/software-factory-at-home/releases/download/nightly`
in its place.

If any of this fails or is refused, use `dotnet build` or `./gradlew` and
say so in one line.
An address or id that still looks like `@...@` means that nothing is published
yet.

## Update

Run the install command again (on Windows `winget upgrade` with the same
options). Linked repositories stay linked. Update when `sfah check` says it has
no worker for the project's .NET SDK, once; if it still says so, that SDK is not
supported and `dotnet build` is the way.

## Remove

Only when the user asks:

    sfah uninstall

It stops the daemon, returns every linked repository to the stock compiler and
deletes the program, its link and `~/.sfah`. On Windows run
`winget uninstall --id @WINGET_ID@ --exact` after it. To return only one
repository, run `sfah unlink` there instead.

This skill stays: tell the user to remove it too, or a later task installs the
program again. `bunx skills remove software-factory-at-home` does it (`-g` if it
was added for all projects).
