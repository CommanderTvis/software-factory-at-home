// Один случай: несколько worktree с одними и теми же файлами, несколько вопросов о них и случайные правки, в том числе посреди вопроса.
using System.Text;

namespace Against;

internal sealed class Case : IDisposable
{
    // Что лежит в каждом worktree и есть ли файл с самого начала.
    private static readonly (string Path, bool Exists)[] Pool =
    [
        ("P/A.cs", true), ("P/B.cs", true), ("P/sub/C.cs", true), ("P/obj/Gen.cs", true), ("P/obj/P.AssemblyInfo.cs", true), ("P/page.razor", true),
        ("P/docs.xml", true), ("P/sub/docs.xml", false), ("P/more.xml", true), ("P/sub/more.xml", false), ("P/late/x.xml", false),
        ("P/data.txt", true), ("P/web.config", true), (".editorconfig", true), ("P/obj/P.editorconfig", true), ("P/res.bin", true), ("P/other.bin", true),
        ("P/main.ruleset", true), ("P/inner.ruleset", true), ("P/deeper.ruleset", false), ("P/key.snk", true), ("P/obj/key.snk", false),
        ("P/app.ico", true), ("P/app.manifest", true), ("P/app.res", true), ("P/obj/P.sourcelink.json", true), ("lib/ext.dll", true), ("P/ext.dll", false), ("lib/an.dll", true),
    ];

    private static readonly string[] Actions = ["Error", "Hidden", "Info", "None"];

    private readonly Random _random;
    private readonly string _folder;
    private readonly string[] _roots;
    private readonly Question[] _questions;
    private readonly Dictionary<string, string[]> _features = new(StringComparer.Ordinal);
    private readonly Disk _disk = new();
    private readonly Host _host;
    private readonly Model _model = new();
    private readonly Dictionary<string, ulong> _numbers = new(StringComparer.Ordinal);
    private readonly List<string> _names = [];
    private readonly List<string> _log = [];

    // В тихом случае диск меняется только вокруг работы компилятора: каждый ключ взят в один миг, и решения можно сравнить с моделью.
    // В шумном он меняется и посреди ключа, а проверка из нескольких вопросов смотрит на файлы один раз.
    private readonly bool _isQuiet;

    public int Asked { get; private set; }
    public int Ready { get; private set; }
    public int Compared { get; private set; }
    public int ModelOnly { get; private set; }

    /// <summary>Первое расхождение и то, что было перед ним.</summary>
    public string? Mistake { get; private set; }

    public Case(string folder, int seed, string? fault)
    {
        _random = new Random(seed);
        _folder = folder;
        _isQuiet = seed % 2 == 0;
        // Имя одного — начало имени другого, третий лежит на другой глубине.
        _roots = [folder + "/tree", folder + "/tree-2", folder + "/deep/tree"];
        _host = new Host(folder + "/cache", fault);
        foreach (var (path, _) in Pool.Where(one => one.Path.EndsWith(".cs", StringComparison.Ordinal)))
            _features[path] = [.. Features(path)];
        foreach (var path in new[] { "P/data.txt", "P/web.config" })
            _features[path] = Chance(3) ? ["{root}/P"] : Chance(6) ? ["{first}/P"] : [];
        foreach (var root in _roots)
        {
            foreach (var (path, _) in Pool.Where(one => one.Exists))
                _disk.Write($"{root}/{path}", Make(path, 0, root), keepsTime: false, replaces: false);
        }
        foreach (var name in new[] { "pk.dll", "an.dll" })
            _disk.Write($"{folder}/packages/{name}", Make(name, 0, folder), keepsTime: false, replaces: false);
        _questions = [Invent(), Invent(), Invent()];
    }

    public void Dispose() => _model.Dispose();

    private bool Chance(int of) => _random.Next(of) == 0;

    private T Any<T>(IReadOnlyList<T> list) => list[_random.Next(list.Count)];

