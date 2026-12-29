// Раздельная сборка программы: публикация с нашим компилятором и своим кешем, запуск, перечень скомпилированного. Подключается через #:include после Ilc.cs.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

/// <summary>Итог публикации. Compiled — что пришлось компилировать, с причинами, Seconds — ILC и компоновка вместе, как их видит MSBuild.</summary>
internal sealed record Published(string Program, string Hash, string[] Log, double Ilc, double Link, double Total)
{
    public string[] Compiled => [.. Log.Where(line => line.StartsWith("compiled ", StringComparison.Ordinal)).Select(line => Regex.Replace(line[9..], @" \d+ ms", ""))];
    public double Seconds => Ilc + Link;
    /// <summary>Почему сборка пошла обычным путём, или пусто.</summary>
    public string Fallback => string.Join("; ", Log.Where(line => line.StartsWith("whole program", StringComparison.Ordinal) || line.StartsWith("full link", StringComparison.Ordinal)));
}

internal static class Separate
{
    /// <summary>Код, от которого зависит раздельная сборка, для паспорта.</summary>
    public static readonly string[] Code = [.. Ilc.Code, "ilc/objects"];

    /// <summary>Настройки раздельной сборки. Для macOS они другие, см. ilc/mac.</summary>
    public static string Props { get; set; } = Host.At("ilc/objects/Separate.props");

    /// <summary>Чем запускать программу, если она не для этой системы, и что ей при этом сказать.</summary>
    public static string[] Launcher { get; set; } = [];

    /// <summary>Рабочая копия программы. У каждой проверки своя, исходный вид возвращает новая копия.</summary>
    public static string Copy(Subject subject, string name)
    {
        var target = Host.At($"artifacts/ilc/work/{name}");
        Host.Delete(target);
        Host.Copy(subject.Name switch
        {
            "lab" => Host.At("ilc/lab"),
            "multi" => Host.At("ilc/objects/lab"),
            _ => Path.GetFullPath(Path.Combine(Ilc.Prepare(subject), subject.Url is null ? "." : "..")),
        }, target, "bin", "obj");
        var project = Path.GetFullPath(Path.Combine(target, subject.Project));
        Ilc.Restore(project, subject);
        return project;
    }

    /// <param name="again">Только ILC и компоновка: сборка .NET уже готова.</param>
    /// <param name="release">Обычная публикация опубликованным компилятором, для сравнения.</param>
    public static Published Publish(string project, Subject subject, string cache, bool again = false, bool release = false, string[]? more = null, (string Name, string? Value)[]? environment = null)
    {
        var log = Host.At($"artifacts/ilc/objects-{Path.GetFileName(cache)}.log");
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.Delete(log);
        if (again)
            Host.Delete(Ilc.Native(project));
        var answer = Probe.Run("dotnet", Ilc.Publish(project, subject, ["-clp:PerformanceSummary", .. release ? [] : new[] { $"-p:CustomAfterDirectoryBuildProps={Props}" }, .. again ? ["--no-build"] : Array.Empty<string>(), .. more ?? []]),
            project, [.. Ilc.Quiet, ("ILC_OBJECTS_CACHE", cache), ("ILC_OBJECTS_LOG", log), .. environment ?? []], 3600);
        answer.Require();
        double Target(string name) => Regex.Match(answer.Text, $@"(\d+) ms\s+{name}\s") is { Success: true } match ? double.Parse(match.Groups[1].Value) / 1000 : 0;
        var program = Program(project, subject);
        return new Published(program, Hash(program), File.Exists(log) ? File.ReadAllLines(log) : [], Target("IlcCompile"), Target("LinkNative"), answer.Seconds);
    }

    /// <summary>Обычная публикация опубликованным компилятором.</summary>
    public static string Release(string project, Subject subject, params string[] more)
    {
        Probe.Run("dotnet", Ilc.Publish(project, subject, more), project, Ilc.Quiet, 1800).Require();
        return Program(project, subject);
    }

    public static string Program(string project, Subject subject) => Path.Combine(project, $"bin/Release/net11.0/{Ilc.Target}/publish", subject.Assembly);

