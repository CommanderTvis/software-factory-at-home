#!/usr/bin/env dotnet
// Цена правила о плагинах компилятора: в модуле с ними правка, которую видно из других файлов, собирает его целиком.
// Один и тот же воркер меряется на проекте service без правила (--fault plugins) и с ним, для новой публичной функции
// и, для сравнения, для правки внутри тела функции. Воркер и Gradle живут в cgroup с пределом памяти.
//
//   mise run kotlin:plugins                      пять правок каждого вида
//   mise run kotlin:plugins -- --save            записать строки с паспортом в kotlin/results
//
// Сначала должны быть скачаны зависимости проекта: mise run kotlin:verify -- --subject service.
#:property PublishAot=false
#:include worker/Worker.cs
#:include lib/Gradle.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run kotlin:plugins -- [--runs 5] [--save]", ["--runs"], ["--save"]);
    var runs = int.Parse(options["--runs"] ?? "5", CultureInfo.InvariantCulture);
    string[] code = ["scripts/lib/KotlinWorker.cs", "kotlin/plugins.cs", "kotlin/lib", "kotlin/gradle", "kotlin/worker", "kotlin/subjects.json"];
    if (options.Has("--save") && Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
        throw new Refusal($"итог на незакоммиченном коде не повторить:\n{changed}");
    var subject = Subject.All()["service"];
    Gradle.Prepare(Subject.All().Values);
    subject.Prepare(1);
    var root = subject.At(1);
    var source = Path.Combine(root, subject.File);
    var original = File.ReadAllText(source);
    var classpath = Worker.Build();
    var rows = new List<string> { "rule\tedit\trun\tms\thow" };
    using var box = new Box();
    foreach (var rule in new[] { "off", "on" })
    {
        var cache = Path.Combine(Subject.Work, "plugins");
        Host.Delete(cache);
        Directory.CreateDirectory(cache);
        var pipe = Path.Combine(cache, "worker.sock");
        var (program, arguments, environment) = Worker.Command(classpath, cache, pipe, rule == "off" ? ["--fault", "plugins"] : []);
        using var worker = box.Start(new(program, arguments, root, [.. environment, ("JAVA_HOME", Subject.Java(Subject.GradleJdk))]), input: true);
        var output = worker.StandardOutput.ReadToEndAsync();
        var errors = worker.StandardError.ReadToEndAsync();
        try
        {
            Check("first", 0);
            // Прогрев: по одной правке каждого вида в счёт не идут.
            for (var run = 0; run <= runs; run++)
                foreach (var edit in new[] { "body", "api" })
                {
                    var text = edit == "body" ? subject.Body.Replace("{n}", $"{run}") : $"  fun sfahNew{run}(): Int = {run}\n\n{subject.Line}";
                    if (original.Split(subject.Line + "\n").Length != 2)
                        throw new Refusal($"{subject.File}: строка для правки должна быть ровно одна: {subject.Line}");
                    File.WriteAllText(source, original.Replace(subject.Line + "\n", text + "\n"));
                    Check(edit, run);
                }
        }
        finally
        {
            File.WriteAllText(source, original);
            worker.StandardInput.Close();
            if (!worker.WaitForExit(10_000))
                worker.Kill(entireProcessTree: true);
        }

        void Check(string edit, int run)
        {
            var reply = Worker.Check(pipe, root, ["--offline", "-I", Gradle.Scripts[1], .. subject.Flags], verbose: true);
            if (reply.Error is { } error || reply.ExitCode != 0)
                throw new Refusal($"проверка не прошла: {reply.Error ?? reply.Output}");
            var how = string.Join("; ", reply.Output.Split('\n').Where(l => l.StartsWith("# ", StringComparison.Ordinal)).Select(l => l[2..]));
            var ms = (reply.Milliseconds - reply.PlanMilliseconds).ToString("0", CultureInfo.InvariantCulture);
            Console.WriteLine($"rule {rule,-3} {edit,-5} {run}: {ms} ms; {how}");
            if (run > 0)
                rows.Add(string.Join('\t', rule, edit, run, ms, how));
        }
    }
    if (options.Has("--save"))
    {
        var file = Host.At("kotlin/results/service.plugins.tsv");
        File.WriteAllLines(file, rows);
        Console.WriteLine(Provenance.Write([file], $"mise run kotlin:plugins -- {string.Join(' ', args)}", [("service", $"{subject.Url}@{subject.Commit}")],
            [("jdk", Subject.GradleJdk), ("memory_limit_gb", $"{Box.LimitGb}")], code));
    }
});