    private IEnumerable<string> Features(string path)
    {
        if (Chance(10))
            yield return "[assembly: System.Reflection.AssemblyKeyFile(\"key.snk\")]";
        if (Chance(3))
            yield return "#warning text";
        if (Chance(12))
            yield return "#warning see {first}/readme";
        if (Chance(8))
            yield return Any(["#line 3 \"page.razor\"", "#line 3 \"../../tree-2/P/page.razor\"", "#line 3 \"{first}/P/page.razor\""]);
        if (path.Contains("/obj/", StringComparison.Ordinal))
        {
            if (Chance(3))
                yield return "#line 3 \"{root}/P/page.razor\"";
            if (Chance(5))
                yield return "#warning made in {root}/P";
            if (Chance(3))
                yield return "// {root}/P";
        }
        if (Chance(3))
            yield return "// caller";
        if (Chance(5))
            yield return "class Decoy { string Text = \"<include file='late/y.xml'\"; }";
        if (Chance(2))
            yield return $"/// <include file='{Any(["docs.xml", "docs.xml", "late/x.xml", "more.xml"])}' path='doc/*'/>";
    }

    /// <summary>Содержимое номер <paramref name="n"/> из четырёх, поэтому прежние диски возвращаются. Чаще всего длина у них одна.</summary>
    private byte[] Make(string path, int n, string root)
    {
        var features = _features.GetValueOrDefault(path, []);
        var said = string.Join('\n', features.Take(n < 2 ? features.Length : features.Length - 1)).Replace("{root}", root, StringComparison.Ordinal).Replace("{first}", _roots[0], StringComparison.Ordinal);
        var name = Path.GetFileNameWithoutExtension(path);
        var text = Path.GetExtension(path) switch
        {
            ".cs" => $"{said}\nclass {name.Replace('.', '_')}{n} {{ }}\n",
            ".xml" => $"<doc n='{n}'>{(name == "docs" && n < 2 ? "<include file='more.xml' path='doc/*'/>" : "")}</doc>",
            ".ruleset" => $"<RuleSet Name=\"r\" ToolsVersion=\"15.0\">{(name == "main" ? Include("inner") : name == "inner" && n < 2 ? Include("deeper") : "")}"
                + $"<Rules AnalyzerId=\"Microsoft.CodeAnalysis.CSharp\" RuleNamespace=\"Microsoft.CodeAnalysis.CSharp\"><Rule Id=\"CS0168\" Action=\"{Actions[n]}\" /></Rules></RuleSet>",
            ".editorconfig" when name == "P" => $"is_global = true\nbuild_property.level = {n}\nbuild_property.projectdir = {root}/P\n",
            ".editorconfig" => $"root = true\n[*.cs]\nlevel = {n}\n",
            // Номера 2 и 3 отличаются только меткой порядка байтов.
            ".config" => $"{(n == 3 ? "\uFEFF" : "")}<configuration n='{Math.Min(n, 2)}' />{said}\n",
            ".dll" when name == "an" => $"analyzer {n} {(n % 2 == 0 ? "curious" : "calm...")}",
            ".json" => $"{{\"documents\":{{\"{root}/*\":\"https://example.org/{n}/*\"}}}}",
            _ => $"content {n}\n{said}",
        };
        return Encoding.UTF8.GetBytes(text);

        static string Include(string path) => $"<Include Path=\"{path}.ruleset\" Action=\"Default\" />";
    }

