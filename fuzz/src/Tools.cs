using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Sfah.Fuzz;

internal static class Tool
{
    private static readonly HashSet<Process> Active = [];
    private static bool interrupted;

    /// <summary>Останавливает запущенные программы. Новые после этого не запускаются, кроме отмеченных как уборка.</summary>
    public static void Interrupt()
    {
        lock (Active)
        {
            interrupted = true;
            foreach (var process in Active)
                process.Kill(entireProcessTree: true);
        }
    }

    /// <summary>Запускает программу и ждёт её. Код -1 означает, что она не уложилась в срок и была остановлена.</summary>
    public static (int ExitCode, string Output, string Errors) Run(
        string program, string cwd, IEnumerable<string> args, IReadOnlyDictionary<string, string?>? environment = null, int seconds = 180,
        bool cleanup = false)
    {
        var start = new ProcessStartInfo(program)
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        // Переменные фаззера, запущенного через dotnet, не должны влиять на проверяемые программы.
        foreach (var name in new[] { "MSBuildSDKsPath", "MSBuildExtensionsPath", "MSBUILD_EXE_PATH", "DOTNET_HOST_PATH", "DOTNET_CLI_USE_MSBUILD_SERVER", "SFAH_DAEMON", "SFAH_WORKERS", "SFAH_VERIFY_INCREMENTAL" })
            start.Environment.Remove(name);
        foreach (var (name, value) in environment ?? new Dictionary<string, string?>())
            start.Environment[name] = value;

        using var process = Start(start, cleanup);
        try
        {
            return Wait(process, seconds);
        }
        finally
        {
            bool stopped;
            lock (Active)
            {
                Active.Remove(process);
                stopped = interrupted && !cleanup;
            }
            // Ответ остановленной программы ничего не значит.
            if (stopped)
                Thread.Sleep(Timeout.Infinite);
        }
    }

    private static Process Start(ProcessStartInfo start, bool cleanup)
    {
        lock (Active)
        {
            if (cleanup || !interrupted)
            {
                var process = Process.Start(start)!;
                if (!cleanup)
                    Active.Add(process);
                return process;
            }
        }
        // Фаззер прерван и вот-вот завершится: иначе новая проверка снова подняла бы демон.
        Thread.Sleep(Timeout.Infinite);
        throw new UnreachableException();
    }

    private static (int ExitCode, string Output, string Errors) Wait(Process process, int seconds)
    {
        process.StandardInput.Close();
        var output = new StringBuilder();
        var errors = new StringBuilder();
        // Демон может унаследовать каналы и держать их открытыми, поэтому ожидание идёт по процессу, а не по концу вывода.
        var reading = Task.WhenAll(Copy(process.StandardOutput, output), Copy(process.StandardError, errors));
        if (!process.WaitForExit(seconds * 1000))
        {
            process.Kill(entireProcessTree: true);
            return (-1, Text(output), Text(errors));
        }
        reading.Wait(5000);
        return (process.ExitCode, Text(output), Text(errors));

        static string Text(StringBuilder builder)
        {
            lock (builder)
                return builder.ToString();
        }

        static async Task Copy(StreamReader from, StringBuilder to)
        {
            var buffer = new char[4096];
            while (await from.ReadAsync(buffer).ConfigureAwait(false) is var read and > 0)
            {
                lock (to)
                    to.Append(buffer, 0, read);
            }
        }
    }

    public static void Git(string cwd, params string[] args)
    {
        var (code, output, errors) = Run("git", cwd, ["-c", "user.name=fuzz", "-c", "user.email=fuzz@localhost", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false", .. args],
            new Dictionary<string, string?> { ["GIT_CONFIG_GLOBAL"] = "/dev/null", ["GIT_CONFIG_NOSYSTEM"] = "1" });
        if (code != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)}: {output}{errors}");
    }

