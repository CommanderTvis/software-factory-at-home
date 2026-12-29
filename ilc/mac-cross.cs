#!/usr/bin/env dotnet
// Проверяет раздельную сборку для macOS на Linux: программа для osx-arm64 после каждой правки совпадает до байта с собранной с нуля, каждая ссылка,
// каждое описание кадра и каждый хеш в ней сверены с объектными файлами, а запущенная через загрузчик она ведёт себя как выпускная.
//   mise run ilc:mac-cross -- [--subject multi] [--edit имя] [--planted] [--bug имя] [--save]
//   mise run ilc:mac-cross -- --measure    время правки и новой основы на этой машине, ilc/results/mac-times.tsv
// Нужны clang, ld64.lld, а для запуска qemu-aarch64-static и aarch64-linux-gnu-gcc (пакеты clang, lld, qemu-user-static, gcc-aarch64-linux-gnu).
// Чего на Linux не увидеть, проверяет на Mac mise run ilc:mac-check.
#:property ConcurrentGarbageCollection=false
#:property TieredPGO=false
#:include lib/Ilc.cs
#:include warm/Edits.cs
#:include objects/Separate.cs
#:include objects/CrossEdits.cs
#:include objects/DailyEdits.cs
#:include mac/Cross.cs
#:include mac/Image.cs
#:include ../scripts/lib/Options.cs

return Host.Script(() =>
{
    var options = new Options(args, "mise run ilc:mac-cross -- [--subject multi] [--edit имя] [--planted] [--bug имя] [--save]", ["--subject", "--edit", "--bug"], ["--planted", "--measure", "--save"]);
    Ilc.Build();
    if (OperatingSystem.IsMacOS())
        Separate.Props = Host.At("ilc/mac/Separate.props");
    else
        MacTarget.Use();
    if (options.Has("--measure"))
    {
        List<string> times = ["subject\trun\tbuild\tilc_ms\tlink_ms\tphase\tphase_ms\tprogram_mb\tsigned_pages"];
        foreach (var subject in new[] { Subject.Find("hello"), Subject.Find("api") })
            times.AddRange(Measure(subject));
        Save("mac-times", times, "--measure");
        return;
    }
    if (options.Has("--planted"))
    {
        List<string> bugs = ["bug\tbreaks\tfound"];
        foreach (var patch in Directory.GetFiles(Host.At("ilc/planted-mac"), "*.patch").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(patch);
            if (options["--bug"] is { } only && only != name)
                continue;
            var breaks = File.ReadLines(patch).First();
            var found = Planted(patch) ?? throw new Refusal($"проверка не заметила ошибку {name}");
            Console.WriteLine($"{name}: {found}");
            bugs.Add($"{name}\t{breaks[(breaks.IndexOf(": ", StringComparison.Ordinal) + 2)..]}\t{found}");
        }
        if (options.Has("--save"))
            Save("mac-planted", bugs, "--planted --save");
        return;
    }
    Subject[] subjects = options["--subject"] is { } chosen ? [Find(chosen)] : [Cross.Subject, Subject.Find("hello"), Subject.Find("api")];
    const string header = "subject\tedit\tsame\tcorrect\tbehaves\tcompiled\tfallback\trelocations\tmethods";
    List<string> wrong = [];
    foreach (var subject in subjects)
    {
        // Файл у каждой программы свой: прерванная проверка не теряет уже готовое.
        List<string> rows = [header];
        wrong.AddRange(Check(subject, options["--edit"], rows));
        if (options.Has("--save"))
            Save($"mac-cross-{subject.Name}", rows, $"--subject {subject.Name} --save");
    }
    if (wrong.Count > 0)
        throw new Refusal($"разошлось: {string.Join("; ", wrong)}");
    Console.WriteLine("всё совпало со сборкой с нуля, с объектными файлами и с выпускной");
});

static Subject Find(string name) => name == Cross.Subject.Name ? Cross.Subject : Subject.Find(name);

