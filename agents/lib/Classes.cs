// Правила из RULES.md в виде программы: какие вызовы — сборки и к какому классу относится каждая. Вход — только results/events.tsv.
using System.Globalization;
using System.Text.RegularExpressions;

internal sealed class Event(Dictionary<string, string> row)
{
    public string Session { get; } = row["session"];
    public int N { get; } = int.Parse(row["n"], CultureInfo.InvariantCulture);
    public double At { get; } = Number(row["at_s"]);
    public double Until { get; } = Number(row["until_s"]);
    public string Kind { get; } = row["kind"];
    public string Tool { get; } = row["tool"];
    public bool Background { get; } = row["background"] == "yes";
    public string Text { get; } = row["text"];
    public string Description { get; } = row["description"];
    public string Folder { get; } = row["folder"];
    public string Code { get; } = row["code"];
    public double Wall { get; } = Number(row["wall_s"]);
    public double Cpu { get; } = Number(row["cpu_s"]);
    public double Peak { get; } = Number(row["peak_mb"]);
    public string State { get; } = row["state"];
    public string After { get; } = row["state_after"];
    public string Tree { get; } = row["tree"];
    public string Cut { get; } = row["cut"];
    public string Nested { get; } = row["nested"];
    public bool Overlap { get; } = row.GetValueOrDefault("overlap") == "yes";
    public int Errors { get; } = (int)Number(row["errors"]);
    public string Codes { get; } = row["codes"];

    public static double Number(string text) => text.Length == 0 ? 0 : double.Parse(text, CultureInfo.InvariantCulture);
}

/// <param name="Target">Проект и параметры без шума: по ним узнаётся повтор той же сборки.</param>
internal sealed record Build(Event Call, Event? Command, string Verb, string Target, string Class, string Why, string Said, string Next, bool Unchanged, bool CompileFailed, string[] Cheaper);

internal static partial class Classes
{
    /// <summary>Столбцы builds.tsv.</summary>
    public static readonly string[] Columns = ["session", "n", "verb", "class", "why", "unchanged", "compile_failed", "code", "wall_s", "cpu_s", "peak_mb", "cheaper", "said", "described", "next", "command"];

    /// <summary>Строки builds.tsv: сборки каждого сеанса с их классами.</summary>
    public static object?[][] Rows(IGrouping<string, Event>[] sessions) =>
        sessions.SelectMany(s => Of([.. s], false).Select(b => (object?[])[s.Key, b.Call.N, b.Verb, b.Class, b.Why, b.Unchanged, b.CompileFailed, b.Call.Code, b.Call.Wall, b.Call.Cpu, b.Call.Peak, string.Join(", ", b.Cheaper), b.Said, b.Command?.Description, b.Next, Cut(b.Call.Text, 200)])).ToArray();

    public const string Needed = "needed", Doubtful = "doubtful", Repeated = "repeated", Checking = "only checking";

