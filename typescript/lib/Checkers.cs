// Проверяльщики TypeScript и их команды. Запускаются сами программы: обёртка на Node у tsc и tsrs заменяет себя ими (execve) и памяти не держит.
#:include Subjects.cs

using System.Security.Cryptography;
using System.Text.Json.Nodes;

/// <param name="Threads">Потоки: "" — по умолчанию, checkers1 — один поток проверки, single — один поток на всё.</param>
/// <param name="Info">Файл состояния --incremental относительно папки запуска. Нет — проверка с нуля.</param>
internal sealed record Request(string Threads = "", string? Info = null);

internal sealed record Command(string Program, string[] Arguments, string Directory, (string Name, string Value)[] Environment);

internal sealed class Checker
{
    public required string Name { get; init; }
    public required string Package { get; init; }
    public required string Binary { get; init; }
    public required string[] Threads { get; init; }
    /// <summary>Режимы, которые остаются в памяти: watch, lsp, tsserver.</summary>
    public string[] Kept { get; init; } = [];
    public string[] Extra { get; init; } = [];
    public (string, string)[] Environment { get; init; } = [];

    private bool Bun => Name == "bun";
    private bool Script => Binary.EndsWith(".js", StringComparison.Ordinal);

    // У Node предел кучи около 4 ГБ, VS Code в него не помещается: не помещается он и в 8 ГБ.
    private static readonly (string, string)[] LargeHeap = [("NODE_OPTIONS", "--max-old-space-size=12288")];

    public static readonly Checker[] All =
    [
        new() { Name = "ts7", Package = "@typescript/typescript-linux-x64", Binary = "lib/tsc", Threads = ["checkers1", "single"], Kept = ["watch", "lsp"] },
        new() { Name = "tsrs", Package = "@tsrs/linux-x64-gnu", Binary = "tsrs", Threads = ["checkers1", "single"], Kept = ["watch", "lsp"] },
        new() { Name = "tsrs-fast", Package = "@tsrs/linux-x64-gnu", Binary = "tsrs", Threads = ["checkers1", "single"], Kept = ["watch", "lsp"], Extra = ["--fast"] },
        new() { Name = "bun", Package = "@oven/bun-linux-x64", Binary = "bin/bun", Threads = ["single"] },
        new() { Name = "ts6", Package = "typescript6", Binary = "lib/tsc.js", Threads = [], Kept = ["watch", "tsserver"], Environment = LargeHeap },
    ];

    private string PathOf(string file) => Path.Combine(Subject.Tools, Package, file);

    public Command Check(Subject subject, int worktree, Request request)
    {
        List<string> arguments = Bun ? ["check", "--no-script", "--no-pretty", "--all"] : ["--noEmit", "--pretty", "false", .. Extra];
        arguments.AddRange(["-p", subject.Config, "--composite", "false"]);
        if (request.Info is { } info)
            arguments.AddRange(["--incremental", "--tsBuildInfoFile", info]);
        else if (!Bun)
            arguments.AddRange(["--incremental", "false"]);
        arguments.AddRange((Bun, request.Threads) switch
        {
            (_, "") => [],
            (true, "single") => ["--threads", "1"],
            (false, "single") => ["--singleThreaded"],
            (false, "checkers1") => ["--checkers", "1"],
            _ => throw new Refusal($"{Name}: нет режима {request.Threads}"),
        });
        return At(subject.At(worktree), arguments);
    }

    public Command Keep(Subject subject, string mode) => At(subject.At(1), mode switch
    {
        "watch" => ["--watch", "--preserveWatchOutput", "--noEmit", "--pretty", "false", "-p", subject.Config, "--composite", "false", "--incremental", "false", .. Extra],
        "lsp" => ["--lsp", "--stdio"],
        _ => ["--disableAutomaticTypingAcquisition"],
    }, mode);

    private Command At(string directory, IEnumerable<string> arguments, string mode = "")
    {
        var binary = PathOf(mode == "tsserver" ? "lib/tsserver.js" : Binary);
        // У языкового сервера tsrs нет флага --fast, режим включает переменная.
        (string, string)[] environment = mode == "lsp" && Extra.Length > 0 ? [.. Environment, ("TSRS_FAST", "1")] : Environment;
        return Script ? new(Node, [binary, .. arguments], directory, environment) : new(binary, [.. arguments], directory, environment);
    }

    private static readonly string Node = Host.Output("node", "-p", "process.execPath").Trim();

    /// <summary>Версия, хеш пакета из package-lock.json и хеш самой программы, для паспорта.</summary>
    public string Describe()
    {
        var locked = JsonNode.Parse(File.ReadAllText(Host.At("typescript/tools/package-lock.json")))!["packages"]![$"node_modules/{Package}"]!;
        return $"{locked["resolved"]} {locked["integrity"]} {Path.GetFileName(Binary)} sha256:{Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(PathOf(Binary))))}";
    }
}
