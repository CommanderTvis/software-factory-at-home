// Открытые проекты на Rust: закреплённый коммит и два worktree. Список в rust/subjects.json.
#:include ../../scripts/lib/Host.cs

using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Правка: строка <c>Insert</c> первой в теле функции, чья подпись начинается с <c>In</c>, или <c>Append</c> в конец файла. Вместо <c>{n}</c> число.</summary>
internal sealed record Edit(string Crate, string File, string? In = null, string? Insert = null, string? Append = null)
{
    public void Apply(string worktree, int number)
    {
        var path = Path.Combine(worktree, File);
        var text = System.IO.File.ReadAllText(path);
        if (Append is not null)
            text += Append.Replace("{n}", $"{number}") + "\n";
        else
        {
            var at = text.IndexOf(In!, StringComparison.Ordinal);
            var body = at < 0 ? -1 : text.IndexOf("{\n", at, StringComparison.Ordinal);
            if (body < 0)
                throw new Refusal($"{File}: место для правки не найдено: {In}");
            text = text.Insert(body + 2, Insert!.Replace("{n}", $"{number}") + "\n");
        }
        System.IO.File.WriteAllText(path, text);
    }
}

/// <summary>Один тест без базы данных и сети и правка в его крейте.</summary>
internal sealed record Probe(string Package, string Test, Edit Edit);

/// <param name="Top">Правка тела в большом крейте на вершине графа.</param>
/// <param name="Deep">Правка тела в крейте, от которого зависят многие.</param>
/// <param name="Api">Новая публичная функция там же.</param>
/// <param name="Error">Ошибка типа.</param>
/// <param name="Tests">Параметры cargo test для замера самих тестов. Базы данных и сети им не нужно.</param>
/// <param name="Program">Программа в target/debug, чей размер сравнивается.</param>
/// <param name="Needs">Пакеты системы, без которых проект не собирается.</param>
/// <param name="Probe">Правка и один тест рядом с ней.</param>
/// <param name="Virtual">В корне workspace нет своего пакета.</param>
/// <param name="Small">Крейт почти без зависимостей.</param>
internal sealed record Subject(string Url, string Commit, string What, Edit Top, Edit Deep, Edit Api, Edit Error, string[] Tests, string Program, string? Needs = null, Probe? Probe = null, bool Virtual = false, string? Small = null)
{
    [JsonIgnore]
    public string Name { get; private set; } = "";

    /// <summary>Клоны, target и инструменты. Другое место задаёт SFAH_RUST_WORK.</summary>
    public static string Work { get; } = Environment.GetEnvironmentVariable("SFAH_RUST_WORK") is { Length: > 0 } work
        ? Path.GetFullPath(work)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "sfah-rust");

    public string At(int worktree) => Path.Combine(Work, "projects", $"{Name}-{worktree}");

    public static Dictionary<string, Subject> All()
    {
        var all = JsonSerializer.Deserialize<Dictionary<string, Subject>>(File.ReadAllText(Host.At("rust/subjects.json")), JsonSerializerOptions.Web)!;
        foreach (var (name, subject) in all)
            subject.Name = name;
        return all;
    }

    public void Prepare(Toolchain toolchain)
    {
        if (!Directory.Exists(At(1)))
        {
            Host.Run("git", ["init", "-q", At(1)]);
            Host.Run("git", ["-C", At(1), "fetch", "-q", "--depth", "1", Url, Commit]);
            Host.Run("git", ["-C", At(1), "-c", "advice.detachedHead=false", "checkout", "-q", Commit]);
        }
        if (!Directory.Exists(At(2)))
            Host.Run("git", ["-C", At(1), "worktree", "add", "-q", "--detach", At(2)]);
        foreach (var worktree in new[] { At(1), At(2) })
        {
            Reset(worktree);
            if (Host.Output("git", "-C", worktree, "rev-parse", "HEAD").Trim() is var head && head != Commit)
                throw new Refusal($"{worktree}: коммит {head}, а закреплён {Commit}");
        }
        // Замер идёт с --offline: сеть нужна только здесь.
        Host.Run(toolchain.Cargo, ["fetch", "--locked", "-q"], [("PATH", $"{toolchain.Bin}:/usr/bin:/bin")], At(1));
    }

    /// <summary>
    /// Возвращает исходники к закреплённому коммиту. Папка target не в git и остаётся. Лишние файлы удаляются: rustc кладёт отчёт
    /// о своём сбое в папку проекта, и следующий способ увидел бы другой пакет.
    /// </summary>
    public static void Reset(string worktree)
    {
        Host.Run("git", ["-C", worktree, "checkout", "-q", "--", "."]);
        Host.Run("git", ["-C", worktree, "clean", "-fdq"]);
    }

    /// <summary>Второй worktree как только что созданный: время всех файлов — сейчас, target нет.</summary>
    public void Recreate()
    {
        Reset(At(2));
        Directories.Delete(Path.Combine(At(2), "target"));
        var now = DateTime.UtcNow;
        foreach (var file in Host.Output("git", "-C", At(2), "ls-files", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries))
            if (Path.Combine(At(2), file) is var path && File.Exists(path) && new FileInfo(path).LinkTarget is null)
                File.SetLastWriteTimeUtc(path, now);
    }
}

/// <summary>Закреплённый в mise.toml набор инструментов Rust, без посредника rustup: тот читал бы rust-toolchain.toml проекта.</summary>
internal sealed record Toolchain(string Root)
{
    public string Bin => Path.Combine(Root, "bin");
    public string Cargo => Path.Combine(Bin, "cargo");
    public string Rustc => Path.Combine(Bin, "rustc");

    public static Toolchain Find() => new(Host.Output("rustc", "--print", "sysroot").Trim());
}

internal static class Directories
{
    /// <summary>Через cp и rm: десятки тысяч файлов .NET копирует и удаляет в несколько раз дольше.</summary>
    public static void Copy(string source, string target) => Host.Run("cp", ["-a", source, target]);

    public static void Delete(string directory)
    {
        // mbx делает target ссылкой и снимает право записи со своих папок кеша: без root rm их не удалит.
        var isLink = new FileInfo(directory).LinkTarget is not null;
        if (!isLink && Directory.Exists(directory))
            Host.Run("chmod", ["-R", "--", "u+w", directory]);
        if (Directory.Exists(directory) || isLink)
            Host.Run("rm", ["-rf", "--", directory]);
    }

    /// <summary>Место на диске, МБ. Файл с несколькими жёсткими ссылками в одном вызове посчитан один раз.</summary>
    public static double Size(params string[] directories)
    {
        var present = directories.Where(Directory.Exists).ToArray();
        return present.Length == 0 ? 0 : long.Parse(Host.Output("du", ["-sck", "--", .. present]).Trim().Split('\n')[^1].Split('\t')[0], System.Globalization.CultureInfo.InvariantCulture) / 1024.0;
    }
}
