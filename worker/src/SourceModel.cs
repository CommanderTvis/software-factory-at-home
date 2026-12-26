using System.Text;

namespace Sfah.Worker;

/// <summary>Сравнение имён так, как это делают файловые системы, которые хранят регистр и форму Unicode, но не различают их.</summary>
internal static class Names
{
    public static string Compose(string text)
    {
        try
        {
            return Ascii.IsValid(text) ? text : text.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // Имя с испорченной кодировкой сравнивается как есть.
            return text;
        }
    }

    public static bool Same(string a, string b) => Compose(a).Equals(Compose(b), StringComparison.OrdinalIgnoreCase);
}

/// <summary>Ответ о файле. <see cref="Maybe"/> — точно знает только MSBuild.</summary>
internal enum FileMatch
{
    No,
    Maybe,
    Yes,
}

/// <summary>Маска или путь из проектного файла. Все пути записаны через метку корня и с «/».</summary>
internal sealed class FilePattern
{
    private readonly string[] _segments;
    private readonly string _written;
    // Что известно о маске с метаданными: лежит ли она вне worktree и какой текст точно есть в пути.
    private readonly bool _outside;
    private readonly string _known = "";
    private readonly string _text, _directory;
    private FilePattern? _composed;

    /// <summary>Папка, ниже которой лежат все подходящие файлы. Для пути без маски — он сам.</summary>
    public string Fixed { get; }

    public bool IsLiteral => _segments.Length == 0;

    /// <summary>Начало маски станет известно только во время сборки.</summary>
    public bool Unrooted { get; }

    /// <summary>Маска записана так, что её смысл лучше спросить у MSBuild.</summary>
    public bool IsOdd { get; }

    /// <summary>Подходящий файл может и не подойти, а неподходящий не подойдёт точно.</summary>
    private bool IsLoose { get; }

    public FilePattern(string text, string directory)
    {
        (_text, _directory) = (text, directory);
        text = text.Replace('\\', '/');
        var segments = text.Split('/');
        var wild = Array.FindIndex(segments, IsWild);
        var head = wild < 0 ? segments : segments[..wild];
        Fixed = Normalize(string.Join('/', head), directory);
        // Начало пути MSBuild передаёт компилятору так, как оно написано в проекте.
        _written = head.Length == 0 ? "" : string.Join('/', head) + (wild < 0 ? "" : "/");
        _segments = wild < 0 ? [] : [.. segments[wild..].Where(segment => segment.Length > 0)];
        if (_segments is [.., "**"])
            _segments = [.. _segments, "*"];
        if (_segments is [.., "*.*"])
            _segments[^1] = "*";
        Unrooted = text.Contains('\u0001') || text.Contains("%(");
        // «a.*» подходит и к файлу «a» без точки: различие с простой маской решает MSBuild.
        if (_segments is [.., var last] && (last.EndsWith('.') || last.EndsWith(".*", StringComparison.Ordinal)))
        {
            IsLoose = true;
            _segments[^1] = last[..last.LastIndexOf('.')] + "*";
        }
        IsOdd = text.Contains('%') || _segments.Any(segment => segment is "." or ".." || segment.Contains("**") && segment != "**");
        if (!Unrooted)
            return;
        var start = text[..text.AsSpan().IndexOfAny(['\u0001', '%', '*', '?'])];
        _outside = !Normalize(start, directory).StartsWith(ProjectPlans.RootMark, StringComparison.Ordinal);
        var end = text[(text.LastIndexOf(')') + 1)..];
        _known = end.AsSpan().IndexOfAny('*', '?') is >= 0 and var star ? end[..star] : end;
        if (_known.Contains("//") || _known.Contains('%') || end.Split('/').Any(segment => segment is "." or ".."))
            _known = "";
    }

    private static bool IsWild(string segment) => segment.AsSpan().IndexOfAny('*', '?') >= 0;

    public static string Normalize(string path, string directory)
    {
        if (!path.StartsWith(ProjectPlans.RootMark, StringComparison.Ordinal) && !path.StartsWith('/') && !(path.Length > 1 && path[1] == ':'))
            path = directory + "/" + path;
        var result = new List<string>();
        foreach (var segment in path.Replace('\\', '/').Split('/'))
        {
            if (segment == ".." && result.Count > 1)
                result.RemoveAt(result.Count - 1);
            else if (segment is not (".." or ".") && (segment.Length > 0 || result.Count == 0))
                result.Add(segment);
        }
        return string.Join('/', result);
    }

