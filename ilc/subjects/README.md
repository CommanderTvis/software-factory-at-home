# Measured programs

- `hello`: `dotnet new console` with `PublishAot`.
- `api`: `dotnet new webapiaot`, unchanged.
- `probe`: small program with mistakes of every kind; it shows which messages come only from an AOT publish.
- `sourcegit.patch`: [SourceGit](https://github.com/sourcegit-scm/sourcegit), a desktop Git client that ships as NativeAOT. The patch moves it to .NET 11, so that all programs use the same compiler, and freezes the build date, which would otherwise differ in every build.
