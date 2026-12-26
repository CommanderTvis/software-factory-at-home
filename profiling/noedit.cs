#!/usr/bin/env dotnet
// Что стоит проверка без правок на большом решении: время и системные вызовы. Числа раздела Files в docs/macos.md.
// Linux, root, strace, несколько минут. Считаются вызовы клиента, демона и воркеров вместе.
//
//   mise run profile:noedit                          замерить OrchardCore, данные и паспорт в profiling/results/noedit
//   mise run profile:noedit:report [-- --check]      вписать числа в docs/macos.md или только сверить
#:include ../scripts/lib/Probe.cs

using System.Diagnostics;
using System.Globalization;

const string Sdk = "11.0.100", Url = "https://github.com/OrchardCMS/OrchardCore", Commit = "61ed01683a5fa7d5ac9f9bc60cdba3acda0aef84", Solution = "OrchardCore.slnx";
const int Runs = 5;
var data = Host.At("profiling/results/noedit/orchardcore.tsv");

return Host.Script(() =>
{
    if (args is ["report", ..])
    {
        Report(args.Contains("--check"));
        return;
    }
    if (args.Length > 0)
        throw new Refusal("нужно без параметров или report [--check]");
    if (!OperatingSystem.IsLinux())
        throw new Refusal("нужны Linux, root и strace");
    var sfah = Host.At("artifacts/dist/bin/sfah");
    var work = Host.At("artifacts/noedit");
    var home = Path.Combine(work, "home");
    Host.Delete(work);
    string[] trees = [Path.Combine(work, "first"), Path.Combine(work, "second")];
    Directory.CreateDirectory(trees[0]);
    Host.Run("git", ["init", "-q"], directory: trees[0]);
    Host.Run("git", ["fetch", "-q", "--depth", "1", Url, Commit], directory: trees[0]);
    Host.Run("git", ["checkout", "-q", "FETCH_HEAD"], directory: trees[0]);
    Host.Run("git", ["worktree", "add", "-q", "--detach", trees[1]], directory: trees[0]);
    (string, string?)[] environment = [("SFAH_HOME", home), ("MSBUILDDISABLENODEREUSE", "1"), ("DOTNET_CLI_USE_MSBUILD_SERVER", "0")];
    foreach (var tree in trees)
    {
        File.WriteAllText(Path.Combine(tree, "global.json"), "{\"sdk\":{\"version\":\"" + Sdk + "\",\"rollForward\":\"disable\"}}");
        Probe.Run("dotnet", ["restore", Solution, "-v:q"], tree, environment, seconds: 1200).Require();
    }

    var lines = new List<string> { "worktrees\twhat\tvalue" };
    double Check(string tree)
    {
        var answer = Probe.Run(sfah, ["check", Solution], tree, environment, seconds: 1200);
        answer.Require();
        return answer.Seconds;
    }
    try
    {
        for (var worktrees = 1; worktrees <= trees.Length; worktrees++)
        {
            Check(trees[worktrees - 1]);
            // Воркер не запоминает хеш файла, записанного только что, и доделывает работу после ответа.
            Thread.Sleep(10_000);
            Check(trees[0]);
            for (var run = 0; run < Runs; run++)
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"{worktrees}\tseconds\t{Check(trees[0]):0.000}"));
            foreach (var (name, calls) in Traced(sfah, trees[0], home, environment))
                lines.Add($"{worktrees}\t{name}\t{calls}");
        }
    }
    finally
    {
        Probe.Run(sfah, ["stop"], work, environment);
    }
    Directory.CreateDirectory(Path.GetDirectoryName(data)!);
    File.WriteAllLines(data, lines);
    Console.WriteLine(Provenance.Write([data], "mise run profile:noedit", [("orchardcore", $"{Url}@{Commit}")], [("sdk", Sdk), ("runs", $"{Runs}"), ("solution", Solution)]));
});