    /// <summary>
    /// macOS не различает составную и разложенную запись буквы: файл называется одним способом, а проект другим.
    /// Совпадает ли такое имя с маской, решает MSBuild.
    /// </summary>
    public FileMatch Test(string path)
    {
        var match = TestWritten(path);
        return match == FileMatch.No && !Ascii.IsValid(path) && Composed.TestWritten(Names.Compose(path)) != FileMatch.No ? FileMatch.Maybe : match;
    }

    private FilePattern Composed => _composed ??= new FilePattern(Names.Compose(_text), Names.Compose(_directory));

    private FileMatch TestWritten(string path)
    {
        if (IsLiteral)
            return path == Fixed ? FileMatch.Yes : path.Equals(Fixed, StringComparison.OrdinalIgnoreCase) ? FileMatch.Maybe : FileMatch.No;
        // Регистр учитывают не все файловые системы: различие только в нём решает MSBuild.
        if (path.Length <= Fixed.Length || path[Fixed.Length] != '/' || !path.StartsWith(Fixed, StringComparison.OrdinalIgnoreCase))
            return FileMatch.No;
        var rest = path[(Fixed.Length + 1)..].Split('/');
        if (IsOdd)
            return FileMatch.Maybe;
        if (path.StartsWith(Fixed, StringComparison.Ordinal) && !IsLoose && Matches(rest, 0, 0, ignoreCase: false))
            return FileMatch.Yes;
        return Matches(rest, 0, 0, ignoreCase: true) ? FileMatch.Maybe : FileMatch.No;
    }

    /// <summary>Может ли маска, начало которой неизвестно, подойти к этому файлу.</summary>
    public bool MayFit(string path) => !_outside && path.Contains(_known, StringComparison.OrdinalIgnoreCase)
        && _segments is [.., var last] && (last.AsSpan().IndexOfAny('%', '\u0001') >= 0 || Fits(last, path[(path.LastIndexOf('/') + 1)..], ignoreCase: true));

    public string Argument(string path) =>
        (IsLiteral ? _written : _written + path[(Fixed.Length + 1)..]).Replace('/', Path.DirectorySeparatorChar);

    private bool Matches(string[] path, int at, int segment, bool ignoreCase)
    {
        if (segment == _segments.Length)
            return at == path.Length;
        if (_segments[segment] == "**")
        {
            for (var next = at; next < path.Length; next++)
            {
                if (Matches(path, next, segment + 1, ignoreCase))
                    return true;
            }
            return false;
        }
        return at < path.Length && Fits(_segments[segment], path[at], ignoreCase) && Matches(path, at + 1, segment + 1, ignoreCase);
    }

    private static bool Fits(string pattern, string name, bool ignoreCase) =>
        System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern.Replace(@"\", @"\\"), name, ignoreCase);
}

/// <summary>
/// Как один проект выбирает файлы. Повторяет вычисление элементов MSBuild для отдельного файла и верит себе,
/// только если на известном наборе файлов получает ровно те исходники, которые назвал сам MSBuild.
/// </summary>
internal sealed class SourceModel
{
    private sealed record Part(FilePattern? Pattern, string List, bool Opaque);

    private sealed record Operation(string Type, bool Sdk, Part[] Include, Part[] Exclude, Part[] Remove);

    /// <param name="Order">Место в аргументах: какой элемент проекта добавил файл.</param>
    internal readonly record struct Source(FileMatch Match, (int Operation, int Part) Order, string Argument);

    private readonly Operation[] _operations;
    private readonly ProjectInputs _inputs;

    public SourceModel(PlannedProject project, ProjectInputs inputs)
    {
        _inputs = inputs;
        Directory = FilePattern.Normalize(project.Project + "/..", "");
        Part[] Parts(string[] values) => [.. values.Select(value => value[0] is '@' or '?'
            ? new Part(null, value[1..], value[0] == '?')
            : new Part(new FilePattern(value, Directory), "", false))];
        _operations = [.. inputs.Items.Select(o => new Operation(o.Type, o.Sdk, Parts(o.Include), Parts(o.Exclude), Parts(o.Remove)))];
        TargetGlobs = [.. inputs.TargetGlobs.Select(glob => new FilePattern(glob, Directory))];
    }

    public string Directory { get; }

    public FilePattern[] TargetGlobs { get; }