    public static List<Build> Of(IReadOnlyList<Event> events, bool typescript)
    {
        var builds = new List<Build>();
        var first = events.FirstOrDefault(e => e.Kind == "call")?.State ?? "";
        for (var i = 0; i < events.Count; i++)
        {
            var call = events[i];
            if (call.Kind != "call" || Verb(call, typescript) is not { } verb)
                continue;
            // Команды одного ответа записаны почти одновременно: своя та, в тексте которой есть этот вызов.
            var open = events.Where(e => e.Kind == "command" && e.At <= call.At && (e.Background || e.Until >= call.At - 0.5)).ToArray();
            var command = open.LastOrDefault(e => e.Text.Contains(string.Join(' ', call.Text.Split(' ').Take(3)))) ?? open.LastOrDefault();
            // Не дошло до компилятора: нет проекта, неверный параметр. Быстрее секунды MSBuild не доходит и до первого проекта.
            if (call.Code is not ("" or "0") && call.Wall is > 0 and < 1)
                continue;
            if (command is not null && call.Code is not ("" or "0") && Regex.IsMatch(command.Codes, @"MSB1\d{3}") && !command.Codes.Contains("CS"))
                continue;
            var target = Target(call);
            var later = events.Skip(i + 1).ToArray();
            var edit = NextEdit(call, later);
            // Команда с правкой могла сначала запустить собранное: такие вызовы видны по состоянию, оно ещё то же.
            var left = call.After == "" ? call.State : call.After;
            var before = later.TakeWhile(e => e != edit).Concat(edit is null ? [] : later.SkipWhile(e => e != edit).Where(e => e.Kind == "call" && e.At <= edit.Until && e.State == left && left != "")).ToArray();
            var ok = call.Code == "0";
            var unchanged = builds.Any(b => b.Call.Code == "0" && b.Call.After == call.State && b.Target == target && b.Call.State != "");
            var failed = !ok && command is not null && Regex.IsMatch(command.Codes, @"\b(?!MSB|NU|NETSDK|TESTERROR)[A-Z]+\d+");
            var (kind, why) = Classify();
            var said = events.Take(i).LastOrDefault(e => e.Kind == "say" && e.At <= (command ?? call).At);
            // Слова относятся к сборке, только если между ними и командой не было других действий.
            var near = said is not null && !events.Any(e => e.Kind is "command" or "edit" or "look" && e.At > said.At && e.At < (command ?? call).At) ? said.Text : "";
            builds.Add(new(call, command, verb, target, kind, why, near, Next(), unchanged, failed, Cheaper(call.Text)));

            (string, string) Classify()
            {
                if (verb is "test" or "run" or "publish" or "pack")
                    return (Needed, $"part of {verb}");
                var use = ok ? before.FirstOrDefault(e => UsesOutput(e, typescript)) : null;
                if (use is not null)
                    return (Needed, "output used: " + Cut(use.Text));
                if (call.State == "")
                    return (Doubtful, "outside the repository");
                if (call.Cut != "")
                    return (Doubtful, "cut off");
                if (call.State == first && !events.Any(e => e.Kind is "edit" or "command" && e.Until < call.At && e.After != "" && e.After != first))
                    return (Doubtful, "before the first edit");
                if (SpecialOutput().IsMatch(call.Text))
                    return (Doubtful, "asked for other output");
                if (before.FirstOrDefault(e => e.Kind == "call" && e.At >= call.Until - 0.5 && Verb(e, typescript) is "test" or "run" or "publish" or "pack") is { } test && ok)
                    return (Doubtful, "picked up by: " + Cut(test.Text));
                if (before.FirstOrDefault(e => e.Kind == "command" && e.At > call.At && Look().IsMatch(e.Text)) is { } look)
                    return (Doubtful, "output folder looked at: " + Cut(look.Text));
                if (ok && edit is not null && RunsOutput().IsMatch(edit.Text))
                    return (Doubtful, "the command with the next edit also ran something from the output folder");
                return unchanged ? (Repeated, "no source changed since the last successful one") : (Checking, ok ? "success, output not used" : "errors read");
            }

            string Next()
            {
                var following = later.FirstOrDefault(e => e.Kind is "edit" or "command" && e.At > call.At);
                if (following is null)
                    return "finished";
                if (edit is not null && following == edit)
                    return failed ? "read the errors and edited" : "went on editing";
                var test = before.Any(e => e.Kind == "call" && Verb(e, typescript) is "test" or "run");
                return test ? "ran tests or the program" : edit is not null ? failed ? "read the errors and edited" : "other commands, then edited" : "other commands, then finished";
            }
        }
        return builds;
    }

    /// <summary>Правка: первое действие после сборки, которое оставило другое состояние исходников, чем было у неё.</summary>
    private static Event? NextEdit(Event call, Event[] later) =>
        later.FirstOrDefault(e => e.Kind is "edit" or "command" && e.Until > call.Until && e.After != "" && e.After != (call.After == "" ? call.State : call.After));

    /// <summary>Глагол, если вызов компилирует; null для прочих вызовов.</summary>
    public static string? Verb(Event call, bool typescript)
    {
        if (typescript)
            return null;
        if (call.Tool != "dotnet")
            return null;
        var words = call.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
        var verb = words.FirstOrDefault(w => !w.StartsWith('-')) ?? "";
        if (words.Contains("--no-build") || words.Contains("--help") || words.Contains("-h") || words.Contains("--list-tests") && words.Contains("--no-build"))
            return null;
        if (Regex.IsMatch(call.Text, @"[-/]t(arget)?:(Restore|Clean)\b", RegexOptions.IgnoreCase) || Regex.IsMatch(call.Text, @"-get(Property|Item)", RegexOptions.IgnoreCase))
            return null;
        if (verb is "build" or "msbuild" or "test" or "run" or "publish" or "pack")
            return verb;
        if (verb.EndsWith(".cs", StringComparison.Ordinal))
            return "run";
        // Скрипт сборки: внешний вызов другой, а внутри него сборка.
        return Regex.Match(call.Nested, @"\bdotnet (build|msbuild|test|run|publish|pack)\b") is { Success: true } inner ? inner.Groups[1].Value : null;
    }