    public static void Delete(string directory)
    {
        for (var attempt = 0; Directory.Exists(directory); attempt++)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            // Остановленный демон ещё может дописывать журнал или кэш.
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(100);
            }
        }
    }
}

/// <summary>Общие настройки всех запусков sfah.</summary>
/// <param name="SelfCheck">Воркер сверяет каждую проверку правки с полной сам: MSBuild для эталона не нужен, и шагов в час во много раз больше.</param>
internal sealed record Settings(string Program, string? Sdk, string Target, int MemoryMb, bool SelfCheck = false)
{
    /// <summary>С чем сравнивается обычный шаг.</summary>
    public string Against => SelfCheck ? Difference.Worker : Difference.FullCheck;

    /// <summary>Закрепляет SDK так же, как это делает репозиторий: через global.json.</summary>
    public State Pin(State state) =>
        Sdk is null ? state : state.With("global.json", $$"""{ "sdk": { "version": "{{Sdk}}", "rollForward": "disable" } }""" + "\n");
}

/// <summary>sfah со своим SFAH_HOME: собственный демон, воркер и кэш.</summary>
internal sealed partial class Sfah : IDisposable
{
    private static readonly ConcurrentDictionary<Sfah, bool> Running = [];

    private readonly Settings settings;
    private readonly Dictionary<string, string?> environment;
    private readonly string home;

    /// <summary>Сборка в том же worktree видит те же свойства MSBuild, что и sfah.</summary>
    public IReadOnlyDictionary<string, string?> Environment => environment;

    public Sfah(Settings settings, string home, int? parallel, bool shortLived = false, bool selfCheck = false, string? trace = null)
    {
        this.settings = settings;
        this.home = home;
        Directory.CreateDirectory(home);
        environment = new Dictionary<string, string?>
        {
            ["SFAH_HOME"] = home, ["SFAH_MEMORY_MB"] = settings.MemoryMb.ToString(), ["SFAH_PARALLEL"] = parallel?.ToString() ?? System.Environment.GetEnvironmentVariable("SFAH_PARALLEL"),
        };
        // Эталон почти всё время проводит в MSBuild, который каждый раз стартует заново: профилирование там не окупается.
        if (shortLived)
            environment["DOTNET_TieredPGO"] = "0";
        if (trace is not null)
            environment["SFAH_TRACE"] = trace;
        if (selfCheck)
        {
            environment["SFAH_VERIFY_INCREMENTAL"] = "1";
            // SDK дописывает в версию сборки хеш коммита. Проверка правки его намеренно не замечает, а ссылочные сборки из-за него разошлись бы.
            environment["IncludeSourceRevisionInInformationalVersion"] = "false";
        }
        Running[this] = true;
    }

    public Outcome Check(string root, bool full)
    {
        string[] args = ["check", settings.Target, "--json", "--verbose", "--limit", "0", .. full ? ["--no-cache"] : Array.Empty<string>()];
        var (code, output, errors) = Tool.Run(settings.Program, root, args, environment);
        if (code == -1)
            return new Outcome(code, [], "сбой: проверка не ответила в срок");
        Outcome? answer = null;
        try
        {
            answer = code is 0 or 1 or Outcome.NotChecked ? Outcome.Parse(code, output, root) : null;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // Ответ не в том виде, который обещан: ниже это станет находкой.
        }
        if (answer is null)
            return new Outcome(code, [], $"сбой: код {code}: {(output + errors).Trim().Replace(root, Outcome.Root, StringComparison.Ordinal)}");
        return errors.Contains("was not confirmed", StringComparison.Ordinal) ? Explain(answer) with { Problem = Outcome.Unconfirmed } : answer;
    }

