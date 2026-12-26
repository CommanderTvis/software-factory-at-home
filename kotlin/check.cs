#!/usr/bin/env dotnet
// Проверяет worktree прототипом: компилируется ли проект Kotlin/JVM. Воркер остаётся работать для следующих проверок.
//
//   mise run kotlin:check -- <worktree> [аргументы Gradle]    код 0 — компилируется, 1 — нет, 2 — прототип не берётся, запустите Gradle
//   mise run kotlin:check -- --stop                           остановить воркер
#:property PublishAot=false
#:include worker/Worker.cs

using System.Diagnostics;
using System.Text.Json.Nodes;

var code = 0;
var failed = Host.Script(() =>
{
    var folder = Path.Combine(Subject.Work, "check");
    Directory.CreateDirectory(folder);
    var pipe = Path.Combine(folder, "worker.sock");
    if (args is ["--stop"])
    {
        if (File.Exists(pipe))
            Worker.Send(pipe, new JsonObject { ["op"] = "shutdown" });
        File.Delete(pipe);
        return;
    }
    if (args is not [var worktree, .. var gradle])
        throw new Refusal("какой worktree проверить? mise run kotlin:check -- <worktree> [аргументы Gradle]");
    if (!File.Exists(pipe))
    {
        var (program, arguments, environment) = Worker.Command(Worker.Build(), Path.Combine(folder, "cache"), pipe, "--stay", "да");
        var start = new ProcessStartInfo(program, arguments);
        foreach (var (name, value) in environment)
            start.Environment[name] = value;
        Process.Start(start);
    }
    var reply = Worker.Check(pipe, Path.GetFullPath(worktree), gradle, verbose: true);
    if (reply.Error is { } error)
    {
        Console.Error.WriteLine($"Прототип не берётся: {error}");
        code = 2;
        return;
    }
    Console.Write(reply.Output);
    Console.WriteLine($"{(reply.ExitCode == 0 ? "компилируется" : "не компилируется")}, {reply.Milliseconds / 1000:0.00} с, из них Gradle и git {reply.PlanMilliseconds / 1000:0.00} с");
    code = reply.ExitCode;
});
return failed != 0 ? failed : code;
