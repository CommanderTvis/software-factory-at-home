using System.Text;
using System.Text.Json;

namespace Sfah.Fuzz;

/// <summary>
/// Самостоятельный случай: папка, которой для повтора хватает sfah и dotnet. Правки лежат обычными файлами.
/// </summary>
internal static class Case
{
    public const string Repro = "repro.cs";

    private const string Deleted = "deleted.txt";

    private sealed record StepInfo(int Round, int Tree, string Kind, string Note, bool Commit, int RaceMs, bool Build, string Folder, int? RestartMs = null);

    private sealed record Info(string? Sdk, string Target, int Seed, Difference Difference, StepInfo[] Steps);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <param name="remark">Примечание для README, на английском.</param>
    public static void Write(string directory, Finding finding, Scenario scenario, Difference difference, string remark)
    {
        Tool.Delete(directory);
        State.Write(Path.Combine(directory, "start"), scenario.Start, finding.Binary);
        var steps = new List<StepInfo>();
        foreach (var (round, index) in scenario.Rounds.Select((r, i) => (r, i)))
        {
            foreach (var step in round)
            {
                var folder = $"steps/{steps.Count + 1:00}-tree{step.Tree}";
                steps.Add(new StepInfo(index, step.Tree, step.Kind, step.Note, step.Commit, step.RaceMs, step.Build, folder, step.RestartMs));
                var target = Path.Combine(directory, folder);
                Directory.CreateDirectory(target);
                State.Write(target, step.Writes.Where(w => w.Value is not null));
                var deleted = step.Writes.Where(w => w.Value is null).Select(w => w.Key + "\n").ToArray();
                if (deleted.Length > 0)
                    File.WriteAllText(Path.Combine(target, Deleted), string.Concat(deleted));
            }
        }
        File.WriteAllText(Path.Combine(directory, "case.json"), JsonSerializer.Serialize(new Info(finding.Settings.Sdk, finding.Settings.Target, finding.Seed, difference, [.. steps]), Json) + "\n");
        File.WriteAllText(Path.Combine(directory, "README.md"), Describe(finding, difference, steps, remark));
        File.WriteAllText(Path.Combine(directory, Repro), Script(directory, finding.Settings.Target, difference, steps));
    }

    /// <summary>Записывает repro.cs заново: он целиком следует из case.json и файлов шагов.</summary>
    public static void Rewrite(string directory)
    {
        var info = Load(directory);
        File.WriteAllText(Path.Combine(directory, Repro), Script(directory, info.Target, info.Difference, info.Steps));
    }

