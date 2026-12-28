// Сценарии замера: что готовит состояние до команды, какая команда мерится и как проверить её ответ.
// Состояние готовит и проверяет сам замер по процессам и файлам: демон тёплый, если sfah status его показывает
// и его окружение несёт метку замера; кэш пуст, если папка SFAH_HOME новая и пустая. Иначе прогон недействителен.
// Метка замера — переменная PERF_SCOPE: демон и все его рабочие процессы её наследуют, по ней считается память.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>Состояние не такое, как нужно: прогон недействителен, команда не запускалась.</summary>
internal sealed class InvalidRun(string reason) : Exception(reason);

/// <summary>Команда, которую мерят: программа, аргументы и папка.</summary>
internal sealed record Command(string Program, string[] Arguments, string Directory, IReadOnlyDictionary<string, string>? Environment = null);

/// <summary>Что мерится и как проверяется: команды, одна за другой или все сразу, и проверка ответа.</summary>
internal sealed record Prepared(IReadOnlyList<Command> Commands, bool Concurrent, string Home, string Scope, Func<Outcome[], string?> Check, Action Cleanup);

/// <summary>Итог одной команды: код, вывод, время.</summary>
internal sealed record Outcome(int Exit, string Output, double Seconds);

/// <summary>Размер решения: имя и число проектов.</summary>
internal sealed record Size(string Name, int Projects);

/// <summary>Инструмент под замером: имя для таблиц и путь к программе. Не путать с паспортом: он пишет путь к коду.</summary>
internal sealed record Tool(string Name, string Sfah, IReadOnlyDictionary<string, string>? Environment = null)
{
    /// <summary>Команда этого инструмента: её переменные — переменные инструмента.</summary>
    public Command Command(string[] arguments, string directory) => new(Sfah, arguments, directory, Environment);
}

/// <summary>Лаборатория: папки решений, рабочих копий и домов демона. Лежит вне репозитория.</summary>
internal sealed class Lab
{
    public required string Root { get; init; }

    public string MainOf(Size size) => Path.Combine(Root, size.Name, "main");

    /// <summary>Решение и его коммит: одинаковые байты и даты в любой машине, поэтому и хеш коммита одинаковый.</summary>
    public string Commit(Size size)
    {
        var main = MainOf(size);
        if (!Directory.Exists(Path.Combine(main, ".git")))
        {
            Generated.Write(main, size.Projects);
            Git(main, ["init", "-q", "-b", "main"]);
            Git(main, ["add", "-A"]);
            Git(main, ["commit", "-q", "-m", $"generated {size.Name}"]);
        }
        return Git(main, ["rev-parse", "HEAD"]).Trim();
    }

    /// <summary>Рабочая копия на коммите: чистая, без сборок. Путь, если его нет, создаётся.</summary>
    public string Worktree(Size size, string name)
    {
        var commit = Commit(size);
        var path = Path.Combine(Root, size.Name, name);
        if (!Directory.Exists(path))
            Git(MainOf(size), ["worktree", "add", "-q", "--detach", path, commit]);
        Reset(size, path);
        return path;
    }

    /// <summary>Убирает правки и сборки: папка снова такая, как после checkout.</summary>
    public void Reset(Size size, string path)
    {
        var commit = Commit(size);
        Git(path, ["checkout", "-q", "-f", commit]);
        Git(path, ["clean", "-fdxq"]);
    }

    /// <summary>Удаляет рабочую копию вместе с записью в репозитории решения.</summary>
    public void Remove(Size size, string path)
    {
        if (Directory.Exists(path))
            Git(MainOf(size), ["worktree", "remove", "--force", path]);
    }

    public static string Git(string directory, string[] arguments)
    {
        var start = new ProcessStartInfo("git", ["-C", directory, .. arguments]) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (name, value) in new[] { ("GIT_AUTHOR_NAME", "perf"), ("GIT_AUTHOR_EMAIL", "perf@localhost"), ("GIT_COMMITTER_NAME", "perf"), ("GIT_COMMITTER_EMAIL", "perf@localhost"), ("GIT_AUTHOR_DATE", "2026-01-01T00:00:00Z"), ("GIT_COMMITTER_DATE", "2026-01-01T00:00:00Z") })
            start.Environment[name] = value;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output : throw new Refusal($"git {string.Join(' ', arguments)}: {error.Trim()}");
    }
}

/// <summary>Сценарии по идентификатору из guarantees.toml.</summary>
internal static class Scenarios
{
    public static readonly string[] Ids = ["check-first", "check-body", "check-api", "check-new-file", "check-nothing", "check-new-worktree", "check-error", "check-four-worktrees"];

    /// <summary>Общая метка демона этого размера: тёплые сценарии работают с одним демоном.</summary>
    public static string WarmHome(Lab lab, Size size) => Path.Combine(lab.Root, size.Name, "home-warm");

