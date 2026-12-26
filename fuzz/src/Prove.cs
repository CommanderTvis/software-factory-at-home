using System.Text.RegularExpressions;

namespace Sfah.Fuzz;

/// <summary>
/// Проверяет сам фаззер: вносит в копию воркера известную ошибку и требует, чтобы он её нашёл, сжал и записал случай,
/// который повторяется на испорченном sfah и не повторяется на исправном.
/// </summary>
internal sealed partial class Prove(IReadOnlyDictionary<string, string> options, string repository, string clean, string temporary)
{
    private const string NoIncremental = "no-incremental";

    private readonly string source = Path.GetFullPath(options.GetValueOrDefault("--source", repository));
    private readonly string sdk = Search.Supported(repository)[^1];

    public int Run(string[] bugs)
    {
        if (bugs.Length == 0)
            bugs = [.. Directory.GetFiles(Path.Combine(repository, "fuzz/bugs"), "*.patch").Select(path => Path.GetFileNameWithoutExtension(path)!).Order(StringComparer.Ordinal)];
        if (bugs.FirstOrDefault(bug => !File.Exists(Patch(bug))) is { } unknown)
        {
            Console.Error.WriteLine($"sfah-fuzz: нет ошибки {unknown}, они лежат в fuzz/bugs");
            return 2;
        }
        var (next, missed) = (-1, 0);
        Arena.OnThreads(Math.Min(bugs.Length, int.Parse(options.GetValueOrDefault("--jobs", "2"))), _ =>
        {
            while (Interlocked.Increment(ref next) is var i && i < bugs.Length)
            {
                var (found, text) = Find(bugs[i]);
                Console.WriteLine($"{bugs[i]}: {text}");
                if (!found)
                    Interlocked.Increment(ref missed);
            }
        });
        return missed == 0 ? 0 : 1;
    }

    private string Patch(string bug) => Path.Combine(repository, "fuzz/bugs", bug + ".patch");

    private (bool Found, string Text) Find(string bug)
    {
        var work = Path.Combine(repository, "artifacts/fuzz/prove", bug);
        Tool.Delete(work);
        if (Build(bug, work, out var broken) is { } failure)
            return (false, failure);

        var patch = File.ReadAllText(Patch(bug));
        if (patch.Contains("+++ b/worker/src/Relocation/", StringComparison.Ordinal))
            return FindInBuilds(bug, work, broken);
        var search = new Dictionary<string, string>
        {
            ["--sdk"] = sdk, ["--quiet"] = "", ["--builds"] = "0", ["--steps"] = "100", ["--max-cases"] = "1",
            // Ошибку, которая есть и без кэша, видно только в сравнении со стоковым csc.
            ["--stock-rate"] = bug == "lost-warning" ? "1" : "0",
            ["--shrink-time"] = options.GetValueOrDefault("--shrink-time", "3m"),
            // Без пути правки расхождений нет, а недействительным прогон становится в самом конце.
            ["--time"] = bug == NoIncremental ? "30s" : options.GetValueOrDefault("--time", "5m"),
        };
        // Ошибки в пути правки ищет самопроверка воркера: ей не нужен MSBuild на каждый шаг, и правок за то же время в разы больше.
        if (bug != NoIncremental && (patch.Contains("+++ b/worker/src/Reuse/", StringComparison.Ordinal) || patch.Contains("+++ b/worker/src/Roots.cs", StringComparison.Ordinal)))
            search["--self-check"] = "";
        // Имена, которых нет в тексте файла, компилятор ищет сам только в шаблонных конструкциях.
        if (bug == "unrecorded-names")
            (search["--solution"], search["--root"]) = (Path.Combine(repository, "fuzz/patterns/Patterns.slnx"), Path.Combine(repository, "fuzz/patterns"));

        var problem = "";
        var first = int.Parse(options.GetValueOrDefault("--seed", "1"));
        // Случай, который держится на порядке потоков, может не повториться. Тогда поиск идёт с другим seed.
        for (var seed = first; seed < first + int.Parse(options.GetValueOrDefault("--tries", "3")); seed++)
        {
            var cases = Path.Combine(work, "cases" + seed);
            var log = Path.Combine(work, $"fuzz{seed}.log");
            int code;
            using (var file = new StreamWriter(log) { AutoFlush = true })
            {
                code = new Search(new Dictionary<string, string>(search) { ["--seed"] = seed.ToString(), ["--out"] = cases },
                    repository, broken, Path.Combine(temporary, $"{bug}{seed}"), TextWriter.Synchronized(file)).Run();
            }
            var text = File.ReadAllText(log);
            if (bug == NoIncremental)
            {
                return code == 2 && text.Contains("прогон недействителен", StringComparison.Ordinal)
                    ? (true, "найдена, прогон признан недействительным") : (false, $"НЕ НАЙДЕНА, код {code}, журнал {log}");
            }
            if (code != 1 || Case.Find([cases]) is not [var found, ..])
            {
                problem = $"НЕ НАЙДЕНА, журнал {log}";
                continue;
            }
            var (bad, good) = (Repro(found, broken, Path.Combine(work, "repro.log")), Repro(found, clean, Path.Combine(work, "repro-clean.log")));
            if (bad == 1 && good == 0)
                return (true, $"найдена, seed {seed}. {Edit().Match(text).Value}. {Shrunk().Match(text).Value} Случай: {found}");
            problem = $"случай не повторяется (испорченный sfah: код {bad}, исправный: код {good}), журнал {work}/repro.log";
        }
        return (false, problem);
    }