    private Question Invent()
    {
        string[] Some(int of, params string[] all) => [.. all.Where(_ => Chance(of))];
        string? Maybe(int of, string path) => Chance(of) ? path : null;
        var pdb = Any([Pdb.None, Pdb.Portable, Pdb.Embedded]);
        var hasAnalyzers = Chance(2);
        var question = new Question
        {
            Check = Chance(2), Define = _random.Next(2), Pdb = pdb, Map = Any([Map.None, Map.Root, Map.Root, Map.Parent, Map.Inside]),
            Sources = ["A.cs", .. Some(2, "B.cs", "sub/C.cs", "obj/Gen.cs", "obj/P.AssemblyInfo.cs")],
            References = [_folder + "/packages/pk.dll", .. Some(3, "ext.dll")], Library = "../lib",
            Analyzers = hasAnalyzers ? [Any(["../lib/an.dll", _folder + "/packages/an.dll"])] : [],
            Additional = hasAnalyzers ? Some(2, "data.txt", "web.config") : Some(6, "data.txt"),
            Configs = Some(2, "../.editorconfig", "obj/P.editorconfig"),
            Embedded = pdb == Pdb.None ? [] : Some(3, "A.cs", "data.txt", "web.config", "obj/Gen.cs"),
            Resources = Some(3, "res.bin", "other.bin"),
            RuleSet = Maybe(3, "main.ruleset"), KeyFile = Maybe(5, "key.snk"), SourceLink = pdb == Pdb.None ? null : Maybe(4, "obj/P.sourcelink.json"),
            Icon = Maybe(6, "app.ico"), Manifest = Maybe(6, "app.manifest"), Documentation = Maybe(2, "obj/P.xml"),
        };
        // Готовые ресурсы Win32 вместе со значком и манифестом csc не принимает.
        return question is { Icon: null, Manifest: null } ? question with { Win32 = Maybe(6, "app.res") } : question;
    }

    /// <summary>Правки, вопрос, иногда тот же вопрос ещё раз: ответ, записанный зря, виден сразу.</summary>
    public void Step()
    {
        for (var count = _random.Next(3); count > 0; count--)
            Edit();
        var root = Any(_roots);
        var question = Any(_questions);
        var files = question.Check ? _host.Look() : null;
        Ask(question, root, files, isRestless: Chance(2), isContinued: false);
        if (Chance(2))
            Ask(question, Chance(4) ? Any(_roots) : root, question.Check ? _host.Look() : null, isRestless: false, isContinued: false);
        else if (!_isQuiet && files is not null && Any(_questions) is { Check: true } another)
            Ask(another, root, files, isRestless: false, isContinued: true);
    }

    private void Edit()
    {
        var root = Any(_roots);
        var (path, exists) = Any(Pool);
        switch (_random.Next(8))
        {
            case 0:
                var other = Any(_roots);
                _log.Add($"{Short(root)} становится как {Short(other)}");
                foreach (var (one, _) in Pool)
                    Put($"{root}/{one}", _disk.Read($"{other}/{one}") is { } content ? IsMade(one) ? Move(content, other, root) : content : null);
                break;
            case 1:
                var n = _random.Next(4);
                foreach (var one in _roots)
                    Put($"{one}/{path}", Make(path, n, one));
                break;
            case 2 when !exists || path.EndsWith("inner.ruleset", StringComparison.Ordinal) || path.EndsWith(".xml", StringComparison.Ordinal):
                Put($"{root}/{path}", null);
                break;
            case 3:
                // Переименование приносит и прежнее время записи, и чужое содержимое.
                var (from, to) = Any([("P/B.cs", "P/A.cs"), ("P/other.bin", "P/res.bin"), ("P/more.xml", "P/docs.xml"), ("P/docs.xml", "P/sub/docs.xml"), ("lib/ext.dll", "P/ext.dll")]);
                if (!_disk.Has($"{root}/{from}"))
                    break;
                _log.Add($"{Short(root)}: {from} переименован в {to}");
                _disk.Move($"{root}/{from}", $"{root}/{to}");
                Put($"{root}/{from}", Make(from, _random.Next(4), root));
                break;
            default:
                Put($"{root}/{path}", Make(path, _random.Next(4), root));
                break;
        }
    }

    /// <summary>Файл записал MSBuild, и он называет свой worktree. Остальное в коммите одно и то же.</summary>
    private static bool IsMade(string path) => path.Contains("/obj/", StringComparison.Ordinal);

