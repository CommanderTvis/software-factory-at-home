#!/usr/bin/env dotnet
// Собирает docs/typescript.md и typescript/results.md из результатов замера с паспортом. Все числа, и в тексте тоже, берутся из данных.
//
//   mise run typescript:report               пересоздать оба документа
//   mise run typescript:report -- --check    убедиться, что они соответствуют данным, ничего не записывая
//   --results ПАПКА --out ПАПКА              другие данные и другое место
#:property PublishAot=false
#:include lib/Data.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

return Host.Script(() =>
{
    var options = new Options(args, "mise run typescript:report -- [--check]", ["--results", "--out"], ["--check"]);
    var results = options["--results"] ?? Host.At("typescript/results");
    var subjects = JsonNode.Parse(File.ReadAllText(Host.At("typescript/subjects.json")))!.AsObject();
    Project[] projects = [.. subjects.Select(s => new Project(s.Key, s.Value!, results))];
    foreach (var (path, text) in new[] { ("docs/typescript.md", Page.Render(projects, results)), ("typescript/results.md", Details.Render(projects)) })
    {
        var target = options["--out"] is { } folder ? Path.Combine(folder, Path.GetFileName(path)) : Host.At(path);
        if (!options.Has("--check"))
            File.WriteAllText(target, text);
        else if (!File.Exists(target) || File.ReadAllText(target) != text)
            throw new Refusal($"{path}: не соответствует данным, пересоздайте: mise run typescript:report");
        Console.WriteLine(options.Has("--check") ? $"{path}: соответствует данным" : target);
    }
});

internal static class Text
{
    public static readonly (string Tool, string Name)[] Tools = [("ts7", "TypeScript 7"), ("tsrs", "tsrs"), ("tsrs-fast", "tsrs --fast"), ("bun", "bun check"), ("ts6", "TypeScript 6")];
    public static readonly string[] Current = ["ts7", "tsrs", "tsrs-fast", "bun"];

    public static string Tool(string tool) => Tools.First(t => t.Tool == tool).Name;

    public static string Project(Project p) => p.Name switch { "hono" => "Hono", "typeorm" => "TypeORM", "vscode" => "VS Code", _ => p.Name };

    public static string Seconds(double s) => $"{s.ToString(s < 0.995 ? "0.00" : s < 9.95 ? "0.0" : "0", CultureInfo.InvariantCulture)} s";

    /// <summary>До 1 ГБ в мегабайтах, дальше в гигабайтах.</summary>
    public static string Memory(double mb) => mb < 1023.5 ? $"{mb:0} MB" : mb < 9.95 * 1024 ? $"{mb / 1024:0.0} GB" : $"{mb / 1024:0} GB";

    public static string Count(double n) => n.ToString("#,0", CultureInfo.InvariantCulture);

    /// <summary>Строки с округлением до двух-трёх значащих цифр.</summary>
    public static string Lines(double n) => n >= 1e6 ? $"{n / 1e6:0.0} million" : Count(Math.Round(n / 1000) * 1000);

    public static string Spread(Spread? s, Func<double, string> format) => s is null ? "" : $"{format(s.Median)} ({format(s.Min)}–{format(s.Max)})";

    public static void Row(StringBuilder text, params string[] cells) => text.Append("| ").AppendJoin(" | ", cells).Append(" |\n");

    public static void Header(StringBuilder text, params string[] cells)
    {
        Row(text, cells);
        text.Append('|').Append(string.Concat(Enumerable.Repeat("---|", cells.Length))).Append('\n');
    }
}

internal static class Details
{
    public static string Render(Project[] projects)
    {
        var text = new StringBuilder("""
            # TypeScript: every measured row

            Built by `mise run typescript:report` from `typescript/results/`, do not edit. Medians, the fastest and the slowest run in brackets. Memory is the peak of the whole process tree: RSS, and PSS for the pair, where a page shared by both processes counts once. What the cases mean is explained in [README.md](README.md), the conclusions are in [docs/typescript.md](../docs/typescript.md).


            """.ReplaceLineEndings("\n"));
        foreach (var p in projects)
        {
            text.Append($"## {Text.Project(p)}\n\n[{p.Source.Replace("https://github.com/", "").Replace("/tree/", " ")}]({p.Source}): {Text.Count(p.Files)} files, {Text.Count(p.Lines)} lines of its own, {Text.Count(p.PackageLines)} lines of declarations from packages. Errors reported by TypeScript 7: {p.ErrorCount}, after the breaking edit {p.BreakingErrors}.\n\n");
            Text.Header(text, "Tool", "Case", "Runs", "Time", "CPU time", "Peak memory", "Errors");
            foreach (var (tool, name) in Text.Tools)
                foreach (var one in p.Cases)
                    if (p.Check(tool, one, "seconds") is { } seconds)
                        Text.Row(text, name, one, $"{seconds.Count}", Text.Spread(seconds, Text.Seconds), Text.Spread(p.Check(tool, one, "cpu_s"), Text.Seconds),
                            Text.Spread(p.Check(tool, one, one == "pair" ? "peak_pss_mb" : "peak_rss_mb"), Text.Memory), p.Mismatches(tool).Contains(one) ? "differ" : "same");
                    else if (p.Failure(tool, one) is { } failure)
                        Text.Row(text, name, one, "0", failure switch { "oom" => "did not fit in the 14 GB limit", "heap" => "did not fit in a 12 GB heap", _ => failure }, "", "", "");
            text.Append('\n');
            Text.Header(text, "Tool", "Stays in memory", "Ready after", "Peak memory", $"Kept after 5 s", "Kept after 20 s", "of it private", "First edit", "Next edit", "Cores when idle");
            foreach (var (tool, name) in Text.Tools)
                foreach (var mode in new[] { "watch", "lsp", "tsserver" })
                    if (p.Kept(tool, mode, "ready_s") is { } ready)
                        Text.Row(text, name, mode, Text.Spread(ready, Text.Seconds), Text.Spread(p.Kept(tool, mode, "peak_rss_mb"), Text.Memory),
                            Text.Spread(p.Kept(tool, mode, "kept_rss_mb"), Text.Memory), Text.Spread(p.Kept(tool, mode, "rested_rss_mb"), Text.Memory), Text.Memory(p.Kept(tool, mode, "rested_own_mb")!.Median),
                            Text.Spread(p.Kept(tool, mode, "edit_s"), Text.Seconds), Text.Spread(p.Kept(tool, mode, "edit_again_s"), Text.Seconds), $"{p.Kept(tool, mode, "idle_cores")!.Median:0.00}");
            text.Append('\n');
            if (p.Differences.Any())
            {
                text.Append("Errors that differ from TypeScript 7 in a check from scratch:\n\n");
                foreach (var (tool, kind, error) in p.Differences)
                    text.Append($"- {Text.Tool(tool)}, {kind}: `{error}`\n");
                text.Append('\n');
            }
        }
        return text.ToString().TrimEnd('\n') + "\n";
    }
}

internal static class Page
{
    public static string Render(Project[] projects, string results) => "TODO\n";
}
