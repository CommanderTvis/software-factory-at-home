using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Sfah.Worker.Engine;

/// <summary>
/// Переменные, которые у каждого сеанса свои (<see cref="EnvironmentKey"/>), но которые проекты этой сборки всё же называют. Тогда они такой же
/// вход, как остальное окружение: сборка с другим значением — другая сборка. Какие названы, видно только после сборки, поэтому имена копятся
/// и действуют для всех worktree. Лишнее имя стоит только лишней сборки.
/// </summary>
internal sealed partial class Variables(string directory)
{
    /// <summary>Имя узнаётся только при вычислении: важны все.</summary>
    private const string Any = "*";

    private readonly string _directory = Path.Combine(directory, "variables");
    private readonly ConcurrentDictionary<string, string[]> _known = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (FileState State, string[] Names)> _files = new(StringComparer.Ordinal);

    [GeneratedRegex(@"GetEnvironmentVariables\s*\(|ExpandEnvironmentVariables\s*\(|GetEnvironmentVariable\s*\(\s*(?!['""`\s]|&quot;|&apos;)")]
    private static partial Regex Computed();

    /// <summary>Имена, которые уже встретились сборке с этим ключом.</summary>
    public string[] Of(string key) => _known.GetOrAdd(key, _ => File.Exists(PathOf(key)) ? File.ReadAllLines(PathOf(key)) : []);

    public void Add(string key, IEnumerable<string> names)
    {
        lock (_known)
        {
            var before = Of(key);
            string[] after = [.. before.Union(names, StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            if (after.Length == before.Length)
                return;
            _known[key] = after;
            Directory.CreateDirectory(_directory);
            var draft = $"{PathOf(key)}.{Environment.ProcessId}";
            File.WriteAllLines(draft, after);
            File.Move(draft, PathOf(key), overwrite: true);
        }
    }

    private string PathOf(string key) => Path.Combine(_directory, key);

    /// <summary>Значения этих переменных. Имя свойства MSBuild от регистра не зависит, а путь worktree у каждого свой.</summary>
    public static string Values(IEnumerable<string> names, IReadOnlyDictionary<string, string> environment, string root)
    {
        var asked = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = environment.Where(pair => asked.Contains(pair.Key) || asked.Contains(Any) && EnvironmentKey.IsVolatile(pair.Key)).OrderBy(pair => pair.Key, StringComparer.Ordinal);
        return string.Concat(found.Select(pair => $"{pair.Key}={(root.Length > 0 ? pair.Value.Replace(root, "\u0001", StringComparison.Ordinal) : pair.Value)}\0"));
    }

    /// <summary>Какие из таких переменных называют файлы проектов и сборки задач.</summary>
    public IReadOnlySet<string> In(IEnumerable<string> projects, IEnumerable<string> tasks)
    {
        var found = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        Parallel.ForEach(projects.Select(path => (Path: path, IsProject: true)).Concat(tasks.Select(path => (Path: path, IsProject: false))), one =>
        {
            foreach (var name in Read(one.Path, one.IsProject))
                found[name] = 0;
        });
        return found.Keys.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Все: когда неизвестно, что прочитано.</summary>
    public static IReadOnlySet<string> Everything { get; } = new HashSet<string>(StringComparer.Ordinal) { Any };

    private string[] Read(string path, bool isProject)
    {
        if (FileState.Of(path) is not { IsDirectory: false } state)
            return [];
        if (_files.TryGetValue(path, out var known) && known.State == state)
            return known.Names;
        var names = isProject ? InProject(File.ReadAllText(path)) : InAssembly(File.ReadAllBytes(path));
        if (state.IsSettled(FileState.Now))
            _files[path] = (state, names);
        return names;
    }

    internal static string[] InProject(string text)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (Computed().IsMatch(text))
            found.Add(Any);
        foreach (Match match in EnvironmentKey.Words().Matches(text))
            found.Add(match.Value);
        foreach (Match match in EnvironmentKey.Properties().Matches(text))
            found.Add(match.Groups[1].Value.ToUpperInvariant());
        return [.. found];
    }

    /// <summary>Строки сборки лежат в UTF-16, и перед каждой стоит её длина, поэтому целое имя не спутать с частью другого.</summary>
    internal static string[] InAssembly(ReadOnlySpan<byte> image)
    {
        var found = new List<string>();
        foreach (var name in EnvironmentKey.Names)
        {
            var text = Encoding.Unicode.GetBytes(name);
            byte[] whole = [(byte)(text.Length + 1), .. text];
            for (var rest = image; rest.IndexOf(whole) is >= 0 and var at; rest = rest[(at + 1)..])
                if (at + whole.Length < rest.Length && rest[at + whole.Length] <= 1)
                {
                    found.Add(name);
                    break;
                }
        }
        foreach (var prefix in EnvironmentKey.Sessions)
        {
            var text = Encoding.Unicode.GetBytes(prefix);
            for (var rest = image; rest.IndexOf(text) is >= 0 and var at; rest = rest[(at + text.Length)..])
            {
                var name = new StringBuilder(prefix);
                for (var next = at + text.Length; next + 1 < rest.Length && rest[next + 1] == 0 && (char.IsAsciiLetterOrDigit((char)rest[next]) || rest[next] == '_'); next += 2)
                    name.Append((char)rest[next]);
                found.Add(name.ToString());
            }
        }
        return [.. found.Distinct(StringComparer.Ordinal)];
    }
}