    /// <summary>Воркер называет разошедшиеся ссылочные сборки файлами своего кэша. Пока он на месте, видно, чем они отличаются.</summary>
    private static Outcome Explain(Outcome answer)
    {
        var lines = new List<string>(answer.Lines);
        foreach (var match in answer.Lines.Select(line => References().Match(line)).Where(m => m.Success))
        {
            var (quick, full) = (match.Groups[1].Value, match.Groups[2].Value);
            if (quick == full || !File.Exists(quick) || !File.Exists(full))
                continue;
            var (own, theirs) = AssemblyText.Compare(quick, full);
            lines.AddRange(own.Select(line => $"{Outcome.OnlyQuick}{Outcome.InReference}{line}"));
            lines.AddRange(theirs.Select(line => $"{Outcome.OnlyFull}{Outcome.InReference}{line}"));
        }
        return answer with { Lines = [.. lines.Order(StringComparer.Ordinal)] };
    }

    [GeneratedRegex(@"ссылочная сборка (\S*) и (\S*)$")]
    private static partial Regex References();

    /// <summary>Следующая проверка запустит новый демон.</summary>
    public void Stop() => Tool.Run(settings.Program, home, ["stop"], environment, seconds: 20);

    public void Dispose()
    {
        if (!Running.ContainsKey(this))
            return;
        Tool.Run(settings.Program, home, ["stop"], environment, seconds: 20, cleanup: true);
        Running.TryRemove(this, out _);
    }

    /// <summary>Демон живёт дольше того, кто его запустил, поэтому останавливается и при прерывании фаззера.</summary>
    public static void StopAll() => Parallel.ForEach(Running.Keys, sfah => sfah.Dispose());
}

/// <summary>
/// Эталон: ответ зависит только от содержимого worktree, поэтому запоминается по его хешу. Считается в отдельной копии
/// и со своим демоном. Проверяемый sfah не видит ни чужого obj, ни плана проектов, который обновляет --no-cache:
/// иначе эталон исправлял бы устаревшие данные раньше, чем их заметят.
/// </summary>
internal abstract class Oracle(string directory, int copies) : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<Outcome>> known = [];
    private readonly BlockingCollection<int> free = new(new ConcurrentQueue<int>(Enumerable.Range(0, copies)));
    private readonly State?[] current = new State?[copies];
    private int runs;

    public int Runs => runs;

    public Outcome Check(State state, IReadOnlyDictionary<string, byte[]> binary) =>
        known.GetOrAdd(state.Hash, _ => new Lazy<Outcome>(() => Calculate(state, binary))).Value;

    /// <summary>Считает ответ заново, не глядя на запомненный.</summary>
    public Outcome Repeat(State state, IReadOnlyDictionary<string, byte[]> binary) => Calculate(state, binary);

    private Outcome Calculate(State state, IReadOnlyDictionary<string, byte[]> binary)
    {
        var copy = free.Take();
        try
        {
            var root = Path.Combine(directory, copy.ToString());
            if (current[copy] is { } old)
            {
                State.Write(root, old.Difference(state));
            }
            else
            {
                State.Write(root, state, binary);
                File.WriteAllText(Path.Combine(root, ".git"), "gitdir: elsewhere\n");
            }
            current[copy] = state;
            Interlocked.Increment(ref runs);
            return Run(root, copy, state);
        }
        finally
        {
            free.Add(copy);
        }
    }

    protected abstract Outcome Run(string root, int copy, State state);

    public virtual void Dispose()
    {
    }
}

internal sealed class FullCheck(Settings settings, string directory, int copies) : Oracle(directory, copies)
{
    private readonly Sfah[] sfah = [.. Enumerable.Range(0, copies).Select(i => new Sfah(settings, Path.Combine(directory, "home" + i), parallel: 1, shortLived: true))];

    protected override Outcome Run(string root, int copy, State state) => sfah[copy].Check(root, full: true);

    public override void Dispose() => Parallel.ForEach(sfah, s => s.Dispose());
}

