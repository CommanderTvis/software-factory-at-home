#!/usr/bin/env dotnet
// Сверяет прототип со стоковой сборкой: серии правок в трёх worktree, после каждой ответ воркера сравнивается с чистой сборкой Gradle.
//
//   mise run kotlin:verify                                       маленький проект, 150 шагов, потом те же шаги с каждой нарочной ошибкой
//   mise run kotlin:verify -- --steps 400 --seed 7               другая и более длинная серия
//   mise run kotlin:verify -- --save                             записать итог с паспортом в kotlin/results
//   mise run kotlin:verify -- --subject detekt --steps 12        проект из замера: правки трёх видов, удаление и перенос файла
//
// Код 0 — расхождений нет, и каждая нарочная ошибка найдена.
#:property PublishAot=false
#:include worker/Worker.cs
#:include lib/Gradle.cs
#:include ../scripts/lib/Options.cs

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

return Host.Script(() =>
{
    var options = new Options(args, "mise run kotlin:verify -- [--steps 150] [--seed 1] [--subject имя] [--fault имя]... [--no-faults] [--save]", ["--steps", "--seed", "--subject", "--fault"], ["--no-faults", "--save"]);
    var steps = int.Parse(options["--steps"] ?? "150", CultureInfo.InvariantCulture);
    var seed = int.Parse(options["--seed"] ?? "1", CultureInfo.InvariantCulture);
    Project project = options["--subject"] is { } name
        ? new Real(Subject.All().GetValueOrDefault(name) ?? throw new Refusal($"нет проекта {name}"))
        : new Sample();
    string[] code = ["scripts/lib/KotlinWorker.cs", "kotlin/verify.cs", "kotlin/lib", "kotlin/gradle", "kotlin/worker", "kotlin/sample", "kotlin/subjects.json"];
    if (options.Has("--save") && Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
        throw new Refusal($"итог на незакоммиченном коде не повторить:\n{changed}");
    Gradle.Prepare(Subject.All().Values);
    project.Prepare();
    var classpath = Worker.Build();
    using var stock = new Stock(project);

    var failed = 0;
    var honest = Series.Run(project, stock, classpath, seed, steps, fault: null);
    var table = new List<string> { "fault\tseed\tsteps\tcompared\tgreen\trefused\tmismatches\tfirst", Row("", honest) };
    string Row(string fault, Result r) => string.Join('\t', fault, seed, r.Steps, r.Steps - r.Refused, r.Green, r.Refused, r.Mismatches, r.First);
    // Отказ безопасен, но сверять в нём нечего. На маленьком проекте прототип отказываться не должен.
    if (honest.Mismatches > 0 || honest.Refused == honest.Steps || project is Sample && honest.Refused > 0)
        failed++;
    var faults = options.Has("--no-faults") ? [] : options.All("--fault") is { Length: > 0 } chosen ? chosen : project.Faults;
    foreach (var fault in faults)
    {
        var broken = Series.Run(project, stock, classpath, seed, steps, fault, loud: options.Has("--fault"));
        // На маленьком проекте отказ тоже находка: без ошибки их там нет.
        Console.WriteLine($"{fault,-10} {(broken.First > 0 ? $"найдена на шаге {broken.First}" : "НЕ НАЙДЕНА")}");
        table.Add(Row(fault, broken));
        if (broken.First == 0)
            failed++;
    }
    if (options.Has("--save"))
    {
        var file = Host.At($"kotlin/results/{project.Name}.verify.tsv");
        File.WriteAllLines(file, table);
        Console.WriteLine(Provenance.Write([file], $"mise run kotlin:verify -- {string.Join(' ', args)}", [], [("jdk", Subject.GradleJdk)], code));
    }
    if (failed > 0)
        throw new Refusal("сверка не прошла");
});

/// <param name="First">Шаг первого расхождения, 0 — его нет.</param>
internal sealed record Result(int Steps, int Green, int Refused, int Mismatches, int First);

/// <summary>Ответ компилятора без лишнего: код и сообщения с путями от корня.</summary>
internal sealed record Verdict(int Code, string[] Messages)
{
    public static Verdict Of(int code, string output, string root) => new(code == 0 ? 0 : 1,
        [.. output.Split('\n').Where(l => l.StartsWith("e: ", StringComparison.Ordinal) || l.StartsWith("w: ", StringComparison.Ordinal))
            .Select(l => l.TrimEnd().Replace(root, "")).Distinct().Order(StringComparer.Ordinal)]);

    public bool Same(Verdict other) => Code == other.Code && Messages.SequenceEqual(other.Messages);
}

internal sealed record Edit(string Name, string Kind, string? File, string? From, string? To, string? Create, string? Text, string? Delete, string? Move)
{
    public void Apply(string root)
    {
        string At(string path) => Path.Combine(root, path);
        if (Create is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(At(Create))!);
            System.IO.File.WriteAllText(At(Create), Text);
        }
        else if (Delete is not null)
        {
            System.IO.File.Delete(At(Delete));
        }
        else if (Move is not null)
        {
            // Файл мог исчезнуть от другой правки: тогда переносить нечего.
            if (!System.IO.File.Exists(At(Move)))
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(At(To!))!);
            System.IO.File.Move(At(Move), At(To!));
        }
        else
        {
            var text = System.IO.File.ReadAllText(At(File!));
            if (text.Split(From).Length != 2)
                throw new Refusal($"{Name}: заменяемый текст должен встречаться в {File} один раз");
            System.IO.File.WriteAllText(At(File!), text.Replace(From!, To));
        }
    }
}

