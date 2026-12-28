#!/usr/bin/env dotnet
// Сверяет готовую команду sfah на проекте Kotlin с чистой сборкой Gradle: демон, перезапуски, состояния на диске, отказы воркера.
// Правки исходников сверяет verify.cs, здесь только то, что добавляют CLI и демон. Сначала: mise run build.
//
//   mise run kotlin:verify-cli                    все случаи, потом случаи с нарочными ошибками воркера
//   mise run kotlin:verify-cli -- --only damaged  один случай
//   mise run kotlin:verify-cli -- --no-faults
//
// Код 0 — ответы совпали, и каждая нарочная ошибка найдена.
#:property PublishAot=false
#:include lib/Gradle.cs
#:include ../scripts/lib/Options.cs
#:include ../scripts/lib/Probe.cs

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run kotlin:verify-cli -- [--only случай]... [--no-faults]", ["--only"], ["--no-faults"]);
    Gradle.Prepare(Subject.All().Values);
    using var bench = new Bench();
    (string Name, Action<Bench> Body, string? Fault)[] cases =
    [
        ("shared", Cases.Shared, null),
        ("restart", Cases.Restart, null),
        ("damaged", Cases.Damaged, "damaged"),
        ("inputs", Cases.Inputs, "inputs"),
        // Верны ли сами первые ошибки, проверяет verify.cs, там же и нарочная ошибка в них.
        ("hasty", Cases.Hasty, null),
        ("refusal", Cases.Refusal, null),
        ("mixed", Cases.Mixed, null),
        ("paths", Cases.Paths, null),
        ("no-jdk", Cases.NoJdk, null),
    ];
    var only = options.All("--only");
    if (only.Except(cases.Select(c => c.Name)).ToArray() is { Length: > 0 } unknown)
        throw new Refusal($"нет случая {string.Join(", ", unknown)}");
    var failed = 0;
    foreach (var (name, body, fault) in cases.Where(c => only.Length == 0 || only.Contains(c.Name)))
    {
        var problem = bench.Try(body, fault: null);
        Console.WriteLine($"{name,-10} {(problem is null ? "сошлось" : $"НЕ СОШЛОСЬ: {problem}")}");
        failed += problem is null ? 0 : 1;
        if (fault is null || problem is not null || options.Has("--no-faults"))
            continue;
        var found = bench.Try(body, fault);
        Console.WriteLine($"{"",-10} ошибка {fault} {(found is null ? "НЕ НАЙДЕНА" : $"найдена: {found.Split('\n')[0]}")}");
        failed += found is null ? 1 : 0;
    }
    if (failed > 0)
        throw new Refusal("сверка не прошла");
});

/// <summary>Расхождение, а не сбой самой проверки.</summary>
internal sealed class Mismatch(string message) : Exception(message);

/// <param name="Messages">Вид, место и текст, пути от корня сборки.</param>
internal sealed record Said(int Code, string[] Messages, JsonNode? Raw)
{
    public string[] Errors => [.. Messages.Where(m => m.StartsWith("error", StringComparison.Ordinal))];
    public bool Incomplete => (bool)Raw!["incomplete"]!;
    public string Notes => string.Join('\n', Raw!["notes"]!.AsArray().Select(n => (string)n!));
    public bool Slow => Notes.Contains("instead of the worker", StringComparison.Ordinal);
}

/// <summary>Свой демон, свой домашний каталог Gradle и копии примера, у каждого случая новые.</summary>
internal sealed class Bench : IDisposable
{
    private readonly string work = Path.Combine(Subject.Work, "cli");
    private readonly List<(string Name, string? Value)> environment = [];
    private int number;

    public string Home { get; private set; } = "";

    public Bench()
    {
        if (!File.Exists(Program))
            throw new Refusal($"нет {Program}: сначала mise run build");
        Host.Delete(work);
        Warm();
    }

    /// <summary>
    /// Одна обычная сборка примера в общем домашнем каталоге, до ссылок на него. На чистой машине ссылаться ещё не на что,
    /// а ключ кэша конфигурации Gradle по ссылке не создаёт: воркер остался бы без списка входов, и случаи restart и inputs не сходились бы.
    /// </summary>
    private void Warm()
    {
        var root = Sample("warm");
        var built = Probe.Run(Path.Combine(root, "gradlew"), ["-q", "--configuration-cache", "-I", Gradle.Scripts[1], "classes"], root,
            [("GRADLE_USER_HOME", Gradle.Home), ("JAVA_HOME", Subject.Java(Subject.GradleJdk))]);
        if (built.Code != 0)
            throw new Refusal($"пример не собрался:\n{built.Text}");
        Probe.Run(Path.Combine(root, "gradlew"), ["--stop"], root, [("GRADLE_USER_HOME", Gradle.Home), ("JAVA_HOME", Subject.Java(Subject.GradleJdk))]);
    }