    public static Prepared Prepare(string id, Lab lab, Size size, Tool tool, int round)
    {
        var warm = WarmHome(lab, size);
        var scope = $"perf-{size.Name}-{id}";
        return id switch
        {
            "check-first" => First(lab, size, tool, round),
            "check-body" => Warm(lab, size, tool, warm, $"perf-{size.Name}-warm", "wt-body", round, path => WriteBody(size, path, round)),
            "check-api" => Warm(lab, size, tool, warm, $"perf-{size.Name}-warm", "wt-api", round, path => WriteFile(path, Generated.RootFile, Generated.ApiText(round))),
            "check-new-file" => Warm(lab, size, tool, warm, $"perf-{size.Name}-warm", "wt-newfile", round, path => WriteFile(path, Generated.NewFileName(size.Projects, round), Generated.NewFileText(size.Projects, round))),
            "check-nothing" => Warm(lab, size, tool, warm, $"perf-{size.Name}-warm", "wt-nothing", round, _ => { }),
            "check-new-worktree" => NewWorktree(lab, size, tool, warm, $"perf-{size.Name}-warm", round),
            "check-error" => Warm(lab, size, tool, warm, $"perf-{size.Name}-warm", "wt-error", round, path => WriteFile(path, Path.Combine(Generated.Name(size.Projects - 1), $"Broken{round}.cs"), Broken(size, round))),
            "check-four-worktrees" => Four(lab, size, tool, warm, $"perf-{size.Name}-warm", round),
            _ => throw new Refusal($"нет сценария {id}"),
        };
    }

    /// <summary>Первая проверка: новая папка SFAH_HOME, демона нет, сборок в копии нет.</summary>
    private static Prepared First(Lab lab, Size size, Tool tool, int round)
    {
        var path = lab.Worktree(size, "wt-first");
        var home = Path.Combine(lab.Root, size.Name, $"home-cold-{round}");
        if (Directory.Exists(home))
            Stop(tool, home, Path.GetFileName(home));
        if (Directory.Exists(home))
            Directory.Delete(home, recursive: true);
        Directory.CreateDirectory(home);
        var scope = $"perf-{size.Name}-check-first";
        var before = Directory.EnumerateFileSystemEntries(home).Count();
        if (before != 0 || Daemon(tool, home) is not null)
            throw new InvalidRun("кэш или демон не пусты перед первой проверкой");
        return new Prepared(
            [tool.Command(["check"], path)],
            false,
            home,
            scope,
            outcomes => Expect(outcomes[0], size, 0),
            () => { Stop(tool, home, scope); });
    }

    /// <summary>Тёплый сценарий: демон уже проверил эту копию в коммите, затем правка, и мерится вторая проверка.</summary>
    private static Prepared Warm(Lab lab, Size size, Tool tool, string home, string scope, string name, int round, Action<string> edit)
    {
        var path = lab.Worktree(size, name);
        WarmDaemon(lab, size, tool, home, scope, path);
        edit(path);
        return new Prepared(
            [tool.Command(["check"], path)],
            false,
            home,
            scope,
            outcomes => Expect(outcomes[0], size, name == "wt-error" ? 1 : 0),
            () => { });
    }

    /// <summary>Новая копия с тем же содержимым, что проверил демон: мерится проверка в ней.</summary>
    private static Prepared NewWorktree(Lab lab, Size size, Tool tool, string home, string scope, int round)
    {
        var main = lab.Worktree(size, "wt-main");
        WarmDaemon(lab, size, tool, home, scope, main);
        var name = $"wt-new-{round}";
        var path = lab.Worktree(size, name);
        return new Prepared(
            [tool.Command(["check"], path)],
            false,
            home,
            scope,
            outcomes => Expect(outcomes[0], size, 0),
            () => lab.Remove(size, path));
    }

    /// <summary>Четыре копии, в каждой своя правка тела, все четыре проверяются одновременно.</summary>
    private static Prepared Four(Lab lab, Size size, Tool tool, string home, string scope, int round)
    {
        var paths = new List<string>();
        var commands = new List<Command>();
        for (var k = 0; k < 4; k++)
        {
            var path = lab.Worktree(size, $"wt-four-{k}");
            WarmDaemon(lab, size, tool, home, scope, path);
            WriteBody(size, path, round * 4 + k);
            paths.Add(path);
            commands.Add(tool.Command(["check"], path));
        }
        return new Prepared(
            commands,
            true,
            home,
            scope,
            outcomes => outcomes.Select((o, i) => Expect(o, size, 0)).FirstOrDefault(message => message is not null),
            () => { });
    }

    /// <summary>Запускает проверку до замера, чтобы демон и кэш были тёплыми, и проверяет по процессам, что демон свой.</summary>
    private static void WarmDaemon(Lab lab, Size size, Tool tool, string home, string scope, string path)
    {
        Directory.CreateDirectory(home);
        if (Daemon(tool, home) is { } pid && !Scope(pid).Contains($"PERF_SCOPE={scope}\0", StringComparison.Ordinal))
            Stop(tool, home, scope);
        var warm = Run(tool, home, scope, path, ["check"]);
        if (warm.Exit != 0)
            throw new InvalidRun($"прогрев демона: код {warm.Exit}: {Trim(warm.Output)}");
        if (Daemon(tool, home) is not { } running || !Scope(running).Contains($"PERF_SCOPE={scope}\0", StringComparison.Ordinal))
            throw new InvalidRun("демон не запущен с меткой замера после прогрева");
    }