/// <summary>Проект, правки к нему и worktree, в которых они делаются.</summary>
internal abstract class Project
{
    public const int Worktrees = 3;
    public abstract string Name { get; }
    public abstract Edit[] Edits { get; }
    public abstract string[] Tasks { get; }
    public virtual string[] Flags => [];
    public abstract string[] Faults { get; }
    public abstract string At(int worktree);
    public abstract void Prepare();

    /// <summary>Подключает библиотеку файлом и кладёт под одним именем то одну её версию, то другую. Возвращает название шага.</summary>
    public virtual string Replace(int worktree, int version) => "";

    /// <summary>Исходный вид с этими правками. Папки сборки остаются: прототип и Gradle должны справляться и с ними.</summary>
    public void Set(int worktree, IReadOnlySet<int> edits)
    {
        Host.Run("git", ["-C", At(worktree), "checkout", "-q", "--", "."]);
        Host.Run("git", ["-C", At(worktree), "clean", "-ffdq"]);
        // Удаления и переносы последними: остальным правкам нужен файл на прежнем месте.
        foreach (var edit in edits.Order().Select(i => Edits[i]).OrderBy(e => e.Move is not null ? 1 : e.Delete is not null ? 2 : 0))
            edit.Apply(At(worktree));
    }
}

internal sealed class Sample : Project
{
    private static readonly string Folder = Path.Combine(Subject.Work, "sample");
    public override string Name => "sample";
    public override Edit[] Edits { get; } = JsonSerializer.Deserialize<Edit[]>(File.ReadAllText(Host.At("kotlin/sample/edits.json")), JsonSerializerOptions.Web)!;
    public override string[] Tasks => ["compileKotlin"];
    public override string[] Faults => ["options", "upstream", "warnings", "red", "library", "inputs", "damaged", "hasty"];
    public override string At(int worktree) => Path.Combine(Folder, $"{worktree}");