    private static string Program => Host.At("artifacts/dist/bin/sfah");

    private string GradleHome => Path.Combine(work, "gradle");

    /// <summary>Возвращает расхождение или null.</summary>
    public string? Try(Action<Bench> body, string? fault)
    {
        var folder = Path.Combine(work, $"{++number}");
        Home = Path.Combine(folder, "home");
        // Скачанное общее с остальными проверками, а зеркало подключается само, как у пользователя.
        Directory.CreateDirectory(Path.Combine(GradleHome, "init.d"));
        foreach (var shared in new[] { "caches", "wrapper" })
            if (!Directory.Exists(Path.Combine(GradleHome, shared)))
                Directory.CreateSymbolicLink(Path.Combine(GradleHome, shared), Path.Combine(Gradle.Home, shared));
        File.Copy(Host.At("kotlin/gradle/repositories.init.gradle"), Path.Combine(GradleHome, "init.d", "repositories.init.gradle"), overwrite: true);
        environment.Clear();
        environment.AddRange([("SFAH_HOME", Home), ("SFAH_WORKERS", null), ("GRADLE_USER_HOME", GradleHome), ("JAVA_HOME", Subject.Java(Subject.GradleJdk)),
            ("JAVA_TOOL_OPTIONS", fault is null ? null : $"-Dsfah.fault={fault}")]);
        try
        {
            body(this);
            return null;
        }
        catch (Mismatch mismatch)
        {
            return mismatch.Message;
        }
        finally
        {
            Stop();
        }
    }

    /// <summary>Копия примера с обёрткой Gradle в отдельном репозитории.</summary>
    public string Sample(string name)
    {
        var target = Path.Combine(work, $"{number}", name);
        Host.Copy(Host.At("kotlin/sample"), target, "edits.json");
        var service = Subject.All()["service"];
        if (!Directory.Exists(service.At(1)))
            service.Prepare(1);
        File.Copy(Path.Combine(service.At(1), "gradlew"), Path.Combine(target, "gradlew"));
        Host.Copy(Path.Combine(service.At(1), "gradle/wrapper"), Path.Combine(target, "gradle/wrapper"));
        return target;
    }

    public Answer Sfah(string directory, IEnumerable<string> arguments, params (string, string?)[] more) =>
        Probe.Run(Program, arguments, directory, [.. environment, .. more]);

    /// <summary>Ответ sfah check --json. Пути от <paramref name="build"/>, без него от папки запуска.</summary>
    public Said Check(string directory, string? build = null, params string[] arguments)
    {
        var answer = Sfah(directory, ["check", "--json", .. arguments]);
        var json = answer.Text.Split('\n').FirstOrDefault(l => l.StartsWith('{')) ?? throw new Mismatch($"ответа нет\n{answer.Text}");
        var raw = JsonNode.Parse(json)!;
        return new Said(answer.Code, [.. raw["diagnostics"]!.AsArray().Where(d => build is null || Path.GetExtension((string?)d!["file"]) != ".cs").Select(d => Message(
            (string)d!["severity"]!, d["file"] is { } file ? Path.GetRelativePath(build ?? directory, Path.GetFullPath((string)file!, directory)) : "",
            $"{d["line"]}:{d["column"]}", (string)d["message"]!)).Distinct().Order(StringComparer.Ordinal)], raw);
    }

    /// <summary>То же от чистой сборки Gradle: без кэшей и без частичной компиляции.</summary>
    public Said Stock(string build)
    {
        var answer = Probe.Run(Path.Combine(build, "gradlew"), ["--console=plain", "--no-scan", "--continue", "--no-build-cache", "--no-configuration-cache", "--rerun-tasks", "-Pkotlin.incremental=false", "classes"],
            build, [.. environment, ("JAVA_TOOL_OPTIONS", null)]);
        string[] messages = [.. answer.Text.Split('\n').Select(l => Regex.Match(l.TrimEnd(), @"^([ew]): (?:file://(.*?):(\d+):(\d+) )?(.*)$")).Where(m => m.Success)
            .Select(m => Message(m.Groups[1].Value == "e" ? "error" : "warning", m.Groups[2].Success ? Path.GetRelativePath(build, m.Groups[2].Value) : "", $"{m.Groups[3]}:{m.Groups[4]}", m.Groups[5].Value))
            .Distinct().Order(StringComparer.Ordinal)];
        if (answer.Code != 0 && !messages.Any(m => m.StartsWith("error", StringComparison.Ordinal)))
            throw new Refusal($"стоковая сборка упала сама:\n{answer.Text}");
        return new Said(answer.Code == 0 ? 0 : 1, messages, null);
    }

