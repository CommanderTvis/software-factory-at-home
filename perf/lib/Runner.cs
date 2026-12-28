// Одна попытка гарантии: состояние, тихая машина, замер, проверка ответа. Общая для perf/run.cs и самопроверки perf/selftest.cs,
// чтобы проверка замера шла тем же путём, что и настоящий замер.
// Недействительная попытка возвращается строкой с причиной и без времени: её не выкидывают, она есть в данных.
using System.Diagnostics;

internal static class Runner
{
    /// <summary>Сценарий и размер гарантии: в файле записано «сценарий@размер».</summary>
    public static (string Scenario, string Size) ScenarioOf(Guarantee g)
    {
        var parts = g.Scenario.Split('@');
        if (parts.Length != 2 || !Scenarios.Ids.Contains(parts[0]) || !Generated.Sizes.Any(s => s.Name == parts[1]))
            throw new Refusal($"{g.Name}: сценарий «{g.Scenario}» — нужен сценарий@размер, сценарии: {string.Join(", ", Scenarios.Ids)}; размеры: {string.Join(", ", Generated.Sizes.Select(s => s.Name))}");
        return (parts[0], parts[1]);
    }

    /// <summary>
    /// Одна попытка. <paramref name="isBaseline"/> ложь — без ожидания тишины по чужим процессам (самопроверка и сравнение на другой машине);
    /// проверки свопа и украденного времени идут в любом случае.
    /// </summary>
    public static Run Attempt(Guarantee g, int round, Lab lab, Tool tool, Size size, Baseline baseline, bool isBaseline)
    {
        var scenario = ScenarioOf(g).Scenario;
        Run Invalid(string reason, bool stateOk, double wait = 0) => new(g.Name, tool.Name, round, false, reason, stateOk, 0, false, 0, 0, 0, 0, 0, wait);
        if (Noise.FreeBytes(lab.Root) < baseline.MinFreeGiB * (1L << 30))
            return Invalid("мало места на диске", false);
        Prepared prepared;
        try
        {
            prepared = Scenarios.Prepare(scenario, lab, size, tool, round);
        }
        catch (InvalidRun error)
        {
            return Invalid(error.Message, false);
        }
        // После прогрева демон ещё пишет свои данные: ждём тишины, ожидание записываем в строку.
        var wait = isBaseline ? Noise.WaitForQuiet(baseline.MaxOther, 30) : 0;
        if (wait < 0)
        {
            prepared.Cleanup();
            return Invalid("чужие процессы не утихли за 30 с", true);
        }
        var pre = Noise.Quiet(baseline.MaxSteal, baseline.MinSteal, null);
        if (pre is not null)
        {
            prepared.Cleanup();
            return Invalid(pre, true, wait);
        }
        var window = new Noise();
        window.Begin();
        var homeBefore = Folder.Megabytes(prepared.Home);
        using var memory = new Memory(prepared.Scope);
        var outcomes = new List<Outcome>();
        var wall = Stopwatch.StartNew();
        if (prepared.Concurrent)
        {
            // Все запускаются до первого ожидания: время — от первого старта до последнего ответа.
            var started = prepared.Commands.Select(c => Start(c, prepared)).ToList();
            foreach (var (process, output, error) in started)
                outcomes.Add(Finish(process, output, error));
        }
        else
        {
            foreach (var command in prepared.Commands)
            {
                var (process, output, error) = Start(command, prepared);
                outcomes.Add(Finish(process, output, error));
            }
        }
        wall.Stop();
        var peak = memory.PeakMb;
        var (stolen, capacity) = window.Since();
        var steal = capacity > 0 ? stolen / capacity : 0;
        var post = Noise.Quiet(baseline.MaxSteal, baseline.MinSteal, null, window);
        var answer = prepared.Check(outcomes.ToArray());
        var exit = outcomes.FirstOrDefault(o => o.Exit != 0)?.Exit ?? 0;
        var disk = Folder.Megabytes(prepared.Home) - homeBefore;
        prepared.Cleanup();
        if (post is not null)
            return new Run(g.Name, tool.Name, round, false, post, true, exit, answer is null, wall.Elapsed.TotalSeconds, peak, 0, disk, steal, wait);
        return new Run(g.Name, tool.Name, round, true, answer ?? "", true, exit, answer is null, wall.Elapsed.TotalSeconds, peak, 0, disk, steal, wait);
    }

    private static (Process Process, Task<string> Output, Task<string> Error) Start(Command command, Prepared prepared)
    {
        var start = Scenarios.Start(command.Program, command.Arguments, prepared.Home, prepared.Scope, command.Directory, command.Environment);
        var process = Process.Start(start)!;
        return (process, process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
    }

    private static Outcome Finish(Process process, Task<string> output, Task<string> error)
    {
        var watch = Stopwatch.StartNew();
        process.WaitForExit();
        var text = output.Result + error.Result;
        return new Outcome(process.ExitCode, text, watch.Elapsed.TotalSeconds);
    }
}
