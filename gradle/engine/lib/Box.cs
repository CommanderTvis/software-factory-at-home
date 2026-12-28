// Замер без root и без cgroup: процессы замера помечены переменной окружения, её наследуют клиент, демоны, их компиляторы и JVM тестов.
// К помеченным добавляются их потомки: так не теряется процесс, которому окружение собрали заново.
// Память — сумма PSS и SwapPss всех процессов в один момент: страница, общая для нескольких процессов, посчитана один раз.
// Предела памяти нет, его не поставить без root: пик сверяется с LimitGb после команды, и превышение записывается.
// Процессор — время помеченных процессов, живых в конце, и их ожидавшихся потомков, плюс время клиентов, которых ждала сама программа.

using System.Diagnostics;
using System.Globalization;

internal sealed record Command(string Program, string[] Arguments, string Directory, (string Name, string Value)[] Environment);

/// <param name="Pss">Пик суммы PSS за время команд, МБ.</param>
internal sealed record Outcome(int[] Codes, double Seconds, double Cpu, double Pss, string[] Outputs);

internal sealed class Box : IDisposable
{
    public const int LimitGb = 14;
    private const string Mark = "SFAH_MEASURE_BOX";
    private static readonly string Token = $"{Mark}=sfah-gradle-{Environment.UserName}";
    private static readonly double Tick = 100.0;

