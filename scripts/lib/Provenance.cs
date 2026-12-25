// Паспорт замера: на какой машине, каком коде и какой командой получены файлы с данными. Отчёты строятся только по данным с паспортом.
// Подключается через #:include, команды даёт scripts/provenance.cs. Паспорт лежит рядом с первым файлом: данные.run.json.
// Имён пользователя, машины и путей в нём нет. Код узнаётся по хешу папок в git, а не по коммиту: хеш папки не меняется,
// когда коммит переносят на другую ветку.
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

    /// <summary>Записывает паспорт. С <paramref name="append"/> добавляет заход к прежним: таблицу дополняли в несколько приёмов.</summary>
    /// <param name="sources">Имя и адрес с коммитом каждого измеренного проекта.</param>
    /// <param name="details">Остальное, без чего замер не повторить: SDK, число запусков.</param>
    public static string Write(IReadOnlyList<string> files, string command, IEnumerable<(string Name, string Value)> sources,
        IEnumerable<(string Name, string Value)> details, string[]? code = null, bool append = false)
    {
        code ??= Code;
        if (Git(["status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
            throw new Refusal($"замер на незакоммиченном коде не повторить:\n{changed}");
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
        return passport;
    }

    /// <summary>Папки, код которых изменился после последнего захода.</summary>
    public static string[] Outdated(JsonObject passport) =>
        [.. passport["sessions"]!.AsArray()[^1]!["code"]!.AsObject().Where(p => Git(["rev-parse", $"HEAD:{p.Key}"], orEmpty: true) != (string?)p.Value).Select(p => p.Key)];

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
