#!/usr/bin/env dotnet
// Случайные операции с файлами: обновлённый план против плана, который MSBuild делает заново.
//   mise run test:plans -- [--steps 50] [--seed 1] [--batch 3] [--sdk версия]   справка по параметрам: tests/plans/Program.cs
// Решение — Quartz.NET (49 компиляций) на закреплённом коммите. Другое: PLANS_URL, PLANS_COMMIT, PLANS_SOLUTION.
// Большое, 224 проекта, шаг около минуты: PLANS_URL=https://github.com/OrchardCMS/OrchardCore
//   PLANS_COMMIT=61ed01683a5fa7d5ac9f9bc60cdba3acda0aef84 PLANS_SOLUTION=OrchardCore.slnx
#:include lib/Build.cs
#:include lib/Probe.cs

return Host.Script(() =>
{
    string Setting(string name, string otherwise) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : otherwise;
    var url = Setting("PLANS_URL", "https://github.com/quartznet/quartznet");
    var commit = Setting("PLANS_COMMIT", "12c8a2598aa9c7862061d31b4658cba970853526");
    var solution = Setting("PLANS_SOLUTION", "Quartz.slnx");
    var name = Setting("PLANS_NAME", url.TrimEnd('/').Split('/')[^1]);
    var work = Directory.CreateDirectory(Host.At("artifacts/plans")).FullName;
    var source = Path.Combine(work, name);

    // Два прогона в одной папке мешали бы друг другу. Для второго задайте PLANS_NAME.
    using var turn = Turn(source + ".lock") ?? throw new Refusal($"в {source} уже идёт прогон");
    Answer Git(params string[] arguments) => Probe.Run("git", ["-C", source, .. arguments]);
    if (!Directory.Exists(source) || Git("rev-parse", "HEAD").Text.Trim() != commit)
    {
        Host.Delete(source);
        Host.Run("git", ["init", "-q", source]);
        Git("config", "core.longpaths", "true").Require();
        Git("fetch", "-q", "--depth", "1", url, commit).Require();
        Git("checkout", "-q", "FETCH_HEAD").Require();
    }
    // Прерванный прогон оставляет свои правки.
    Git("checkout", "-q", "--", ".").Require();
    Git("clean", "-fdq").Require();
    var program = Path.Combine(work, $"bin-{name}");
    Probe.Run("dotnet", ["build", .. Host.Frugal, "-nologo", "-clp:NoSummary", "-v", "q", "-c", "Release", Host.At("tests/plans"), "-o", program]).Require();
    string[] sdk = args.Contains("--sdk") ? [] : ["--sdk", Build.Versions()[^1].Version];
    Host.Run("dotnet",
    [
        Path.Combine(program, "plans.dll"), "--workers", Host.At("artifacts/workers"), "--cache", Path.Combine(work, $"cache-{name}"),
        "--solution", Path.Combine(source, solution), .. sdk, .. args,
    ], directory: source);
});

// Файл открыт, пока жив этот процесс, поэтому после прерванного прогона удалять ничего не нужно.
static FileStream? Turn(string path)
{
    try
    {
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    catch (IOException)
    {
        return null;
    }
}