    /// <summary>В каких списках проекта оказался бы файл и каким исходником он был бы.</summary>
    public (Dictionary<string, FileMatch> Lists, Source Source) Evaluate(string path)
    {
        var lists = new Dictionary<string, FileMatch>(StringComparer.OrdinalIgnoreCase);
        var source = default(Source);
        FileMatch Test(Part part)
        {
            if (part.Pattern is { } pattern)
                return pattern.Test(path);
            var match = lists.GetValueOrDefault(part.List);
            return part.Opaque && match != FileMatch.No ? FileMatch.Maybe : match;
        }

        for (var i = 0; i < _operations.Length; i++)
        {
            var operation = _operations[i];
            var known = lists.GetValueOrDefault(operation.Type);
            if (operation.Remove.Length > 0 && known != FileMatch.No)
            {
                var removed = operation.Remove.Max(Test);
                if (removed != FileMatch.No)
                    known = lists[operation.Type] = removed == FileMatch.Yes ? FileMatch.No : FileMatch.Maybe;
            }
            var isSource = operation.Type.Equals("Compile", StringComparison.OrdinalIgnoreCase);
            for (var j = 0; j < operation.Include.Length; j++)
            {
                var part = operation.Include[j];
                var match = Test(part);
                if (match == FileMatch.No || operation.Exclude.Length > 0 && operation.Exclude.Max(Test) is var excluded && excluded == FileMatch.Yes)
                    continue;
                if (operation.Exclude.Length > 0 && operation.Exclude.Max(Test) == FileMatch.Maybe)
                    match = FileMatch.Maybe;
                // Дважды добавленный исходник SDK считает ошибкой, а порядок файлов из другого списка здесь не известен.
                if (isSource && (known != FileMatch.No || part.Pattern is null))
                    match = FileMatch.Maybe;
                known = lists[operation.Type] = match > known || isSource ? match : known;
                if (isSource)
                    source = new Source(match, (i, j), part.Pattern?.Argument(path) ?? "");
            }
        }
        return (lists, source with { Match = lists.GetValueOrDefault("Compile") });
    }

    /// <summary>Важен ли список для компилятора. Про списки из SDK известно, что остальные до csc не доходят.</summary>
    public bool Matters(string type, string path)
    {
        if (type.Equals("Compile", StringComparison.OrdinalIgnoreCase))
            return false;
        if (type is "None" or "Content")
            // Razor и привязанные к нему стили берутся из этих списков.
            return _inputs.Mentioned.Contains(type) || path.Contains(".cshtml", StringComparison.OrdinalIgnoreCase) || path.Contains(".razor", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/app.config", StringComparison.OrdinalIgnoreCase);
        return !(type.StartsWith('_') || type is "UpToDateCheckInput" or "Watch") || _operations.Any(o => o.Type == type && !o.Sdk);
    }

    /// <summary>Аргументы с исходниками, которые проект выбрал бы из этих файлов, или null, если это знает только MSBuild.</summary>
    public string[]? Sources(string[] args, PlanFiles files, string intermediate)
    {
        if (_inputs.Uncertain is not null)
            return null;
        var chosen = new Dictionary<string, Source>(StringComparer.Ordinal);
        foreach (var path in Candidates(files))
        {
            var source = Evaluate(path).Source;
            if (source.Match == FileMatch.Maybe || source.Match == FileMatch.Yes && !IsPlain(path))
                return null;
            if (source.Match == FileMatch.Yes)
                chosen[path] = source;
        }

        // Известные модели исходники стоят в аргументах подряд. Остальные создал MSBuild или они лежат вне worktree.
        int first = -1, last = -1;
        for (var i = 0; i < args.Length; i++)
        {
            if (!IsSource(args[i]))
                continue;
            var path = FilePattern.Normalize(args[i], Directory);
            if (path.StartsWith(intermediate, StringComparison.Ordinal) || !path.StartsWith(ProjectPlans.RootMark + "/", StringComparison.Ordinal))
                continue;
            if (first < 0)
                first = i;
            else if (last != i - 1)
                return null;
            last = i;
        }
        // Куда встанет первый исходник, заранее не известно.
        if (first < 0 || chosen.Count == 0)
            return first < 0 && chosen.Count == 0 ? args : null;
        // Порядок файлов в папке у каждого worktree свой, а план общий: внутри одной маски файлы идут по алфавиту.
        return
        [
            .. args[..first],
            .. chosen.OrderBy(pair => pair.Value.Order).ThenBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value.Argument),
            .. args[(last + 1)..],
        ];
    }