// SHA256 в macOS считает CryptoKit, а его в загрузчике нет: выпускная программа там тоже останавливается. Новый вызов платформы здесь другой.
static Edit[] Edits(Subject subject) => subject == Cross.Subject ? Cross.Edits : [.. Daily.Edits(subject).Select(edit => subject.Name == "api" && edit.Name == "new framework call"
    ? new Edit(edit.Name, "Program.cs", "app.Run();", "app.Logger.LogInformation(\"{power}\", System.Numerics.BigInteger.Pow(7, args.Length));\napp.Run();") : edit)];

// Как в objects-check: сборки пробной программы делятся на несколько объектных файлов, а граница обычно от 256 КБ.
static (string, string?)[] Parts(Subject subject) => subject == Cross.Subject ? [("ILC_OBJECTS_PART", "2000")] : [];

static void Save(string name, List<string> rows, string arguments)
{
    var data = Host.At($"ilc/results/{name}.tsv");
    File.WriteAllLines(data, rows);
    Provenance.Write([data], $"mise run ilc:mac-cross -- {arguments}", [], [("sdk", Ilc.Sdk), ("ilc", Ilc.Version)], [.. Separate.Code, "ilc/mac", "ilc/mac-cross.cs", "ilc/planted-mac"]);
}

static List<string> Check(Subject subject, string? only, List<string> rows)
{
    var project = Separate.Copy(subject, $"{subject.Name}-mac");
    var release = Separate.Copy(subject, $"{subject.Name}-mac-release");
    string cache = Host.At("artifacts/ilc/mac-cache"), clean = Host.At("artifacts/ilc/mac-cache-clean"), map = Host.At("artifacts/ilc/mac.map"), copies = Host.At("artifacts/ilc/mac-copy");
    Directory.CreateDirectory(copies);
    Dictionary<string, string> originals = [], releaseOriginals = [];
    List<string> wrong = [];
    Separate.ForgetOwn(cache);
    // Программы больше 128 МБ кода здесь нет, поэтому далёкие переходы проверяются с меньшим пределом: длинными считаются все от 8 МБ.
    List<(Edit Edit, string? Limit)> edits = [.. Edits(subject).Select(edit => (edit, (string?)null))];
    if (subject == Cross.Subject)
        edits.AddRange(Cross.Edits.Take(2).Select(edit => (edit with { Name = edit.Name + ", far branches" }, (string?)"8000000")));
    foreach (var (edit, limit) in edits.Where(pair => only is null || pair.Edit.Name == only))
    {
        (string, string?)[] environment = [("ILC_OBJECTS_BRANCH_LIMIT", limit), .. Parts(subject)];
        edit.Apply(project, originals);
        edit.Apply(release, releaseOriginals);
        // Выпускная сборка, сверка и чистая сборка друг от друга не зависят и идут сразу.
        var releaseProgram = Task.Run(() => MacTarget.CanRun ? Separate.Release(release, subject, MacTarget.Release) : "");
        var built = Separate.Publish(project, subject, cache, environment: [("ILC_OBJECTS_MAP", map), .. environment]);
        // Чистая сборка пишет на те же места.
        string program = Path.Combine(copies, subject.Assembly), script = program + ".o";
        File.Copy(built.Program, program, overwrite: true);
        File.Copy(Path.Combine(Ilc.Native(project), subject.Assembly + ".o"), script, overwrite: true);
        var check = Task.Run(() => built.Fallback.Length > 0 ? (new List<string> { "собрана целиком" }, "0 relocations, 0 methods") : Image.Check(program, script, map));
        Separate.ForgetOwn(clean);
        // И основа, и свой код с нуля. Объектные файлы пакетов второй кеш собрал сам, один раз.
        Host.Delete(Path.Combine(clean, "bases"));
        var fresh = Separate.Publish(project, subject, clean, again: true, environment: environment);
        var (errors, summary) = check.Result;
        if (OperatingSystem.IsMacOS() && built.Fallback.Length == 0 && Probe.Run("codesign", ["--verify", "--strict", program]) is { Code: not 0 } sign)
            errors.Add($"codesign: {sign.Text.Trim()}");
        // Запуск под qemu ждёт готовности сервера 20 с и на четырёх ядрах не успевает, пока рядом идут сборка и сверка.
        string expected = MacTarget.CanRun ? Separate.Behaviour(releaseProgram.Result, subject) : "";
        string behaviour = MacTarget.CanRun ? Separate.Behaviour(program, subject) : "";
        bool same = built.Hash == fresh.Hash, behaves = behaviour == expected;
        var fallback = built.Fallback + fresh.Fallback;
        if (!same || errors.Count > 0 || !behaves || fallback.Length > 0)
            wrong.Add($"{subject.Name}, {edit.Name}: {(same ? "" : "файл ")}{(errors.Count == 0 ? "" : "содержимое ")}{(behaves ? "" : "поведение ")}{fallback}");
        var numbers = summary.Split(", ").Select(part => part.Split(' ')).ToDictionary(part => part[1], part => part[0]);
        rows.Add(string.Join('\t', subject.Name, edit.Name, same ? 1 : 0, errors.Count == 0 ? 1 : 0, !MacTarget.CanRun ? "" : behaves ? 1 : 0, built.Compiled.Length, fallback, numbers["relocations"], numbers["methods"]));
        Console.WriteLine($"{(same ? "same" : "DIFFERENT")}\t{(errors.Count == 0 ? "correct" : "WRONG")}\t{(!MacTarget.CanRun ? "not run" : behaves ? "behaves" : "BEHAVES DIFFERENTLY")}\t{rows[^1]}");
        foreach (var error in errors)
            Console.WriteLine($"    {error}");
        if (!behaves)
            Console.WriteLine($"--- release\n{expected}\n--- separate\n{behaviour}");
    }
    return wrong;
}

