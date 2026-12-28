// Файл гарантий perf/guarantees.toml и базовая машина perf/baseline.toml: чтение и проверка при загрузке.
// Ошибка в файле — отказ до замера: гарантию нельзя проверить, если её условия записаны неполно.
using Tomlyn;
using Tomlyn.Model;

/// <summary>Одна гарантия или цель: что измеряем, в каком состоянии, с какой границей и долей прогонов.</summary>
internal sealed record Guarantee(
    string Name,
    string Command,
    string Scenario,
    string State,
    string Metric,
    double Bound,
    string Unit,
    double Share,
    int Runs,
    string Status,
    string Note,
    string Measure)
{
    /// <summary>Цель или ещё не измеряемая: в выпуск не идёт и обещанием не является.</summary>
    public bool Target => Status is "target" or "missing";

    public bool Missing => Status == "missing";

    /// <summary>Долю и число прогонов печатают в отчёте, без них граница ничего не значит.</summary>
    public string Promise => $"{Stats.Percent(Share)} of {Runs} runs within {Bound:0.###} {Unit}";

    public static readonly string[] Metrics = ["time", "peak_mb", "idle_mb", "disk_mb"];
    public static readonly string[] Statuses = ["guaranteed", "target", "missing"];
}

internal static class Guarantees
{
    public static List<Guarantee> Load(string path)
    {
        var table = Toml.ToModel(File.ReadAllText(path));
        var list = new List<Guarantee>();
        if (!table.TryGetValue("guarantee", out var value) || value is not TomlTableArray entries)
            throw new Refusal($"{path}: нет ни одной [[guarantee]]");
        foreach (TomlTable entry in entries)
            list.Add(Read(entry, path));
        if (list.GroupBy(g => g.Name).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new Refusal($"{path}: имя {twice.Key} дважды");
        return list;
    }

    private static Guarantee Read(TomlTable entry, string path)
    {
        string Text(string key) => entry.TryGetValue(key, out var v) && v is string s ? s : throw new Refusal($"{path}: в гарантии {Name(entry)} нет строки {key}");
        double Number(string key) => entry.TryGetValue(key, out var v) && v is double or long ? Convert.ToDouble(v) : throw new Refusal($"{path}: в гарантии {Name(entry)} нет числа {key}");
        string Optional(string key, string fallback) => entry.TryGetValue(key, out var v) && v is string s ? s : fallback;
        var status = Text("status");
        // Не измеряемая пока: сценария и границ нет, есть только причина в note. Измеряемая: всё обязательно.
        if (status == "missing")
        {
            return new Guarantee(Text("name"), Text("command"), "", Optional("state", ""), "time", 1, "s", 0.95, 0, status, Optional("note", ""), Optional("measure", Text("name")));
        }
        var guarantee = new Guarantee(
            Text("name"),
            Text("command"),
            Text("scenario"),
            Text("state"),
            Text("metric"),
            Number("bound"),
            Text("unit"),
            Number("share"),
            (int)Number("runs"),
            status,
            Optional("note", ""),
            Optional("measure", Text("name")));
        var where = $"{path}: {guarantee.Name}";
        if (!Guarantee.Metrics.Contains(guarantee.Metric))
            throw new Refusal($"{where}: метрика {guarantee.Metric}, есть {string.Join(", ", Guarantee.Metrics)}");
        if (!Guarantee.Statuses.Contains(guarantee.Status))
            throw new Refusal($"{where}: статус {guarantee.Status}, есть {string.Join(", ", Guarantee.Statuses)}");
        if (guarantee.Bound <= 0 || guarantee.Share is <= 0 or > 1)
            throw new Refusal($"{where}: граница должна быть больше нуля, доля в (0, 1]");
        // План без промахов обязан давать долю: иначе гарантия не может выполниться ни при каком исходе.
        if (!guarantee.Target && guarantee.Runs < Stats.RunsNeeded(guarantee.Share))
            throw new Refusal($"{where}: {guarantee.Runs} прогонов мало для доли {Stats.Percent(guarantee.Share)}, нужно {Stats.RunsNeeded(guarantee.Share)}");
        return guarantee;
    }

    private static string Name(TomlTable entry) => entry.TryGetValue("name", out var v) && v is string s ? s : "?";
}

/// <summary>Базовая машина и допуски калибровки из baseline.toml.</summary>
internal sealed class Baseline
{
    public required string[] Cpu { get; init; }
    public required int Cores { get; init; }
    public required double MemoryMin { get; init; }
    public required double MemoryMax { get; init; }
    public required double SwapGiB { get; init; }
    public required string KernelPrefix { get; init; }
    public required string Filesystem { get; init; }
    public required bool Hypervisor { get; init; }
    public required double MaxSteal { get; init; }
    /// <summary>Абсолютный пол украденного времени за прогон, секунды: короткий прогон на одном тике не считается.</summary>
    public required double MinSteal { get; init; }
    /// <summary>Сколько других готовых к работе процессов допускается перед прогоном.</summary>
    public required int MaxOther { get; init; }
    public required double MinFreeGiB { get; init; }
    public required double MaxInvalidShare { get; init; }
    /// <summary>Эталон и допуск каждой работы калибровки.</summary>
    public required Dictionary<string, (double Reference, double Tolerance)> Calibration { get; init; }