    public override string Replace(int worktree, int version)
    {
        var number = version == 0 ? "3.12.0" : "3.18.0";
        var library = Path.Combine(Folder, "library.jar");
        File.Copy(Directory.GetFiles(Path.Combine(Gradle.Home, "caches/modules-2"), $"commons-lang3-{number}.jar", SearchOption.AllDirectories)[0], library, overwrite: true);
        File.SetLastWriteTimeUtc(library, DateTime.UtcNow);
        File.WriteAllText(Path.Combine(At(worktree), "core/build.gradle.kts"), $"dependencies {{\n    \"api\"(files(\"{library}\"))\n}}\n");
        // Новая функция нужна, чтобы модуль не нашёлся среди уже собранных с той же библиотекой из репозитория.
        File.AppendAllText(Path.Combine(At(worktree), "core/src/main/kotlin/core/Text.kt"), $"\nfun replaced{version}() = StringUtils.equals(\"a\", \"b\")\n");
        return $" library.jar={number}";
    }

    public override void Prepare()
    {
        Host.Delete(Folder);
        Host.Copy(Host.At("kotlin/sample"), At(1), "edits.json");
        // Обёртка Gradle берётся у проекта замера: её jar в этом репозитории не нужен.
        var wrapper = Subject.All()["service"];
        wrapper.Prepare(1);
        File.Copy(Path.Combine(wrapper.At(1), "gradlew"), Path.Combine(At(1), "gradlew"));
        Host.Copy(Path.Combine(wrapper.At(1), "gradle/wrapper"), Path.Combine(At(1), "gradle/wrapper"));
        Host.Run("git", ["init", "-q", At(1)]);
        Host.Run("git", ["-C", At(1), "add", "-A"]);
        Host.Run("git", ["-C", At(1), "-c", "user.name=sfah", "-c", "user.email=sfah@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "sample"]);
        for (var i = 2; i <= Worktrees; i++)
            Host.Run("git", ["-C", At(1), "worktree", "add", "-q", "--detach", At(i)]);
        // Обе версии библиотеки скачиваются заранее, сама серия идёт без сети.
        foreach (var edits in new[] { new HashSet<int> { Array.FindIndex(Edits, e => e.Name == "library-version") }, [] })
        {
            Set(1, edits);
            Host.Run(Path.Combine(At(1), "gradlew"), ["-q", "-I", Gradle.Scripts[1], "-Pkotlin.suppressWarnings=true", .. Tasks],
                [("GRADLE_USER_HOME", Gradle.Home), ("JAVA_HOME", Subject.Java(Subject.GradleJdk))], At(1));
        }
    }
}

/// <summary>Проект замера: его правки, удаление и перенос того же файла.</summary>
internal sealed class Real(Subject subject) : Project
{
    public override string Name => subject.Name;
    public override string[] Tasks => subject.Tasks;
    public override string[] Flags => subject.Flags;
    public override string[] Faults => [];
    public override string At(int worktree) => subject.At(worktree);

    public override Edit[] Edits { get; } =
    [
        Replace(subject, "body", subject.Body), Replace(subject, "api", subject.Api), Replace(subject, "error", subject.Error), Replace(subject, "break", subject.Break),
        new("delete", "deleted file", null, null, null, null, null, subject.File, null),
        new("move", "moved file", null, null, Path.Combine(Path.GetDirectoryName(subject.File)!, "moved", Path.GetFileName(subject.File)), null, null, null, subject.File),
    ];

    private static Edit Replace(Subject subject, string name, string text) => new(name, name, subject.File, subject.Line + "\n", text.Replace("{n}", "7") + "\n", null, null, null, null);

    public override void Prepare()
    {
        subject.Prepare(Worktrees);
        for (var i = 1; i <= Worktrees; i++)
            Set(i, new HashSet<int>());
        // Воркер спрашивает план без сети. На чистой машине плагинов и библиотек проекта ещё нет, и он отказывался бы на каждом шаге.
        Host.Run(Path.Combine(At(1), "gradlew"), ["-q", "-I", Gradle.Scripts[1], .. Tasks],
            [("GRADLE_USER_HOME", Gradle.Home), ("JAVA_HOME", Subject.Java(Subject.GradleJdk))], At(1));
    }
}

/// <summary>Стоковая сборка с нуля: без кэша, без частичной компиляции, все модули. Одинаковое содержимое собирается один раз.</summary>
internal sealed class Stock(Project project) : IDisposable
{
    private readonly Dictionary<string, Verdict> known = [];

    public Verdict Build(int worktree, string content)
    {
        if (known.TryGetValue(content, out var ready))
            return ready;
        var start = new ProcessStartInfo(Path.Combine(project.At(worktree), "gradlew"),
            ["--console=plain", "--no-scan", "--continue", "-I", Gradle.Scripts[1], "--no-build-cache", "--no-configuration-cache", "--rerun-tasks", "-Pkotlin.incremental=false", .. project.Tasks])
        {
            WorkingDirectory = project.At(worktree), RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment["GRADLE_USER_HOME"] = Gradle.Home;
        start.Environment["JAVA_HOME"] = Subject.Java(Subject.GradleJdk);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd() + errors.Result;
        process.WaitForExit();
        var verdict = Verdict.Of(process.ExitCode, output, project.At(worktree));
        // Красная сборка без единой ошибки компилятора — это сбой Gradle, а не ответ.
        if (verdict.Code != 0 && !verdict.Messages.Any(m => m.StartsWith("e: ", StringComparison.Ordinal)))
            throw new Refusal($"стоковая сборка упала сама:\n{output}");
        return known[content] = verdict;
    }

    public void Dispose()
    {
        var start = new ProcessStartInfo(Path.Combine(project.At(1), "gradlew"), ["--stop"]) { WorkingDirectory = project.At(1), RedirectStandardOutput = true };
        start.Environment["GRADLE_USER_HOME"] = Gradle.Home;
        start.Environment["JAVA_HOME"] = Subject.Java(Subject.GradleJdk);
        Process.Start(start)!.WaitForExit();
    }
}

internal static class Series
{
    /// <summary>Сначала каждая правка отдельно, дальше каждый шаг добавляет или убирает одну в случайном worktree. Серия зависит только от seed.</summary>
    public static Result Run(Project project, Stock stock, string classpath, int seed, int steps, string? fault, bool loud = false)
    {
        var random = new Random(seed);
        var cache = Path.Combine(Subject.Work, "verify");
        Host.Delete(cache);
        Directory.CreateDirectory(cache);
        var pipe = Path.Combine(cache, "worker.sock");
        var (program, arguments, environment) = Worker.Command(classpath, cache, pipe, fault is null ? [] : ["--fault", fault]);
        var start = new ProcessStartInfo(program, arguments) { RedirectStandardInput = true };
        foreach (var (name, value) in environment)
            start.Environment[name] = value;
        var worker = Process.Start(start)!;
        var active = Enumerable.Range(0, Project.Worktrees + 1).Select(_ => new HashSet<int>()).ToArray();
        var (done, mismatches, first, green, refused, hurried, total) = (0, 0, 0, 0, 0, 0, 0.0);
        (int Worktree, Verdict Verdict)? previous = null;
        var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
        try
        {
            for (var step = 1; step <= steps; step++)
            {
                done = step;
                var worktree = random.Next(1, Project.Worktrees + 1);
                var set = active[worktree];
                void Add(int edit)
                {
                    if (set.Add(edit))
                        kinds[project.Edits[edit].Kind] = kinds.GetValueOrDefault(project.Edits[edit].Kind) + 1;
                }
                if (steps - step < 2)
                {
                    set.Clear();
                }
                else if (step <= project.Edits.Length)
                {
                    // Сначала каждая правка по одному разу, отдельно от остальных.
                    set.Clear();
                    Add(step - 1);
                }
                else if (set.Count >= random.Next(1, 4))
                {
                    // Правок накапливается немного: иначе почти все ответы красные из-за первого же модуля.
                    set.Remove(set.ElementAt(random.Next(set.Count)));
                }
                else if (random.Next(project.Edits.Length) is var edit && !set.Any(e => Clash(project.Edits[e], project.Edits[edit])))
                {
                    Add(edit);
                }
                // Два последних шага подменяют библиотеку. Перезапуск между ними скрыл бы ошибку: у нового воркера старый файл не открыт.
                if (step % Restart == 0 && step < steps)
                {
                    worker = Again(worker, start, cache, pipe, project, previous, damage: step % (Restart * 2) == 0, out var forgotten);
                    // Лишний вопрос к Gradle — не неверный ответ: нарочная ошибка так найденной не считается.
                    if (forgotten is not null && fault is null)
                    {
                        mismatches++;
                        first = first == 0 ? step : first;
                        Console.WriteLine($"     ПОСЛЕ ПЕРЕЗАПУСКА: {forgotten}");
                    }
                }
                project.Set(worktree, set);
                // Последние два шага: библиотеку подменяют на месте, имя файла то же.
                var library = steps - step < 2 ? project.Replace(worktree, step - steps + 1) : "";
                var names = string.Join('+', set.Order().Select(e => project.Edits[e].Name)) + library;
                // Сначала первые ошибки, потом тот же вопрос с полным списком.
                var hasty = Worker.Check(pipe, project.At(worktree), Flags(project), verbose: true, hasty: true);
                var reply = (bool?)hasty.Raw["incomplete"] == true ? Worker.Check(pipe, project.At(worktree), Flags(project), verbose: true) : hasty;
                if (reply.Error is { } error)
                {
                    refused++;
                    if (first == 0 && project is Sample)
                        first = step;
                    Console.WriteLine($"{step,4} worktree {worktree} [{names}]: отказ: {error.Split('\n')[0]}");
                    continue;
                }
                var got = Verdict.Of(reply.ExitCode, reply.Output, project.At(worktree));
                var expected = stock.Build(worktree, names);
                total += reply.Milliseconds - reply.PlanMilliseconds;
                green += got.Code == 0 ? 1 : 0;
                var how = string.Join("; ", reply.Output.Split('\n').Where(l => l.StartsWith("# ", StringComparison.Ordinal)).Select(l => l[2..]));
                previous = (worktree, got);
                var partial = Verdict.Of(hasty.ExitCode, hasty.Output, project.At(worktree));
                if (fault is null || loud)
                    Console.WriteLine($"{step,4} worktree {worktree} [{names}]: {(got.Code == 0 ? "зелёный" : "красный")}, {reply.Milliseconds:0} мс; {how}"
                        + (ReferenceEquals(hasty, reply) ? "" : $"; первые ошибки {partial.Messages.Length} из {got.Messages.Length} за {hasty.Milliseconds:0} мс"));
                hurried += ReferenceEquals(hasty, reply) ? 0 : 1;
                // Неполный ответ обязан быть частью полного и назвать хотя бы одну ошибку.
                var fair = ReferenceEquals(hasty, reply) || partial.Code == expected.Code && partial.Messages.Length > 0 && !partial.Messages.Except(expected.Messages).Any();
                if (got.Same(expected) && fair)
                    continue;
                mismatches++;
                if (first == 0)
                    first = step;
                if (fault is not null)
                    break;
                Console.WriteLine($"     РАСХОЖДЕНИЕ: код {got.Code} вместо {expected.Code}");
                foreach (var line in expected.Messages.Except(got.Messages))
                    Console.WriteLine($"       пропало  {line}");
                foreach (var line in got.Messages.Except(expected.Messages))
                    Console.WriteLine($"       лишнее   {line}");
                foreach (var line in fair ? [] : partial.Messages.Except(expected.Messages))
                    Console.WriteLine($"       ложная первая ошибка  {line}");
            }
            if (fault is null)
                Console.WriteLine($"{project.Name}: шагов {steps}, расхождений {mismatches}, зелёных {green}, отказов {refused}, неполных ответов {hurried}, в среднем {total / Math.Max(1, steps - refused):0} мс; правки: "
                    + string.Join(", ", kinds.Select(k => $"{k.Key} {k.Value}")) + $"; {Worker.Send(pipe, new JsonObject { ["op"] = "stats" }).Raw["stats"]!["checks"]!.ToJsonString()}");
        }
        finally
        {
            worker.StandardInput.Close();
            if (!worker.WaitForExit(10_000))
                worker.Kill();
            worker.Dispose();
        }
        return new(done, green, refused, mismatches, first);
    }

    /// <summary>Каждый такой шаг начинается с нового воркера на прежней папке.</summary>
    private const int Restart = 4;

    private static string[] Flags(Project project) => ["--offline", "-I", Gradle.Scripts[1], .. project.Flags];

    /// <summary>
    /// Убивает воркер, как это делает демон, и запускает новый. Новый обязан ответить то же без Gradle и без компиляции, даже если
    /// изменился README. Через раз воркер гибнет сразу после ответа, а половина его состояний портится: тогда верным должен остаться только ответ.
    /// </summary>
    private static Process Again(Process worker, ProcessStartInfo start, string cache, string pipe, Project project, (int Worktree, Verdict Verdict)? previous, bool damage, out string? forgotten)
    {
        if (!damage)
            Thread.Sleep(1000);
        worker.Kill();
        worker.WaitForExit();
        worker.Dispose();
        if (damage)
            foreach (var (state, number) in Directory.GetDirectories(Path.Combine(cache, "kotlin/states")).SelectMany(Directory.GetDirectories).Order(StringComparer.Ordinal).Select((s, i) => (s, i)))
                Damage(state, number % 6);
        var next = Process.Start(start)!;
        forgotten = null;
        if (damage || previous is not var (worktree, verdict))
            return next;
        var readme = Path.Combine(project.At(worktree), "README.md");
        if (!File.Exists(readme))
            throw new Refusal($"в проекте {project.Name} нет README.md");
        File.AppendAllText(readme, "\nedited\n");
        var reply = Worker.Check(pipe, project.At(worktree), Flags(project), verbose: true);
        var runs = (int)(double)Worker.Send(pipe, new JsonObject { ["op"] = "stats" }).Raw["stats"]!["gradleRuns"]!;
        if (reply.Error is { } error)
            forgotten = $"отказ: {error}";
        else if (!Verdict.Of(reply.ExitCode, reply.Output, project.At(worktree)).Same(verdict))
            forgotten = "другой ответ";
        else if (runs > 0)
            forgotten = "план спрошен заново";
        else if (verdict.Code == 0 && (bool?)reply.Raw["fromCache"] != true)
            forgotten = $"состояние не нашлось: {reply.Output}";
        return next;
    }

    private static void Damage(string state, int kind)
    {
        var mark = Path.Combine(state, "state.json");
        var classes = Directory.Exists(Path.Combine(state, "classes")) ? Directory.GetFiles(Path.Combine(state, "classes"), "*.class", SearchOption.AllDirectories) : [];
        if (kind == 0 && classes.Length > 0)
            File.Delete(classes[0]);
        else if (kind == 2 && classes.Length > 0)
            File.WriteAllBytes(classes[^1], File.ReadAllBytes(classes[^1])[..20]);
        else if (kind == 4 && File.Exists(mark))
            File.WriteAllText(mark, File.ReadAllText(mark)[..100]);
    }

    /// <summary>Правки одного файла совместимы, только если обе заменяют текст, и тексты разные.</summary>
    private static bool Clash(Edit one, Edit two)
    {
        string? Whole(Edit e) => e.Delete ?? e.Move;
        if (one.File is not null && two.File == one.File)
            return one.From!.Contains(two.From!) || two.From!.Contains(one.From!) || one.From.Split('\n').Intersect(two.From.Split('\n')).Any(l => l.Trim().Length > 1);
        return Whole(one) is { } file && Whole(two) == file;
    }
}