/// <summary>Обычная сборка MSBuild со стоковым csc, без демона и без сервера компиляции.</summary>
internal sealed partial class StockBuild(Settings settings, string directory) : Oracle(directory, copies: 1)
{
    public static string[] Arguments(string target) =>
        ["build", target, "-nologo", "-v:q", "-clp:NoSummary", "-nodeReuse:false", "-m:2", "-p:UseSharedCompilation=false", "-p:SfahDisabled=true"];

    protected override Outcome Run(string root, int copy, State state)
    {
        var (code, output, errors) = Tool.Run("dotnet", root, [.. Arguments(settings.Target), "--no-incremental"], seconds: 300);
        if (code == -1)
            return new Outcome(code, [], "сбой: dotnet build не ответил в срок");

        var lines = new SortedSet<string>(StringComparer.Ordinal);
        var failed = new HashSet<string>(StringComparer.Ordinal);
        var broken = false;
        foreach (var line in Outcome.Normalize(output + errors, root))
        {
            if (Reported().Match(line) is not { Success: true } match)
                continue;
            var project = match.Groups["project"].Value.Replace(Outcome.Root + "/", "", StringComparison.Ordinal);
            var compiler = match.Groups["id"].Value.StartsWith("CS", StringComparison.Ordinal);
            // Анализаторы sfah check не запускает, это записано в Blueprint.
            if (!compiler && Analyzer().IsMatch(match.Groups["id"].Value))
                continue;
            if (match.Groups["level"].Value == "error")
            {
                failed.Add(project);
                broken = true;
            }
            if (compiler)
                lines.Add(match.Groups["at"].Value.Replace("CSC : ", "", StringComparison.Ordinal) + match.Groups["what"].Value.Replace(Outcome.Root + "/", "", StringComparison.Ordinal));
        }
        // Проекты, зависящие от сломанных, MSBuild не компилирует: о них стоковая сборка ничего не говорит.
        var blocked = failed.Where(state.Projects.Dependents.ContainsKey).SelectMany(p => state.Projects.Dependents[p]).ToHashSet(StringComparer.Ordinal);
        return new Outcome(broken ? 1 : 0, [.. lines]) { Blocked = blocked };
    }

    /// <summary>Сравнивает ответ sfah со стоковой сборкой там, где она вообще что-то говорит.</summary>
    public static Difference? Compare(Outcome ours, Outcome stock, State state)
    {
        if (stock.Problem is not null)
            return new Difference("сбой", Difference.Stock, [stock.Problem], []);
        // MSBuild не смог подготовить проекты: стоковая сборка обязана сломаться тоже.
        if (ours.ExitCode == Outcome.NotChecked)
            return stock.Green ? Difference.Between(ours, stock, Difference.Stock) : null;
        // Строка без файла могла прийти и из проекта, до которого стоковая сборка не дошла. Но то, что напечатала она, должно быть и у нас.
        string[] comparable = [.. ours.Lines.Where(line => Compiler().IsMatch(line) && (!IsBlocked(line) || stock.Lines.Contains(line)))];
        return Difference.Between(ours with { Lines = comparable }, stock, Difference.Stock);

        bool IsBlocked(string line) =>
            line.StartsWith(Outcome.Root, StringComparison.Ordinal)
                ? state.Projects.Owner(line[(Outcome.Root.Length + 1)..]) is not { } owner ? stock.Blocked.Count > 0 : stock.Blocked.Contains(owner)
                : stock.Blocked.Count > 0 && !stock.Lines.Contains(line);
    }

    [GeneratedRegex(@"^(?<at>.*?)(?<what>\b(?<level>error|warning) (?<id>[A-Z]+\d+):.*?)(?: \[(?<project>[^\]]*?)(?:::[^\]]*)?\])?$")]
    private static partial Regex Reported();

    [GeneratedRegex(@"^(CA|IDE|RS|SA|SYSLIB)\d+$")]
    private static partial Regex Analyzer();

    [GeneratedRegex(@"\b(error|warning) CS\d+:")]
    private static partial Regex Compiler();
}