    /// <summary>Каждая папка — либо случай, либо место, где лежат случаи.</summary>
    public static string[] Find(IEnumerable<string> folders) =>
        [.. folders.Select(folder => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)))
            .SelectMany(folder => IsCase(folder) ? (string[])[folder] : [.. Directory.GetDirectories(folder).Where(IsCase).Order(StringComparer.Ordinal)])];

    private static bool IsCase(string folder) => File.Exists(Path.Combine(folder, "case.json")) || Builds.IsCase(folder);

    private static Info Load(string directory) =>
        JsonSerializer.Deserialize<Info>(File.ReadAllText(Path.Combine(directory, "case.json")), Json)!;

    /// <summary>Читает случай обратно, чтобы повторить его теми же средствами, которыми он найден.</summary>
    public static (Scenario Scenario, IReadOnlyDictionary<string, byte[]> Binary, string? Sdk, string Target, Difference Difference) Read(string directory)
    {
        var info = Load(directory);
        var (start, binary) = State.Read(Path.Combine(directory, "start"));
        var rounds = info.Steps.GroupBy(s => s.Round).OrderBy(g => g.Key).Select(group => group.Select(step =>
        {
            var folder = Path.Combine(directory, step.Folder);
            var (written, _) = Directory.Exists(folder) ? State.Read(folder) : (new State(System.Collections.Immutable.ImmutableSortedDictionary<string, string>.Empty), []);
            var writes = new SortedDictionary<string, string?>(StringComparer.Ordinal);
            foreach (var (path, text) in written.Files.Where(f => f.Key != Deleted))
                writes[path] = text;
            foreach (var path in written.Files.TryGetValue(Deleted, out var list) ? list.Split('\n', StringSplitOptions.RemoveEmptyEntries) : [])
                writes[path] = null;
            return new Step(step.Tree, step.Kind, step.Note, writes, step.Commit, step.RaceMs, step.Build, step.RestartMs);
        }).ToArray());
        return (new Scenario(start, [.. rounds]), binary, info.Sdk, info.Target, info.Difference);
    }

    private static string Describe(Finding finding, Difference difference, List<StepInfo> steps, string remark)
    {
        var text = new StringBuilder();
        var kind = English.Kind(difference.Kind);
        text.Append($"# {char.ToUpperInvariant(kind[0])}{kind[1..]}\n\n");
        text.Append($"The answer of `sfah check` is compared with: {English.Kind(difference.Against)}. SDK {finding.Settings.Sdk ?? "default"}, seed {finding.Seed}. {remark}\n\n");
        text.Append("Reproduce without the fuzzer: `dotnet run --file repro.cs -- path/to/sfah`. Exit code 1 means the difference is there.\n\n");
        text.Append("## Steps\n\nThe initial state is in `start`, the files of each step are in `steps`. `sfah check` runs after every step.\n\n");
        foreach (var (step, index) in steps.Select((s, i) => (s, i)))
            text.Append($"{index + 1}. worktree {step.Tree}, {English.Kind(step.Kind)}: {English.Note(step.Note).ReplaceLineEndings(" ")}{(step.Commit ? ", then a commit" : "")}{(step.Build && step.Note != "dotnet build" ? ", then dotnet build" : "")}{(step.RaceMs > 0 ? $", written {step.RaceMs} ms after another check started" : "")}{(step.RestartMs is { } pause ? $"; before this round the daemon was stopped {pause} ms after the previous answers" : "")}\n");
        text.Append("\nStep descriptions were made during the search. After shrinking, a step's files may hold only a part of that edit.\n\n## Difference\n\n```\n");
        foreach (var line in difference.Missing)
            text.Append($"missing: {English.Line(line)}\n");
        foreach (var line in difference.Extra)
            text.Append($"extra:   {English.Line(line)}\n");
        return text.Append("```\n").ToString();
    }

    private static string Script(string directory, string target, Difference difference, IReadOnlyList<StepInfo> steps)
    {
        var text = new StringBuilder($$"""
            // Повторяет случай на пустом кэше: dotnet run --file repro.cs -- путь/к/sfah
            // Без параметра берётся sfah из PATH. Код 1 — расхождение есть, 0 — его нет.
            using System.Diagnostics;{{(difference.Against == Difference.Stock ? "\nusing System.Text.RegularExpressions;" : "")}}

            var here = (string)AppContext.GetData("EntryPointFileDirectoryPath")!;
            var sfah = args.Length > 0 ? Path.GetFullPath(args[0]) : "sfah";
            var work = Directory.CreateTempSubdirectory("sfah-repro-").FullName;
            // На macOS временная папка доступна и через ссылку, а программы печатают настоящий путь.
            if (Directory.Exists("/private" + work))
                work = "/private" + work;
            Environment.SetEnvironmentVariable("SFAH_MEMORY_MB", Environment.GetEnvironmentVariable("SFAH_MEMORY_MB") ?? "1024");

            """);
        if (difference.Against == Difference.Worker)
        {
            text.Append("""
                // Воркер сам сверяет проверку правки с полной.
                Environment.SetEnvironmentVariable("SFAH_VERIFY_INCREMENTAL", "1");
                Environment.SetEnvironmentVariable("IncludeSourceRevisionInInformationalVersion", "false");

                """);
        }
        text.Append("""
            var unconfirmed = false;
            var finished = false;
            string[] ours = [];
            Console.CancelKeyPress += (_, _) => Finish();
            try
            {

            """);
        foreach (var round in steps.GroupBy(s => s.Round))
        {
            var actions = round.Select(step => (Step: step, Lines: Actions(step))).ToArray();
            if (round.Select(step => step.RestartMs).FirstOrDefault(pause => pause is not null) is { } pause)
                text.Append($"    // Демон останавливается, пока воркер, может быть, ещё пишет на диск.\n    Thread.Sleep({pause});\n    Run(sfah, work, \"home\", [\"stop\"]);\n");
            foreach (var (step, _) in actions)
                text.Append($"    // Worktree {step.Tree}, {$"{step.Kind}: {step.Note}".TrimEnd(' ', ':').ReplaceLineEndings(" ")}\n");
            if (actions.Length == 1)
                text.Append(string.Concat(actions[0].Lines.Select(line => $"    {line}\n")));
            else
                text.Append($"    Together(\n{string.Join(",\n", actions.Select(a => $"        () => {{ {string.Join(' ', a.Lines)} }}"))});\n");
        }
        text.Append(difference.Against == Difference.Worker
            ? """

                  Console.WriteLine(unconfirmed ? string.Join('\n', ours) : "расхождения нет");
                  return unconfirmed ? 1 : 0;

              """
            : difference.Against == Difference.Stock
            ? $$"""

                  // Сравниваются только диагностики компилятора. Проекты, зависящие от сломанных, стоковый csc не компилирует.
                  var stock = Path.Combine(work, "stock");
                  Copy(Tree({{steps[^1].Tree}}), stock);
                  var built = Run("dotnet", stock, "home", [{{Build(target)}}]);
                  return Compare("стоковый csc", Compiler(built.StandardOutput.Split('\n'), stock), Compiler(ours, stock));

              """
            : $$"""

                  // Полная проверка идёт в чистой копии и со своим демоном: чужие obj и bin ей тоже мешали бы.
                  var full = Path.Combine(work, "full");
                  Copy(Tree({{steps[^1].Tree}}), full);
                  return Compare("полная проверка", Ask(full, "full-home", "--no-cache"), ours);

              """);
        text.Append($$"""
            }
            finally
            {
                Finish();
            }

            string Tree(int tree)
            {
                var root = Path.Combine(work, "tree" + tree);
                if (!Directory.Exists(root))
                {
                    Copy(Path.Combine(here, "start"), root);
                    File.WriteAllText(Path.Combine(root, ".git"), "gitdir: elsewhere\n");
                }
                return root;
            }

            string[] Check(int tree) => Ask(Tree(tree), "home");

            // Последняя строка ответа — итог со временем, сравнивать её незачем. Код 2 с обеих сторон — согласие.
            string[] Ask(string root, string home, params string[] more)
            {
                var answer = Run(sfah, root, home, ["check", {{Quoted(target)}}, "--limit", "0", .. more]);
                if (answer.StandardError.Contains("was not confirmed"))
                {
                    unconfirmed = true;
                    Console.WriteLine(answer.StandardError.Trim());
                }
                var lines = answer.ExitStatus.ExitCode == 2 ? [] : answer.StandardOutput.TrimEnd().Split('\n').SkipLast(1).Select(line => line.TrimEnd());
                return [.. lines, $"код {answer.ExitStatus.ExitCode}"];
            }

            ProcessTextOutput Run(string program, string root, string home, string[] arguments)
            {
                // После Ctrl-C новая проверка снова подняла бы демон.
                if (finished && arguments is not ["stop"])
                    Thread.Sleep(Timeout.Infinite);
                var start = new ProcessStartInfo(program, arguments) { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
                start.Environment["SFAH_HOME"] = Path.Combine(work, home);
                return Process.RunAndCaptureText(start);
            }

            // Время файлов не сохраняется: для MSBuild и sfah это обычная новая запись.
            void Copy(string from, string to)
            {
                foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
                {
                    var path = Path.GetRelativePath(from, file);
                    if (path == "{{Deleted}}" || path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
                        continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(to, path))!);
                    File.WriteAllBytes(Path.Combine(to, path), File.ReadAllBytes(file));
                }
            }

            void Finish()
            {
                finished = true;
                foreach (var home in new[] { "home", "full-home" }.Where(home => Directory.Exists(Path.Combine(work, home))))
                    Run(sfah, work, home, ["stop"]);
                // Остановленный демон ещё может дописывать журнал.
                for (var left = 50; Directory.Exists(work) && left > 0; left--)
                {
                    try { Directory.Delete(work, recursive: true); }
                    catch (IOException) { Thread.Sleep(100); }
                }
            }

            """);
        // Остальное нужно не каждому случаю.
        if (steps.Any(HasFiles))
        {
            text.Append($$"""

                void Put(int tree, string step)
                {
                    Copy(Path.Combine(here, step), Tree(tree));
                    var deleted = Path.Combine(here, step, "{{Deleted}}");
                    foreach (var path in File.Exists(deleted) ? File.ReadAllLines(deleted) : [])
                        File.Delete(Path.Combine(Tree(tree), path));
                }

                """);
        }
        if (steps.Any(step => step.RaceMs > 0 && HasFiles(step)))
        {
            text.Append("""

                // Файлы меняются, пока идёт другая проверка. Её ответ ни о чём не говорит.
                void PutDuringCheck(int tree, string step, int milliseconds)
                {
                    var other = Task.Run(() => Check(tree));
                    Thread.Sleep(milliseconds);
                    Put(tree, step);
                    other.Wait();
                }

                """);
        }
        if (steps.Any(step => step.Build))
            text.Append($"\nvoid Build(int tree) => Run(\"dotnet\", Tree(tree), \"home\", [{Build(target)}]);\n");
        if (steps.GroupBy(step => step.Round).Any(round => round.Count() > 1))
        {
            text.Append("""

                void Together(params Action[] steps)
                {
                    var threads = steps.Select(step => new Thread(() => step())).ToList();
                    threads.ForEach(thread => thread.Start());
                    threads.ForEach(thread => thread.Join());
                }

                """);
        }
        if (difference.Against == Difference.Stock)
        {
            text.Append("""

                string[] Compiler(string[] lines, string root) =>
                    [.. lines.Where(line => Regex.IsMatch(line, "(error|warning) CS[0-9]+:"))
                        .Select(line => Regex.Replace(line.TrimEnd().Replace(root + Path.DirectorySeparatorChar, "").Replace('\\', '/'), @"^CSC : | \[[^\]]*\]$", ""))];

                """);
        }
        if (difference.Against != Difference.Worker)
        {
            text.Append("""

                int Compare(string against, string[] expected, string[] actual)
                {
                    foreach (var line in expected.Except(actual).Order())
                        Console.WriteLine($"нет:     {line}");
                    foreach (var line in actual.Except(expected).Order())
                        Console.WriteLine($"лишнее:  {line}");
                    var same = !unconfirmed && expected.ToHashSet().SetEquals(actual);
                    Console.WriteLine(same ? "расхождения нет" : $"расхождение, образец — {against}");
                    return same ? 0 : 1;
                }

                """);
        }
        return text.ToString();

        bool HasFiles(StepInfo step) =>
            Directory.Exists(Path.Combine(directory, step.Folder)) && Directory.EnumerateFileSystemEntries(Path.Combine(directory, step.Folder)).Any();

        string[] Actions(StepInfo step)
        {
            string[] put = !HasFiles(step) ? [] : step.RaceMs > 0 ? [$"PutDuringCheck({step.Tree}, \"{step.Folder}\", {step.RaceMs});"] : [$"Put({step.Tree}, \"{step.Folder}\");"];
            string[] build = step.Build ? [$"Build({step.Tree});"] : [];
            return [.. put, .. build, $"{(step == steps[^1] ? "ours = " : "")}Check({step.Tree});"];
        }
    }

    private static string Build(string target) => string.Join(", ", StockBuild.Arguments(target).Select(Quoted));

    private static string Quoted(string text) => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(text, quote: true);
}
