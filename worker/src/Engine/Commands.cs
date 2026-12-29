using Sfah.Engine;

namespace Sfah.Worker.Engine;

/// <summary>Программа, которую запустила задача, со всеми своими потомками: что о ней рассказала слежка.</summary>
internal sealed class TracedCommand
{
    /// <summary>Текст команды Exec. Пусто: программу запустила другая задача.</summary>
    public string Script { get; set; } = "";

    public string Program { get; set; } = "";
    public HashSet<string> Read { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Written { get; } = new(StringComparer.Ordinal);

    /// <summary>Открывала библиотеку, которая выполняет тесты.</summary>
    public bool RunsTests { get; set; }

    /// <summary>Спросила, который час, хотя сам запуск таких программ времени не спрашивает.</summary>
    public bool AsksTime { get; set; }

    /// <summary>То же о среде выполнения: её запуск спрашивает время всегда, и о самой программе это ничего не говорит.</summary>
    public bool MayAskTime { get; set; }

    /// <summary>Соединялась по сети: что ей ответили, неизвестно.</summary>
    public bool IsNetworked { get; set; }

    /// <summary>Только git, которому нужны лишь коммиты и метки.</summary>
    public bool IsHistoryOnly { get; set; } = true;

    private static readonly string[] Runners =
    [
        "testhost", "vstest.console", "microsoft.testplatform.", "microsoft.visualstudio.testplatform.", "microsoft.testing.platform", "xunit.runner", "xunit.execution", "xunit.core", "xunit.console", "xunit.v3.",
        "nunit.framework", "nunit.engine", "nunit3-console", "nunitlite", "tunit.", "fixie", "expecto",
    ];

    private static readonly string[] Folders = ["/node_modules/jest", "/node_modules/vitest/", "/node_modules/mocha/", "/node_modules/ava/", "/node_modules/karma/", "/node_modules/@playwright/test/", "/node_modules/cypress/", "/_pytest/", "/unittest/"];

    /// <summary>
    /// Библиотека, которая выполняет тесты. Компилятор и подобные ему читают такие же файлы как ссылки, поэтому решает папка: программа загружает их
    /// оттуда, где лежит сама.
    /// </summary>
    public static bool IsRunnerLibrary(string path) => Path.GetExtension(path).ToLowerInvariant() is ".dll" or ".exe" or "" && Runners.Any(name => Path.GetFileName(path).StartsWith(name, StringComparison.OrdinalIgnoreCase));

    public static bool IsRunnerScript(string path) => Folders.Any(folder => path.Contains(folder, StringComparison.Ordinal));

    /// <summary>Программа, чей запуск сам спрашивает время.</summary>
    public static bool IsRuntime(string program) => Path.GetFileName(program) is var name
        && (name is "dotnet" or "node" or "bash" or "git" or "ruby" or "perl" or "java" || name.StartsWith("python", StringComparison.Ordinal));
}

/// <summary>
/// Что нельзя повторить по записи. Стоковая сборка выполняет такую команду или задачу каждый раз, и её ответ верен только сейчас: тесты, которые
/// не запускались, не должны выглядеть прошедшими. Сами файлы такой программы ничего не доказывают: она могла спросить время или переменную.
/// </summary>
internal sealed record Checks
{
    /// <summary>Почему цели нужны каждой сборке, даже если ничего не изменилось.</summary>
    public string[] Always { get; init; } = [];

    /// <summary>Почему нельзя взять готовые результаты с другого места или из прошлого. Стоковая сборка на том же месте считает эти цели свежими.</summary>
    public string[] Elsewhere { get; init; } = [];

    /// <summary>Объявленные результаты этих целей: без них MSBuild на новом месте выполнит цель.</summary>
    public string[] Marks { get; init; } = [];

    /// <summary>
    /// Команды сред выполнения, о которых неизвестно, спрашивали ли они время. Верить их файлам можно, когда два запуска в разное время написали
    /// одно и то же, и только до конца дня: дата за это время измениться не успела.
    /// </summary>
    public string[] Timed { get; init; } = [];

    public string[] Settled { get; init; } = [];
    public string Day { get; init; } = "";

