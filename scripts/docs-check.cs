#!/usr/bin/env dotnet
// Все сверки документов с их данными, по строке на каждую: mise run docs:check. Ничего не измеряет и файлов репозитория не меняет.
//
// «old code» — документ совпадает с данными, но после замера изменился измеренный код или сама программа замера.
// Код выхода 1, если хотя бы одна сверка не прошла.
#:include lib/Probe.cs

(string Task, string Document, string[] Arguments)[] checks =
[
    ("agents:report", "docs/agent-builds.md", ["--check"]),
    ("bench:analyzers:report", "docs/analyzers.md", ["--check"]),
    ("bench:cache:report", "docs/stock-cache.md", ["--check"]),
    ("bench:roi", "docs/ROI.md", ["--check"]),
    ("compat:report", "compat/RESULTS.md", ["--check"]),
    ("direct:report", "docs/direct-aot.md", ["--check"]),
    ("gradle:kotlin:report", "docs/gradle-kotlin.md", ["--check"]),
    ("gradle:native:report", "docs/native-gradle.md", ["--check"]),
    ("gradle:report", "docs/gradle-builds.md", ["--check"]),
    ("gradle:restore:report", "docs/gradle-restore.md", ["--check"]),
    ("ilc:report", "docs/incremental-ilc.md", ["--check"]),
    ("profile:areas:doc", "profiling/AREAS.md", ["--check"]),
    ("profile:firstcheck:report", "docs/first-check.md", ["--check"]),
    ("profile:linkbuild:report", "profiling/LINKBUILD.md", ["--check"]),
    ("profile:memory", "docs/memory-profile.md", ["check"]),
    ("profile:noedit:report", "docs/macos.md", ["--check"]),
    ("profile:startup:report", "docs/precompiled-roslyn.md", ["--check"]),
    ("profile:native:report", "docs/native-csharp.md", ["--check"]),
    ("profile:tests:doc", "docs/test-command-times.md", ["--check"]),
    ("report", "docs/memory-areas.html", ["--check"]),
    ("reuse:report", "docs/reuse.md", ["--check"]),
    ("scheduling:report", "docs/scheduling.md", ["--check"]),
    ("typescript:report", "docs/typescript.md, typescript/results.md", ["--check"]),
];

return Host.Script(() =>
{
    // scripts/mise не кладёт mise в PATH, но оставляет задачам его адрес.
    var mise = Environment.GetEnvironmentVariable("MISE_INSTALL_PATH") is { Length: > 0 } path ? path : "mise";
    var failed = 0;
    foreach (var (task, document, arguments) in checks)
    {
        var answer = Probe.Run(mise, ["run", task, "--", .. arguments], seconds: 900);
        var lines = answer.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(line => !line.StartsWith('[')).ToArray();
        var old = lines.Any(line => line.Contains("после замера", StringComparison.Ordinal));
        var state = answer.Code != 0 ? "FAIL" : old ? "ok, old code" : "ok";
        var reason = answer.Code == 0 ? "" : ": " + (lines.FirstOrDefault(line => !line.Contains("после замера", StringComparison.Ordinal)) ?? $"exit {answer.Code}");
        Console.WriteLine($"{state,-12}  {task,-26} {document}{reason}");
        failed += answer.Code == 0 ? 0 : 1;
    }
    if (failed > 0)
        throw new Refusal($"не прошло сверок: {failed} из {checks.Length}");
});