// Правка тела с каждый раз новым числом, чтобы её не было в кеше, и правка с новой основой. Время делится по журналу драйвера.
static List<string> Measure(Subject subject)
{
    var project = Separate.Copy(subject, $"{subject.Name}-mac");
    var cache = Host.At("artifacts/ilc/mac-cache");
    var file = Path.Combine(project, subject.Edited);
    var original = File.ReadAllText(file);
    List<string> rows = [];
    // Первая сборка с пустым кешем: сколько стоит каждая сборка пакетов по отдельности.
    if (subject.Name == "hello")
    {
        cache = Host.At("artifacts/ilc/mac-cache-measure");
        Host.Delete(cache);
    }
    Separate.ForgetOwn(cache);
    var first = Separate.Publish(project, subject, cache);
    if (subject.Name == "hello")
    {
        var sizes = Directory.GetFiles(Ilc.Packages, "*.dll", SearchOption.AllDirectories).Where(path => path.Contains("osx-arm64")).GroupBy(path => Path.GetFileNameWithoutExtension(path)!).ToDictionary(group => group.Key, group => new FileInfo(group.First()).Length);
        foreach (var line in first.Log.Where(line => line.StartsWith("compiled ", StringComparison.Ordinal)))
        {
            var words = line.Split(' ');
            if (sizes.TryGetValue(words[1], out var size))
                rows.Add(string.Join('\t', subject.Name, 1, "package", "", "", $"{words[1]} {size >> 10} KB", words[2], "", ""));
        }
        rows.Add(string.Join('\t', subject.Name, 1, "first", first.Ilc * 1000, first.Link * 1000, "", "", new FileInfo(first.Program).Length >> 20, ""));
    }
    for (var run = 1; run <= 5; run++)
    {
        File.WriteAllText(file, original + $"\ninternal static class Extra {{ internal static int Number() => {run}; }}\n".Replace("Number() =>", $"Number() => {DateTime.UtcNow.Ticks % 1000000} +"));
        Add("edit", run);
        Host.Delete(Path.Combine(cache, "bases"));
        Add("new base", run, again: true);
    }
    return rows;

    void Add(string build, int run, bool again = false)
    {
        var built = Separate.Publish(project, subject, cache, again);
        if (built.Fallback.Length > 0)
            throw new Refusal(built.Fallback);
        // Времена в журнале идут от начала шага, а нужна длина каждой части.
        double last = 0;
        var phases = new List<(string Name, double Milliseconds)>();
        var linking = false;
        var pages = "";
        foreach (var line in built.Log.Where(line => line.EndsWith(" ms", StringComparison.Ordinal) && !line.StartsWith("compiled ", StringComparison.Ordinal)))
        {
            var words = line.Split(' ');
            var time = double.Parse(words[^2], System.Globalization.CultureInfo.InvariantCulture);
            var name = string.Join(' ', words[..^2]);
            if (name.StartsWith("signed ", StringComparison.Ordinal))
                (pages, name) = (words[1], "signed");
            if (name.EndsWith(" total", StringComparison.Ordinal))
            {
                phases.Add((name, time));
                (last, linking) = (0, true);
                continue;
            }
            phases.Add(((linking ? "link: " : "compile: ") + name, time - last));
            last = time;
        }
        foreach (var (name, time) in phases)
            rows.Add(string.Join('\t', subject.Name, run, build, built.Ilc * 1000, built.Link * 1000, name, time, new FileInfo(built.Program).Length >> 20, pages));
        Console.WriteLine($"{subject.Name}\t{build}\tILC {built.Ilc * 1000} ms, link {built.Link * 1000} ms");
    }
}

