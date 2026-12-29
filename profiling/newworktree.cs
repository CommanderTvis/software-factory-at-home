#!/usr/bin/env dotnet
// Что проверяется заново в новом worktree на osu!: первое дерево, второе с тем же содержимым, потом по одной правке тела в каждом.
// Каждый ответ сверяется с sfah check --no-cache в третьем worktree с тем же содержимым и своим демоном: в замеряемом дереве
// полная проверка обновила бы план и файлы в obj.
//
//   dotnet run --file profiling/newworktree.cs -- --runs 5
#:include ../scripts/lib/Probe.cs
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

const string Sdk = "10.0.404", Url = "https://github.com/ppy/osu", Commit = "fbbb469a0f91864804a1bd2b1f39a03b020a8add", Solution = "osu.Desktop.slnf";
const string Source = "osu.Game/Beatmaps/BeatmapManager.cs";
var data = Host.At("profiling/results/newworktree/osu.tsv");
var work = Host.At("artifacts/newworktree");
var sfah = Host.At("artifacts/dist/bin/sfah");
string[] trees = [.. new[] { "first", "second", "reference" }.Select(name => Path.Combine(work, name))];
(string Method, string Argument)[] edits =
[
    ("public bool Hide(BeatmapInfo beatmapInfo)", "beatmapInfo"),
    ("public void DeleteDifficultyImmediately(BeatmapInfo beatmapInfo)", "beatmapInfo"),
];

return Host.Script(() =>
{
    var runs = args is ["--runs", var count] ? int.Parse(count, CultureInfo.InvariantCulture) : 5;
    Prepare();
    var lines = new List<string> { "run\tstep\tseconds\texit\tfrom_cache\tbodies_only\tfull\tsame_as_no_cache" };
    var differences = 0;
    for (var run = 1; run <= runs; run++)
    {
        foreach (var tree in trees)
            Probe.Run("git", ["checkout", "-q", "--", Source], tree).Require();
        var home = Path.Combine(work, "home");
        var referenceHome = Path.Combine(work, "home-reference");
        Host.Delete(home);
        Host.Delete(referenceHome);
        try
        {
            Step(run, "first worktree, first check", 0, null);
            Step(run, "second worktree, same content", 1, null);
            // Сначала новый worktree: в нём это первая правка.
            Step(run, "second worktree, first body edit", 1, 0);
            Step(run, "first worktree, body edit", 0, 1);
        }
        finally
        {
            Probe.Run(sfah, ["stop"], work, [("SFAH_HOME", home)]);
            Probe.Run(sfah, ["stop"], work, [("SFAH_HOME", referenceHome)]);
        }

        void Step(int number, string name, int tree, int? edit)
        {
            if (edit is { } index)
                Insert(trees[tree], edits[index]);
            // Воркер не запоминает хеш файла, записанного только что.
            File.Copy(Path.Combine(trees[tree], Source), Path.Combine(trees[2], Source), overwrite: true);
            Thread.Sleep(1500);
            var answer = Check(trees[tree], home, ["--verbose"]);
            var reference = Check(trees[2], referenceHome, ["--no-cache"]);
            var same = answer.Code == reference.Code && answer.Diagnostics.SequenceEqual(reference.Diagnostics);
            differences += same ? 0 : 1;
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"{number}\t{name}\t{answer.Seconds:0.00}\t{answer.Code}\t{answer.Cached}\t{answer.Bodies}\t{answer.Full}\t{(same ? "yes" : "no")}"));
            Console.WriteLine(lines[^1]);
            File.WriteAllLines(Path.Combine(work, $"notes-{number}-{name.Replace(' ', '-').Replace(",", "")}.txt"), answer.Notes);
            if (!same)
                Console.WriteLine($"ответ:\n{string.Join('\n', answer.Diagnostics.Except(reference.Diagnostics).Take(20))}\nбез кэша:\n{string.Join('\n', reference.Diagnostics.Except(answer.Diagnostics).Take(20))}");
        }
    }
    if (runs >= 5)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(data)!);
        File.WriteAllText(data, string.Join('\n', lines) + "\n");
        Console.WriteLine(Provenance.Write([data], $"dotnet run --file profiling/newworktree.cs -- --runs {runs}", [("osu", $"{Url}@{Commit}")],
            [("sdk", Sdk), ("runs", $"{runs}"), ("solution", Solution)], [.. Provenance.Code, "profiling/newworktree.cs"]));
    }
    if (differences > 0)
        throw new Refusal($"ответов, не совпавших с sfah check --no-cache: {differences}");
});