    private static string Message(string severity, string file, string place, string text) => $"{severity} {file}:{place} {text}";

    public void Stop() => Sfah(work, ["stop"]);

    /// <summary>Сколько раз воркер спрашивал план у Gradle.</summary>
    public int Asked => !Directory.Exists(Path.Combine(Home, "logs")) ? 0 : Directory.GetFiles(Path.Combine(Home, "logs"), "kotlin*")
        .Sum(file =>
        {
            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            return Regex.Count(reader.ReadToEnd(), "is asked from Gradle");
        });

    /// <summary>Состояния на диске. Их пишут уже после ответа, а остановка этого не ждёт: недописанное просто пропадёт.</summary>
    public string[] States()
    {
        var known = -1;
        for (var i = 0; i < 20; i++)
        {
            var states = Directory.GetFiles(Home, "state.json", SearchOption.AllDirectories);
            if (states.Length >= 3 && states.Length == known)
                return states;
            known = states.Length;
            Thread.Sleep(500);
        }
        throw new Refusal($"состояний на диске {known}, а модулей 3");
    }

    public void Dispose()
    {
        if (Home != "")
            Stop();
        // Иначе демоны Gradle ещё три часа пишут в эту папку и мешают следующему запуску её удалить.
        if (Directory.Exists(work) && Directory.GetFiles(work, "gradlew", SearchOption.AllDirectories).FirstOrDefault() is { } gradlew)
            Probe.Run(gradlew, ["--stop"], Path.GetDirectoryName(gradlew), environment);
    }
}

internal static class Cases
{
    private const string Main = "app/src/main/kotlin/app/Main.kt", Middle = "logic/src/main/kotlin/logic/Middle.kt";

    private static void Same(Said stock, Said said, string when)
    {
        if (stock.Code != said.Code || !stock.Messages.SequenceEqual(said.Messages))
            throw new Mismatch($"{when}: код {said.Code} вместо {stock.Code}\n  Gradle: {string.Join("\n          ", stock.Messages)}\n  sfah:   {string.Join("\n          ", said.Messages)}\n  {said.Notes}");
    }

    private static void True(bool condition, string text)
    {
        if (!condition)
            throw new Mismatch(text);
    }

    private static int Cached(Said said) => (int)said.Raw!["cachedProjects"]!;

    /// <summary>Второй worktree получает готовое, хотя сам ни разу не собирался.</summary>
    public static void Shared(Bench bench)
    {
        var one = bench.Sample("one");
        var two = Path.Combine(Path.GetDirectoryName(one)!, "two");
        Host.Run("git", ["init", "-q", one]);
        Host.Run("git", ["-C", one, "add", "-A"]);
        Host.Run("git", ["-C", one, "-c", "user.name=sfah", "-c", "user.email=sfah@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "sample"]);
        Host.Run("git", ["-C", one, "worktree", "add", "-q", "--detach", two]);
        // Стоковая сборка последней: она оставляет файлы, которых в новом worktree нет.
        var first = bench.Check(one, null, "--limit", "0");
        True(!first.Slow && Cached(first) == 0, $"первая проверка не у воркера: {first.Notes}");
        var second = bench.Check(two, null, "--limit", "0");
        True(Cached(second) == 3, $"из кэша {Cached(second)} модулей, а не 3");
        // Скрипт примера читает .git, а в worktree это не папка, а файл, и создаёт файл, которого во втором ещё нет.
        True(bench.Asked == 1, $"план спрошен {bench.Asked} раз, а не один на оба worktree");
        var stock = bench.Stock(one);
        Same(stock, first, "первая проверка");
        Same(stock, second, "второй worktree");
        Same(stock, bench.Check(one, null, "--no-cache", "--limit", "0"), "--no-cache");
    }

    public static void Restart(Bench bench)
    {
        var root = bench.Sample("one");
        var stock = bench.Stock(root);
        Same(stock, bench.Check(root), "до перезапуска");
        var asked = bench.Asked;
        True(asked == 1, $"план спрошен {asked} раз, а не один");
        bench.States();
        bench.Stop();
        File.AppendAllText(Path.Combine(root, "README.md"), "\nedited\n");
        var after = bench.Check(root);
        Same(stock, after, "после перезапуска");
        True(Cached(after) == 3, $"после перезапуска из кэша {Cached(after)} модулей, а не 3");
        True(bench.Asked == asked, "после правки README план спрошен заново");
    }

    /// <summary>Каждое состояние испорчено. Правка заставляет воркер продолжать с них, а не только прочесть готовый ответ.</summary>
    public static void Damaged(Bench bench)
    {
        var root = bench.Sample("one");
        bench.Check(root);
        var states = bench.States();
        bench.Stop();
        foreach (var state in states)
        {
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(state)!, "*.class", SearchOption.AllDirectories))
                File.WriteAllBytes(file, File.ReadAllBytes(file)[..20]);
        }
        File.AppendAllText(Path.Combine(root, Main), "\nval added = 1\n");
        Compare("испорченные состояния");
        states = bench.States();
        bench.Stop();
        foreach (var state in states)
            File.WriteAllText(state, File.ReadAllText(state)[..40]);
        Compare("недописанные состояния");

        void Compare(string when)
        {
            var said = bench.Check(root, null, "--limit", "0");
            Same(bench.Stock(root), said, when);
            // Упавший на них воркер заменила бы Gradle, и ответ всё равно был бы верный.
            True(!said.Slow, $"{when}: ответил не воркер: {said.Notes}");
        }
    }