    public static string Today => DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Почему сборку, в которой ничего не изменилось, всё равно делают цели. null: незачем.</summary>
    public string? Repeated => Always.FirstOrDefault() ?? (Settled.Length > 0 && Day != Today ? $"{Settled[0]} may depend on the date" : null);

    /// <summary>То же о результатах, которые сделаны не здесь или не последней сборкой.</summary>
    public string? Moved => Repeated ?? Elsewhere.FirstOrDefault();

    public static Checks Of(IReadOnlyCollection<TracedCommand> traced, HostAnswer answer, Facts facts, BuildRecord? earlier, string root)
    {
        List<string> always = [], elsewhere = [], marks = [], timed = [], settled = [];
        var known = answer.Commands.Where(command => !command.IsTest).ToLookup(command => command.Text.Trim(), StringComparer.Ordinal);
        void Add(IEnumerable<HostCommand> commands, string reason)
        {
            // Команда, о которой журнал не знает, считается повторяемой.
            var all = commands.ToArray();
            if (all.Length == 0 || all.Any(command => command.IsRepeated))
                always.Add(reason);
            else
                elsewhere.Add(reason);
            marks.AddRange(all.SelectMany(command => command.Outputs));
        }
        foreach (var task in answer.Commands.Where(command => command.IsTest))
            Add([task], $"the task {task.Text} runs tests");
        foreach (var command in traced)
        {
            if (command.Script.Length == 0)
            {
                if (command.RunsTests)
                    always.Add($"{command.Program} runs tests");
                continue;
            }
            var text = command.Script.Trim();
            var name = $"the command {(text.Length > 100 ? text[..100] + "…" : text).ReplaceLineEndings(" ")}";
            if (command.RunsTests)
                Add(known[text], $"{name} runs tests");
            else if (command.IsNetworked)
                Add(known[text], $"{name} uses the network");
            else if (command.Written.Count == 0 && !(command.IsHistoryOnly || HostCommand.ChecksNothing(text)))
                Add(known[text], $"{name} leaves no files, only its answer");
            else if (command.AsksTime)
                Add(known[text], $"{name} asks for the time");
            else if (EnvironmentKey.Mentioned(text, command.Read.Where(path => path.StartsWith(root + "/", StringComparison.Ordinal))) is { } variable)
                Add(known[text], $"{name} may read {variable}, which every session has its own");
            else if (command.MayAskTime && command.Written.Count > 0)
            {
                timed.Add(text);
                bool IsSame(string path) => facts.HashOf(path) == earlier!.Facts.HashOf(path);
                if (earlier is not null && (earlier.Checks.Timed.Contains(text, StringComparer.Ordinal) || earlier.Checks.Settled.Contains(text, StringComparer.Ordinal)) && command.Written.All(IsSame))
                    settled.Add(text);
                else
                    Add(known[text], $"{name} has not yet written the same files twice");
            }
        }
        // Команду свежей цели эта сборка не выполняла, и о ней верно то, что узнала прежняя.
        if (earlier is not null)
        {
            var ran = traced.Select(command => command.Script.Trim()).ToHashSet(StringComparer.Ordinal);
            timed.AddRange(earlier.Checks.Timed.Where(text => !ran.Contains(text)));
            settled.AddRange(earlier.Checks.Settled.Where(text => !ran.Contains(text)));
            elsewhere.AddRange(earlier.Checks.Elsewhere);
            marks.AddRange(earlier.Checks.Marks.Where(File.Exists));
        }
        return new Checks
        {
            Always = [.. always.Distinct()], Elsewhere = [.. elsewhere.Distinct()], Marks = [.. marks.Distinct()], Timed = [.. timed.Distinct()], Settled = [.. settled.Distinct()], Day = Today,
        };
    }

    public Checks Renamed(Relocation move) => this with
    {
        Always = [.. Always.Select(move.Text)], Elsewhere = [.. Elsewhere.Select(move.Text)], Marks = [.. Marks.Select(move.Path)], Timed = [.. Timed.Select(move.Text)], Settled = [.. Settled.Select(move.Text)],
    };
}