    private static void WriteBody(Size size, string path, int mark) => WriteFile(path, Generated.BodyFile(size.Projects), Generated.BodyText(size.Projects, mark));

    private static void WriteFile(string root, string relative, string text)
    {
        var full = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static string Broken(Size size, int mark) =>
        $"namespace {Generated.Name(size.Projects - 1)};\n\npublic static class Broken{mark} {{ public static int Value() => \"x\"; }}\n";

    /// <summary>Ответ проверки: код и число проектов. Пусто — ответ верный, иначе причина.</summary>
    public static string? Expect(Outcome outcome, Size size, int code)
    {
        if (outcome.Exit != code)
            return $"код {outcome.Exit}, нужен {code}: {Trim(outcome.Output)}";
        if (code == 0)
        {
            if (!outcome.Output.Contains("no errors", StringComparison.Ordinal))
                return $"нет слов «no errors»: {Trim(outcome.Output)}";
            var projects = Regex.Match(outcome.Output, @"projects (\d+)");
            if (!projects.Success || int.Parse(projects.Groups[1].Value, CultureInfo.InvariantCulture) != size.Projects)
                return $"проектов не {size.Projects}: {Trim(outcome.Output)}";
            return null;
        }
        return outcome.Output.Contains("CS0029", StringComparison.Ordinal) ? null : $"нет CS0029: {Trim(outcome.Output)}";
    }

    private static string Trim(string text) => text.Length > 300 ? text[..300] + "…" : text.Trim();

    /// <summary>Запускает команду sfah с меткой замера и домом демона: по метке считается память.</summary>
    public static Outcome Run(Tool tool, string home, string scope, string directory, string[] arguments)
    {
        var start = Start(tool.Sfah, arguments, home, scope, directory, tool.Environment);
        var watch = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return new Outcome(process.ExitCode, output, watch.Elapsed.TotalSeconds);
    }

    /// <summary>Настройки запуска: дом демона и метка замера; остальное — как у агента.</summary>
    public static ProcessStartInfo Start(string program, IEnumerable<string> arguments, string home, string scope, string directory, IReadOnlyDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo(program, arguments)
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        start.Environment["SFAH_HOME"] = home;
        start.Environment["PERF_SCOPE"] = scope;
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        if (environment is not null)
            foreach (var pair in environment)
                start.Environment[pair.Key] = pair.Value;
        return start;
    }

    /// <summary>Остановить демон этого дома; ошибка «не запущен» не считается.</summary>
    public static void Stop(Tool tool, string home, string scope) => Run(tool, home, scope, Path.GetTempPath(), ["stop"]);

    /// <summary>Идентификатор демона из sfah status, либо пусто, если он не запущен.</summary>
    public static int? Daemon(Tool tool, string home)
    {
        var status = Run(tool, home, "perf-status", Path.GetTempPath(), ["status"]).Output;
        var match = Regex.Match(status, @"the daemon is running, pid (\d+)");
        return match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>Окружение процесса по /proc: метки замера проверяются в нём.</summary>
    public static string Scope(int pid)
    {
        try
        {
            return File.ReadAllText($"/proc/{pid}/environ");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }
}

/// <summary>Память процессов одной метки замера, по RSS каждые 50 мс. Ошибка — нижняя граница пика.</summary>
internal sealed class Memory : IDisposable
{
    private readonly string _scope;
    private readonly Timer _timer;
    private double _peak;

    public Memory(string scope)
    {
        _scope = scope;
        _timer = new Timer(_ => Sample(), null, 0, 50);
    }

    /// <summary>Пик суммы RSS, МБ.</summary>
    public double PeakMb => _peak;

    /// <summary>Текущая сумма RSS процессов метки, МБ.</summary>
    public static double Now(string scope)
    {
        var marker = $"PERF_SCOPE={scope}\0";
        double total = 0;
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var pid))
                continue;
            try
            {
                if (!File.ReadAllText($"{directory}/environ").Contains(marker, StringComparison.Ordinal))
                    continue;
                foreach (var line in File.ReadLines($"{directory}/status"))
                {
                    if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                        total += double.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Процесс уже ушёл.
            }
        }
        return total;
    }

    /// <summary>Выборка по таймеру. Исключение здесь уронило бы процесс замера, поэтому ошибка выборки пропускается.</summary>
    private void Sample()
    {
        try
        {
            var now = Now(_scope);
            lock (this)
            {
                _peak = Math.Max(_peak, now);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Один пропущенный отсчёт не меняет пик существенно: процессы живут дольше 50 мс.
        }
    }

    public void Dispose() => _timer.Dispose();
}

/// <summary>Размер папки в байтах: файлы, с симлинками не ходим.</summary>
internal static class Folder
{
    public static double Megabytes(string path)
    {
        if (!Directory.Exists(path))
            return 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try
            {
                total += new FileInfo(file).Length;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Файл исчез во время подсчёта.
            }
        }
        return total / 1048576.0;
    }
}
