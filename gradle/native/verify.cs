#!/usr/bin/env dotnet
// Сверяет другую установку Gradle со стоковой той же версии: исходы задач, коды выхода, сообщения и файлы на ряде правок.
//
//   mise run gradle:native:verify                                    все проекты verify.json, образ
//   mise run gradle:native:verify -- --project ktlint --keep         один проект, вывод обеих сборок остаётся в рабочей папке verify/
//   mise run gradle:native:verify -- --with flat                     вместо образа установка с одним загрузчиком на JVM
//   mise run gradle:native:verify -- --with stock --fault file       нарочная ошибка (file, task, code, message): сверка обязана её найти
//
// Стоковая сборка идёт дважды: что отличается у неё самой, сравнивать нельзя, такие файлы и строки считаются отдельно.
#:include lib/Runner.cs
#:include build/Steps.cs
#:include ../../scripts/lib/Options.cs

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:native:verify -- [--project имя]... [--with image|flat|stock] [--fault file|task|code|message] [--keep]", ["--project", "--with", "--fault"], ["--keep"]);
    var with = options["--with"] ?? "image";
    var fault = options["--fault"];
    var all = Subject.All();
    var chosen = options.All("--project") is { Length: > 0 } names ? names.Select(n => all.SingleOrDefault(s => s.Name == n) ?? throw new Refusal($"нет такого: {n}")).ToArray() : all;
    var gradle = with switch { "image" => Build.Image, "flat" => Build.Home, "stock" => Pins.Gradle, _ => throw new Refusal($"--with {with}: нужно image, flat или stock") };
    string[] code = ["gradle/native/verify.cs", "gradle/native/verify.json", "gradle/native/build", "gradle/native/java", "gradle/native/patches", "gradle/native/pins.json"];
    var cleanCode = Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]).Length == 0;
    using var box = new Box();
    var bad = 0;
    var broken = new List<string>();
    foreach (var subject in chosen)
    {
        var check = new Check(box, subject, gradle, fault);
        var subjectRows = new List<string>();
        try
        {
            foreach (var result in check.Run())
            {
                var row = string.Join('\t', subject.Name, result.Name, result.Code, result.Tasks, result.Files, result.Unstable, result.Reordered.Count, result.Differences.Count);
                subjectRows.Add(row);
                Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {row}");
                foreach (var file in result.Reordered)
                    Console.WriteLine($"    другой порядок в файле {file}");
                foreach (var line in result.Differences.Take(12))
                    Console.WriteLine($"    {line}");
                bad += result.Differences.Count > 0 ? 1 : 0;
            }
            if (with == "image" && fault is null && cleanCode && subjectRows.Count > 0)
            {
                // Каждый проверенный проект сохраняется со своим паспортом сразу после прогона.
                var file = Host.At($"gradle/native/results/verify.{subject.Name}.tsv");
                File.WriteAllLines(file, ["project\tstep\tcode\ttasks\tfiles\tunstable\treordered\tdifferences", .. subjectRows]);
                Provenance.Write([file], $"mise run gradle:native:verify -- --project {subject.Name}", [(subject.Name, subject.Source)], [("gradle", Pins.GradleVersion)], code);
            }
        }
        catch (Refusal refusal)
        {
            // Проект не удалось подготовить: остальные это не останавливает, но проверка не пройдена.
            Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {subject.Name}\tне проверен: {refusal.Message}");
            broken.Add(subject.Name);
        }
        finally
        {
            Box.Kill();
        }
    }
    if (broken.Count > 0)
        throw new Refusal($"не проверены: {string.Join(", ", broken)}");
    if (fault is not null)
    {
        Console.WriteLine(bad > 0 ? $"нарочная ошибка «{fault}» найдена" : "нарочная ошибка не найдена");
        if (bad == 0)
            throw new Refusal("сверка не видит нарочную ошибку");
        return;
    }
    if (bad > 0)
        throw new Refusal($"отличаются шаги: {bad}");
});

/// <summary>Проект сверки. Правку и ошибку сверка вносит сама в первый по алфавиту исходник: правило одно для всех.</summary>
internal sealed record Subject(string Name, string? Url, string? Commit, string? Sample, string[] Tasks, string Edit)
{
    public string Source => Url is null ? Sample! : $"{Url}@{Commit}";

