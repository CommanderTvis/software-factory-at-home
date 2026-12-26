// Паспорт замера: на какой машине, каком коде и какой командой получены файлы с данными. Отчёты строятся только по данным с паспортом.
// Подключается через #:include, команды даёт scripts/provenance.cs. Паспорт лежит рядом с первым файлом: данные.run.json.
// Имён пользователя, машины и путей в нём нет. Код узнаётся по хешу папок в git, а не по коммиту: хеш папки не меняется,
// когда коммит переносят на другую ветку.
// Сама программа замера тоже записывается: её файл и всё, что он подключает через #:include. Изменения в них видны без того,
// чтобы каждый замер называл свои файлы. В паспортах без этой записи сверяются только папки из code, они остаются годными.
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>Отказ, который пользователь видит одной строкой, без стека.</summary>
internal sealed class Refusal(string message) : Exception(message);

internal static class Provenance
{
    /// <summary>Папки, от которых зависит любой замер sfah.</summary>
    public static readonly string[] Code = ["src", "worker", "roslyn"];

    public static string Root { get; } = Path.GetFullPath("../..", Path.GetDirectoryName(Here())!);

    private static string Here([CallerFilePath] string path = "") => path;

    /// <summary>Команда скрипта: отказ печатается строкой, код выхода 1.</summary>
    public static int Run(Action action)
    {
        try
        {
            action();
            return 0;
        }
        catch (Refusal refusal)
        {
            Console.Error.WriteLine(refusal.Message);
            return 1;
        }
    }

    public static string PathOf(string data) => Path.ChangeExtension(data, ".run.json");