    public Box()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/proc/self/smaps_rollup"))
            throw new Refusal("для замера нужен Linux с /proc/<pid>/smaps_rollup");
        Kill();
        // Gradle берёт любой подходящий демон Kotlin на машине. Чужой работал бы вне замера, и его память и процессор пропали бы.
        if (All().Any(p => !Pids().Contains(p) && Has(p, "KotlinCompileDaemon")))
            throw new Refusal("на машине уже работает демон компилятора Kotlin, замер взял бы его: остановите его");
    }

    /// <summary>Как устроен замер. Записывается в паспорт.</summary>
    public static string Kind => "process marks, no cgroup: the limit is checked after the run, not enforced";

    private static IEnumerable<int> All() => Directory.EnumerateDirectories("/proc").Select(Path.GetFileName).Select(n => int.TryParse(n, out var pid) ? pid : 0).Where(p => p > 0);

    /// <summary>Помеченные процессы и все их потомки.</summary>
    public static int[] Pids()
    {
        var parents = new Dictionary<int, int>();
        var marked = new HashSet<int>();
        var self = Environment.ProcessId;
        foreach (var pid in All())
        {
            if (pid == self || Stat(pid) is not { } stat)
                continue;
            parents[pid] = stat.Parent;
            try
            {
                if (File.ReadAllText($"/proc/{pid}/environ").Split('\0').Contains(Token))
                    marked.Add(pid);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        for (var grown = true; grown;)
        {
            grown = false;
            foreach (var (pid, parent) in parents)
                if (!marked.Contains(pid) && marked.Contains(parent))
                    grown = marked.Add(pid);
        }
        return [.. marked.Order()];
    }

    /// <summary>Родитель и время процессора процесса вместе с ожидавшимися потомками, в тиках.</summary>
    private static (int Parent, long Cpu)? Stat(int pid)
    {
        try
        {
            // В имени программы бывают скобки и пробелы, поэтому поля считаются от последней скобки.
            var text = File.ReadAllText($"/proc/{pid}/stat");
            var fields = text[(text.LastIndexOf(')') + 2)..].Split(' ');
            long Field(int number) => long.Parse(fields[number - 3], CultureInfo.InvariantCulture);
            return ((int)Field(4), Field(14) + Field(15) + Field(16) + Field(17));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Время процессора потомков самой программы, которых она дождалась: клиенты команд.</summary>
    private static long Waited()
    {
        var text = File.ReadAllText("/proc/self/stat");
        var fields = text[(text.LastIndexOf(')') + 2)..].Split(' ');
        return long.Parse(fields[16 - 3], CultureInfo.InvariantCulture) + long.Parse(fields[17 - 3], CultureInfo.InvariantCulture);
    }

    public Process Start(Command command, bool input = false)
    {
        var start = new ProcessStartInfo(command.Program, command.Arguments)
        {
            WorkingDirectory = command.Directory, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input,
        };
        // Чистое окружение: прокси и JAVA_TOOL_OPTIONS этой машины замеру не нужны, он идёт без сети.
        start.Environment.Clear();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var (name, value) in new[] { ("PATH", "/usr/bin:/bin"), ("HOME", home), ("LANG", "C.UTF-8"), (Mark, Token[(Mark.Length + 1)..]) }.Concat(command.Environment))
            start.Environment[name] = value;
        return Process.Start(start)!;
    }

    /// <summary>Запускает команды одновременно и ждёт все. Время — до конца последней.</summary>
    public Outcome Run(params Command[] commands) => Measure(() =>
    {
        var processes = commands.Select(c => Start(c)).ToArray();
        var outputs = processes.Select(p => p.StandardOutput.ReadToEndAsync()).ToArray();
        var errors = processes.Select(p => p.StandardError.ReadToEndAsync()).ToArray();
        foreach (var process in processes)
            if (!process.WaitForExit(TimeSpan.FromMinutes(15)))
                throw new Refusal("команда не завершилась за 15 минут");
        return ([.. processes.Select(p => p.ExitCode)], [.. outputs.Zip(errors, (o, e) => o.Result + e.Result)]);
    });

    /// <summary>Время, процессор и пик памяти помеченных процессов, пока идёт работа.</summary>
    public Outcome Measure(Func<(int[] Codes, string[] Outputs)> work)
    {
        var done = false;
        var peak = 0.0;
        var before = Pids().ToDictionary(p => p, p => Stat(p)?.Cpu ?? 0);
        var sampler = new Thread(() =>
        {
            while (!Volatile.Read(ref done))
            {
                var started = Stopwatch.GetTimestamp();
                peak = Math.Max(peak, Pss());
                // Чтение smaps_rollup большого процесса дорогое, поэтому оно занимает не больше двадцатой доли одного ядра.
                Thread.Sleep(Stopwatch.GetElapsedTime(started) * 19 + TimeSpan.FromMilliseconds(20));
            }
        });
        var waited = Waited();
        var clock = Stopwatch.StartNew();
        sampler.Start();
        try
        {
            var (codes, outputs) = work();
            var seconds = clock.Elapsed.TotalSeconds;
            var self = Environment.ProcessId;
            // Процессы, которые родились в замере, считаются целиком, жившие до него — приростом.
            var after = Pids().Where(p => Stat(p) is { } s && s.Parent != self).Sum(p => (Stat(p)?.Cpu ?? 0) - before.GetValueOrDefault(p));
            var cpu = (after + Waited() - waited) / Tick;
            return new(codes, seconds, cpu, Math.Max(peak, Pss()), outputs);
        }
        finally
        {
            done = true;
            sampler.Join();
        }
    }

    /// <summary>Сумма PSS и SwapPss помеченных процессов сейчас, МБ.</summary>
    public static double Pss() => Pids().Sum(pid =>
    {
        try
        {
            var total = 0.0;
            foreach (var line in File.ReadLines($"/proc/{pid}/smaps_rollup"))
                if (line.StartsWith("Pss:", StringComparison.Ordinal) || line.StartsWith("SwapPss:", StringComparison.Ordinal))
                    total += double.Parse(line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024;
            return total;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    });

    /// <summary>Сколько процессов замера запущено с этим словом в командной строке.</summary>
    public static int Count(string word) => Pids().Count(pid => Has(pid, word));

    private static bool Has(int pid, string word)
    {
        try
        {
            return File.ReadAllText($"/proc/{pid}/cmdline").Contains(word, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Завершает все процессы замера.</summary>
    public static void Kill()
    {
        for (var i = 0; Pids() is { Length: > 0 } pids; i++)
        {
            if (i > 200)
                throw new Refusal("процессы замера не завершаются");
            foreach (var pid in pids)
                try
                {
                    Process.GetProcessById(pid).Kill();
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
            Thread.Sleep(50);
        }
    }

    public void Dispose() => Kill();
}