void Prepare()
{
    if (!Directory.Exists(trees[2]))
    {
        Host.Delete(work);
        Directory.CreateDirectory(trees[0]);
        Host.Run("git", ["init", "-q"], directory: trees[0]);
        Host.Run("git", ["fetch", "-q", "--depth", "1", Url, Commit], directory: trees[0]);
        Host.Run("git", ["checkout", "-q", "FETCH_HEAD"], directory: trees[0]);
        foreach (var tree in trees.Skip(1))
            Host.Run("git", ["worktree", "add", "-q", "--detach", tree], directory: trees[0]);
    }
    foreach (var tree in trees)
    {
        File.WriteAllText(Path.Combine(tree, "global.json"), "{\"sdk\":{\"version\":\"" + Sdk + "\",\"rollForward\":\"disable\"}}");
        Probe.Run("dotnet", ["restore", Solution, "-v:q"], tree, [("MSBUILDDISABLENODEREUSE", "1")], seconds: 1800).Require();
    }
}

(double Seconds, int Code, string[] Diagnostics, string[] Notes, int Cached, int Bodies, int Full) Check(string tree, string home, string[] options)
{
    var answer = Probe.Run(sfah, ["check", Solution, "--json", "--limit", "0", .. options], tree,
        [("SFAH_HOME", home), ("MSBUILDDISABLENODEREUSE", "1"), ("DOTNET_CLI_USE_MSBUILD_SERVER", "0")], seconds: 900);
    if (answer.Code is not (0 or 1))
        answer.Require();
    using var document = JsonDocument.Parse(answer.Text);
    var root = document.RootElement;
    string Portable(string text) => text.Replace(tree, "{root}", StringComparison.Ordinal);
    string[] diagnostics = [.. root.GetProperty("diagnostics").EnumerateArray().Select(item => Portable(item.GetRawText())).Order(StringComparer.Ordinal)];
    string[] notes = [.. root.GetProperty("notes").EnumerateArray().Select(note => note.GetString()!)];
    // Строка проекта: время, откуда ответ и имя. Так же их разбирает fuzz/src/Outcome.cs.
    var (cached, bodies, full) = (0, 0, 0);
    foreach (var note in notes)
    {
        if (Regex.Match(note, @"^\s*\d+ ms  (?<from>cache|body |     )?(  )?(?<name>\S.*)$") is not { Success: true } timing)
        {
            full -= note.Contains(": skipped,", StringComparison.Ordinal) ? 1 : 0;
            continue;
        }
        var from = timing.Groups["from"].Value.Trim();
        cached += from == "cache" ? 1 : 0;
        bodies += from == "body" ? 1 : 0;
        full += from == "" && !timing.Groups["name"].Value.StartsWith("project plan", StringComparison.Ordinal) ? 1 : 0;
    }
    return (answer.Seconds, answer.Code, diagnostics, notes, cached, bodies, full);
}

void Insert(string tree, (string Method, string Argument) edit)
{
    var path = Path.Combine(tree, Source);
    var source = Encoding.UTF8.GetString(File.ReadAllBytes(path));
    var newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
    var from = $"        {edit.Method}{newline}        {{{newline}";
    if (!source.Contains(from, StringComparison.Ordinal))
        throw new Refusal($"{Source}: не найден метод {edit.Method}");
    File.WriteAllBytes(path, Encoding.UTF8.GetBytes(source.Replace(from, $"{from}            System.ArgumentNullException.ThrowIfNull({edit.Argument});{newline}", StringComparison.Ordinal)));
}