    /// <summary>Файл, который прочёл скрипт сборки, меняет ответ: с -Werror предупреждение становится ошибкой.</summary>
    public static void Inputs(Bench bench)
    {
        var root = bench.Sample("one");
        Same(bench.Stock(root), bench.Check(root, null, "--limit", "0"), "до правки");
        var asked = bench.Asked;
        File.AppendAllText(Path.Combine(root, "logic/options.txt"), "-Werror\n");
        Same(bench.Stock(root), bench.Check(root, null, "--limit", "0"), "после правки options.txt");
        True(bench.Asked == asked + 1, $"план спрошен {bench.Asked - asked} раз, а не один");
    }

    public static void Hasty(Bench bench)
    {
        var root = bench.Sample("one");
        bench.Check(root);
        // Правка одного файла ломает другой.
        var edits = JsonNode.Parse(File.ReadAllText(Host.At("kotlin/sample/edits.json")))!.AsArray();
        var edit = edits.Single(e => (string?)e!["name"] == "inferred-elsewhere-error")!;
        var file = Path.Combine(root, (string)edit["file"]!);
        File.WriteAllText(file, File.ReadAllText(file).Replace((string)edit["from"]!, (string)edit["to"]!) + "\nval broken: Int = \"\"\n");
        var stock = bench.Stock(root);
        var hasty = bench.Check(root);
        True(hasty.Code == stock.Code, $"код {hasty.Code}, у Gradle {stock.Code}");
        True(hasty.Errors.Length > 0 && !hasty.Errors.Except(stock.Errors).Any(), "первые ошибки не часть полного списка");
        True(hasty.Incomplete || hasty.Errors.Length == stock.Errors.Length, $"ошибок {hasty.Errors.Length} из {stock.Errors.Length}, а список назван полным");
        var full = bench.Check(root, null, "--limit", "0");
        True(!full.Incomplete, "полный список назван неполным");
        Same(stock, full, "полный список");
    }

    /// <summary>Рядом с Kotlin лежит Java: воркер отказывается, отвечает Gradle.</summary>
    public static void Refusal(Bench bench)
    {
        var root = bench.Sample("one");
        var java = Path.Combine(root, "app/src/main/java/app/Plain.java");
        Directory.CreateDirectory(Path.GetDirectoryName(java)!);
        File.WriteAllText(java, "package app;\n\npublic class Plain {\n}\n");
        var green = bench.Check(root, null, "--no-cache", "--limit", "0");
        True(green.Slow, "воркер принял модуль с Java: для этого случая нужен другой отказ");
        True(!Regex.IsMatch(green.Notes, @"\p{IsCyrillic}"), $"причина не по-английски: {green.Notes}");
        Same(bench.Stock(root), green, "отказ, зелёная сборка");
        File.AppendAllText(Path.Combine(root, Main), "\nval broken: Int = \"\"\n");
        Same(bench.Stock(root), bench.Check(root, null, "--no-cache", "--limit", "0"), "отказ, ошибка Kotlin");
        // Сообщения javac чистая сборка печатает иначе, поэтому здесь важны код и место.
        File.WriteAllText(java, "package app;\n\npublic class Plain {\n    int broken = \"\";\n}\n");
        File.Copy(Host.At($"kotlin/sample/{Main}"), Path.Combine(root, Main), overwrite: true);
        var broken = bench.Check(root, null, "--limit", "0");
        True(broken.Code == 1 && broken.Errors.Any(e => e.StartsWith("error app/src/main/java/app/Plain.java:4:", StringComparison.Ordinal)), $"ошибки javac нет: код {broken.Code}\n{string.Join('\n', broken.Messages)}\n{broken.Notes}");
    }