    /// <summary>TypeScript: check — ошибки типов без вывода, build — запись вывода, test — прогон тестов. Один вызов может быть и проверкой, и тестом.</summary>
    public static string[] TypeScript(Event call)
    {
        if (call.Kind != "call")
            return [];
        var text = call.Text + " ; " + call.Nested;
        var kinds = new List<string>();
        // tsconfig.spec.json в hono и scripts typecheck в trpc пишут noEmit сами.
        // Считается только проверка, которая запустилась: «npx tsc» без установленных пакетов до tsc не доходит.
        if (Regex.IsMatch(call.Nested, @"/tsgo\b|\bvp check\b|/tsc\b[^;]*(--noEmit|tsconfig\.spec\.json)"))
            kinds.Add("check");
        if (Regex.IsMatch(text, @"\btsdown\b|\bvp pack\b|\bturbo\b[^;]*\bbuild\b|\b(pnpm|npm|yarn|bun)( run| -r| -w|( --filter|-F)[ =]\S+)* build\b|\btsc\b[^;]*( -b\b|--build|--outDir|--emitDeclarationOnly)"))
            kinds.Add("build");
        if (Regex.IsMatch(text, @"\bvitest\b|\bvp test\b|\b(pnpm|npm|yarn|bun)( run)? test\b"))
            kinds.Add("test");
        return [.. kinds];
    }

    private static string Target(Event call)
    {
        var words = call.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Where(w => !Regex.IsMatch(w, @"^(-v|--verbosity|-clp|-nologo|--nologo|-m|-tl|--no-restore|-consoleloggerparameters|/clp)") && w is not ("q" or "quiet" or "minimal" or "m" or "n" or "normal"));
        return call.Folder + "|" + string.Join(' ', words);
    }

    private static bool UsesOutput(Event e, bool typescript) =>
        e.Kind == "call" && e.Tool == "dotnet" && (Regex.IsMatch(e.Text, @"\b(test|run|pack|publish)\b.*--no-build|--no-build.*\b(test|run|pack|publish)\b") || Regex.IsMatch(e.Text, @"^dotnet (exec |vstest )?(\S*/)?[\w.]+\.dll\b"))
        || e.Kind == "command" && RunsOutput().IsMatch(e.Text);

    private static string[] Cheaper(string text) =>
    [
        .. new (string Name, string Pattern)[]
        {
            ("--no-restore", "--no-restore"), ("--no-dependencies", "--no-dependencies"), ("one framework", @"(\s-f |--framework|-p:TargetFrameworks?=)"),
            ("another target", @"[-/]t(arget)?:"), ("no compiler", "SkipCompilerExecution"), ("analyzers off", "RunAnalyzers[a-zA-Z]*=false|EnforceCodeStyleInBuild=false"),
        }.Where(p => Regex.IsMatch(text, p.Pattern)).Select(p => p.Name),
    ];

    public static string Cut(string text, int limit = 120) => text.Length <= limit ? text : text[..limit] + "…";

    [GeneratedRegex(@"-bl\b|[-/]binaryLogger|EmitCompilerGeneratedFiles|GenerateDocumentationFile|GenerateAPI|ReportAnalyzer|[-/]pp\b|preprocess", RegexOptions.IgnoreCase)]
    private static partial Regex SpecialOutput();
    // Запуск готовой программы из bin или artifacts: путь стоит там, где у команды программа.
    [GeneratedRegex(@"(^|[;&|(]\s*|\btimeout \S+ |\btime |\w=\S+ )(\S*/)?(bin|artifacts)/\S*(Debug|Release|debug|release)\S*")]
    private static partial Regex RunsOutput();
    [GeneratedRegex(@"\b(ls|find|cat|strings|file|stat|cp|du|unzip|monodis|ilspycmd|grep)\b[^|;&]*\b(bin|obj|artifacts)/", RegexOptions.IgnoreCase)]
    private static partial Regex Look();
}
