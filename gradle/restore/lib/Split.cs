// Куда ушло время сборки: части по журналу операций Gradle и «наше или чужое» по профилю JFR.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class Operations
{
    /// <summary>Части в порядке старшинства: момент, когда идёт несколько операций, достаётся первой из них. Сумма частей равна времени сборки.</summary>
    private static readonly (string Part, Func<string, string, bool> Is)[] Parts =
    [
        ("download", (name, details) => details.Contains("ExternalResource", StringComparison.Ordinal) && IsArtifact(name)),
        ("metadata", (name, details) => details.Contains("ExternalResource", StringComparison.Ordinal)),
        ("instrument", (name, _) => name.Contains("nstrument", StringComparison.Ordinal)),
        ("transform", (name, details) => details.Contains("Transform", StringComparison.Ordinal) || name.StartsWith("Execute transform", StringComparison.Ordinal)),
        ("graph", (_, details) => details.Contains("ResolveConfigurationDependencies", StringComparison.Ordinal) || details.Contains("ResolveConfigurationResolution", StringComparison.Ordinal)),
        ("files", (name, _) => name.StartsWith("Resolve files of", StringComparison.Ordinal)),
        ("scripts", (name, _) => name.StartsWith("Compile ", StringComparison.Ordinal) || name.Contains("script compilation", StringComparison.Ordinal)),
        ("configure", (name, _) => name is "Configure build" or "Load build" || name.StartsWith("Evaluate settings", StringComparison.Ordinal)),
        ("cache", (name, _) => name.Contains("configuration cache", StringComparison.OrdinalIgnoreCase)),
        ("rest", (name, _) => name == "Run build"),
    ];

    public static readonly string[] Names = [.. Parts.Select(p => p.Part)];

    private static bool IsArtifact(string name) => !Regex.IsMatch(name, @"\.(pom|module|xml|sha1|sha256|sha512|md5|asc)\b");

    public static Dictionary<string, double> Read(string file)
    {
        var started = new Dictionary<long, (int Part, long Start)>();
        var edges = new List<(long Time, int Part, int Sign)>();
        foreach (var line in File.ReadLines(file))
        {
            if (!line.Contains("\"startTime\"", StringComparison.Ordinal) && !line.Contains("\"endTime\"", StringComparison.Ordinal))
                continue;
            using var node = JsonDocument.Parse(line);
            var root = node.RootElement;
            var id = root.GetProperty("id").GetInt64();
            if (root.TryGetProperty("startTime", out var start))
            {
                var name = root.GetProperty("displayName").GetString()!;
                var details = root.TryGetProperty("detailsClassName", out var type) ? type.GetString() ?? "" : "";
                var part = Array.FindIndex(Parts, p => p.Is(name, details));
                if (part >= 0)
                    started[id] = (part, start.GetInt64());
            }
            else if (started.Remove(id, out var known))
            {
                edges.Add((known.Start, known.Part, 1));
                edges.Add((root.GetProperty("endTime").GetInt64(), known.Part, -1));
            }
        }
        var active = new int[Parts.Length];
        var spent = new double[Parts.Length];
        long before = 0;
        foreach (var (time, part, sign) in edges.OrderBy(e => e.Time))
        {
            var first = Array.FindIndex(active, a => a > 0);
            if (first >= 0)
                spent[first] += (time - before) / 1000.0;
            before = time;
            active[part] += sign;
        }
        return Names.Zip(spent).ToDictionary(p => p.First, p => p.Second);
    }
}

/// <summary>На что ушло время, пока Gradle ждал описания и файлы: журнал операций Gradle, сложенный с журналом зеркала.</summary>
internal static class Waits
{
    /// <summary>
    /// Части в порядке старшинства, как и у Operations. late — вопрос ещё не дошёл до источника: запуск нашего демона, соединение, очередь;
    /// trip — задержка первого ответа, redirect — задержка после переадресации, body — байты,
    /// ready — источник уже ответил, и остались передача ответа Gradle и запись в его кэш.
    /// </summary>
    public static readonly string[] Names = ["late", "trip", "redirect", "body", "ready"];

    /// <summary>Адрес, который узнаётся и после переадресации на другой узел: имя, версия и файл.</summary>
    private static string Key(string address) => string.Join('/', address.Split('/').TakeLast(3));