    /// <summary>Ошибки переноса между worktree видны только в файлах, которые записала сборка.</summary>
    private (bool Found, string Text) FindInBuilds(string bug, string work, string broken)
    {
        var problem = "";
        var first = int.Parse(options.GetValueOrDefault("--seed", "1"));
        for (var seed = first; seed < first + int.Parse(options.GetValueOrDefault("--tries", "3")); seed++)
        {
            var search = new Dictionary<string, string>
            {
                ["--sdk"] = sdk, ["--quiet"] = "", ["--steps"] = "15", ["--max-cases"] = "1", ["--seed"] = ((seed + 1) * 1000).ToString(),
                ["--shrink-time"] = options.GetValueOrDefault("--shrink-time", "1m"), ["--time"] = options.GetValueOrDefault("--time", "5m"),
                ["--out"] = Path.Combine(work, "cases" + seed),
            };
            var log = Path.Combine(work, $"fuzz{seed}.log");
            int code;
            using (var file = new StreamWriter(log) { AutoFlush = true })
                code = new Builds(search, repository, broken, Path.Combine(temporary, $"{bug}{seed}"), TextWriter.Synchronized(file)).Run();
            if (code != 1 || Directory.GetDirectories(search["--out"]) is not [var found, ..])
            {
                problem = $"НЕ НАЙДЕНА, журнал {log}";
                continue;
            }
            using var replay = new StreamWriter(Path.Combine(work, "repro.log")) { AutoFlush = true };
            int Again(string sfah) => new Builds(search, repository, sfah, Path.Combine(temporary, $"{bug}{seed}r"), replay).Replay(found);
            var (bad, good) = (Again(broken), Again(clean));
            if (bad == 1 && good == 0)
                return (true, $"найдена, seed {(seed + 1) * 1000}. {Trials().Match(File.ReadAllText(log)).Value}. Случай: {found}");
            problem = $"случай не повторяется (испорченный sfah: код {bad}, исправный: код {good}), журнал {work}/repro.log";
        }
        return (false, problem);
    }

    /// <summary>Собирает sfah с ошибкой в <paramref name="work"/>. Возвращает причину неудачи.</summary>
    private string? Build(string bug, string work, out string broken)
    {
        var tree = Path.Combine(work, "tree");
        var program = Path.GetFileName(clean);
        broken = Path.Combine(work, "dist/bin", program);
        foreach (var name in new[] { "worker", "scripts", "roslyn" })
            Copy(Path.Combine(source, name), Path.Combine(tree, name));
        foreach (var name in new[] { "mise.toml", "mise.lock" })
            File.Copy(Path.Combine(source, name), Path.Combine(tree, name));
        // Ошибки вносятся в воркер, а Roslyn с патчами берётся готовый.
        var ready = Path.Combine(source, "artifacts/roslyn");
        if (!File.ReadAllText(Patch(bug)).Contains("+++ b/roslyn/", StringComparison.Ordinal) && Directory.Exists(Path.Combine(source, ".roslyn")) && Directory.Exists(ready))
        {
            Copy(ready, Path.Combine(tree, "artifacts/roslyn"));
            // Без отметок Roslyn собирался бы ещё раз, а через ссылку на .roslyn он выходит без ресурсов, и любая программа не собралась бы.
            Copy(Path.Combine(source, "artifacts/stamps"), Path.Combine(tree, "artifacts/stamps"));
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(tree, ".roslyn"), Path.Combine(source, ".roslyn"));
            }
            catch (IOException)
            {
                // В Windows на ссылку нужны права.
                Copy(Path.Combine(source, ".roslyn"), Path.Combine(tree, ".roslyn"));
            }
        }
        // Папка лежит внутри репозитория. Без этой границы git молча пропустил бы файлы вне его корня.
        var (code, output, errors) = Tool.Run("git", tree, ["apply", "--ignore-whitespace", Patch(bug)],
            new Dictionary<string, string?> { ["GIT_CEILING_DIRECTORIES"] = work });
        if (code != 0)
            return $"патч не ложится: {(output + errors).Trim()}";
        // То же, что mise run build:worker. Инструменты уже в PATH, а самой mise там может не быть, если её запустил scripts/mise.
        (code, output, errors) = Tool.Run("dotnet", tree, ["run", "--file", "scripts/build.cs", "--", "worker", sdk],
            new Dictionary<string, string?> { ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0" }, seconds: 1800);
        File.WriteAllText(Path.Combine(work, "build.log"), output + errors);
        if (code != 0)
            return $"воркер не собрался, код {code}, журнал {work}/build.log";
        Directory.CreateDirectory(Path.GetDirectoryName(broken)!);
        File.Copy(clean, broken);
        Directory.CreateDirectory(Path.Combine(work, "dist/libexec/sfah"));
        Directory.Move(Path.Combine(tree, "artifacts/workers"), Path.Combine(work, "dist/libexec/sfah/workers"));
        return null;
    }

    private static int Repro(string folder, string sfah, string log)
    {
        var (code, output, errors) = Tool.Run("dotnet", folder, ["run", "--file", Case.Repro, "--", sfah],
            new Dictionary<string, string?> { ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0" }, seconds: 900);
        File.WriteAllText(log, output + errors);
        return code;
    }

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var folder in Directory.GetDirectories(from).Where(folder => Path.GetFileName(folder) is not ("bin" or "obj")))
            Copy(folder, Path.Combine(to, Path.GetFileName(folder)));
    }

    [GeneratedRegex("Сжато за [0-9]+ запусков")]
    private static partial Regex Trials();

    [GeneratedRegex("расхождение на правке [0-9]+")]
    private static partial Regex Edit();

    [GeneratedRegex("Шагов было .*(?= Случай:)")]
    private static partial Regex Shrunk();
}
