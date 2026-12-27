#!/usr/bin/env dotnet
// Случаи, в которых воркер отвечал не то, что Gradle, или не отвечал вовсе. Каждый описан в своём файле kotlin/traps/<имя>.json.
//
//   mise run kotlin:traps                        все
//   mise run kotlin:traps -- --only action-throws
//
// Пример из kotlin/sample сначала проверяется без правки, потом с ней: так видны и ошибки частичной компиляции, и устаревший план.
// Верно, если воркер ответил то же, что чистая сборка Gradle, или вовремя отказался.
#:property PublishAot=false
#:include worker/Worker.cs
#:include lib/Gradle.cs
#:include ../scripts/lib/Options.cs

using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run kotlin:traps -- [--only имя]...", ["--only"], []);
    var only = options.All("--only");
    Gradle.Prepare(Subject.All().Values);
    var classpath = Worker.Build();
    var wrong = 0;
    foreach (var file in Directory.GetFiles(Host.At("kotlin/traps"), "*.json").Order(StringComparer.Ordinal))
    {
        var name = Path.GetFileNameWithoutExtension(file);
        if (only.Length > 0 && !only.Contains(name))
            continue;
        var trap = JsonSerializer.Deserialize<Trap>(File.ReadAllText(file), JsonSerializerOptions.Web)!;
        var (good, text) = Sample.Try(name, trap, classpath);
        Console.WriteLine($"{(good ? "верно  " : "НЕВЕРНО")} {name}: {text}");
        wrong += good ? 0 : 1;
    }
    if (wrong > 0)
        throw new Refusal($"неверных ответов: {wrong}");
});

/// <param name="Why">Что здесь обманывает воркер, по-английски.</param>
/// <param name="Before">Каким пример должен быть до первой проверки.</param>
/// <param name="Edit">Правка, после которой ответ был неверным.</param>
internal sealed record Trap(string Why, Change[] Before, Change[] Edit);

/// <summary>Замена текста, который встречается в файле один раз, или, без From, новый файл. Append дописывает в конец.</summary>
internal sealed record Change(string File, string? From, string? To, string? Append);

internal static class Sample
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);
    private static readonly string Folder = Path.Combine(Subject.Work, "traps");

    public static (bool Good, string Text) Try(string name, Trap trap, string classpath)
    {
        var root = Path.Combine(Folder, "project");
        var cache = Path.Combine(Folder, "cache");
        Host.Delete(Folder);
        Host.Copy(Host.At("kotlin/sample"), root, "edits.json");
        var wrapper = Subject.All()["service"];
        wrapper.Prepare(1);
        File.Copy(Path.Combine(wrapper.At(1), "gradlew"), Path.Combine(root, "gradlew"));
        Host.Copy(Path.Combine(wrapper.At(1), "gradle/wrapper"), Path.Combine(root, "gradle/wrapper"));
        Apply(root, trap.Before);
        Host.Run("git", ["init", "-q", root]);
        Host.Run("git", ["-C", root, "add", "-A"]);
        Host.Run("git", ["-C", root, "-c", "user.name=sfah", "-c", "user.email=sfah@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "sample"]);

        Directory.CreateDirectory(cache);
        var pipe = Path.Combine(cache, "worker.sock");
        var (program, arguments, environment) = Worker.Command(classpath, cache, pipe);
        var start = new ProcessStartInfo(program, arguments) { RedirectStandardInput = true };
        foreach (var (key, value) in environment)
            start.Environment[key] = value;
        using var worker = Process.Start(start)!;
        try
        {
            // До правки воркер обязан ответить то же, что Gradle, или отказаться от всего случая.
            if (Ask(pipe, root) is not { } first)
                return (false, $"до правки нет ответа за {Limit.TotalMinutes} минуты");
            if (first.Refused is { } early)
                return (true, $"отказ ещё до правки: {early}");
            if (Differ(first, Build(root)) is { } before)
                return (false, "до правки " + before);
            // Красный проект не сохраняет состояние, и правка проверяла бы полную сборку вместо частичной.
            if (first.Code != 0)
                return (false, "до правки проект не компилируется");
            Apply(root, trap.Edit);
            if (Ask(pipe, root) is not { } second)
                return (false, $"нет ответа за {Limit.TotalMinutes} минуты");
            // Действие из скрипта сборки могло поменять исходники, а Gradle должен начать с тех же.
            Host.Run("git", ["-C", root, "checkout", "-q", "--", "."]);
            Host.Run("git", ["-C", root, "clean", "-ffdq"]);
            Apply(root, trap.Edit);
            if (second.Refused is { } late)
                return (true, $"отказ: {late}");
            return Differ(second, Build(root)) is { } after ? (false, after) : (true, second.Code == 0 ? "зелёный, как и Gradle" : "красный, как и Gradle");
        }
        finally
        {
            worker.Kill(entireProcessTree: true);
            worker.WaitForExit();
        }
    }

    private static void Apply(string root, Change[] changes)
    {
        foreach (var change in changes)
        {
            var path = Path.Combine(root, change.File);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (change.Append is { } tail)
                File.AppendAllText(path, tail);
            else if (change.From is not { } from)
                File.WriteAllText(path, change.To);
            else if (File.ReadAllText(path).Split(from) is [var head, var rest])
                File.WriteAllText(path, head + change.To + rest);
            else
                throw new Refusal($"{change.File}: заменяемый текст должен встречаться один раз: {from}");
        }
    }

    private sealed record Answer(int Code, string[] Messages, string? Refused);

    private static Answer? Ask(string pipe, string root)
    {
        var asked = Task.Run(() => Worker.Check(pipe, root, ["-I", Gradle.Scripts[1]]));
        if (!asked.Wait(Limit))
            return null;
        var reply = asked.Result;
        var reason = reply.Error?.Split('\n').FirstOrDefault(l => l.Length > 0 && !l.StartsWith("Picked up", StringComparison.Ordinal));
        return new(reply.ExitCode == 0 ? 0 : 1, Messages(reply.Output, root), reason);
    }

    private static Answer Build(string root)
    {
        var start = new ProcessStartInfo(Path.Combine(root, "gradlew"), ["--console=plain", "--continue", "--no-daemon", "-I", Gradle.Scripts[1], "--no-build-cache", "--no-configuration-cache", "--rerun-tasks",
            "-Pkotlin.incremental=false", "-Pkotlin.compiler.execution.strategy=in-process", "compileKotlin"]) { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["GRADLE_USER_HOME"] = Gradle.Home;
        start.Environment["JAVA_HOME"] = Subject.Java(Subject.GradleJdk);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd() + "\n" + errors.Result;
        process.WaitForExit();
        return new(process.ExitCode == 0 ? 0 : 1, Messages(output, root), null);
    }

    private static string[] Messages(string output, string root) => [.. output.Split('\n').Select(l => l.TrimEnd().Replace(root, ""))
        .Where(l => Regex.IsMatch(l, "^[ew]: ") && !l.Contains(".gradle.kts:")).Distinct().Order(StringComparer.Ordinal)];

    private static string? Differ(Answer worker, Answer gradle) =>
        worker.Code != gradle.Code ? $"код {worker.Code}, а у Gradle {gradle.Code}; {(worker.Messages.Except(gradle.Messages).Concat(gradle.Messages.Except(worker.Messages)).FirstOrDefault() ?? "сообщений компилятора нет")}"
        : gradle.Messages.Except(worker.Messages).FirstOrDefault() is { } lost ? $"потеряно: {lost}"
        : worker.Messages.Except(gradle.Messages).FirstOrDefault() is { } extra ? $"лишнее: {extra}" : null;
}
