// Машина замера: что на ней можно проверить, совпадает ли она с базовой (perf/baseline.toml) и шум во время прогона.
// Всё читается из /proc, /sys и statvfs: ни имён пользователя, ни путей на машине в данные не попадают.
// Идентификатор машины — хеш аппаратного описания и случайного числа, сохранённого в кэше замера: две одинаковые ВМ не сольются в одну.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

/// <summary>Описание машины, которое можно проверить.</summary>
internal sealed record Fingerprint(
    string[] CpuModels,
    int Cores,
    double MemoryGiB,
    double SwapGiB,
    string Kernel,
    string Filesystem,
    bool Hypervisor,
    string CpuQuota)
{
    /// <summary>Все ядра одной модели и с одинаковыми family, model, stepping. Смешанная машина не базовая.</summary>
    public bool Uniform => CpuModels.Length == 1;

    public static Fingerprint Read(string workDirectory)
    {
        var processors = File.ReadAllLines("/proc/cpuinfo").Where(line => line.Contains(':')).Select(line => (Key: line[..line.IndexOf(':')].Trim(), Value: line[(line.IndexOf(':') + 1)..].Trim()));
        var models = new List<string>();
        var cores = 0;
        var flags = "";
        string? name = null, family = null, model = null, stepping = null;
        foreach (var (key, value) in processors)
        {
            switch (key)
            {
                case "processor":
                    cores++;
                    name = family = model = stepping = null;
                    break;
                case "model name": name = value; break;
                case "cpu family": family = value; break;
                case "model": model = value; break;
                case "stepping": stepping = value; break;
                case "flags" when flags.Length == 0: flags = value; break;
            }
            if (key is "stepping" && name is not null)
            {
                var entry = $"{name} | family {family} | model {model} | stepping {stepping}";
                if (!models.Contains(entry))
                    models.Add(entry);
            }
        }
        var meminfo = File.ReadAllLines("/proc/meminfo");
        var memory = Kilobytes(meminfo, "MemTotal");
        var swap = Kilobytes(meminfo, "SwapTotal");
        var kernel = File.ReadAllText("/proc/sys/kernel/osrelease").Trim();
        return new Fingerprint(
            [.. models],
            cores,
            Math.Round(memory / 1048576.0, 1),
            Math.Round(swap / 1048576.0, 1),
            kernel,
            FilesystemOf(workDirectory),
            flags.Split(' ').Contains("hypervisor"),
            Quota());
    }

    /// <summary>Ограничение процессора от контейнера или ВМ: квота cgroup, «нет» если её нет.</summary>
    private static string Quota()
    {
        foreach (var path in new[] { "/sys/fs/cgroup/cpu.max", "/sys/fs/cgroup/cpu/cpu.cfs_quota_us" })
        {
            if (File.Exists(path))
                return File.ReadAllText(path).Trim().Replace('\n', ' ');
        }
        return "нет";
    }

    /// <summary>Тип файловой системы, на которой лежит папка: самая длинная точка монтирования, которая её содержит.</summary>
    private static string FilesystemOf(string directory)
    {
        var full = Path.GetFullPath(directory);
        var best = ("", "");
        foreach (var line in File.ReadLines("/proc/mounts"))
        {
            var parts = line.Split(' ');
            if (parts.Length >= 3 && full.StartsWith(parts[1], StringComparison.Ordinal) && parts[1].Length >= best.Item1.Length)
                best = (parts[1], parts[2]);
        }
        return best.Item2;
    }

    private static long Kilobytes(string[] meminfo, string key) =>
        long.Parse(meminfo.First(line => line.StartsWith(key + ":", StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture);

    /// <summary>Хеш описания и случайного числа машины: идентификатор файла замера, без имени машины.</summary>
    public string Identifier(string nonce)
    {
        var text = string.Join("\n", CpuModels) + $"\n{Cores}\n{MemoryGiB}\n{Kernel}\n{Filesystem}\n{nonce}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..10];
    }
}

/// <summary>Случайное число машины, хранится в кэше замера вне репозитория.</summary>
internal static class MachineNonce
{
    public static string Get(string cacheDirectory)
    {
        Directory.CreateDirectory(cacheDirectory);
        var path = Path.Combine(cacheDirectory, "machine-nonce");
        if (!File.Exists(path))
            File.WriteAllText(path, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) + "\n");
        return File.ReadAllText(path).Trim();
    }
}

/// <summary>Шум за окно замера: украденное гипервизором время процессора, своп, нагрузка и место на диске.</summary>
internal sealed class Noise
{
    private (long Busy, long Total, long Steal) _start;

    /// <summary>Начало окна: запоминает счётчики процессора.</summary>
    public void Begin() => _start = Counters();

    /// <summary>Доля украденного гипервизором времени с <see cref="Begin"/>, от 0 до 1.</summary>
    public double StealSince()
    {
        var now = Counters();
        var total = now.Total - _start.Total;
        return total <= 0 ? 0 : (double)(now.Steal - _start.Steal) / total;
    }

    /// <summary>
    /// Ошибка, если машина не тихая: украдено больше допуска, есть своп или чужие процессы готовы к работе.
    /// Нагрузку за минуту не берём: она помнит прошлые прогоны этого же замера и не говорит о чужой работе.
    /// </summary>
    /// <param name="maxOther">Сколько других готовых процессов допускается; null — не проверять (после прогона).</param>
    public static string? Quiet(double maxSteal, int? maxOther, Noise? window = null)
    {
        if (maxOther is { } allowed && OtherBusy() is var others && others > allowed)
            return $"чужих процессов с заметной работой {others}, допуск {allowed}";
        var meminfo = File.ReadAllLines("/proc/meminfo");
        var swapUsed = Kilobytes(meminfo, "SwapTotal") - Kilobytes(meminfo, "SwapFree");
        if (swapUsed > 0)
            return $"в свопе {swapUsed / 1024} МБ: память не хватает";
        if (window is not null && window.StealSince() > maxSteal)
            return $"гипервизор украл {window.StealSince():P1} времени процессора: допуск {maxSteal:P1}";
        return null;
    }

    /// <summary>
    /// Ждёт, пока чужие процессы перестанут заметно работать: после прогрева демон ещё пишет свои данные на диск.
    /// Ожидание записывается в строку прогона; не утихли за <paramref name="seconds"/> — возвращает -1.
    /// </summary>
    public static double WaitForQuiet(int maxBusy, int seconds)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (OtherBusy() > maxBusy)
        {
            if (watch.Elapsed.TotalSeconds > seconds)
                return -1;
        }
        return watch.Elapsed.TotalSeconds;
    }

    /// <summary>
    /// Чужие процессы, которые заметно работают: за секунду их процессорное время больше 5 % одного ядра.
    /// Считает по /proc/<pid>/stat, свой процесс не учитывает. Ядерные потоки тоже учитываются: они шумят так же.
    /// </summary>
    public static int OtherBusy()
    {
        var before = Ticks();
        Thread.Sleep(1000);
        var after = Ticks();
        var self = Environment.ProcessId;
        return after.Count(pair => pair.Key != self && before.TryGetValue(pair.Key, out var old) && (pair.Value - old) > 5);
    }

    /// <summary>Тики процессора (сотые секунды) по каждому процессу: utime + stime.</summary>
    private static Dictionary<int, long> Ticks()
    {
        var result = new Dictionary<int, long>();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var pid))
                continue;
            try
            {
                // После имени в скобках: в имени процесса может быть пробел или скобка.
                var fields = File.ReadAllText($"{directory}/stat");
                var rest = fields[(fields.LastIndexOf(')') + 2)..].Split(' ');
                result[pid] = long.Parse(rest[11], CultureInfo.InvariantCulture) + long.Parse(rest[12], CultureInfo.InvariantCulture);
            }
            catch (Exception error) when (error is IOException or FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException)
            {
                // Процесс ушёл, или строка другого вида.
            }
        }
        return result;
    }

    private static (long Busy, long Total, long Steal) Counters()
    {
        var fields = File.ReadLines("/proc/stat").First(line => line.StartsWith("cpu ", StringComparison.Ordinal))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(long.Parse).ToArray();
        var total = fields.Sum();
        var idle = fields[3] + fields[4];
        return (total - idle, total, fields[7]);
    }

    private static long Kilobytes(string[] meminfo, string key) =>
        long.Parse(meminfo.First(line => line.StartsWith(key + ":", StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture);

    /// <summary>Свободное место на диске, в байтах, на котором лежит папка.</summary>
    public static long FreeBytes(string directory)
    {
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))!);
        return drive.AvailableFreeSpace;
    }
}