    private static byte[] Move(byte[] content, string from, string to) =>
        Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(content).Replace(from, to, StringComparison.Ordinal));

    private void Put(string path, byte[]? content)
    {
        var isSame = Disk.Same(_disk.Read(path), content);
        if (isSame && (content is null || !Chance(8)))
            return;
        if (content is null)
            _disk.Delete(path);
        else
            _disk.Write(path, content, keepsTime: Chance(2), replaces: Chance(3));
        _log.Add($"{Short(path)} = {(content is null ? "нет" : isSame ? "то же" : Encoding.UTF8.GetString(content).Replace('\n', '|'))}");
    }

    private string Short(string text) => text.Replace(_folder + "/", "", StringComparison.Ordinal);

    private void Ask(Question question, string root, Sfah.Worker.CheckedFiles? files, bool isRestless, bool isContinued)
    {
        Asked++;
        _log.Add($"вопрос {Short(root)}: {Short(string.Join(' ', question.Args(root)))}{(question.Check ? " (проверка)" : "")}");
        if (!isContinued)
            _disk.Begin();
        var events = isRestless ? Plan(question, root) : new Queue<(int At, Action Change)>();
        var tick = 0;
        void Pass()
        {
            tick++;
            while (events.TryPeek(out var next) && next.At <= tick)
                events.Dequeue().Change();
        }

        Named? before = _isQuiet ? KeyOf(question, root) : null, after = null;
        var known = before is { } first ? first.Ours.Select(key => _model.Find(first.Question, key)).FirstOrDefault(found => found is not null) : null;
        if (known is { } number && _names[(int)number].Replace("\u0002", root, StringComparison.Ordinal) != question.Run(root, _disk.Read).Flat())
            throw new InvalidOperationException($"{_folder}: ошиблась сама модель");
        if (!_isQuiet)
            Sfah.Worker.File.Before = Pass;
        (Answer Answer, bool IsReady, bool HasKey) given;
        try
        {
            given = _host.Ask(question, root, files, () => question.Run(root, path =>
            {
                Pass();
                return _disk.Read(path);
            }), () =>
            {
                Pass();
                after = _isQuiet ? KeyOf(question, root) : null;
            });
        }
        finally
        {
            Sfah.Worker.File.Before = null;
        }

        _log.Add(given.IsReady ? "  готовый ответ" : given.HasKey ? "  посчитан" : "  посчитан, ключа нет");
        if (given.IsReady)
        {
            Ready++;
            if (!_disk.Seen().Any(disk => question.Run(root, disk).Says(given.Answer)))
                Report("готовый ответ не тот, что с нуля", question.Run(root, _disk.Read), given.Answer);
        }
        if (before is not { } asked || !given.HasKey)
            return;
        Compared++;
        if (known is not null)
            ModelOnly += given.IsReady ? 0 : 1;
        else if (given.IsReady)
            Report("готовый ответ там, где у модели его нет", question.Run(root, _disk.Read), given.Answer);
        else if (after is { } later && given.Answer.IsGood)
            _model.Ask(asked.Question, asked.Mine, later.Mine, Number(given.Answer.Template(root)));
    }

    private void Report(string what, Answer expected, Answer given)
    {
        if (Mistake is not null)
            return;
        var (a, b) = (Short(expected.Flat()).Split('\n', '\u0001'), Short(given.Flat()).Split('\n', '\u0001'));
        Mistake = $"{what}\n{string.Join('\n', _log.TakeLast(12))}\nс нуля, чего нет в ответе:\n  {string.Join("\n  ", a.Except(b))}\nв ответе, чего нет с нуля:\n  {string.Join("\n  ", b.Except(a))}";
    }

    /// <summary>Что случится, пока вопрос ждёт ответа: чаще всего файл изменится и вернётся.</summary>
    private Queue<(int At, Action Change)> Plan(Question question, string root)
    {
        var read = new List<string>();
        question.Run(root, path =>
        {
            read.Add(path);
            return _disk.Read(path);
        });
        string[] own = [.. Pool.Select(one => one.Path).Where(path => read.Contains($"{root}/{path}"))];
        // В шумном случае чтений больше: их делают и оба ключа.
        var length = read.Count * (_isQuiet ? 1 : 3) + 2;
        var events = new List<(int At, Action Change)>();
        for (var count = _random.Next(1, 3); count > 0; count--)
        {
            var name = Any(own);
            var path = $"{root}/{name}";
            var old = _disk.Read(path);
            var changed = old is not null && Chance(6) ? null : Make(name, _random.Next(4), root);
            var at = _random.Next(length);
            events.Add((at, () => Put(path, changed)));
            if (!Chance(4))
                events.Add((at + 1 + _random.Next(Chance(2) ? 4 : length), () => Put(path, old)));
        }
        return new Queue<(int, Action)>(events.OrderBy(one => one.At));
    }

    private ulong Number(string text)
    {
        if (!_numbers.TryGetValue(text, out var number))
        {
            _numbers[text] = number = (ulong)_names.Count;
            _names.Add(text);
        }
        return number;
    }

    /// <param name="Mine">Файлы, их содержимое и времена, а в конце те места, которым годится ответ, посчитанный здесь.</param>
    /// <param name="Ours">Те же файлы со всеми наборами мест, среди которых есть это.</param>
    private readonly record struct Named(ulong Question, ulong[] Mine, ulong[][] Ours);

    /// <summary>
    /// Ключ модели на нынешнем диске: всё, что прочёл бы компилятор, в том числе файлы, которых нет. Содержимое, которое записал MSBuild,
    /// и настройки анализаторов названы без корня.
    /// </summary>
    private Named KeyOf(Question question, string root)
    {
        var read = new List<string>();
        var answer = question.Run(root, path =>
        {
            if (!read.Contains(path))
                read.Add(path);
            return _disk.Read(path);
        });
        bool IsPortable(string path) => (question.Check || !question.Embedded.Any(one => Path.GetFullPath(one, Question.Folder(root)) == path))
            && (path.EndsWith("config", StringComparison.Ordinal) || path.EndsWith(".cs", StringComparison.Ordinal) && IsMade(path));
        var key = new List<ulong>();
        foreach (var path in read)
        {
            key.Add(Number("файл " + path.Replace(root + "/", "\u0002/", StringComparison.Ordinal)));
            key.Add(Number(_disk.Read(path) is not { } content ? "нет"
                : IsPortable(path) ? "текст " + new StreamReader(new MemoryStream(content)).ReadToEnd().Replace(root, "\u0002", StringComparison.Ordinal) : "байты " + Convert.ToBase64String(content)));
            key.Add(_disk.VersionOf(path));
        }
        // Кому годится этот ответ, если тот же диск перенести в другое место: например, всем, кроме worktree, который назвал автор.
        var template = answer.Template(root);
        string[] places = [.. _roots, _folder + "/some/where/else"];
        bool IsGoodFor(string other) => template.Replace("\u0002", other, StringComparison.Ordinal) == question.Run(other, path =>
        {
            if (!path.StartsWith(other + "/", StringComparison.Ordinal))
                return _disk.Read(path);
            var own = root + path[other.Length..];
            return _disk.Read(own) is { } content ? IsPortable(own) ? Move(content, root, other) : content : null;
        }).Flat();
        var good = places.Index().Sum(place => IsGoodFor(place.Item) ? 1 << place.Index : 0);
        var here = 1 << Array.IndexOf(places, root);
        ulong[] With(int set) => [.. key, Number("места"), Number($"места {set}"), 0];
        return new Named(Number(question.Name(root)), With(good), [.. Enumerable.Range(1, (1 << places.Length) - 1).Where(set => (set & here) != 0).Select(With)]);
    }
}
