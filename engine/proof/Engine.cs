using System.Diagnostics;
using System.Globalization;

/// <summary>Готовый sfah со своей домашней папкой: демон, воркеры и записи не смешиваются с теми, что на машине.</summary>
internal sealed class Engine : IDisposable
{
    private readonly string _program;
    public string Home { get; }
    private readonly (string, string?)[] _environment;

    /// <param name="fault">Нарочная ошибка движка, см. Faults в worker/src/Engine.</param>
    public Engine(string home, string? fault = null)
    {
        Home = home;
        var dist = Environment.GetEnvironmentVariable("SFAH_DIST") is { Length: > 0 } other ? other : Host.At("artifacts/dist");
        _program = Path.Combine(dist, "bin", "sfah" + Host.Exe);
        if (!File.Exists(_program))
            throw new Refusal($"нет {_program}, его собирает mise run build");
        _environment = [("SFAH_HOME", home), ("SFAH_ENGINE_FAULT", fault), ("MSBUILDDISABLENODEREUSE", null), ("EnableWindowsTargeting", "true"), ("NuGetAudit", "false")];
    }

    /// <summary>Воркер у обоих worktree один. Его потерю демон прощает сборке однажды, а завершить его могли и дважды: тогда она повторяется.</summary>
    public Answer Build(string target, params string[] arguments)
    {
        while (true)
        {
            var before = Volatile.Read(ref _killed);
            var answer = Probe.Run(_program, ["build", target, .. arguments], Path.GetDirectoryName(target), _environment, seconds: 1200);
            if (!answer.Text.Contains("the engine did not build this, dotnet build does: worker ", StringComparison.Ordinal) || Volatile.Read(ref _killed) == before)
                return answer;
        }
    }

    private int _killed;

    /// <summary>Начинает сборку и обрывает её: завершает клиента, воркер или процесс с целями.</summary>
    public string Interrupt(string target, Random random)
    {
        var start = new ProcessStartInfo(_program, ["build", target]) { WorkingDirectory = Path.GetDirectoryName(target)!, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (name, value) in _environment)
            if (value is null)
                start.Environment.Remove(name);
            else
                start.Environment[name] = value;
        using var client = Process.Start(start)!;
        _ = client.StandardOutput.ReadToEndAsync();
        _ = client.StandardError.ReadToEndAsync();
        var pause = random.Next(50, 4000);
        if (client.WaitForExit(pause))
            return "finished before the kill";
        var victim = random.Next(3);
        if (victim == 0)
        {
            client.Kill();
        }
        else
        {
            // Клиент остаётся ждать, и демон повторяет запрос на новом воркере. Поэтому после воркера завершается и он.
            string[] marks = victim == 1 ? ["sfah-worker-"] : ["sfah-engine.dll", "/MSBuild\0--sdk"];
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        if (File.ReadAllText($"/proc/{process.Id}/cmdline") is var line && marks.Any(mark => line.Contains(mark, StringComparison.Ordinal)) && File.ReadAllText($"/proc/{process.Id}/environ").Contains(Home + "\0", StringComparison.Ordinal))
                        {
                            if (victim == 1)
                                Interlocked.Increment(ref _killed);
                            process.Kill();
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        // Процесс закончился сам.
                    }
                }
            }
            if (random.Next(2) == 0)
                client.Kill();
        }
        client.WaitForExit();
        return $"killed {(victim switch { 0 => "the client", 1 => "the worker", _ => "the host" })} after {pause.ToString(CultureInfo.InvariantCulture)} ms";
    }

    /// <summary>Чем собирал движок и для чего понадобилась среда выполнения: без этого не видно, что проверялся не машинный код. После обрыва счёт начинается заново.</summary>
    public string Kind() => Probe.Run(_program, ["status"], environment: _environment, seconds: 60).Text.Split('\n').FirstOrDefault(line => line.StartsWith("  build engine: ", StringComparison.Ordinal))?.Trim()
        ?? "build engine: .NET runtime";

    public void Dispose() => Probe.Run(_program, ["stop"], environment: _environment, seconds: 60);
}
