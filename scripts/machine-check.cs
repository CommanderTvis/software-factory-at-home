#!/usr/bin/env dotnet
// Проверка sfah на настоящей машине, прежде всего на Mac: mise run check:machine -- [параметры] <архив или artifacts/dist>
// Описание и как читать вывод: docs/macos.md. Чего на этой системе нет, то пропускается.
#:include lib/Options.cs
#:include lib/Processes.cs

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

return Host.Script(() =>
{
    var options = new Options(args, """
        mise run check:machine -- [ПАРАМЕТРЫ] <архив релиза или artifacts/dist>

          --quick            только проверки правильности, без замеров на открытых проектах
          --dotnet ПАПКА     какой .NET SDK брать (папка с файлом dotnet); по умолчанию ищет сам
          --work ПАПКА       где создать временную папку, по умолчанию /tmp, на Windows %TEMP%

        Код выхода: 0 всё прошло, 1 есть непройденные проверки, 2 проверять не на чем.
        """, ["--dotnet", "--work"], ["--quick"]);
    if (options.Rest is not [var package] || !Path.Exists(package))
    {
        Console.Error.WriteLine("нужен архив релиза или artifacts/dist, справка: --help");
        Environment.ExitCode = 2;
        return;
    }
    // Не TMPDIR: на macOS он длинный, и сокеты не поместились бы рядом с SFAH_HOME.
    var place = options["--work"] ?? (OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp");
    using var check = new MachineCheck(Path.GetFullPath(package), Path.GetFullPath(place), options["--dotnet"], options.Has("--quick"));
    Environment.ExitCode = check.All();
}) is var code and not 0 ? code : Environment.ExitCode;

internal sealed class MachineCheck : IDisposable
{
    private const int Deadline = 540;     // Секунд на всё вместе. Дальше сторож останавливает работу.
    private const int MemoryCap = 3900;   // МБ на все процессы проверки вместе.
    private const int WorkerBudget = 1536; // МБ на воркер. Остальное занимает MSBuild.
    private const string Sdk = "11.0.100";

    private static readonly bool Mac = OperatingSystem.IsMacOS();
    private static readonly bool Windows = OperatingSystem.IsWindows();

    private readonly string package, place;
    private readonly bool quick;
    private readonly string? wantedDotnet;
    private readonly string sample = Host.At("tests/sample");
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Lock cleaning = new();
    private readonly List<PosixSignalRegistration> signals = [];
    private readonly HashSet<string> socketsBefore = [];
    private string work = "", sfah = "", longHome = "";
    private Processes? processes;
    private volatile string? stopped;
    private volatile bool finished;
    private long peak;
    private int passed, failed, skipped;

    public MachineCheck(string package, string place, string? dotnet, bool quick) => (this.package, this.place, wantedDotnet, this.quick) = (package, place, dotnet, quick);

    public int All()
    {
        Title("SDK на этой машине");
        if (FindSdk() is not { } dotnet)
        {
            Say($"Нужен .NET SDK {Sdk}: под другие версии в sfah нет воркера. Его ставит scripts/mise install в папке sfah.");
            return 2;
        }
        Say($"  беру {dotnet}");
        if (!Prepare(dotnet))
            return 2;

        if (!Package())
            return 1;
        var first = Names();
        DotnetSearch(first, dotnet);
        Limits(first);
        if (!quick)
        {
            Title("Машина");
            Say("  " + Probe.Run(sfah, ["machine"], work).Text.Trim().ReplaceLineEndings(" "));
            Measure(new Subject("GuardClauses", "https://github.com/ardalis/GuardClauses", "7a5cbc075fe80066682359b2d086ad3b86864c44", "GuardClauses.slnx",
                "test/GuardClauses.UnitTests/GuardAgainstNull.cs", "Assert.", "src/GuardClauses/GuardAgainstNullExtensions.cs", "if (input is null)"));
            Measure(new Subject("Quartz", "https://github.com/quartznet/quartznet", "12c8a2598aa9c7862061d31b4658cba970853526", "Quartz.slnx",
                "src/Quartz.Tests.Unit/CronFieldTest.cs", "field.Add(CronExpressionConstants.AllSpec);", "src/Quartz/JobKey.cs", "return base.CompareTo(other);"));
            Idle();
        }

        Title("Итог");
        if (stopped is { } reason)
            Bad($"остановлено: {reason}");
        Say($"  прошло {passed}, не прошло {failed}, пропущено {skipped}; {clock.Elapsed.TotalSeconds:0} с, пик памяти всех процессов {Interlocked.Read(ref peak)} МБ");
        return failed == 0 ? 0 : 1;
    }

    // ---- Вывод ----

    private static void Say(string text) => Console.WriteLine(text);

    private static void Title(string text) => Console.WriteLine($"\n{text}");

    private static void Note(string text) => Say($"  внимание    {text}");

    private void Ok(string what)
    {
        passed++;
        Say($"  прошло      {what}");
    }

    private void Skip(string what)
    {
        if (stopped is not null)
            return;
        skipped++;
        Say($"  пропущено   {what}");
    }

    private void Bad(string what, string text = "")
    {
        failed++;
        Say($"  НЕ ПРОШЛО   {what}");
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(5))
            Say("              " + (line.Length > 200 ? line[..200] : line));
    }

    // ---- .NET SDK. Ищется до подмены HOME: SDK берётся у пользователя, но только читается. ----

    private string? FindSdk()
    {
        var name = "dotnet" + Host.Exe;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Variable(string variable, string otherwise) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value ? value : otherwise;
        var tools = Variable("MISE_DATA_DIR", Windows ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "mise") : Path.Combine(home, ".local/share/mise"));
        string[] candidates = wantedDotnet is not null ? [wantedDotnet] :
        [
            Variable("DOTNET_ROOT", ""), .. Variable("PATH", "").Split(Path.PathSeparator), Path.Combine(tools, "dotnet-root"),
            .. Windows ? new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet") }
                : ["/usr/local/share/dotnet", "/opt/homebrew/bin", "/usr/local/bin", Path.Combine(home, ".dotnet")],
        ];
        string? chosen = null;
        foreach (var root in candidates.Where(c => c.Length > 0).Select(c => Path.Combine(c, name)).Where(File.Exists).Select(RootOf).OfType<string>().Distinct())
        {
            string[] versions = [.. Directory.GetDirectories(Path.Combine(root, "sdk")).Select(d => Path.GetFileName(d)!).Where(v => char.IsAsciiDigit(v[0])).Order(StringComparer.Ordinal)];
            Say($"  {root}: {string.Join(' ', versions)}");
            if (versions.Contains(Sdk))
                chosen ??= root;
        }
        return chosen;
    }

    /// <summary>Папка с SDK, которой принадлежит этот dotnet. У Homebrew в bin лежит скрипт, а сам SDK рядом, в libexec.</summary>
    private static string? RootOf(string dotnet)
    {
        var directory = Path.GetDirectoryName(Real(Path.GetFullPath(dotnet)))!;
        return new[] { directory, Path.GetFullPath("../libexec", directory) }.FirstOrDefault(d => Directory.Exists(Path.Combine(d, "sdk")));
    }

    /// <summary>Настоящий путь, сквозь ссылки в любой его части.</summary>
    private static string Real(string path)
    {
        if (Path.GetDirectoryName(path) is not { } parent)
            return path;
        var here = Path.Combine(Real(parent), Path.GetFileName(path));
        FileSystemInfo entry = Directory.Exists(here) ? new DirectoryInfo(here) : new FileInfo(here);
        return entry.ResolveLinkTarget(returnFinalTarget: false) is { } target ? Real(target.FullName) : here;
    }

    // ---- Своя временная папка: всё, что пишут sfah, MSBuild и NuGet, остаётся в ней. ----

    private bool Prepare(string dotnet)
    {
        // Прерывание тоже убирает за собой. Обычный выход из программы его пропустил бы.
        foreach (var signal in new[] { PosixSignal.SIGINT, PosixSignal.SIGTERM, PosixSignal.SIGHUP })
        {
            signals.Add(PosixSignalRegistration.Create(signal, context =>
            {
                context.Cancel = true;
                stopped = "прервано";
                Clean();
                Environment.Exit(130);
            }));
        }
        work = Path.Combine(Real(place), $"sfah-check.{Guid.NewGuid().ToString("N")[..6]}");
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(work);
        else
            Directory.CreateDirectory(work, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        socketsBefore.UnionWith(SocketDirectories());

        string root;
        if (Directory.Exists(package))
            Host.Copy(package, root = Path.Combine(work, "package"));
        else
            root = Probe.Unpack(package, Path.Combine(work, "package"));
        sfah = Path.Combine(root, "bin", "sfah" + Host.Exe);
        if (!File.Exists(sfah))
        {
            Say($"в {package} нет bin/sfah{Host.Exe}");
            return false;
        }
        processes = new Processes(work, sfah);

        foreach (var name in new[] { "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64", "DOTNET_HOST_PATH", "SFAH_LIMITS", "SFAH_DAEMON", "SFAH_WORKERS",
            "SFAH_PARALLEL", "SfahDisabled", "MSBuildSDKsPath", "MSBUILDFAILONDRIVEENUMERATINGWILDCARD" })
            Environment.SetEnvironmentVariable(name, null);
        var user = Directory.CreateDirectory(At("user")).FullName;
        var temporary = Directory.CreateDirectory(At("tmp")).FullName;
        File.WriteAllText(At("gitconfig"), "");
        foreach (var (name, value) in new[]
        {
            ("HOME", user), ("DOTNET_CLI_HOME", user), ("NUGET_PACKAGES", At("packages")), ("TMPDIR", temporary),
            ("XDG_CONFIG_HOME", Path.Combine(user, ".config")), ("XDG_DATA_HOME", Path.Combine(user, ".local/share")), ("GIT_CONFIG_GLOBAL", At("gitconfig")),
            ("SFAH_HOME", At("home")), ("SFAH_MEMORY_MB", $"{WorkerBudget}"), ("PATH", dotnet + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH")),
            ("DOTNET_CLI_TELEMETRY_OPTOUT", "1"), ("DOTNET_NOLOGO", "1"), ("DOTNET_SKIP_FIRST_TIME_EXPERIENCE", "1"), ("DOTNET_GENERATE_ASPNET_CERTIFICATE", "false"),
        })
            Environment.SetEnvironmentVariable(name, value);
        if (Windows)
        {
            foreach (var (name, value) in new[]
            {
                ("USERPROFILE", user), ("TEMP", temporary), ("TMP", temporary),
                ("APPDATA", Directory.CreateDirectory(Path.Combine(user, "AppData", "Roaming")).FullName),
                ("LOCALAPPDATA", Directory.CreateDirectory(Path.Combine(user, "AppData", "Local")).FullName),
            })
                Environment.SetEnvironmentVariable(name, value);
        }
        clock.Restart();
        new Thread(Watch) { IsBackground = true }.Start();
        return true;
    }

    private string At(string name) => Path.Combine(work, name);

    /// <summary>Сторож: память и время.</summary>
    private void Watch()
    {
        while (!finished && stopped is null)
        {
            Thread.Sleep(2000);
            var used = processes!.Sum("footprint_mb", processes.Ours());
            if (used > Interlocked.Read(ref peak))
                Interlocked.Exchange(ref peak, used);
            var reason = used > MemoryCap ? $"память проверки дошла до {used} МБ при пределе {MemoryCap}"
                : clock.Elapsed.TotalSeconds > Deadline ? $"вышло время: {Deadline} с" : null;
            if (reason is null || finished)
                continue;
            stopped = reason;
            processes.Kill();
        }
    }

    /// <summary>Короткие папки сокетов живут вне SFAH_HOME. Рядом лежат и временные папки чужих воркеров, их трогать нельзя.</summary>
    private static IEnumerable<string> SocketDirectories() =>
        Windows ? [] : Directory.EnumerateDirectories("/tmp", "sfah-*").Where(d => Path.GetFileName(d)[5..] is { Length: 16 } hash && hash.All(char.IsAsciiHexDigitLower));

    public void Dispose()
    {
        Clean();
        signals.ForEach(signal => signal.Dispose());
    }

    private void Clean()
    {
        lock (cleaning)
        {
            finished = true;
            if (work.Length == 0 || !Directory.Exists(work))
                return;
            if (processes is not null)
            {
                Probe.Run(sfah, ["stop"], work, seconds: 30);
                if (longHome.Length > 0 && Directory.Exists(longHome))
                    Probe.Run(sfah, ["stop"], work, [("SFAH_HOME", longHome)], seconds: 30);
                processes.Stop();
            }
            // После остановки демона такая папка пуста, непустую Delete не тронет.
            foreach (var directory in SocketDirectories().Where(d => !socketsBefore.Contains(d)).ToList())
                Quietly(() => Directory.Delete(directory));
            Quietly(() => Host.Delete(work));
            if (Directory.Exists(work))
                Say($"не удалилась временная папка {work}");
        }
    }

    private static void Quietly(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ---- Запуск. После остановки сторожем проверки молчат: причина одна, и она в итоге. ----

    private Answer Run(string directory, string program, IEnumerable<string> arguments, params (string, string?)[] environment) =>
        stopped is null ? Probe.Run(program, arguments, directory, environment) : new Answer(program, 99, "", 0);

    private Answer Sfah(string directory, string command, params (string, string?)[] environment) => Run(directory, sfah, command.Split(' '), environment);

    private void Expect(string what, int code, string text, Answer answer)
    {
        if (stopped is not null)
            return;
        if (answer.Code == code && answer.Text.Contains(text, StringComparison.Ordinal))
            Ok(what);
        else
            Bad(what, $"код {answer.Code}, ждали {code} и «{text}»\n{answer.Text}");
    }

    private void StopDaemon(params (string, string?)[] environment) => Sfah(work, "stop", environment);

    private List<int> Daemon() =>
        [.. System.Text.RegularExpressions.Regex.Matches(Sfah(work, "status").Text, "pid ([0-9]+)").Select(m => int.Parse(m.Groups[1].Value))];

    private string Worktree(string name) => Probe.Worktree(sample, At(name), Sdk);

    // ---- Проверки правильности ----

    private bool Package()
    {
        Title("Архив");
        var version = Sfah(work, "--version");
        if (version.Code != 0)
        {
            Bad("sfah не запускается", version.Text);
            return false;
        }
        Ok($"запускается: {version.Text.Trim()}");
        if (!Mac)
        {
            Skip("подпись и карантин есть только на macOS");
            return true;
        }
        var signature = Run(work, "codesign", ["--verify", sfah]);
        if (signature.Code == 0)
            Ok($"подпись цела: {Run(work, "codesign", ["-dv", sfah]).Text.Split('\n').FirstOrDefault(l => l.StartsWith("Signature", StringComparison.Ordinal)) ?? "есть"}");
        else
            Bad("подпись", signature.Text);
        if (Run(work, "xattr", ["-p", "com.apple.quarantine", package]).Code == 0)
            Note($"на {package} стоит карантин: распакованное из Finder macOS не запустит, см. docs/macos.md");
        else
            Ok("карантина на архиве нет");
        if (Run(work, "spctl", ["--assess", "--type", "execute", sfah]).Code != 0)
            Note("без нотариального заверения Gatekeeper не пустит файл, скачанный браузером");
        return true;
    }

    private string Names()
    {
        Title("Пути и имена");
        var first = Worktree("first");
        Expect("первая проверка", 0, "no errors", Sfah(first, "check"));
        Expect("вторая папка берёт всё из кэша", 0, "from cache 3", Sfah(Worktree("second"), "check"));

        File.WriteAllText(At("CaseTest"), "");
        if (File.Exists(At("casetest")))
            LetterCase(first);
        else
            Skip("диск различает регистр, проверять нечего");

        // «й» двумя знаками: так имена пишут распаковщики и Finder.
        var composed = Path.Combine(first, "Core", "Ру\u0439.cs");
        var decomposed = Path.Combine(first, "Core", "Ру\u0438\u0306.cs");
        File.WriteAllText(decomposed, "namespace Core; public static class Accent { public static int One => 1; }\n");
        Expect("имя файла с разложенной «й»", 0, "no errors", Sfah(first, "check"));
        File.WriteAllText(decomposed, "namespace Core; public static class Accent { public static int One => \"\"; }\n");
        Expect("правка такого файла замечена", 1, "CS0029", Sfah(first, "check"));
        if (!Mac)
            Skip("он же, названный слитной «й»: имя с диска по такому пути отдаёт только macOS");
        else if (File.Exists(composed))
            Expect("он же, названный слитной «й»", 1, "CS0029", Run(first, sfah, ["check", "Core/Ру\u0439.cs"]));
        else
            Skip("диск различает формы Unicode");
        File.Delete(decomposed);
        Expect("после его удаления чисто", 0, "no errors", Sfah(first, "check"));

        Links(first);

        longHome = At(Path.Combine(new string('x', 40), new string('y', 40)));
        socketsBefore.UnionWith(SocketDirectories());
        Expect($"SFAH_HOME длиннее предела для сокета ({longHome.Length} знаков)", 0, "no errors", Sfah(first, "check", ("SFAH_HOME", longHome)));
        StopDaemon(("SFAH_HOME", longHome));
        return first;
    }

    private void LetterCase(string first)
    {
        var upper = At("FIRST");
        string Core(string name) => Path.Combine(first, "Core", name);
        void Rename(string from, string to)
        {
            // В два шага: не всякая система переименует файл сам в себя.
            File.Move(from, from + ".tmp");
            File.Move(from + ".tmp", to);
        }

        Expect("путь в другом регистре — тот же проект", 0, "from cache", Sfah(upper, "check core/CORE.cs"));
        Rename(Core("Text.cs"), Core("text.cs"));
        Expect("файл переименован только регистром", 0, "no errors", Sfah(first, "check"));
        File.WriteAllText(Core("text.cs"), "namespace Core; class Broken { int X = \"\"; }\n");
        Expect("ошибка в переименованном файле видна под новым именем", 1, Path.Combine("Core", "text.cs") + "(", Sfah(first, "check"));
        if (Mac)
            Expect("она же по пути в другом регистре", 1, "CS0029", Sfah(upper, "check core/TEXT.cs"));
        else
            Skip("путь к файлу в другом регистре: имя с диска по нему отдаёт только macOS");
        Rename(Core("text.cs"), Core("Text.cs"));
        File.Copy(Path.Combine(sample, "Core", "Text.cs"), Core("Text.cs"), overwrite: true);

        var project = Path.Combine(first, "App", "App.csproj");
        var text = File.ReadAllText(project);
        var other = text.Replace("Core/Core.csproj", "core/CORE.csproj").Replace(@"Core\Core.csproj", "core/CORE.csproj");
        if (other == text)
        {
            Skip("ссылка на проект в другом регистре: в примере её нет");
            return;
        }
        File.WriteAllText(project, other);
        Expect("ссылка на проект в другом регистре", 0, "no errors", Sfah(first, "check"));
        File.WriteAllText(project, text);
    }

    private void Links(string first)
    {
        try
        {
            Directory.CreateSymbolicLink(At("link"), first);
            Directory.CreateSymbolicLink(At("home-link"), At("home"));
        }
        catch (Exception error) when (Windows && error is IOException or UnauthorizedAccessException)
        {
        }
        if (!File.Exists(At("link/Sample.slnx")))
        {
            Skip("символьные ссылки: Windows не разрешает их этому пользователю");
            return;
        }
        // На macOS /tmp и /var — ссылки в /private. Здесь ссылка своя, а настоящая проверяется рядом.
        Expect("папка через символьную ссылку", 0, "from cache 3", Sfah(At("link"), "check"));
        var before = Daemon().FirstOrDefault();
        var status = Sfah(work, "status", ("SFAH_HOME", At("home-link")));
        if (stopped is null && before != 0 && status.Text.Contains($"pid {before}", StringComparison.Ordinal))
            Ok("SFAH_HOME через ссылку — тот же демон");
        else if (stopped is null)
            Bad("SFAH_HOME через ссылку поднял бы второй демон", status.Text);
        if (first.StartsWith("/private/", StringComparison.Ordinal))
            Expect("та же папка без /private", 0, "from cache 3", Sfah(first["/private".Length..], "check"));
        else
            Skip("временная папка не в /private");
    }

    private void DotnetSearch(string first, string root)
    {
        Title("Поиск dotnet");
        var bare = Windows ? Environment.SystemDirectory : "/usr/bin:/bin:/usr/sbin:/sbin";
        StopDaemon();
        if (OperatingSystem.IsWindows())
        {
            Skip("DOTNET_ROOT, ссылка и скрипт вместо dotnet: на Windows sfah берёт его только из PATH");
        }
        else
        {
            Expect("своя папка через DOTNET_ROOT, в PATH dotnet нет", 0, "no errors", Sfah(first, "check", ("PATH", bare), ("DOTNET_ROOT", root)));
            StopDaemon();
            var links = Directory.CreateDirectory(At("links")).FullName;
            File.CreateSymbolicLink(Path.Combine(links, "dotnet"), Path.Combine(root, "dotnet"));
            Expect("в PATH ссылка на dotnet", 0, "no errors", Sfah(first, "check", ("PATH", $"{links}:{bare}")));
            StopDaemon();
            var script = Path.Combine(Directory.CreateDirectory(At("bin")).FullName, "dotnet");
            File.WriteAllText(script, $"#!/bin/sh\nexec \"{root}/dotnet\" \"$@\"\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Expect("в PATH скрипт, как у Homebrew", 0, "no errors", Sfah(first, "check", ("PATH", $"{At("bin")}:{bare}")));
            StopDaemon();
        }
        var answer = Sfah(first, "check", ("PATH", bare));
        if (stopped is null)
        {
            if (answer.Code == 0)
                Ok("без PATH найден установленный dotnet");
            else if (answer.Code == 2)
                Ok($"без PATH понятный отказ: {answer.Text.Split('\n')[0]}");
            else
                Bad("без PATH", answer.Text);
        }
        StopDaemon();
    }

    private void Limits(string first)
    {
        Title("Пределы и давление");
        string[] many = [.. Enumerable.Range(1, 8).Select(i => Worktree(Path.Combine("many", $"{i}")))];
        // Предел достаётся и демону, которого поднимет первая из проверок.
        var crowd = Task.WhenAll(many.Select(directory => Task.Run(() => Windows
            ? Sfah(directory, "check")
            : Run(directory, "/bin/sh", ["-c", "ulimit -n 256; exec \"$0\" check", sfah])))).Result;
        Expect(Windows ? "8 проверок сразу" : "8 проверок сразу при пределе в 256 открытых файлов", 0, "no errors", crowd.FirstOrDefault(a => a.Code != 0) ?? crowd[0]);
        StopDaemon();

        if (!Mac)
        {
            Skip("классы QoS есть только на macOS");
        }
        else if (stopped is null)
        {
            Run(first, "taskpolicy", ["-b", sfah, "check", "--no-cache"]);
            var daemon = Daemon();
            var (fast, all) = (processes!.Sum("fast_ms", daemon), processes.Sum("cpu_ms", daemon));
            if (fast > 0)
                Ok($"демон, поднятый фоновой задачей, считает на быстрых ядрах: {fast} из {all} мс");
            else
                Note($"демон, поднятый через taskpolicy -b, на быстрые ядра не попал ({all} мс процессора): см. docs/macos.md");
            StopDaemon();
        }

        Expect("при сильном давлении памяти проверка доходит до конца", 0, "no errors",
            Sfah(first, "check", ("SFAH_LIMITS", "pressure=4,relief-short=1000,idle-tick=500")));
        if (stopped is null)
        {
            Thread.Sleep(4000);
            var status = Sfah(work, "status").Text;
            if (System.Text.RegularExpressions.Regex.IsMatch(status, "roslyn-[^\n]*pid"))
                Bad("свободный воркер при таком давлении не завершён", status);
            else
                Ok("потом свободный воркер отдаёт память");
        }
        StopDaemon();
    }

    // ---- Замеры на открытых проектах ----

    /// <summary>Решение на закреплённом коммите и места правок: метод в листе графа проектов и метод в его корне.</summary>
    private sealed record Subject(string Name, string Url, string Commit, string Solution, string Leaf, string LeafAt, string Root, string RootAt);

    private void Measure(Subject subject)
    {
        if (stopped is not null)
            return;
        Title($"{subject.Name}: {subject.Solution}, коммит {subject.Commit[..8]}");
        var directory = Directory.CreateDirectory(At(subject.Name)).FullName;
        Answer Git(params string[] arguments) => Run(directory, "git", arguments);
        var got = Git("init", "-q", ".");
        foreach (var step in new string[][] { ["config", "core.longpaths", "true"], ["fetch", "-q", "--depth", "1", subject.Url, subject.Commit], ["checkout", "-q", "FETCH_HEAD"] })
            got = got.Code == 0 ? Git(step) : got;
        if (got.Code != 0)
        {
            if (stopped is null)
                Bad($"не скачался {subject.Url}", got.Text);
            return;
        }
        File.WriteAllText(Path.Combine(directory, "global.json"), $$$"""{"sdk":{"version":"{{{Sdk}}}","rollForward":"disable"}}""");
        // Пакеты качаются отдельно, иначе первая строка меряла бы сеть.
        var restore = Run(directory, "dotnet", ["restore", subject.Solution, "-maxCpuCount:4", "-nodeReuse:false"]);
        if (stopped is null)
            Say($"  {restore.Seconds:0.000} с ушло на загрузку пакетов");

        Answer? Row(string name, int code = 0, string? where = null) => Line(name, code, () => Run(where ?? directory, sfah, ["check", subject.Solution]));
        if (Row("первая проверка с пустым кэшем") is not { } first)
            return;
        Say("              " + first.Text.TrimEnd().Split('\n')[^1]);
        Row("без правок");
        var (leaf, root) = (Path.Combine(directory, subject.Leaf), Path.Combine(directory, subject.Root));
        for (var i = 1; i <= 3; i++)
        {
            if (Insert(leaf, subject.LeafAt, $"        _ = {i};"))
                Row($"тело метода в листе, {i}");
        }
        for (var i = 1; i <= 3; i++)
        {
            if (Insert(root, subject.RootAt, $"        _ = {i};"))
                Row($"тело метода в корне, {i}");
        }
        if (Insert(root, "    /// <summary>", "    /// <summary>sfah</summary>\n    public static int SfahAdded1 => 1;"))
            Row("новый публичный член в корне");
        if (stopped is not null)
            return;
        var saved = File.ReadAllBytes(root);
        if (Insert(root, subject.RootAt, "int sfahWrong = \"\";"))
            Row("ошибка в корне", code: 1);
        File.WriteAllBytes(root, saved);
        Row("ошибка исправлена");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(leaf)!, "SfahAdded.cs"), "internal static class SfahAdded { }\n");
        Row("новый файл в листе");
        var second = directory + "-second";
        Git("add", "-A");
        Git("-c", "user.name=sfah", "-c", "user.email=sfah@localhost", "commit", "-q", "--no-verify", "-m", "sfah");
        var worktree = Git("worktree", "add", "-q", second);
        if (worktree.Code == 0)
            Row("второй worktree, те же исходники", where: second);
        else if (stopped is null)
            Bad("второй worktree не создан", worktree.Text);
        if (stopped is not null)
            return;
        // Цена обхода: столько, не больше, сберёг бы FSEvents.
        var watch = Stopwatch.StartNew();
        var files = Walk(new DirectoryInfo(directory));
        Say($"  {watch.Elapsed.TotalSeconds:0.000} с занимает обход дерева со временем каждого файла ({files} файлов)");
    }

    private static int Walk(DirectoryInfo directory)
    {
        var files = 0;
        foreach (var entry in directory.EnumerateFileSystemInfos().Where(entry => entry.Name != ".git"))
        {
            if (entry is DirectoryInfo { LinkTarget: null } inner)
                files += Walk(inner);
            else if (entry.LastWriteTimeUtc > DateTime.MinValue)
                files++;
        }
        return files;
    }

    /// <summary>Ставит строку перед первой, где есть якорь. Остальные байты файла не меняются.</summary>
    private bool Insert(string file, string anchor, string line)
    {
        var text = File.ReadAllText(file, Encoding.Latin1);
        var at = text.IndexOf(anchor, StringComparison.Ordinal);
        if (at < 0)
        {
            Bad($"правка: в {file} нет «{anchor}»");
            return false;
        }
        File.WriteAllText(file, text.Insert(text.LastIndexOf('\n', at) + 1, line + "\n"), Encoding.Latin1);
        return true;
    }

    /// <summary>Строка таблицы. Процессорное время считается по демону, воркеру и их завершённым детям.</summary>
    private Answer? Line(string name, int code, Func<Answer> action)
    {
        long Cpu(List<int> ids) => processes!.Sum("cpu_ms", ids) + processes.Sum("children_ms", ids);
        var before = Daemon();
        var (cpu, fast) = (Cpu(before), processes!.Sum("fast_ms", before));
        var answer = action();
        if (stopped is not null)
            return null;
        if (answer.Code != code)
        {
            Bad($"{name}: код {answer.Code}, ждали {code}", answer.Text);
            return null;
        }
        var after = Daemon();
        cpu = Cpu(after) - cpu;
        var share = Mac && cpu > 0 ? $"быстрых {100 * (processes.Sum("fast_ms", after) - fast) / cpu}%" : "";
        Say($"  {answer.Seconds,7:0.00} с  {(answer.Seconds > 0 ? cpu / 1000.0 / answer.Seconds : 0),5:0.0} ядра  {processes.Sum("footprint_mb", after),5} МБ  {name}  {share}".TrimEnd());
        return answer;
    }

    private void Idle()
    {
        if (stopped is not null)
            return;
        Title("Простой");
        var daemon = Daemon();
        var before = processes!.Sum("footprint_mb", daemon);
        Pause(45);
        var after = processes.Sum("footprint_mb", daemon);
        var (wakeups, cpu) = (processes.Sum("wakeups", daemon), processes.Sum("cpu_ms", daemon));
        Pause(20);
        if (stopped is not null)
            return;
        Say($"  {before} МБ сразу после работы, {after} МБ через 45 с");
        var load = (processes.Sum("cpu_ms", daemon) - cpu) / 200.0;
        Say(Windows ? $"  {load:0.00}% одного ядра" : $"  {(processes.Sum("wakeups", daemon) - wakeups) / 20.0:0.0} пробуждения в секунду, {load:0.00}% одного ядра");
    }

    private void Pause(int seconds)
    {
        for (var i = 0; i < seconds && stopped is null; i++)
            Thread.Sleep(1000);
    }
}