// Чем обнаружилась ошибка, или null. Программу собирает испорченный компилятор, а сверяет её тот же код, что и исправную.
static string? Planted(string patch)
{
    Ilc.Fetch();
    var name = Path.GetFileNameWithoutExtension(patch);
    string tools = Host.At($"artifacts/ilc/planted/{name}"), cache = Host.At("artifacts/ilc/mac-cache"), map = Host.At("artifacts/ilc/mac.map");
    Host.Run("git", ["-C", Ilc.Source, "apply", "--whitespace=nowarn", patch]);
    try
    {
        Ilc.Compile($"artifacts/ilc/planted/{name}", "ilc-planted-objects");
    }
    finally
    {
        Host.Run("git", ["-C", Ilc.Source, "apply", "-R", "--whitespace=nowarn", patch]);
    }
    File.Delete(Path.Combine(tools, "clang-objects"));
    File.CreateSymbolicLink(Path.Combine(tools, "clang-objects"), "ilc");
    Host.Copy(Host.At("artifacts/ilc/bin/separate"), Path.Combine(tools, "separate"));
    var subject = Cross.Subject;
    var project = Separate.Copy(subject, "multi-mac");
    Dictionary<string, string> originals = [];
    // Все ошибки в шаге компоновки, поэтому объектные файлы у этих компиляторов общие, а основа у каждого своя.
    (string, string?)[] environment = [("ILC_OBJECTS_MAP", map), .. Parts(subject), ("ILC_OBJECTS_TOOLS", tools + "/"), ("ILC_OBJECTS_COMPILER", "planted-mac"), ("ILC_OBJECTS_BRANCH_LIMIT", name.StartsWith("branch", StringComparison.Ordinal) ? "8000000" : null)];
    void ForgetBases() => Host.Delete(Path.Combine(cache, "bases"));
    ForgetBases();
    try
    {
        foreach (var edit in Cross.Edits.Take(2))
        {
            edit.Apply(project, originals);
            Published built;
            try
            {
                built = Separate.Publish(project, subject, cache, environment: environment);
            }
            catch (Refusal refusal)
            {
                return "the build stopped: " + refusal.Message.Split('\n').FirstOrDefault(line => line.Contains("Exception"), "error").Trim();
            }
            if (built.Fallback.Length > 0)
                throw new Refusal($"{name}: программа собрана целиком, ошибке негде проявиться: {built.Fallback}");
            if (Image.Check(built.Program, Path.Combine(Ilc.Native(project), subject.Assembly + ".o"), map).Wrong is [var error, ..])
                return $"{edit.Name}: {error[..error.IndexOf(':')]}";
        }
        return null;
    }
    finally
    {
        Host.Delete(tools);
        ForgetBases();
    }
}