    public static void Mixed(Bench bench)
    {
        var server = bench.Sample("both/server");
        var root = Path.GetDirectoryName(server)!;
        Probe.Worktree(Host.At("tests/sample"), Path.Combine(root, "tools"), Build());
        File.Delete(Path.Combine(root, "tools/.git"));
        Host.Run("git", ["init", "-q", root]);
        var green = bench.Check(root, server, "--limit", "0");
        Same(bench.Stock(server), green, "оба языка");
        True((int)green.Raw!["projects"]! == 6 && green.Raw["checked"]!.AsArray().Count == 2, $"проверено не всё: {green.Raw.ToJsonString()}");
        File.AppendAllText(Path.Combine(server, Main), "\nval broken: Int = \"\"\n");
        File.AppendAllText(Path.Combine(root, "tools/Core/Core.cs"), "\nclass Broken { int x = \"\"; }\n");
        var red = bench.Check(root, server, "--limit", "0");
        Same(bench.Stock(server), red, "оба языка с ошибками");
        True(red.Raw!["diagnostics"]!.AsArray().Any(d => (string?)d!["code"] == "CS0029"), "ошибки C# нет");
        // Из папки одного языка проверяется только он.
        True(bench.Check(Path.Combine(root, "tools")).Raw!["checked"]!.AsArray().Count == 1, "из папки C# проверен и Kotlin");

        static string Build() => Path.GetFileName(Directory.GetDirectories(Host.At("artifacts/dist/libexec/sfah/workers"), "roslyn-*").Order(StringComparer.Ordinal).Last())["roslyn-".Length..];
    }

    public static void Paths(Bench bench)
    {
        var root = bench.Sample("one");
        File.AppendAllText(Path.Combine(root, Main), "\nval broken: Int = \"\"\n");
        var other = bench.Check(root, null, "--limit", "0", Middle);
        True(other.Code == 1 && other.Errors.Length == 0 && (int)other.Raw!["outside"]!["errors"]! == 1, "ошибка в другом файле не названа");
        var test = Path.Combine(root, "app/src/test/kotlin/app/SomeTest.kt");
        Directory.CreateDirectory(Path.GetDirectoryName(test)!);
        File.WriteAllText(test, "package app\n");
        var answer = bench.Sfah(root, ["check", test]);
        True(answer.Code == 2 && answer.Text.Contains("testClasses", StringComparison.Ordinal), $"проверка теста: код {answer.Code}\n{answer.Text}");
    }

    /// <summary>Подходящей Java нет нигде: ответ — код 2 и что сделать, а не «ошибок нет».</summary>
    public static void NoJdk(Bench bench)
    {
        // Общую папку Java от sfah не спрятать без прав администратора: sudo unshare -m и mount -t tmpfs none /usr/lib/jvm.
        if (Directory.Exists("/usr/lib/jvm") && Directory.EnumerateFileSystemEntries("/usr/lib/jvm").Any())
        {
            Console.WriteLine("no-jdk     пропущен: на машине есть Java в /usr/lib/jvm");
            return;
        }
        var root = bench.Sample("one");
        var bin = Path.Combine(bench.Home, "bin");
        Directory.CreateDirectory(bin);
        foreach (var tool in new[] { "sh", "uname", "dirname", "ls", "sed", "xargs", "git" })
            File.CreateSymbolicLink(Path.Combine(bin, tool), Path.Combine("/usr/bin", tool));
        var answer = bench.Sfah(root, ["check"], ("JAVA_HOME", "/nonexistent"), ("PATH", bin), ("HOME", bench.Home), ("GRADLE_USER_HOME", Path.Combine(bench.Home, "gradle")), ("MISE_DATA_DIR", null), ("SDKMAN_DIR", null));
        True(answer.Code == 2 && answer.Text.Contains("JDK", StringComparison.Ordinal) | answer.Text.Contains("JAVA_HOME", StringComparison.Ordinal), $"код {answer.Code}\n{answer.Text}");
    }
}
