#!/usr/bin/env dotnet
// Проверка готового архива: mise run release:smoke -- <архив, распакованная папка или artifacts/dist> [пример]
// Нужен только .NET SDK. Кладёт импорт MSBuild в папку пользователя и убирает в конце,
// поэтому запускается в контейнере или на CI, а не на рабочей машине.
#:include ../scripts/lib/Probe.cs

using System.Text.RegularExpressions;

return Host.Script(() =>
{
    if (args is not [var archive, ..])
        throw new Refusal("нужно: smoke АРХИВ [ПРИМЕР]");
    var sample = args.Length > 1 ? Path.GetFullPath(args[1]) : Host.At("tests/sample");
    var work = Directory.CreateTempSubdirectory("sfah-smoke.").FullName;
    var home = Path.Combine(work, "home");
    // dotnet run передал бы sfah и свои переменные, а у пользователя их нет.
    foreach (var name in new[] { "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64", "MSBUILDFAILONDRIVEENUMERATINGWILDCARD" })
        Environment.SetEnvironmentVariable(name, null);
    Environment.SetEnvironmentVariable("SFAH_HOME", home);
    Environment.SetEnvironmentVariable("SFAH_PARALLEL", "1");
    if (Environment.GetEnvironmentVariable("SFAH_MEMORY_MB") is null or "")
        Environment.SetEnvironmentVariable("SFAH_MEMORY_MB", "1024");
    Smoke? smoke = null;
    try
    {
        var package = Directory.Exists(archive) ? Path.GetFullPath(archive) : Probe.Unpack(archive, Path.Combine(work, "package"));
        smoke = new Smoke(package, sample, work, home);
        smoke.Check();
    }
    catch (Refusal)
    {
        foreach (var log in Directory.Exists(Path.Combine(home, "logs")) ? Directory.GetFiles(Path.Combine(home, "logs"), "*.log") : [])
            Console.Error.WriteLine($"{log}:\n{Smoke.Read(log)}");
        throw;
    }
    finally
    {
        smoke?.Sfah(work, "uninstall");
        try
        {
            Host.Delete(work);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Windows отпускает файлы завершённого процесса не сразу. Папка временная.
        }
    }
});

internal sealed class Smoke(string package, string sample, string work, string home)
{
    private static readonly string[] Patched = ["Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll"];

    private readonly string program = Path.Combine(package, "bin", "sfah" + Host.Exe);

    public Answer Sfah(string directory, params string[] arguments) => Probe.Run(program, arguments, directory, seconds: 300);

    public void Check()
    {
        Console.Write(Sfah(work, "--version").Require());
        Expect(2, "не найдено решение", Sfah(Directory.CreateDirectory(Path.Combine(work, "empty")).FullName, "check"));
        // Лицензии добавляет выпуск, в artifacts/dist их нет.
        var built = Path.GetFullPath(package) == Host.At("artifacts/dist");
        var notice = built ? "" : File.ReadAllText(Path.Combine(package, "licenses", "roslyn", "NOTICE.txt"));
        var installed = Probe.Run("dotnet", ["--list-sdks"], work).Require().Split('\n').Select(line => line.Trim()).ToList();
        var tested = 0;
        foreach (var worker in Directory.GetDirectories(Path.Combine(package, "libexec", "sfah", "workers"), "roslyn-*").Order(StringComparer.Ordinal))
        {
            var sdk = Path.GetFileName(worker)["roslyn-".Length..];
            foreach (var name in Patched)
            {
                if (new FileInfo(Path.Combine(worker, name)) is not { Exists: true, Length: > 0 })
                    throw Failure($"в архиве нет изменённой сборки roslyn-{sdk}/{name}");
                if (!built && !notice.Contains($"workers/roslyn-{sdk}/{name}", StringComparison.Ordinal))
                    throw Failure($"NOTICE.txt не называет roslyn-{sdk}/{name}");
            }
            if (installed.FirstOrDefault(line => line.StartsWith(sdk + " [", StringComparison.Ordinal)) is not { } found)
            {
                Console.WriteLine($"SDK {sdk} не установлен, пропущен");
                continue;
            }
            foreach (var name in Patched)
            {
                var stock = Path.Combine(found[(sdk.Length + 2)..^1], sdk, "Roslyn", "bincore", name);
                if (File.ReadAllBytes(Path.Combine(worker, name)).AsSpan().SequenceEqual(File.ReadAllBytes(stock)))
                    throw Failure($"roslyn-{sdk}/{name} не изменена: совпадает с файлом из SDK");
            }
            Try(sdk);
            tested++;
            Console.WriteLine($"SDK {sdk}: изменённые сборки Roslyn, check, кэш между worktree, ошибки, dotnet build через демон, verify — прошли");
        }
        if (tested == 0)
            throw Failure("нет ни одного SDK из архива");
    }