    public static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>Убирает из кеша всё, кроме пакетов и среды: следующая сборка компилирует свой код с нуля.</summary>
    public static void ForgetOwn(string cache)
    {
        if (!Directory.Exists(Path.Combine(cache, "units")))
            return;
        var frozen = Directory.GetFiles(Ilc.Packages, "*.dll", SearchOption.AllDirectories).Select(Path.GetFileNameWithoutExtension).Append("generic-virtual-methods").ToHashSet();
        foreach (var unit in Directory.GetDirectories(Path.Combine(cache, "units")))
        {
            if (Directory.EnumerateFiles(unit, "*.o", SearchOption.AllDirectories).FirstOrDefault() is not { } file || !frozen.Contains(Path.GetFileNameWithoutExtension(file)))
                Host.Delete(unit);
        }
        Host.Delete(Path.Combine(cache, "assemblies"));
    }

    /// <summary>Что делает программа: вывод и код консольной, ответы сервера, «открыла окно» для программы с окном.</summary>
    public static string Behaviour(string program, Subject subject) => subject.Name switch
    {
        "api" => Requests(program),
        "sourcegit" => Window(program),
        _ => Probe.Run(Launcher.Append(program).First(), Launcher.Append(program).Skip(1), environment: [("DOTNET_TieredCompilation", null)], seconds: 60) is var answer ? $"{answer.Code}\n{answer.Text}" : "",
    };

    private static string Requests(string program)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        listener.Stop();
        using var server = Process.Start(new ProcessStartInfo(Launcher.Append(program).First(), [.. Launcher.Append(program).Skip(1), "--urls", address]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        try
        {
            _ = server.StandardOutput.ReadToEndAsync();
            var errors = server.StandardError.ReadToEndAsync();
            using var client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(10) };
            List<string> answers = [];
            foreach (var path in new[] { "/todos", "/todos/1", "/todos/3", "/todos/999", "/todos/text", "/nothing" })
            {
                for (var wait = Stopwatch.StartNew(); ; Thread.Sleep(20))
                {
                    try
                    {
                        using var answer = client.GetAsync(path).Result;
                        answers.Add($"{path} {(int)answer.StatusCode} {answer.Content.Headers.ContentType} {answer.Content.ReadAsStringAsync().Result}");
                        break;
                    }
                    catch (AggregateException) when (!server.HasExited && wait.Elapsed.TotalSeconds < 20)
                    {
                        // Ещё не слушает.
                    }
                }
            }
            // Под загрузчиком ilc/mac/loader.c сервер, и выпускной тоже, по сигналу не останавливается: не все вызовы macOS там переведены.
            if (Launcher.Length > 0)
                return string.Join('\n', answers);
            Probe.Run("kill", ["-TERM", $"{server.Id}"]).Require();
            if (!server.WaitForExit(20000))
                throw new Refusal($"{program}: сервер не остановился");
            return string.Join('\n', answers.Append($"exit {server.ExitCode} {errors.Result}"));
        }
        finally
        {
            if (!server.HasExited)
                server.Kill();
        }
    }

    // Окно с заголовком программы появилось, и через несколько секунд она ещё жива.
    private static string Window(string program)
    {
        var home = Host.At("artifacts/ilc/home");
        Host.Delete(home);
        Directory.CreateDirectory(home);
        const string display = ":78";
        using var screen = Process.Start(new ProcessStartInfo("Xvfb", [display, "-screen", "0", "1280x800x24"]) { RedirectStandardError = true })!;
        try
        {
            Thread.Sleep(1000);
            var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = home };
            start.Environment["DISPLAY"] = display;
            start.Environment["HOME"] = home;
            using var process = Process.Start(start)!;
            Thread.Sleep(8000);
            var alive = !process.HasExited;
            // Рабочий стол без окон одноцветный и сжимается до нескольких сотен байт.
            var picture = Path.Combine(home, "screen.png");
            Probe.Run("import", ["-display", display, "-window", "root", picture]).Require();
            if (alive)
                process.Kill();
            process.WaitForExit();
            return $"alive {alive}, window {new FileInfo(picture).Length > 5000}, errors {process.StandardError.ReadToEnd().Length > 0}";
        }
        finally
        {
            screen.Kill();
            screen.WaitForExit();
        }
    }
}
