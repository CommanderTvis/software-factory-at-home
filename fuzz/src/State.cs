using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Sfah.Fuzz;

/// <summary>Содержимое одного worktree. Неизменяемо, поэтому откат — это просто прежнее состояние.</summary>
internal sealed partial class State(ImmutableSortedDictionary<string, string> files)
{
    private static readonly HashSet<string> Skipped =
        new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", ".git", ".vs", ".idea", "node_modules", "artifacts", "TestResults" };

    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static readonly State Empty = new(ImmutableSortedDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal));

    private string? hash;
    private Projects? projects;

    /// <summary>Относительный путь через / и текст файла. BOM остаётся первым символом текста.</summary>
    public ImmutableSortedDictionary<string, string> Files => files;

    public string Hash => hash ??= Digest(files.Select(f => f.Key + "\0" + f.Value));

    public Projects Projects => projects ??= new Projects(this);

    public IEnumerable<string> Sources => files.Keys.Where(IsSource);

    public static bool IsSource(string path) => path.EndsWith(".cs", StringComparison.Ordinal);

    public State With(string path, string? text) =>
        new(text is null ? files.Remove(path) : files.SetItem(path, text));

    public State With(IEnumerable<KeyValuePair<string, string?>> writes) =>
        writes.Aggregate(this, (state, write) => state.With(write.Key, write.Value));

    /// <summary>Записи, которые превращают это состояние в <paramref name="next"/>. null означает удаление.</summary>
    public SortedDictionary<string, string?> Difference(State next)
    {
        var writes = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (path, text) in next.Files)
        {
            if (!files.TryGetValue(path, out var old) || old != text)
                writes[path] = text;
        }
        foreach (var path in files.Keys.Where(path => !next.Files.ContainsKey(path)))
            writes[path] = null;
        return writes;
    }

    public static string Digest(IEnumerable<string> parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in parts)
        {
            var bytes = Encoding.UTF8.GetBytes(part);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..24];
    }

    /// <summary>Читает папку решения. Двоичные файлы правкам не подлежат и копируются как есть.</summary>
    public static (State State, SortedDictionary<string, byte[]> Binary) Read(string root)
    {
        var files = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        var binary = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var pending = new Stack<string>([root]);
        while (pending.TryPop(out var directory))
        {
            foreach (var nested in Directory.GetDirectories(directory))
            {
                if (!Skipped.Contains(Path.GetFileName(nested)) && new DirectoryInfo(nested).LinkTarget is null)
                    pending.Push(nested);
            }
            foreach (var file in Directory.GetFiles(directory))
            {
                if (Path.GetFileName(file) == ".git")
                    continue;
                var path = Path.GetRelativePath(root, file).Replace('\\', '/');
                var bytes = File.ReadAllBytes(file);
                try
                {
                    files[path] = Strict.GetString(bytes);
                }
                catch (DecoderFallbackException)
                {
                    binary[path] = bytes;
                }
            }
        }
        return (new State(files.ToImmutable()), binary);
    }

    public static void Write(string root, IEnumerable<KeyValuePair<string, string?>> writes)
    {
        foreach (var (path, text) in writes)
        {
            var file = Path.Combine(root, path);
            if (text is null)
            {
                // При сжатии файла могло не быть с самого начала, а вместе с ним и его папки.
                if (File.Exists(file))
                    File.Delete(file);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, Strict.GetBytes(text));
        }
    }

    public static void Write(string root, State state, IEnumerable<KeyValuePair<string, byte[]>> binary)
    {
        Directory.CreateDirectory(root);
        Write(root, state.Files.Select(f => KeyValuePair.Create(f.Key, (string?)f.Value)));
        foreach (var (path, bytes) in binary)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, path))!);
            File.WriteAllBytes(Path.Combine(root, path), bytes);
        }
    }

    [GeneratedRegex("""<ProjectReference\s[^>]*Include\s*=\s*"([^"]+)"[^>]*?(/>|>)""")]
    public static partial Regex ProjectReference();
}

/// <summary>Проекты решения и зависимости между ними. Файл принадлежит проекту, в папке которого лежит.</summary>
internal sealed class Projects
{
    private readonly SortedDictionary<string, string[]> direct = new(StringComparer.Ordinal);

    public Projects(State state)
    {
        foreach (var (path, text) in state.Files.Where(f => f.Key.EndsWith(".csproj", StringComparison.Ordinal)))
        {
            direct[path] = [.. State.ProjectReference().Matches(text)
                .Select(match => Normalize(Folder(path) + match.Groups[1].Value.Replace('\\', '/')))
                .Where(state.Files.ContainsKey).Distinct()];
        }
        All = [.. direct.Keys];
        Dependents = All.ToDictionary(p => p, p => All.Where(other => other != p && Dependencies(other).Contains(p)).ToArray(), StringComparer.Ordinal);
    }

    public string[] All { get; }

    /// <summary>Все зависимые проекты, прямые и транзитивные.</summary>
    public IReadOnlyDictionary<string, string[]> Dependents { get; }

    public bool IsDirect(string project, string dependency) => direct[project].Contains(dependency);

    /// <summary>Проекты, от которых зависит этот, прямо или транзитивно.</summary>
    public HashSet<string> Dependencies(string project)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>([project]);
        while (pending.TryPop(out var current))
        {
            foreach (var next in direct[current].Where(found.Add))
                pending.Push(next);
        }
        return found;
    }

    public string? Owner(string path) =>
        All.Where(project => path.StartsWith(Folder(project), StringComparison.Ordinal)).MaxBy(project => Folder(project).Length);

    public static string Folder(string path) => path[..(path.LastIndexOf('/') + 1)];

    private static string Normalize(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Split('/'))
        {
            if (part == ".." && parts.Count > 0)
                parts.RemoveAt(parts.Count - 1);
            else if (part is not ("." or "" or ".."))
                parts.Add(part);
        }
        return string.Join('/', parts);
    }
}

/// <summary>Одна правка в одном worktree и следующая за ней проверка.</summary>
/// <param name="Commit">После записи файлов сделать коммит: так выглядит переключение ветки.</param>
/// <param name="RaceMs">Записать файлы через столько миллисекунд после начала другой проверки. 0 — обычная правка.</param>
/// <param name="Build">Перед проверкой собрать решение командой dotnet build: после неё в obj и bin лежат готовые сборки.</param>
/// <param name="RestartMs">Остановить демон через столько миллисекунд после прошлых ответов, до этого раунда. null — не трогать.</param>
internal sealed record Step(int Tree, string Kind, string Note, SortedDictionary<string, string?> Writes, bool Commit = false, int RaceMs = 0, bool Build = false, int? RestartMs = null);