    public static Subject[] All() =>
        [.. JsonNode.Parse(File.ReadAllText(Host.At("gradle/native/verify.json")))!.AsObject().Select(p => new Subject(p.Key, (string?)p.Value!["url"], (string?)p.Value["commit"], (string?)p.Value["sample"],
            p.Value["tasks"]!.Deserialize<string[]>()!, (string)p.Value["edit"]!))];
}

internal sealed record Step(string Name, int Code, int Tasks, int Files, int Unstable, List<string> Reordered, List<string> Differences);

internal sealed record Outputs(int Code, string[] Lines, Dictionary<string, string> Files);

internal sealed partial class Check(Box box, Subject subject, string other, string? fault)
{
    private readonly string at = Path.Combine(Pins.Work, "verify", subject.Name, "project");

    public IEnumerable<Step> Run()
    {
        Prepare();
        Download();
        // Каждая сторона проходит весь ряд сама, в той же папке и со своей домашней папкой: кэши одной стороны другой не видны.
        foreach (var row in new[] { "edits", "hits" })
        {
            var stock = Known("stock", row);
            var again = Known("again", row);
            var tested = Series("tested", other, row);
            if (row == "edits")
            {
                if (stock.Single(s => s.Name == "build").Outputs.Code != 0)
                    throw new Refusal("не собирается в стоке без сети: сверять нечего");
                Damage(tested);
            }
            for (var i = 0; i < stock.Count; i++)
                yield return Compare(stock[i].Name, stock[i].Outputs, again[i].Outputs, tested[i].Outputs);
        }
    }