    public static Baseline Load(string path)
    {
        var table = Toml.ToModel(File.ReadAllText(path));
        var machine = (TomlTable)table["machine"];
        var noise = (TomlTable)table["noise"];
        var calibration = (TomlTable)table["calibration"];
        return new Baseline
        {
            Cpu = [.. ((TomlArray)machine["cpu"]).Cast<string>()],
            Cores = (int)(long)machine["cores"],
            MemoryMin = Convert.ToDouble(((TomlArray)machine["memory_gib"])[0]),
            MemoryMax = Convert.ToDouble(((TomlArray)machine["memory_gib"])[1]),
            SwapGiB = Convert.ToDouble(machine["swap_gib"]),
            KernelPrefix = (string)machine["kernel_prefix"],
            Filesystem = (string)machine["filesystem"],
            Hypervisor = (bool)machine["hypervisor"],
            MaxSteal = Convert.ToDouble(noise["max_steal"]),
            MinSteal = Convert.ToDouble(noise["min_steal_s"]),
            MaxOther = (int)(long)noise["max_other_busy"],
            MinFreeGiB = Convert.ToDouble(noise["min_free_gib"]),
            MaxInvalidShare = Convert.ToDouble(noise["max_invalid_share"]),
            Calibration = calibration.Keys.ToDictionary(
                key => key,
                key => (Convert.ToDouble(((TomlArray)calibration[key])[0]), Convert.ToDouble(((TomlArray)calibration[key])[1]))),
        };
    }

    /// <summary>Причины, по которым эта машина не базовая. Пусто — базовая. Смешанные модели ядер тоже перечисляются.</summary>
    public List<string> Mismatches(Fingerprint machine)
    {
        var reasons = new List<string>();
        if (!machine.Uniform)
            reasons.Add($"ядра разных моделей: {string.Join("; ", machine.CpuModels)}");
        else if (machine.CpuModels[0] != Cpu[0])
            reasons.Add($"процессор {machine.CpuModels[0]}");
        if (machine.Cores != Cores)
            reasons.Add($"ядер {machine.Cores}, нужно {Cores}");
        if (machine.MemoryGiB < MemoryMin || machine.MemoryGiB > MemoryMax)
            reasons.Add($"память {machine.MemoryGiB} ГиБ вне {MemoryMin}–{MemoryMax}");
        if (machine.SwapGiB > SwapGiB)
            reasons.Add($"есть своп {machine.SwapGiB} ГиБ");
        if (!machine.Kernel.StartsWith(KernelPrefix, StringComparison.Ordinal))
            reasons.Add($"ядро {machine.Kernel}, нужно {KernelPrefix}*");
        if (machine.Filesystem != Filesystem)
            reasons.Add($"файловая система {machine.Filesystem}, нужна {Filesystem}");
        if (machine.Hypervisor != Hypervisor)
            reasons.Add("без гипервизора");
        return reasons;
    }
}