    /// <param name="requests">Строки зеркала: узел, путь, байты, начало, конец, код.</param>
    /// <returns>Секунды по частям; сколько адресов источник услышал не раньше вопроса самого Gradle; сколько ещё были в пути.</returns>
    public static (Dictionary<string, double> Spent, int First, int OnTheWay) Read(string file, string[][] requests, int latency)
    {
        var legs = requests.Select(r => (Address: r[0] + r[1], From: long.Parse(r[3], CultureInfo.InvariantCulture), To: long.Parse(r[4], CultureInfo.InvariantCulture), IsMoved: r[5].StartsWith('3') && r[5] != "304"))
            .OrderBy(r => r.From).ToArray();
        var byAddress = legs.ToLookup(l => l.Address);
        var byKey = legs.ToLookup(l => Key(l.Address));
        var started = new Dictionary<long, (string Address, long Start)>();
        var edges = new List<(long Time, int Part, int Sign)>();
        var (first, onTheWay) = (0, 0);
        void Add(long from, long to, int part)
        {
            if (to > from)
                edges.AddRange([(from, part, 1), (to, part, -1)]);
        }
        foreach (var line in File.ReadLines(file).Where(l => l.Contains("\"startTime\"", StringComparison.Ordinal) || l.Contains("\"endTime\"", StringComparison.Ordinal)))
        {
            using var node = JsonDocument.Parse(line);
            var root = node.RootElement;
            var id = root.GetProperty("id").GetInt64();
            if (root.TryGetProperty("startTime", out var start))
            {
                if (root.TryGetProperty("detailsClassName", out var type) && (type.GetString() ?? "").Contains("ExternalResource", StringComparison.Ordinal))
                    started[id] = (root.GetProperty("details").GetProperty("location").GetString()!.Split("://")[^1], start.GetInt64());
                continue;
            }
            if (!started.Remove(id, out var asked))
                continue;
            var end = root.GetProperty("endTime").GetInt64();
            var at = asked.Start;
            var way = byAddress[asked.Address].Take(1).ToArray();
            if (way.Any(l => l.IsMoved))
                way = [.. way, .. byKey[Key(asked.Address)].Where(l => l.Address != asked.Address && l.From >= way[0].From)];
            if (way.Length > 0 && way[0].From >= asked.Start)
                first++;
            else if (way.Length > 0 && way[^1].To > asked.Start)
                onTheWay++;
            foreach (var (leg, index) in way.Select((l, i) => (l, i)).TakeWhile(l => l.l.From < end))
            {
                void Until(long time, int part)
                {
                    Add(at, Math.Min(time, end), part);
                    at = Math.Max(at, Math.Min(time, end));
                }
                Until(leg.From, 0);
                // Таймер зеркала просыпается на миллисекунду позже.
                Until(Math.Min(leg.To, leg.From + latency + 1), index == 0 ? 1 : 2);
                Until(leg.To, 3);
            }
            Add(at, end, 4);
        }
        var active = new int[Names.Length];
        var spent = new double[Names.Length];
        long before = 0;
        foreach (var (time, part, sign) in edges.OrderBy(e => e.Time))
        {
            var current = Array.FindIndex(active, a => a > 0);
            if (current >= 0)
                spent[current] += (time - before) / 1000.0;
            before = time;
            active[part] += sign;
        }
        return (Names.Zip(spent).ToDictionary(p => p.First, p => p.Second), first, onTheWay);
    }
}

/// <summary>Доля времени процессора по хозяину: ours — Gradle, JVM и повторы, theirs — код скриптов и плагинов.</summary>
/// <param name="Owner">ours или theirs.</param>
/// <param name="What">Для ours — причина, для theirs — плагин или скрипт.</param>
internal sealed record Share(string Owner, string What, int Samples);

