using Microsoft.CodeAnalysis;

namespace Sfah.Worker.Engine;

/// <summary>Directory.Build.rsp: ключи MSBuild, которые репозиторий добавляет к каждой сборке.</summary>
internal static class ResponseFiles
{
    private const string Name = "Directory.Build.rsp";

    /// <summary>Ключи, которые меняют только вывод и число процессов.</summary>
    private static readonly string[] Harmless =
    [
        "nologo", "v", "verbosity", "m", "maxcpucount", "nr", "nodereuse", "clp", "consoleloggerparameters", "tl", "terminallogger", "bl", "binarylogger", "noconlog", "noconsolelogger",
        "graph", "graphbuild", "lowpriority", "low", "ds", "detailedsummary", "fl", "filelogger", "flp", "fileloggerparameters", "mt", "multithreaded",
    ];

    /// <summary>Файл, который действует на этот проект, и те места выше него, где его нет.</summary>
    public static IEnumerable<string> Places(string target)
    {
        for (var folder = Path.GetDirectoryName(target); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            var path = Path.Combine(folder, Name);
            yield return path;
            if (File.Exists(path))
                yield break;
        }
    }

    /// <summary>Свойства из файла. Ключ, который движок не выполняет, называется в отказе.</summary>
    public static Dictionary<string, string> Read(string target, out string? refusal)
    {
        refusal = null;
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var path = Places(target).Last();
        if (!File.Exists(path))
            return properties;
        foreach (var argument in File.ReadLines(path).SelectMany(line => CommandLineParser.SplitCommandLineIntoArguments(line, removeHashComments: true)).Select(a => a.Replace("\"", "")))
        {
            var key = argument.TrimStart('-', '/');
            var name = key.Split(':')[0].ToLowerInvariant();
            if (name is "p" or "property" && key.Contains(':'))
            {
                foreach (var pair in key[(key.IndexOf(':') + 1)..].Split([';', ','], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (pair.Split('=', 2) is [var property, var value])
                        properties[property.Trim()] = value;
                    else
                        refusal = $"{path}: {argument}";
                }
            }
            else if (!Harmless.Contains(name))
            {
                refusal = $"{path}: {argument}";
            }
        }
        return properties;
    }
}