    /// <summary>Файлы настроек анализа, которые компилятор получил бы из папок над исходниками.</summary>
    public HashSet<string> Configs(PlanFiles files)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in Candidates(files).Where(path => Evaluate(path).Source.Match != FileMatch.No))
        {
            for (var directory = path; directory.LastIndexOf('/') is > 0 and var slash && seen.Add(directory = directory[..slash]);)
                result.UnionWith(PlanFiles.ConfigNames.Select(name => directory + "/" + name).Where(files.Contains));
        }
        return result;
    }

    private IEnumerable<string> Candidates(PlanFiles files)
    {
        var patterns = _operations.Where(o => o.Type.Equals("Compile", StringComparison.OrdinalIgnoreCase))
            .SelectMany(o => o.Include).Select(part => part.Pattern).OfType<FilePattern>().ToArray();
        // Путь без маски попадает в аргументы, даже если файла нет.
        return patterns.Where(p => p.IsLiteral).Select(p => p.Fixed)
            .Concat(patterns.Where(p => !p.IsLiteral).Select(p => p.Fixed).Distinct(StringComparer.Ordinal).SelectMany(files.Under))
            .Distinct(StringComparer.Ordinal);
    }

    /// <summary>MSBuild по-своему записывает имена со знаками вроде «%» и «;».</summary>
    private static bool IsPlain(string path) =>
        !path.AsSpan(ProjectPlans.RootMark.Length).ContainsAny("%;*?$@'\"=,") && !path.Any(char.IsControl);

    /// <summary>На macOS и Linux полный путь к исходнику начинается так же, как параметр.</summary>
    public static bool IsSource(string arg)
    {
        if (!arg.StartsWith('/'))
            return true;
        var slash = arg.IndexOf('/', 1);
        var colon = arg.IndexOf(':');
        return slash > 0 && (colon < 0 || slash < colon);
    }
}

/// <summary>Файлы worktree, от которых зависит план: все пути и хеши проектных файлов.</summary>
internal sealed class PlanFiles
{
    public static readonly string[] ConfigNames = [".editorconfig", ".globalconfig"];

    private readonly HashSet<string> _set;

    public PlanFiles(IEnumerable<string> paths, IReadOnlyDictionary<string, string> hashes)
    {
        Paths = [.. paths.Order(StringComparer.Ordinal)];
        Hashes = hashes;
        _set = new HashSet<string>(Paths, StringComparer.Ordinal);
    }

    public string[] Paths { get; }

    public IReadOnlyDictionary<string, string> Hashes { get; }

    public bool Contains(string path) => _set.Contains(path);

    public bool IsSame(PlanFiles other) => Paths.AsSpan().SequenceEqual(other.Paths) && Difference(other).Changed.Count == 0;

    public IEnumerable<string> Under(string directory)
    {
        var prefix = directory + "/";
        var index = Array.BinarySearch(Paths, prefix, StringComparer.Ordinal);
        for (index = index < 0 ? ~index : index; index < Paths.Length && Paths[index].StartsWith(prefix, StringComparison.Ordinal); index++)
            yield return Paths[index];
    }

    public static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    public static string DirectoryOf(string path) => path[..Math.Max(path.LastIndexOf('/'), 0)];

    /// <summary>Файлы, которые появились, исчезли или изменились по содержимому.</summary>
    public (List<string> Added, List<string> Removed, List<string> Changed) Difference(PlanFiles next) =>
        ([.. next.Paths.Where(path => !_set.Contains(path))], [.. Paths.Where(path => !next._set.Contains(path))],
            [.. next.Hashes.Where(pair => Hashes.TryGetValue(pair.Key, out var hash) && hash != pair.Value).Select(pair => pair.Key)]);

    public byte[] Write()
    {
        using var stream = new MemoryStream();
        using (var writer = new StreamWriter(new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionLevel.Fastest)))
        {
            foreach (var path in Paths)
                writer.Write(Hashes.TryGetValue(path, out var hash) ? $"{path}\t{hash}\n" : path + "\n");
        }
        return stream.ToArray();
    }

    public static PlanFiles Read(byte[] content)
    {
        using var reader = new StreamReader(new System.IO.Compression.GZipStream(new MemoryStream(content), System.IO.Compression.CompressionMode.Decompress));
        var paths = new List<string>();
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            var tab = line.IndexOf('\t');
            paths.Add(tab < 0 ? line : line[..tab]);
            if (tab > 0)
                hashes[line[..tab]] = line[(tab + 1)..];
        }
        return new PlanFiles(paths, hashes);
    }
}
