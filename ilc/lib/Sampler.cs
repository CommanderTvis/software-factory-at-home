// Пик памяти каждой программы сборки: /proc обходится каждые 25 мс. VmHWM сам помнит пик процесса, поэтому частый обход не нужен.
using System.Globalization;

internal sealed class Sampler : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;
    private readonly Dictionary<int, (string Kind, long Peak)> processes = [];

    /// <summary>Наибольшая сумма памяти всех процессов сборки в один момент, МБ.</summary>
    public long Total { get; private set; }

    public Sampler() => loop = Task.Run(async () =>
    {
        while (!stop.IsCancellationRequested)
        {
            Look();
            await Task.Delay(25);
        }
    });

    public long Peak(string kind) => processes.Values.Where(p => p.Kind == kind).Select(p => p.Peak).DefaultIfEmpty(0).Max();

    public void Dispose()
    {
        stop.Cancel();
        loop.Wait();
    }

    private void Look()
    {
        var parents = new Dictionary<int, int>();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (int.TryParse(Path.GetFileName(directory), out var id) && Read($"{directory}/stat") is { Length: > 0 } stat)
                parents[id] = int.Parse(stat[(stat.LastIndexOf(')') + 4)..].Split(' ')[0], CultureInfo.InvariantCulture);
        }
        var ours = new HashSet<int> { Environment.ProcessId };
        while (parents.Where(p => ours.Contains(p.Value)).Count(p => ours.Add(p.Key)) > 0)
        {
        }
        ours.Remove(Environment.ProcessId);
        long now = 0;
        foreach (var id in ours)
        {
            var command = Read($"/proc/{id}/cmdline");
            // У завершающегося процесса командной строки уже нет: остаётся то, что узнали раньше.
            if (command.Length == 0)
                continue;
            var status = Read($"/proc/{id}/status").Split('\n');
            now += Field(status, "VmRSS:");
            var kind = Kind(command.Split('\0'));
            var before = processes.TryGetValue(id, out var known) ? known.Peak : 0;
            processes[id] = (kind, Math.Max(before, Field(status, "VmHWM:")));
        }
        Total = Math.Max(Total, now);
    }

    private static string Kind(string[] command) => Path.GetFileName(command[0]) switch
    {
        "ilc" => "ilc",
        "csc" => "csc",
        "dotnet" => command.Any(part => part.EndsWith("csc.dll", StringComparison.Ordinal)) ? "csc" : "msbuild",
        "ld" or "ld.bfd" or "ld.lld" or "ld.gold" or "ld.mold" => "link",
        var other => other,
    };

    private static long Field(string[] status, string name) =>
        status.FirstOrDefault(line => line.StartsWith(name, StringComparison.Ordinal)) is { } line
            ? long.Parse(line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024 : 0;

    private static string Read(string file)
    {
        try
        {
            return File.ReadAllText(file);
        }
        // Процесс успел завершиться.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }
}
