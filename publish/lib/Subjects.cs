// Программы замера: открытая замена и SourceGit. Подключается через #:include.
#:include Standin.cs
#:include Trial.cs

/// <param name="Folder">Готовые исходники со своим git и скриптом run.cs, который пользователь запускает.</param>
/// <param name="Edited">Файл C#, который меняется на другой ветке.</param>
internal sealed record Subject(string Name, string Folder, string Edited, string Size, (string, string)[] Sources)
{
    private const string SourceGitCommit = "50d7101d461be04c6871f8fbe9a2ed53c7633689";

    public static Subject Prepare(string name)
    {
        var folder = Host.At($"artifacts/publish/subjects/{name}");
        switch (name)
        {
            case "standin":
                Standin.Create(folder);
                return new Subject(name, folder, "src/App.Part50/OrderService.cs", Standin.Describe(folder), [("stand-in", "publish/standin.cs"), ("ControlCatalog", $"https://github.com/AvaloniaUI/Avalonia/tree/{Standin.AvaloniaCommit}")]);
            case "sourcegit":
                SourceGit(folder);
                return new Subject(name, folder, "src/App.Commands.cs", Standin.Describe(folder), [("SourceGit", $"https://github.com/sourcegit-scm/sourcegit/tree/{SourceGitCommit}")]);
            default:
                throw new Refusal($"неизвестная программа {name}: есть standin и sourcegit");
        }
    }

    /// <summary>
    /// SourceGit с патчем из ilc/subjects: .NET 11 и постоянная дата сборки, без неё две обычные сборки не сравнить. Версию из `git describe` он,
    /// в отличие от патча, спрашивает по-настоящему: это вход сборки, который кеш обязан заметить.
    /// </summary>
    private static void SourceGit(string folder)
    {
        var clone = Host.At("artifacts/publish/src/sourcegit");
        void Git(string directory, params string[] arguments) => Host.Run("git", ["-C", directory, "-c", "user.name=standin", "-c", "user.email=standin@localhost", .. arguments],
            [("GIT_AUTHOR_DATE", "2026-01-01T00:00:00Z"), ("GIT_COMMITTER_DATE", "2026-01-01T00:00:00Z")]);
        if (!Directory.Exists(clone))
        {
            Directory.CreateDirectory(clone);
            Git(clone, "init", "-q");
            Git(clone, "remote", "add", "origin", "https://github.com/sourcegit-scm/sourcegit");
            Git(clone, "fetch", "-q", "--depth", "1", "origin", SourceGitCommit);
            Git(clone, "checkout", "-q", "FETCH_HEAD");
            Git(clone, "submodule", "update", "-q", "--init", "--depth", "1");
        }
        Host.Delete(folder);
        Host.Copy(clone, folder, ".git", ".gitmodules", "bin", "obj");
        Git(folder, "init", "-q", "-b", "main");
        Git(folder, "apply", Host.At("ilc/subjects/sourcegit.patch"));
        var project = Path.Combine(folder, "src/SourceGit.csproj");
        File.WriteAllText(project, File.ReadAllText(project).Replace("echo v2026.26", "git describe --abbrev=8 --dirty", StringComparison.Ordinal));
        File.Copy(Host.At("publish/subjects/sourcegit.run.cs"), Path.Combine(folder, "run.cs"));
        File.AppendAllText(Path.Combine(folder, ".gitignore"), "\n/out/\n");
        // Часть хранимых файлов SourceGit подходит под его же .gitignore: без -f их не было бы в новой рабочей копии.
        Git(folder, "add", "-A", "-f");
        Git(folder, "commit", "-q", "-m", "SourceGit");
        Git(folder, "tag", "-a", "v2026.26", "-m", "v2026.26");
        // Обычный день разработки: последняя метка позади. Первый коммит после метки удлиняет ответ git describe, и о нём в отчёте сказано отдельно.
        Git(folder, "commit", "-q", "--allow-empty", "-m", "after the release");
    }
}
