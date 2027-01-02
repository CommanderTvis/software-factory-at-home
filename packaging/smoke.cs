#!/usr/bin/env dotnet
// Проверка готового архива: mise run release:smoke -- <архив, распакованная папка или artifacts/dist> [пример]
// Нужен только .NET SDK, а для примера на Kotlin ещё JDK 21 или новее: без него этот пример пропускается. Кладёт импорт MSBuild в папку пользователя и убирает в конце,
// поэтому запускается в контейнере или на CI, а не на рабочей машине.
#:include ../scripts/lib/Probe.cs

using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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

    /// <summary>Для Windows arm64 jar собираются на другой системе (scripts/lib/KotlinWorker.cs), и в artifacts/dist их нет. В архивах они есть.</summary>
    private readonly bool hasJars = !(OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.Arm64 && Path.GetFullPath(package) == Host.At("artifacts/dist"));

    private readonly string program = Path.Combine(package, "bin", "sfah" + Host.Exe);

    public Answer Sfah(string directory, params string[] arguments) => Probe.Run(program, arguments, directory, seconds: 300);

    public void Check()
    {
        Console.Write(Sfah(work, "--version").Require());
        Expect(2, "no C# solution", Sfah(Directory.CreateDirectory(Path.Combine(work, "empty")).FullName, "check"));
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
        TryMaven();
        TryKotlin();
    }

    /// <summary>Подключение загрузчика Gradle: скрипт пользователя указывает на jar из архива, а отключение его убирает.</summary>
    private void TryMaven()
    {
        if (!hasJars)
        {
            Console.WriteLine("загрузчик Gradle: на Windows arm64 его не из чего собрать, пропущен");
            return;
        }
        var home = Path.Combine(work, "maven-home");
        var script = Path.Combine(home, "init.d", "sfah-maven.init.gradle");
        var hook = Path.Combine(package, "libexec", "sfah", "workers", "maven", "hook.jar");
        Answer Maven(string action) => Probe.Run(program, ["maven", action], work, seconds: 60, environment: [("GRADLE_USER_HOME", home)]);
        if (new FileInfo(hook) is not { Exists: true, Length: > 0 })
            throw Failure("в архиве нет maven/hook.jar");
        Expect(0, "on: ", Maven("on"));
        if (!File.Exists(script) || !Read(script).Contains("hook.jar", StringComparison.Ordinal))
            throw Failure("sfah maven on не подключил загрузчик");
        Expect(0, "", Maven("off"));
        if (File.Exists(script))
            throw Failure("sfah maven off не убрал загрузчик");
        Console.WriteLine("загрузчик Gradle: подключение и отключение — прошли");
    }

    private const string Gradle = "9.9.4", GradleHash = "b2e9488498a2495d12f499d55c9a16fc48b1961ef051d384e13276e333de9f9b";

    /// <summary>Три модуля Kotlin: ответ, кэш между worktree, состояния на диске после остановки демона и ошибка.</summary>
    private void TryKotlin()
    {
        var worker = Path.Combine(package, "libexec", "sfah", "workers", "kotlin");
        foreach (var name in (string[])[.. hasJars ? ["sfah-worker-kotlin.jar"] : Array.Empty<string>(), "plan.init.gradle", "inputs.init.gradle", "check.init.gradle"])
            if (new FileInfo(Path.Combine(worker, name)) is not { Exists: true, Length: > 0 })
                throw Failure($"в архиве нет kotlin/{name}");
        if (OperatingSystem.IsWindows())
        {
            Console.WriteLine("Kotlin: на Windows воркер не работает, пропущен");
            return;
        }
        if (Java() is not { } java)
        {
            Console.WriteLine("Kotlin: в JAVA_HOME и PATH нет JDK 21 или новее, пропущен");
            return;
        }
        // У примера нет обёртки Gradle, поэтому заодно проверяется и запуск из PATH.
        var archive = Path.Combine(work, "gradle.zip");
        using (var client = new HttpClient())
            File.WriteAllBytes(archive, client.GetByteArrayAsync($"https://services.gradle.org/distributions/gradle-{Gradle}-bin.zip").GetAwaiter().GetResult());
        if (Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(archive))) != GradleHash)
            throw Failure($"сумма gradle-{Gradle}-bin.zip не совпала с закреплённой");
        ZipFile.ExtractToDirectory(archive, work);
        Environment.SetEnvironmentVariable("JAVA_HOME", java);
        // Свой домашний каталог Gradle, с зеркалом: сам Maven Central отказывает общим адресам облачных машин.
        var home = Path.Combine(work, "gradle-home");
        Directory.CreateDirectory(Path.Combine(home, "init.d"));
        File.Copy(Host.At("kotlin/gradle/repositories.init.gradle"), Path.Combine(home, "init.d", "repositories.init.gradle"));
        Environment.SetEnvironmentVariable("GRADLE_USER_HOME", home);
        Environment.SetEnvironmentVariable("PATH", $"{Path.Combine(work, $"gradle-{Gradle}", "bin")}:{Environment.GetEnvironmentVariable("PATH")}");
        File.SetUnixFileMode(Path.Combine(work, $"gradle-{Gradle}", "bin", "gradle"), (UnixFileMode)0b111_101_101);

        string Tree(string name)
        {
            var target = Path.Combine(work, "kotlin", name);
            Host.Copy(Host.At("kotlin/sample"), target, "edits.json");
            Host.Run("git", ["init", "-q", target]);
            return target;
        }
        var (first, second) = (Tree("first"), Tree("second"));
        // Памяти, которой хватает C#, воркеру на Java мало.
        Environment.SetEnvironmentVariable("SFAH_MEMORY_MB", "3072");
        Expect(0, "", Sfah(first, "stop"));
        Worker(Expect(0, "no errors", Sfah(first, "check")));
        Worker(Expect(0, "from cache 3", Sfah(second, "check")));
        // Состояния пишутся уже после ответа, а остановка этого не ждёт.
        for (var i = 0; i < 60 && Directory.GetFiles(work, "state.json", SearchOption.AllDirectories).Length < 3; i++)
            Thread.Sleep(500);
        Expect(0, "", Sfah(second, "stop"));
        Worker(Expect(0, "from cache 3", Sfah(second, "check")));
        var source = Path.Combine(second, "app/src/main/kotlin/app/Main.kt");
        File.AppendAllText(source, "\nval broken: Int = \"\"\n");
        Worker(Expect(1, "Main.kt(", Sfah(second, "check")));
        Expect(0, "", Sfah(second, "stop"));
        Console.WriteLine($"Kotlin на {java}: check, кэш между worktree, состояния после остановки, ошибка — прошли");

        // Движок Gradle складывается из файлов архива и того Gradle, что стоит в PATH.
        // Домашняя папка пустая: видно, что с SFAH_MAVEN=on зависимости движок берёт у демона, без sfah maven on.
        var empty = Path.Combine(work, "gradle-home-empty");
        Host.Copy(Path.Combine(home, "init.d"), Path.Combine(empty, "init.d"));
        Environment.SetEnvironmentVariable("GRADLE_USER_HOME", empty);
        Environment.SetEnvironmentVariable("SFAH_MAVEN", "on");
        Expect(0, "BUILD SUCCESSFUL", Sfah(first, "gradle", "--console=plain", "classes"));
        var status = Sfah(first, "maven", "status");
        if (!Regex.IsMatch(status.Text, "asked\\D*[1-9]"))
            throw Failure($"движок Gradle не спросил зависимости у демона\n{status.Text}");
        if (Directory.GetFiles(work, "patched.jar", SearchOption.AllDirectories).Count(file => file.Contains("gradle-dists", StringComparison.Ordinal)) != 1)
            throw Failure($"сборку сделал не движок Gradle {Gradle}");
        Expect(0, "", Sfah(first, "gradle", "--stop"));
        Console.WriteLine($"движок Gradle {Gradle}: установка из архива и сборка — прошли");

        // Верный ответ даёт и Gradle, но здесь проверяется воркер.
        static void Worker(Answer answer)
        {
            if (answer.Text.Contains("instead of the worker", StringComparison.Ordinal))
                throw Failure($"вместо воркера ответила Gradle\n{answer.Text}");
        }
    }

    private static string? Java()
    {
        string?[] homes =
        [
            Environment.GetEnvironmentVariable("JAVA_HOME"),
            .. (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(folder => Path.Combine(folder, "java")).Where(File.Exists)
                .Select(file => Path.GetDirectoryName(Path.GetDirectoryName(new FileInfo(file).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? file))),
        ];
        return homes.FirstOrDefault(home => home is { Length: > 0 } && File.Exists(Path.Combine(home, "release"))
            && Regex.Match(File.ReadAllText(Path.Combine(home, "release")), "JAVA_VERSION=\"(\\d+)") is { Success: true } match && int.Parse(match.Groups[1].Value) >= 21);
    }

    private void Try(string sdk)
    {
        var first = Probe.Worktree(sample, Path.Combine(work, sdk, "first"), sdk);
        var second = Probe.Worktree(sample, Path.Combine(work, sdk, "second"), sdk);
        Host.Delete(Path.Combine(home, "cache"));

        Expect(0, "from cache 0", Sfah(first, "check"));
        Expect(0, "from cache 3", Sfah(second, "check"));
        // Демон стартует из check, вывод которого читают из канала, и не должен держать этот канал открытым.
        Expect(0, "", Sfah(second, "stop"));
        Expect(0, "no errors", Sfah(second, "check"));
        var source = Path.Combine(second, "Core", "Core.cs");
        File.WriteAllText(source, File.ReadAllText(source).Replace("Hello", "Hallo"));
        Expect(1, "CS0117", Sfah(second, "check"));

        Expect(0, "sfah", Sfah(first, "link"));
        Expect(0, "compiles through sfah", Sfah(first, "doctor"));
        Expect(0, "", Sfah(first, "stop"));
        var log = Path.Combine(home, "logs", "daemon.log");
        File.Delete(log);
        // Здесь демон стартует из самой сборки, и канал у него её.
        Expect(0, "Build succeeded", Probe.Run("dotnet", ["build", "-m:1", "-nodeReuse:false"], first, [("DOTNET_CLI_UI_LANGUAGE", "en")], seconds: 300));
        var isNative = File.Exists(Path.Combine(package, "libexec", "sfah", "workers", $"roslyn-{sdk}", "sfah-worker-native" + Host.Exe));
        Expect(0, isNative ? "\n  native code" : $"roslyn-{sdk}", Sfah(first, "status"));
        // Если подмена не справится, проект молча соберёт стоковый csc. Поэтому считаем ответы демона.
        var compiled = File.Exists(log) ? Regex.Count(Read(log), " compile .*: код 0, ") : 0;
        if (compiled != 3)
            throw Failure($"демон собрал проектов: {compiled} из 3, остальные собрал стоковый csc");
        if (!OperatingSystem.IsWindows())
            Front(sdk);
        // Соседний репозиторий не подключён, и подмена в нём не участвует.
        var other = Probe.Worktree(sample, Path.Combine(work, sdk, "other"), sdk);
        Expect(0, "", Sfah(first, "stop"));
        Expect(0, "Build succeeded", Probe.Run("dotnet", ["build", "-m:1", "-nodeReuse:false"], other, [("DOTNET_CLI_UI_LANGUAGE", "en")], seconds: 300));
        Expect(0, "the daemon is not running", Sfah(other, "status"));
        Expect(0, "no mismatches with stock csc", Sfah(first, "verify"));
        Expect(0, "uses stock csc again", Sfah(first, "unlink"));
        Expect(0, "", Sfah(first, "stop"));
    }

    /// <summary>Под именем dotnet собирает движок. Вторую сборку он узнаёт, только если за файлами первой следила библиотека из архива.</summary>
    private void Front(string sdk)
    {
        var tree = Probe.Worktree(sample, Path.Combine(work, sdk, "front"), sdk);
        var folder = Directory.CreateDirectory(Path.Combine(work, sdk, "bin")).FullName;
        File.CreateSymbolicLink(Path.Combine(folder, "dotnet"), program);
        var log = Path.Combine(work, sdk, "front.tsv");
        (string, string?)[] environment = [("PATH", $"{folder}:{Environment.GetEnvironmentVariable("PATH")}"), ("SFAH_BUILD_LOG", log), ("DOTNET_CLI_UI_LANGUAGE", "en")];
        foreach (var work in new[] { "ran the targets", "nothing changed" })
        {
            Expect(0, "Build succeeded", Probe.Run(Path.Combine(folder, "dotnet"), ["build"], tree, environment, seconds: 300));
            var line = File.ReadLines(log).Last();
            if (!line.Contains(work, StringComparison.Ordinal) || line.Contains("not remembered", StringComparison.Ordinal))
                throw Failure($"dotnet build под именем dotnet: ждали «{work}», а в журнале\n{line}");
        }
        Expect(0, "", Sfah(tree, "stop"));
    }

    /// <summary>Журнал, в который ещё пишет демон.</summary>
    public static string Read(string file)
    {
        using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }

    private static Answer Expect(int code, string text, Answer answer)
    {
        if (answer.Code != code || !answer.Text.Contains(text, StringComparison.Ordinal))
            throw Failure($"{answer.Command} (код {answer.Code}, ждали {code} и «{text}»)\n{answer.Text}");
        return answer;
    }

    private static Refusal Failure(string what) => new($"НЕ ПРОШЛО: {what}");
}
