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
    public HashSet<string> Deleted { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Listed { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Asked { get; } = new(StringComparer.Ordinal);

    /// <summary>Открывала библиотеку, которая выполняет тесты.</summary>
    public bool RunsTests { get; set; }

    /// <summary>Спросила, который час, хотя сам запуск таких программ времени не спрашивает.</summary>
    public bool AsksTime { get; set; }

    /// <summary>То же о среде выполнения: её запуск спрашивает время всегда, и о самой программе это ничего не говорит.</summary>
    public bool MayAskTime { get; set; }

    /// <summary>Соединялась по сети: что ей ответили, неизвестно.</summary>
    public bool IsNetworked { get; set; }

    /// <summary>Писала или удаляла файлы вне worktree: такой побочный эффект записями worktree не закрыт.</summary>
    public bool WrittenOutside { get; set; }

    /// <summary>Обращалась к .git, не будучи исторической командой git.</summary>
    public bool ReadsGit { get; set; }

    /// <summary>Только git, которому нужны лишь коммиты и метки.</summary>
    public bool IsHistoryOnly { get; set; } = true;

    /// <summary>Только оболочка, git и программы .NET, чей код проверен. Прочие могли обратиться к службе на этом же компьютере, и файлы этого не покажут.</summary>
    public bool IsPredictable { get; set; } = true;

    /// <summary>Видела хотя бы один путь внутри worktree: значит, её поведение привязано к записанным фактам.</summary>
    public bool TouchedWorktree => Read.Count > 0 || Listed.Count > 0 || Asked.Count > 0 || Deleted.Count > 0;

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

    /// <summary>Проекты, из-за которых сработало <see cref="Always"/>; <c>*</c> — владелец неизвестен и нужно всё решение.</summary>
    public string[] RepeatedProjects { get; init; } = [];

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
        List<string> always = [], repeatedProjects = [], elsewhere = [], marks = [], timed = [], settled = [];
        var known = answer.Commands.Where(command => !command.IsTest).ToLookup(command => command.Text.Trim(), StringComparer.Ordinal);
        void Add(IEnumerable<HostCommand> commands, string reason)
        {
            // Команда, о которой журнал не знает, считается повторяемой.
            var all = commands.ToArray();
            if (all.Length == 0 || all.Any(command => command.IsRepeated))
            {
                always.Add(reason);
                var owners = all.Where(command => command.IsRepeated).Select(command => command.Project).ToArray();
                if (all.Length == 0 || owners.Any(owner => owner.Length == 0))
                    repeatedProjects.Add("*");
                else
                    repeatedProjects.AddRange(owners);
            }
            else
            {
                elsewhere.Add(reason);
            }
            marks.AddRange(all.SelectMany(command => command.Outputs));
        }
        foreach (var task in answer.Commands.Where(command => command.IsTest))
            Add([task], $"the task {task.Text} runs tests");
        foreach (var command in traced)
        {
            if (command.Script.Length == 0)
            {
                if (command.RunsTests)
                {
                    always.Add($"{command.Program} runs tests");
                    repeatedProjects.Add("*");
                }
                continue;
            }
            var text = command.Script.Trim();
            var name = $"the command {(text.Length > 100 ? text[..100] + "…" : text).ReplaceLineEndings(" ")}";
            var left = command.Written.Where(path => facts.HashOf(path) is not null).ToArray();
            var allKnown = known[text].ToArray();
            if (command.RunsTests)
                Add(allKnown, $"{name} runs tests");
            else if (command.IsNetworked)
                Add(allKnown, $"{name} uses the network");
            else if (command.AsksTime)
                Add(allKnown, $"{name} asks for the time");
            else if (EnvironmentKey.Mentioned(text, command.Read.Where(path => path.StartsWith(root + "/", StringComparison.Ordinal))) is { } variable)
                Add(allKnown, $"{name} may read {variable}, which every session has its own");
            else if (left.Length == 0)
            {
                // Команда не оставила записанных файлов, но её повторение не нужно, если доказана полная детерминированность:
                // нет незнакомых программ, сети, часов, записи наружу, чтения .git и подавленного кода возврата, а все прочитанные, перечисленные,
                // проверенные и удалённые пути внутри worktree уже записаны в Facts.
                var canSkip = command.IsHistoryOnly || HostCommand.ChecksNothing(text)
                    || command.IsPredictable && !command.MayAskTime && !command.WrittenOutside && !command.ReadsGit && command.TouchedWorktree && !allKnown.Any(c => c.IgnoresExitCode);
                if (!canSkip)
                    Add(allKnown, $"{name} leaves no files, only its answer");
            }
            else if (command.MayAskTime)
            {
                timed.Add(text);
                bool IsSame(string path) => facts.HashOf(path) == earlier!.Facts.HashOf(path);
                if (earlier is not null && (earlier.Checks.Timed.Contains(text, StringComparer.Ordinal) || earlier.Checks.Settled.Contains(text, StringComparer.Ordinal)) && left.All(IsSame))
                    settled.Add(text);
                else
                    Add(allKnown, $"{name} has not yet written the same files twice");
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
            Always = [.. always.Distinct()], RepeatedProjects = [.. repeatedProjects.Distinct(StringComparer.Ordinal)], Elsewhere = [.. elsewhere.Distinct()], Marks = [.. marks.Distinct()], Timed = [.. timed.Distinct()], Settled = [.. settled.Distinct()], Day = Today,
        };
    }

    public Checks Renamed(Relocation move) => this with
    {
        Always = [.. Always.Select(move.Text)], RepeatedProjects = [.. RepeatedProjects.Select(project => project == "*" ? "*" : move.Path(project))], Elsewhere = [.. Elsewhere.Select(move.Text)], Marks = [.. Marks.Select(move.Path)], Timed = [.. Timed.Select(move.Text)], Settled = [.. Settled.Select(move.Text)],
    };
}