    /// <summary>Отказ, если код в этих папках не закоммичен. Долгий замер спрашивает об этом до начала.</summary>
    public static void Require(string[] code)
    {
        if (Git(["status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
            throw new Refusal($"замер на незакоммиченном коде не повторить:\n{changed}");
    }

    /// <summary>Записывает паспорт. С <paramref name="append"/> добавляет заход к прежним: таблицу дополняли в несколько приёмов.</summary>
    /// <param name="sources">Имя и адрес с коммитом каждого измеренного проекта.</param>
    /// <param name="details">Остальное, без чего замер не повторить: SDK, число запусков.</param>
    public static string Write(IReadOnlyList<string> files, string command, IEnumerable<(string Name, string Value)> sources,
        IEnumerable<(string Name, string Value)> details, string[]? code = null, bool append = false, [CallerFilePath] string caller = "")
    {
        code ??= Code;
        var program = Program(AppContext.GetData("EntryPointFilePath") as string ?? caller);
        Require([.. code, .. program]);
        var path = PathOf(files[0]);
        var sessions = append && File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path))!["sessions"]!.DeepClone().AsArray() : [];
        var session = new JsonObject
        {
            ["date"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture),
            ["command"] = command,
            ["machine"] = Machine(),
            ["code"] = Object(code.Select(name => (name, Git(["rev-parse", $"HEAD:{name}"])))),
            ["sources"] = Object(sources),
        };
        // Паспорт из командной строки пишут за другую программу, и о ней здесь ничего не известно.
        if (program.Length > 0)
            session["program"] = Object(program.Select(name => (name, Git(["rev-parse", $"HEAD:{name}"]))));
        foreach (var (name, value) in details)
            session[name] = value;
        sessions.Add(session);
        var passport = new JsonObject { ["sessions"] = sessions, ["files"] = Object(files.Select(file => (Path.GetFileName(file), Hash(file)))) };
        var options = new JsonSerializerOptions { WriteIndented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        File.WriteAllText(path, passport.ToJsonString(options) + "\n");
        return path;
    }

    /// <summary>Паспорт этих файлов. Отказ, если его нет или данные после замера изменили.</summary>
    public static JsonObject Load(params string[] files)
    {
        var path = PathOf(files[0]);
        if (!File.Exists(path))
            throw new Refusal($"{files[0]}: нет паспорта {Path.GetFileName(path)}, неизвестно, как получены эти числа");
        var passport = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var known = passport["files"]!.AsObject();
        if (files.FirstOrDefault(file => !known.ContainsKey(Path.GetFileName(file))) is { } stranger)
            throw new Refusal($"{path}: в паспорте нет {Path.GetFileName(stranger)}");
        foreach (var (name, hash) in known)
        {
            var file = Path.Combine(Path.GetDirectoryName(path)!, name);
            if (!File.Exists(file) || Hash(file) != (string?)hash)
                throw new Refusal($"{file}: файл не тот, что получен замером");
        }
        // Отчёты не обязаны спрашивать об устаревании, а об изменённой программе замера читатель должен узнать от любого из них.
        if (Changed(passport, "program") is { Length: > 0 } program && s_warned.Add(path))
            Console.Error.WriteLine($"{Path.GetFileName(path)}: после замера изменилась программа замера: {string.Join(", ", program)}");
        return passport;
    }

    /// <summary>Папки и файлы программы замера, изменившиеся после последнего захода.</summary>
    public static string[] Outdated(JsonObject passport) => [.. Changed(passport, "code").Union(Changed(passport, "program"))];

    private static string[] Changed(JsonObject passport, string key) =>
        passport["sessions"]!.AsArray()[^1]![key] is JsonObject known
            ? [.. known.Where(p => Git(["rev-parse", $"HEAD:{p.Key}"], orEmpty: true) != (string?)p.Value).Select(p => p.Key)]
            : [];

    /// <summary>
    /// Файл программы и всё, что он подключает, пути от корня. Без самого паспорта: он ничего не измеряет.
    /// Пусто для scripts/provenance.cs и для файла вне репозитория.
    /// </summary>
    private static string[] Program(string entry)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>();
        var queue = new Queue<string>([Path.GetFullPath(entry)]);
        while (queue.TryDequeue(out var file))
        {
            var name = Path.GetRelativePath(Root, file).Replace('\\', '/');
            if (!seen.Add(file) || name.StartsWith("..", StringComparison.Ordinal) || !File.Exists(file) || name is "scripts/provenance.cs" or "scripts/lib/Provenance.cs")
                continue;
            found.Add(name);
            foreach (var line in File.ReadLines(file).Where(line => line.StartsWith("#:include ", StringComparison.Ordinal)))
                queue.Enqueue(Path.GetFullPath(line["#:include ".Length..].Trim(), Path.GetDirectoryName(file)!));
        }
        return [.. found];
    }

    private static readonly HashSet<string> s_warned = [];

    private static JsonObject Object(IEnumerable<(string Name, string Value)> pairs) => new(pairs.Select(p => KeyValuePair.Create(p.Name, (JsonNode?)p.Value)));

    private static string Hash(string file) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));

    private static JsonObject Machine()
    {
        string cpu;
        long memory;
        if (OperatingSystem.IsMacOS())
        {
            cpu = Output("sysctl", ["-n", "machdep.cpu.brand_string"]);
            memory = long.Parse(Output("sysctl", ["-n", "hw.memsize"]), CultureInfo.InvariantCulture);
        }
        else
        {
            cpu = File.ReadLines("/proc/cpuinfo").FirstOrDefault(line => line.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2)[1].Trim() ?? "";
            memory = long.Parse(File.ReadLines("/proc/meminfo").First().Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) * 1024;
        }
        return new JsonObject
        {
            ["cpu"] = cpu,
            ["cores"] = Environment.ProcessorCount,
            ["memory_gb"] = Math.Round(memory / (double)(1 << 30), 1),
            ["system"] = $"{(OperatingSystem.IsMacOS() ? "macOS" : "Linux")} {(OperatingSystem.IsMacOS() ? Environment.OSVersion.Version : Output("uname", ["-r"]))} {RuntimeInformation.OSArchitecture}",
        };
    }

    private static string Git(string[] arguments, bool orEmpty = false) => Output("git", ["-C", Root, .. arguments], orEmpty);

    private static string Output(string program, string[] arguments, bool orEmpty = false)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = orEmpty })!;
        var text = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return process.ExitCode == 0 ? text : orEmpty ? "" : throw new Refusal($"{program} {string.Join(' ', arguments)}: код {process.ExitCode}");
    }
}