// Число вызовов каждого вида за одну проверку: strace -c на демоне с воркерами и отдельный на клиенте.
IEnumerable<(string Name, long Calls)> Traced(string sfah, string tree, string home, (string, string?)[] environment)
{
    var resident = Directory.GetDirectories("/proc").Select(Path.GetFileName).Where(name => int.TryParse(name, out var pid) && pid != Environment.ProcessId && Has(pid, $"SFAH_HOME={home}")).ToArray();
    if (resident.Length == 0)
        throw new Refusal("не найден демон");
    var daemon = Path.Combine(home, "daemon.strace");
    var client = Path.Combine(home, "client.strace");
    using var tracer = Process.Start(new ProcessStartInfo("strace", ["-f", "-c", "-o", daemon, .. resident.SelectMany(pid => new[] { "-p", pid! })]) { RedirectStandardError = true })!;
    var messages = tracer.StandardError.ReadToEndAsync();
    Thread.Sleep(3000);
    if (tracer.HasExited)
        throw new Refusal($"strace не присоединился: {messages.Result}");
    Probe.Run("strace", ["-f", "-c", "-o", client, sfah, "check", Solution], tree, environment, seconds: 600).Require();
    Probe.Run("kill", ["-INT", $"{tracer.Id}"]).Require();
    tracer.WaitForExit();
    var total = new SortedDictionary<string, long>(StringComparer.Ordinal);
    foreach (var file in new[] { daemon, client })
        // Строка: доля, секунды, мкс на вызов, вызовы, ошибки (могут отсутствовать), имя.
        foreach (var fields in File.ReadLines(file).Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(f => f.Length is 5 or 6 && char.IsAsciiDigit(f[0][0])))
            total[fields[^1]] = total.GetValueOrDefault(fields[^1]) + long.Parse(fields[3], CultureInfo.InvariantCulture);
    return total.Select(p => (p.Key, p.Value));
}

static bool Has(int pid, string variable)
{
    try
    {
        return File.ReadAllText($"/proc/{pid}/environ").Split('\0').Contains(variable);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
        return false;
    }
}

void Report(bool check)
{
    var passport = Provenance.Load(data);
    var session = passport["sessions"]!.AsArray()[^1]!;
    var rows = File.ReadLines(data).Skip(1).Select(line => line.Split('\t')).ToLookup(f => (f[0], f[1]), f => double.Parse(f[2], CultureInfo.InvariantCulture));
    double Calls(string worktrees) => rows[(worktrees, "total")].Single();
    var seconds = rows[("1", "seconds")].Order().ToArray();
    var machine = session["machine"]!;
    var block = string.Create(CultureInfo.InvariantCulture,
        $"On Linux, a check of OrchardCore with no edits takes {seconds[seconds.Length / 2] * 1000:0} ms ({seconds[0] * 1000:0}–{seconds[^1] * 1000:0}, {seconds.Length} runs) and makes {Calls("1") / 1000:0} thousand system calls in the client, the daemon and the workers together; with a second worktree checked, {Calls("2") / 1000:0} thousand. "
        + $"Measured with `mise run profile:noedit` on {((string)session["date"]!)[..10]}: {machine["cpu"]}, {machine["cores"]} cores, {machine["memory_gb"]} GB, {machine["system"]}.\n");
    var document = Host.At("docs/macos.md");
    var text = File.ReadAllText(document);
    const string Begin = "<!-- begin noedit -->\n", End = "<!-- end noedit -->";
    var (from, to) = (text.IndexOf(Begin, StringComparison.Ordinal), text.IndexOf(End, StringComparison.Ordinal));
    if (from < 0 || to < from)
        throw new Refusal("docs/macos.md: нет места для блока noedit");
    var result = text[..(from + Begin.Length)] + block + text[to..];
    if (!check)
        File.WriteAllText(document, result);
    else if (result != text)
        throw new Refusal("docs/macos.md не соответствует данным: mise run profile:noedit:report");
    Console.WriteLine(check ? "docs/macos.md: соответствует данным" : document);
}