    private void Try(string sdk)
    {
        var first = Probe.Worktree(sample, Path.Combine(work, sdk, "first"), sdk);
        var second = Probe.Worktree(sample, Path.Combine(work, sdk, "second"), sdk);
        Host.Delete(Path.Combine(home, "cache"));

        Expect(0, "из кэша 0", Sfah(first, "check"));
        Expect(0, "из кэша 3", Sfah(second, "check"));
        // Демон стартует из check, вывод которого читают из канала, и не должен держать этот канал открытым.
        Expect(0, "", Sfah(second, "stop"));
        Expect(0, "ошибок нет", Sfah(second, "check"));
        var source = Path.Combine(second, "Core", "Core.cs");
        File.WriteAllText(source, File.ReadAllText(source).Replace("Hello", "Hallo"));
        Expect(1, "CS0117", Sfah(second, "check"));

        Expect(0, "sfah", Sfah(first, "link"));
        Expect(0, "компилирует через sfah", Sfah(first, "doctor"));
        Expect(0, "", Sfah(first, "stop"));
        var log = Path.Combine(home, "logs", "daemon.log");
        File.Delete(log);
        // Здесь демон стартует из самой сборки, и канал у него её.
        Expect(0, "Build succeeded", Probe.Run("dotnet", ["build", "-m:1", "-nodeReuse:false"], first, [("DOTNET_CLI_UI_LANGUAGE", "en")], seconds: 300));
        Expect(0, $"roslyn-{sdk}", Sfah(first, "status"));
        // Если подмена не справится, проект молча соберёт стоковый csc. Поэтому считаем ответы демона.
        var compiled = File.Exists(log) ? Regex.Count(Read(log), " compile .*: код 0, ") : 0;
        if (compiled != 3)
            throw Failure($"демон собрал проектов: {compiled} из 3, остальные собрал стоковый csc");
        // Соседний репозиторий не подключён, и подмена в нём не участвует.
        var other = Probe.Worktree(sample, Path.Combine(work, sdk, "other"), sdk);
        Expect(0, "", Sfah(first, "stop"));
        Expect(0, "Build succeeded", Probe.Run("dotnet", ["build", "-m:1", "-nodeReuse:false"], other, [("DOTNET_CLI_UI_LANGUAGE", "en")], seconds: 300));
        Expect(0, "демон не запущен", Sfah(other, "status"));
        Expect(0, "расхождений со стоковым csc нет", Sfah(first, "verify"));
        Expect(0, "снова использует стоковый csc", Sfah(first, "unlink"));
        Expect(0, "", Sfah(first, "stop"));
    }

    /// <summary>Журнал, в который ещё пишет демон.</summary>
    public static string Read(string file)
    {
        using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }

    private static void Expect(int code, string text, Answer answer)
    {
        if (answer.Code != code || !answer.Text.Contains(text, StringComparison.Ordinal))
            throw Failure($"{answer.Command} (код {answer.Code}, ждали {code} и «{text}»)\n{answer.Text}");
    }

    private static Refusal Failure(string what) => new($"НЕ ПРОШЛО: {what}");
}