internal static class Profile
{
    /// <summary>
    /// Хозяин отсчёта — ближайший к вершине кадр не из JDK и не из языка (Groovy, Kotlin). Код плагина или скрипта чужой,
    /// но интерпретируемый кадр, загрузка классов и связывание вызовов остаются нашими: медленным этот код делает JVM, а не автор плагина.
    /// </summary>
    public static List<Share> Read(string jfr)
    {
        var tool = Path.Combine(Lab.Jdk("25"), "bin", "jfr");
        var counts = new Dictionary<(string, string), int>();
        using var print = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(tool, ["print", "--json", "--stack-depth", "256", "--events", "jdk.ExecutionSample", jfr]) { RedirectStandardOutput = true })!;
        // Запись большого проекта — гигабайты JSON, поэтому событие разбирается, как только дочитано. Каждое начинается строкой с "type" на своём отступе.
        const string Start = "      \"type\": \"jdk.ExecutionSample\"";
        var text = new System.Text.StringBuilder();
        void Count()
        {
            if (text.Length == 0)
                return;
            // После события идёт его хвост: «}, {» или конец списка.
            var end = text.ToString().LastIndexOf("\n    }", StringComparison.Ordinal);
            using var document = JsonDocument.Parse("{" + text.ToString(0, end) + "}");
            text.Clear();
            var trace = document.RootElement.GetProperty("values").GetProperty("stackTrace");
            if (trace.ValueKind != JsonValueKind.Object || trace.GetProperty("frames").GetArrayLength() == 0)
                return;
            var key = Owner([.. trace.GetProperty("frames").EnumerateArray().Select(Frame)]);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        while (print.StandardOutput.ReadLine() is { } line)
        {
            if (line.StartsWith(Start, StringComparison.Ordinal))
            {
                Count();
                text.Append(line).Append('\n');
            }
            else if (text.Length > 0)
                text.Append(line).Append('\n');
        }
        Count();
        print.WaitForExit();
        if (print.ExitCode != 0)
            throw new Refusal($"{jfr}: jfr print, код {print.ExitCode}");
        return [.. counts.OrderByDescending(c => c.Value).Select(c => new Share(c.Key.Item1, c.Key.Item2, c.Value))];
    }

    private readonly record struct Call(string Type, string Method, string Loader, bool IsInterpreted);

    private static Call Frame(JsonElement frame)
    {
        var method = frame.GetProperty("method");
        var type = method.GetProperty("type");
        // Имён у загрузчиков Gradle нет, но их классы разные: у плагинов свой, у скриптов свой.
        var loader = type.TryGetProperty("classLoader", out var it) && it.ValueKind == JsonValueKind.Object && it.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.Object
            ? kind.GetProperty("name").GetString() ?? "" : "";
        return new(type.GetProperty("name").GetString()!.Replace('/', '.'), method.GetProperty("name").GetString()!, loader, frame.GetProperty("type").GetString() == "Interpreted");
    }

    private static readonly string[] Runtime = ["java.", "javax.", "jdk.", "sun.", "groovy.", "org.codehaus.groovy.", "org.apache.groovy.", "kotlin.", "kotlinx.", "com.sun."];

    private static (string, string) Owner(Call[] calls)
    {
        if (calls.Any(c => c.Method is "loadClass" or "defineClass" or "defineClass1" && c.Type.Contains("Loader", StringComparison.Ordinal)))
            return ("ours", "class loading");
        if (calls.Take(40).Any(c => c.Type.StartsWith("java.lang.invoke.", StringComparison.Ordinal) && (c.Method.StartsWith("link", StringComparison.Ordinal) || c.Method == "makeImpl")))
            return ("ours", "call site linking");
        if (calls.Any(c => c.Type.StartsWith("org.codehaus.groovy.control.", StringComparison.Ordinal) || c.Type.StartsWith("org.jetbrains.kotlin.cli.", StringComparison.Ordinal)))
            return ("ours", "compiling build scripts");
        var at = Array.FindIndex(calls, c => !Runtime.Any(r => c.Type.StartsWith(r, StringComparison.Ordinal)));
        if (at < 0)
            return ("ours", "JVM");
        var owner = calls[at];
        // Наш init-скрипт — это сам замер, а не проект.
        if (owner.Type.StartsWith("resolve_init_", StringComparison.Ordinal) || owner.Type.StartsWith("SfahResolve", StringComparison.Ordinal))
            return ("lab", "resolve.init.gradle");
        if (!IsForeign(owner))
            return ("ours", owner.Type.Contains(".ivyservice.", StringComparison.Ordinal) || owner.Type.Contains(".artifacts.", StringComparison.Ordinal) || owner.Type.Contains(".resource.", StringComparison.Ordinal) ? "dependency resolution"
                : owner.IsInterpreted ? "Gradle, interpreted" : "Gradle, compiled");
        return owner.IsInterpreted ? ("ours", "plugin code, interpreted") : ("theirs", Name(owner));
    }

    private static bool IsForeign(Call call) => call.Loader.EndsWith("InstrumentingVisitableURLClassLoader", StringComparison.Ordinal) || call.Loader.EndsWith("ScriptClassLoader", StringComparison.Ordinal);

    /// <summary>Чем назвать хозяина агенту: скрипт или первые три части пакета плагина.</summary>
    private static string Name(Call call) => call.Type.Contains('.', StringComparison.Ordinal) ? string.Join('.', call.Type.Split('.').SkipLast(1).Take(3)) : call.Type.Split('$')[0];
}