    /// <summary>Стоковая сторона зависит только от закреплённых версий и шагов ряда, поэтому её результат хранится до их изменения.</summary>
    private List<(string Name, Outputs Outputs)> Known(string side, string row)
    {
        // Номер ряда растёт, когда меняются его шаги или параметры команды.
        var key = $"3 {Pins.GradleVersion} {subject.Source} {string.Join(' ', subject.Tasks)}{(Cache().Length > 1 ? " без кэша" : "")}";
        var file = Path.Combine(Path.GetDirectoryName(at)!, (row == "edits" ? side : $"{side}.{row}") + ".json");
        if (File.Exists(file) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(file)) is { } saved && saved.Key == key)
            return [.. saved.Steps.Select(s => (s.Name, s.Outputs))];
        var steps = Series(side, Pins.Gradle, row);
        File.WriteAllText(file, JsonSerializer.Serialize(new Saved(key, [.. steps.Select(s => new SavedStep(s.Name, s.Outputs))])));
        return steps;
    }

    private sealed record Saved(string Key, SavedStep[] Steps);

    private sealed record SavedStep(string Name, Outputs Outputs);

    private void Prepare()
    {
        if (!Directory.Exists(at))
        {
            Host.Run("git", ["init", "-q", at]);
            if (subject.Url is not null)
            {
                Host.Run("git", ["-C", at, "fetch", "-q", "--depth", "1", subject.Url, subject.Commit!]);
                Host.Run("git", ["-C", at, "-c", "advice.detachedHead=false", "checkout", "-q", "FETCH_HEAD"]);
            }
            else
            {
                Host.Copy(Host.At(subject.Sample!), at, "build", ".gradle", ".kotlin");
                Host.Run("git", ["-C", at, "add", "-A"]);
                Host.Run("git", ["-C", at, "-c", "user.name=sfah", "-c", "user.email=sfah@localhost", "commit", "-q", "-m", "sample"]);
            }
        }
        Clean();
    }

    private void Clean()
    {
        Host.Run("git", ["-C", at, "checkout", "-q", "--", "."]);
        Host.Run("git", ["-C", at, "clean", "-xffdq"]);
    }

    private static string Home(string side) => Path.Combine(Pins.Work, "verify", "home-" + side);

    /// <summary>Зависимости скачиваются один раз в общую домашнюю папку, каждая сторона получает копию только скачанного.</summary>
    private void Download()
    {
        var ready = Path.Combine(Path.GetDirectoryName(at)!, "ready");
        Runner.PrepareHome(Home("download"));
        if (File.Exists(ready))
            return;
        // Прокси этой машины Gradle берёт из JAVA_TOOL_OPTIONS. Скрипты некоторых проектов сами отсылают отчёт о сборке на gradle.com: --no-scan это запрещает.
        void Online(params string[] arguments) => Host.Run(Path.Combine(Pins.Gradle, "bin", "gradle"), ["--console=plain", "--no-daemon", "--continue", "--no-scan", "-I", Host.At("kotlin/gradle/repositories.init.gradle"), "-I", Host.At("gradle/native/repositories.init.gradle"), .. arguments, .. subject.Tasks],
            [("GRADLE_USER_HOME", Home("download")), ("JAVA_HOME", Pins.Jdk("25"))], at);
        for (var attempt = 1; ; attempt++)
            try
            {
                Online("--no-configuration-cache", "-Dorg.gradle.isolated-projects=false");
                break;
            }
            catch (Refusal) when (attempt < 5)
            {
                // Maven Central отвечает 429 на частые запросы. Скачанное остаётся, следующая попытка продолжает.
                Thread.Sleep(TimeSpan.FromMinutes(1));
            }
        // Не каждый проект умеет configuration cache: тогда стоковая сборка с ним падает и сверка на ней слабая. Запись кэша к тому же качает своё.
        Clean();
        var cache = "--configuration-cache";
        try
        {
            Online(cache);
        }
        catch (Refusal)
        {
            cache = "--no-configuration-cache";
        }
        File.WriteAllText(ready, cache);
        Clean();
    }

    private string[] Cache() => File.ReadAllText(Path.Combine(Path.GetDirectoryName(at)!, "ready")) is "--no-configuration-cache" and var no ? ["-Dorg.gradle.isolated-projects=false", no] : ["--configuration-cache"];

    private List<(string Name, Outputs Outputs)> Series(string side, string gradle, string row)
    {
        var home = Home(side);
        Box.Kill();
        Host.Delete(home);
        Runner.PrepareHome(home);
        Host.Run("cp", ["-a", "--reflink=auto", Path.Combine(Home("download"), "caches", "modules-2"), Directory.CreateDirectory(Path.Combine(home, "caches")).FullName]);
        Clean();
        var file = Path.Combine(at, subject.Edit);
        var original = File.ReadAllText(file);
        List<(string, Outputs)> done = [];
        void Step(string name, params string[] arguments) => done.Add((name, Once(side, name, gradle, home, arguments, at)));
        if (row == "hits")
        {
            // Полное попадание в кэш: результат обязан быть тем же, что у сборки с нуля, и в другом worktree на другом коммите тоже.
            string[] cached = ["--build-cache", .. subject.Tasks];
            Step("filled", cached);
            Host.Run("git", ["-C", at, "clean", "-xffdq", "-e", ".gradle"]);
            Step("deleted", cached);
            var worktree = Path.Combine(Path.GetDirectoryName(at)!, "worktree");
            Host.Delete(worktree);
            Host.Run("git", ["-C", at, "worktree", "prune"]);
            Host.Run("git", ["-C", at, "worktree", "add", "-q", "--detach", worktree, "HEAD"]);
            Host.Run("git", ["-C", worktree, "-c", "user.name=sfah", "-c", "user.email=sfah@localhost", "commit", "-q", "--allow-empty", "--date=2026-01-01T00:00:00Z", "-m", "same content"]);
            done.Add(("worktree", Once(side, "worktree", gradle, home, cached, worktree)));
            Box.Kill();
            Host.Delete(worktree);
            Clean();
            return done;
        }
        Step("tasks", "tasks", "--all");
        Step("build", subject.Tasks);
        Step("again", subject.Tasks);
        File.WriteAllText(file, original + "\n// правка\n");
        Step("comment", subject.Tasks);
        File.WriteAllText(file, original + "\nclass SfahVerify { int answer() { return 42 } }\n".Replace("42 }", file.EndsWith(".java", StringComparison.Ordinal) ? "42; }" : "42 }").Replace("int answer()", file.EndsWith(".kt", StringComparison.Ordinal) ? "fun answer(): Int" : "int answer()"));
        Step("class", subject.Tasks);
        File.WriteAllText(file, original + "\nclass {\n");
        Step("error", subject.Tasks);
        File.WriteAllText(file, original);
        Step("fixed", subject.Tasks);
        Step("unknown", "sfahNoSuchTask");
        Step("clean", ["clean", .. subject.Tasks]);
        Box.Kill();
        Clean();
        return done;
    }

    private Outputs Once(string side, string name, string gradle, string home, string[] arguments, string folder)
    {
        var command = new Command(Path.Combine(gradle, "bin", "gradle"), ["--offline", "--console=plain", "--no-scan", .. Cache(), "-I", Host.At("kotlin/gradle/repositories.init.gradle"), "-I", Host.At("gradle/native/repositories.init.gradle"), .. arguments], folder,
            [("GRADLE_USER_HOME", home), ("JAVA_HOME", Pins.Jdk("25"))]);
        var result = box.Run(command);
        var log = Path.Combine(Path.GetDirectoryName(at)!, $"{side}.{name}.log");
        File.WriteAllText(log, result.Outputs[0]);
        return new(result.Codes[0], [.. result.Outputs[0].Split('\n').Select(l => Tidy(l, side)).Where(l => l.Length > 0)], Files(folder));
    }

    /// <summary>Строка без того, что обязано отличаться: длительность, папка стороны, номер процесса.</summary>
    private static string Tidy(string line, string side)
    {
        line = line.TrimEnd().Replace(Home(side), "$HOME");
        line = Duration().Replace(line, "$1 *");
        // Первая сборка новой домашней папки пишет о запуске демона, а число своих занятых демонов — какое придётся.
        return line.StartsWith("Starting a Gradle Daemon", StringComparison.Ordinal) ? "" : Hash().Replace(line, "#");
    }

    // Случайное число или время сборки в имени файла: 0.0.0-2026-12-27T04-51-22-abc.
    [GeneratedRegex(@"\d{15,}|\d{4}-\d\d-\d\dT\d\d[-:]\d\d[-:]\d\d")]
    private static partial Regex Random();

    [GeneratedRegex(@"(DefaultPlanExecutor\$ExecutorWorker\.run\([\w.:]+\))(\\n\\t[^""\\]+)+")]
    private static partial Regex Caller();

    [GeneratedRegex(@"\b(in|took) (\d+(\.\d+)?(ms|s|m|h)? ?)+(\w+)?")]
    private static partial Regex Duration();

    [GeneratedRegex(@"\d{4}-\d\d-\d\d[T ][\d:.,]+Z?\s+(\w+)\s+\d+ ---")]
    private static partial Regex LogTime();

    [GeneratedRegex(@"(?<=[/_-])[0-9a-z]{22,32}\b")]
    private static partial Regex Hash();

    /// <summary>Всё, что лежит в папке проекта и не отслеживается git, кроме служебных кэшей самого Gradle.</summary>
    private static Dictionary<string, string> Files(string at)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Host.Files(at))
        {
            var name = Path.GetRelativePath(at, file);
            if (name == ".git" || name.StartsWith(".git/", StringComparison.Ordinal) || name.StartsWith(".gradle/", StringComparison.Ordinal) || name.Contains("/.gradle/", StringComparison.Ordinal) || name.StartsWith(".kotlin/", StringComparison.Ordinal))
                continue;
            // Папка отчёта кэша конфигурации названа ключом, который зависит от домашней папки стороны.
            name = Hash().Replace(Random().Replace(name, "#"), "#");
            while (files.ContainsKey(name))
                name += "+";
            // Задачу выполняет либо поток пула, либо главный поток сборки, как решит случай: дальше этого места стек ошибки у стока бывает разный.
            using Stream stream = name.EndsWith("/problems-report.html", StringComparison.Ordinal) ? new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Caller().Replace(File.ReadAllText(file), "$1"))) : File.OpenRead(file);
            files[name] = Contents(stream);
        }
        return files;
    }

    private void Damage(List<(string Name, Outputs Outputs)> tested)
    {
        if (fault is null)
            return;
        var index = tested.FindIndex(t => t.Name == "class");
        var (name, outputs) = tested[index];
        string[] Without(Func<string, bool> which) => outputs.Lines.ToList() is var lines && lines.FindIndex(l => which(l)) is >= 0 and var at ? [.. lines.Where((_, i) => i != at)] : throw new Refusal("нечего портить");
        tested[index] = (name, fault switch
        {
            "file" => outputs with { Files = outputs.Files.Select((f, i) => i == outputs.Files.Count / 2 ? KeyValuePair.Create(f.Key, "0") : f).ToDictionary() },
            "task" => outputs with { Lines = [.. outputs.Lines.Select(l => l.Replace(" UP-TO-DATE", ""))] },
            "message" => outputs with { Lines = Without(l => l.StartsWith("BUILD", StringComparison.Ordinal)) },
            "code" => outputs with { Code = 1 - outputs.Code },
            _ => throw new Refusal($"нет такой ошибки: {fault}"),
        });
    }

    private static Step Compare(string name, Outputs stock, Outputs again, Outputs tested)
    {
        List<string> differences = [], reordered = [];
        // У каждого запуска свои время и номер процесса в журнале приложений, случайные числа в именах временных файлов и ключи кэша.
        // Заголовок задачи Gradle печатает ещё раз, когда между строками её вывода попала другая задача.
        static string Name(string text) => Hash().Replace(Random().Replace(LogTime().Replace(text, "# $1 # ---"), "#"), "#");
        static Outputs Plain(Outputs side) => side with
        {
            Lines = [.. side.Lines.Where(l => !l.StartsWith("> Task ", StringComparison.Ordinal)).Select(Name), .. side.Lines.Where(l => l.StartsWith("> Task ", StringComparison.Ordinal)).Distinct()],
            Files = side.Files.GroupBy(f => Name(f.Key.TrimEnd('+'))).SelectMany(g => g.OrderBy(f => f.Value, StringComparer.Ordinal).Select((f, i) => KeyValuePair.Create(g.Key + new string('+', i), f.Value))).ToDictionary(),
        };
        (stock, again, tested) = (Plain(stock), Plain(again), Plain(tested));
        if (stock.Code != tested.Code)
            differences.Add($"код выхода {tested.Code} вместо {stock.Code}");
        // После первой ошибки Gradle не начинает новых задач. Какие из параллельных успели начаться, у стока решает случай, поэтому сравниваются только упавшие.
        if (stock.Code != 0)
        {
            static Outputs Failed(Outputs side) => side with { Lines = [.. side.Lines.Where(l => l.StartsWith("> Task ", StringComparison.Ordinal) ? l.EndsWith(" FAILED", StringComparison.Ordinal) : !l.Contains(" actionable task", StringComparison.Ordinal))] };
            (stock, again, tested) = (Failed(stock), Failed(again), Failed(tested));
        }
        // Задачи идут параллельно, порядок строк у стока свой в каждом запуске: сравниваются наборы строк.
        var unstable = stock.Lines.Except(again.Lines).Concat(again.Lines.Except(stock.Lines)).ToHashSet();
        foreach (var (line, sign) in Extra(stock.Lines, tested.Lines).Select(l => (l, "нет строки")).Concat(Extra(tested.Lines, stock.Lines).Select(l => (l, "лишняя строка"))))
            if (!unstable.Contains(line))
                differences.Add($"{sign}: {line}");
        var skipped = 0;
        foreach (var file in stock.Files.Keys.Union(tested.Files.Keys).Order(StringComparer.Ordinal))
        {
            var expected = stock.Files.GetValueOrDefault(file);
            if (expected != again.Files.GetValueOrDefault(file))
            {
                skipped++;
                // Содержимое у стока плавает, но сам файл должен быть.
                if (expected is not null && again.Files.ContainsKey(file) && !tested.Files.ContainsKey(file))
                    differences.Add($"нет файла {file}");
            }
            else if (expected is not null && tested.Files.TryGetValue(file, out var actual) && actual != expected && actual.Split('|')[^1] == expected.Split('|')[^1])
                reordered.Add(file);
            else if (expected != tested.Files.GetValueOrDefault(file))
                differences.Add(expected is null ? $"лишний файл {file}" : tested.Files.ContainsKey(file) ? $"другой файл {file}" : $"нет файла {file}");
        }
        return new(name, stock.Code, stock.Lines.Count(l => l.StartsWith("> Task", StringComparison.Ordinal)), stock.Files.Count, skipped, reordered, differences);
    }

    /// <summary>Сумма содержимого и сумма числа вхождений каждого байта: вторая одинакова у файлов, где то же самое записано в другом порядке.</summary>
    private static string Contents(Stream stream)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var (buffer, counts) = (new byte[1 << 16], new long[256]);
        for (int read; (read = stream.Read(buffer)) > 0;)
        {
            hash.AppendData(buffer, 0, read);
            foreach (var one in buffer.AsSpan(0, read))
                counts[one]++;
        }
        return $"{Convert.ToHexStringLower(hash.GetHashAndReset())}|{Convert.ToHexStringLower(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(counts.AsSpan())))}";
    }

    /// <summary>Строки первого набора, которых нет во втором, с учётом повторов.</summary>
    private static IEnumerable<string> Extra(string[] first, string[] second)
    {
        var counts = second.GroupBy(l => l).ToDictionary(g => g.Key, g => g.Count());
        foreach (var line in first)
            if (counts.GetValueOrDefault(line) is > 0 and var count)
                counts[line] = count - 1;
            else
                yield return line;
    }
}
