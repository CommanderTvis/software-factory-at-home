#!/usr/bin/env dotnet
// Проверяет раздельную сборку на настоящем Mac и пишет отчёт, который можно прислать: artifacts/ilc/mac-check.md.
//   mise run ilc:mac-check                  всё: компилятор, консольная программа, веб-программа, правки против чистых сборок, .app с подписью
//   mise run ilc:mac-check -- --keep        не удалять временную папку: повторный запуск пропустит долгую часть
//   mise run ilc:mac-check -- --rehearse    то же на Linux, без Apple: по нему записаны ожидаемые память и время, --save сохраняет их
// Ничего не устанавливает. Пакеты, кеш и программы лежат в artifacts/ilc/mac-check, собранный компилятор — в artifacts/ilc.
#:property ConcurrentGarbageCollection=false
#:property TieredPGO=false
#:include lib/Ilc.cs
#:include warm/Edits.cs
#:include objects/Separate.cs
#:include objects/DailyEdits.cs
#:include mac/Cross.cs
#:include mac/Image.cs
#:include mac/Watch.cs
#:include ../scripts/lib/Options.cs

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

return Host.Script(() =>
{
    const long Limit = 4L << 30, Spare = 2L << 30, Disk = 8L << 30;
    // Новые шаги после этого срока не начинаются.
    var deadline = TimeSpan.FromMinutes(12);
    var options = new Options(args, "mise run ilc:mac-check -- [--keep] [--rehearse [--save]]", [], ["--keep", "--rehearse", "--save"]);
    var rehearse = options.Has("--rehearse");
    var expected = Host.At("ilc/results/mac-rehearsal.tsv");
    if (!rehearse)
        Refuse();
    if (File.Exists(expected))
    {
        var rows = File.ReadAllLines(expected).Skip(1).Select(line => line.Split('\t')).ToArray();
        var cpu = (string?)Provenance.Load(expected)["sessions"]![0]!["machine"]!["cores"]?.ToString();
        Console.WriteLine($"Память: до {rows.Max(row => Read(row[2])) / 1024:0.0} ГБ, время: около {rows.Sum(row => Read(row[1])) / 60:0} мин (так вышло при репетиции на Linux, {cpu} ядра). Предел памяти {Limit >> 30} ГБ: за ним проверка останавливает свои процессы.");
    }
    Console.WriteLine($"Место на диске: до {Disk >> 30} ГБ в artifacts/ilc, после проверки временная папка удаляется. Из сети: исходники компилятора с github.com и пакеты с api.nuget.org, если их ещё нет.");
    var free = Watch.Free();
    if (free < Limit + Spare)
        throw new Refusal($"свободно {free / 1e9:0.0} ГБ памяти, нужно {(Limit + Spare) / 1e9:0.0}: закройте лишнее и повторите");
    if (new DriveInfo(Host.Root).AvailableFreeSpace < Disk)
        throw new Refusal($"на диске меньше {Disk >> 30} ГБ");

    var folder = Host.At("artifacts/ilc/mac-check");
    Directory.CreateDirectory(folder);
    File.Delete(Host.At("artifacts/ilc/mac-check-errors.log"));
    // Не больше четырёх процессов компилятора сразу: память зависит от их числа, а машина занята и другим.
    // Сверка держит в памяти программу и её адреса. Предел не даёт сборщику мусора откладывать уборку.
    AppContext.SetData("GCHeapHardLimit", 2UL << 30);
    GC.RefreshMemoryLimit();
    Environment.SetEnvironmentVariable("DOTNET_PROCESSOR_COUNT", Math.Min(4, Environment.ProcessorCount).ToString(CultureInfo.InvariantCulture));
    Packages(folder);
    var cache = Path.Combine(folder, "cache");
    var report = new StringBuilder("# Separate object files on this Mac\n\n");
    report.Append(Machine());
    var clock = Stopwatch.StartNew();
    var steps = new List<(string Name, double Seconds, double Megabytes)>();
    var failed = new List<string>();
    using (var watch = new Watch(Limit))
    {
        // Ошибка одного шага не отменяет остальные: отчёт нужен целиком.
        void Step(string name, Func<string> body)
        {
            if (watch.Stopped || clock.Elapsed > deadline)
            {
                failed.Add(name);
                report.Append(CultureInfo.InvariantCulture, $"## {name}\n\nSkipped: {(watch.Stopped ? "over the memory limit" : "out of time")}.\n\n");
                return;
            }
            Console.WriteLine($"[{clock.Elapsed:mm\\:ss}] {name}");
            watch.TakePeak();
            var time = Stopwatch.StartNew();
            string text;
            try
            {
                text = body();
            }
            catch (Exception error)
            {
                failed.Add(name);
                File.AppendAllText(Host.At("artifacts/ilc/mac-check-errors.log"), $"{name}\n{error}\n\n");
                text = $"FAILED: {(watch.Stopped ? "over the memory limit\n" : "")}\n```\n{Short(error is Refusal ? error.Message : error.ToString())}\n```\n";
            }
            steps.Add((name, time.Elapsed.TotalSeconds, watch.TakePeak() / 1048576.0));
            report.Append(CultureInfo.InvariantCulture, $"## {name}\n\n{text}\n{steps[^1].Seconds:0} s, peak memory {steps[^1].Megabytes / 1024:0.0} GB.\n\n");
        }

        Step("Compiler", () =>
        {
            // На репетиции готовый компилятор уже есть, а измерить надо сборку.
            if (rehearse)
            {
                Ilc.Compile("artifacts/ilc/mac-check/compiler", "ilc-mac-check");
                MacTarget.Use();
            }
            else
            {
                Ilc.Build();
                Separate.Props = Host.At("ilc/mac/Separate.props");
            }
            return "Built from the patched sources.\n";
        });
        Step("Console program", () => Program(Subject.Find("hello"), cache, 5, failed));
        Step("Application bundle", () => Bundle(folder, cache, rehearse));
        Step("API program", () => Program(Subject.Find("api"), cache, 3, failed));
    }
    report.Append(failed.Count == 0 ? "Result: everything matched.\n" : $"Result: FAILED: {string.Join("; ", failed.Distinct())}.\n");
    var output = Host.At("artifacts/ilc/mac-check.md");
    // Имя пользователя есть только в путях.
    var text = report.ToString().Replace(folder, "TEMP").Replace(Host.Root, "REPO").Replace(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "HOME");
    File.WriteAllText(output, text);
    Console.WriteLine($"\n{text}\nОтчёт: {output}");
    if (options.Has("--save"))
    {
        File.WriteAllLines(expected, steps.Select(step => string.Create(CultureInfo.InvariantCulture, $"{step.Name}\t{step.Seconds:0}\t{step.Megabytes:0}")).Prepend("step\tseconds\tpeak_mb"));
        Provenance.Write([expected], "mise run ilc:mac-check -- --rehearse --save", [], [("sdk", Ilc.Sdk), ("ilc", Ilc.Version)], [.. Separate.Code, "ilc/mac", "ilc/mac-check.cs"]);
    }
    if (!options.Has("--keep"))
    {
        Host.Delete(folder);
        foreach (var work in new[] { "hello-mac", "hello-mac-release", "api-mac", "api-mac-release" })
            Host.Delete(Host.At($"artifacts/ilc/work/{work}"));
    }
    if (failed.Count > 0)
        throw new Refusal("проверка не прошла, пришлите отчёт и artifacts/ilc/mac-check-errors.log");
});

// Из вывода MSBuild нужны ошибки, а не таблица времени в конце.
static string Short(string message)
{
    var lines = message.Split('\n');
    var errors = lines.Where(line => line.Contains("error", StringComparison.OrdinalIgnoreCase)).Distinct().Take(20).ToArray();
    return string.Join('\n', lines.Take(1).Concat(errors.Length > 0 ? errors : lines.Skip(1).TakeLast(40)));
}

static double Read(string value) => double.Parse(value, CultureInfo.InvariantCulture);

static void Refuse()
{
    if (!OperatingSystem.IsMacOS() || RuntimeInformation.OSArchitecture != Architecture.Arm64)
        throw new Refusal("проверка для Mac на Apple silicon; на Linux есть --rehearse и mise run ilc:mac-cross");
    // xcode-select только отвечает, а clang без инструментов открыл бы окно установки.
    if (Probe.Run("xcode-select", ["-p"]).Code != 0)
        throw new Refusal("нет инструментов командной строки Xcode, без них не компонует и обычный NativeAOT. Проверка их не ставит");
}

// Пакеты кладутся во временную папку. Те, что уже есть у пользователя, копируются: на APFS это не занимает ни места, ни времени.
static void Packages(string folder)
{
    var ours = Path.Combine(folder, "packages");
    var known = Ilc.Packages;
    if (!Directory.Exists(ours))
        foreach (var name in new[] { "microsoft.dotnet.ilcompiler", "runtime.osx-arm64.microsoft.dotnet.ilcompiler", "microsoft.netcore.app.runtime.nativeaot.osx-arm64", "microsoft.aspnetcore.app.runtime.osx-arm64" })
            if (File.Exists(Path.Combine(known, name, Ilc.Version, ".nupkg.metadata")))
                Host.Copy(Path.Combine(known, name, Ilc.Version), Path.Combine(ours, name, Ilc.Version));
    Environment.SetEnvironmentVariable("NUGET_PACKAGES", ours);
}

static string Machine()
{
    string Ask(string program, params string[] arguments) => Probe.Run(program, arguments) is { Code: 0 } answer ? answer.Text.Trim().Split('\n')[0] : "unknown";
    var lines = OperatingSystem.IsMacOS()
        ? [$"{Ask("sysctl", "-n", "machdep.cpu.brand_string")}, {long.Parse(Ask("sysctl", "-n", "hw.memsize"), CultureInfo.InvariantCulture) >> 30} GB, macOS {Ask("sw_vers", "-productVersion")}", Ask("xcrun", "clang", "--version"), Ask("xcrun", "ld", "-v")]
        : new[] { "Rehearsal on Linux" };
    return string.Concat(lines.Select(line => $"- {line}\n")) + $"- .NET SDK {Ask("dotnet", "--version")}, {Host.Output("git", "rev-parse", "--short", "HEAD").Trim()}\n\n";
}

// Выпускная программа и раздельная ведут себя одинаково, а после каждой правки раздельная та же, что с нуля.
static string Program(Subject subject, string cache, int edits, List<string> failed)
{
    var text = new StringBuilder();
    var map = Host.At("artifacts/ilc/mac-check/map");
    string project = Separate.Copy(subject, $"{subject.Name}-mac"), release = Separate.Copy(subject, $"{subject.Name}-mac-release");
    var expected = Separate.Behaviour(Separate.Release(release, subject, MacTarget.Release), subject);
    var first = Separate.Publish(project, subject, cache, environment: [("ILC_OBJECTS_MAP", map)]);
    text.Append(CultureInfo.InvariantCulture, $"First build with an empty cache: ILC {first.Ilc:0.0} s, link {first.Link:0.0} s. Size {new FileInfo(first.Program).Length >> 20} MB.\n\n");
    var (wrong, summary) = Image.Check(first.Program, Path.Combine(Ilc.Native(project), subject.Assembly + ".o"), map);
    text.Append(CultureInfo.InvariantCulture, $"Compared with the object files: {summary}, {wrong.Count} wrong.\n\n");
    // Следующему шагу нужна своя память, а эта больше не нужна никому.
    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    foreach (var error in wrong)
        text.Append(CultureInfo.InvariantCulture, $"    {error}\n");
    var signature = Verify(first.Program);
    text.Append(CultureInfo.InvariantCulture, $"codesign --verify --strict: {signature}.\n\n");
    text.Append("| Edit | Same as clean | Runs like release | ILC and link, ms | Driver, ms | Base again, ms |\n|---|---|---|--:|--:|--:|\n");
    var bad = wrong.Count > 0 || signature != "valid" && OperatingSystem.IsMacOS();
    Dictionary<string, string> originals = [], releaseOriginals = [];
    var fallback = first.Fallback;
    foreach (var edit in Daily.Edits(subject).Take(edits))
    {
        edit.Apply(project, originals);
        var built = Separate.Publish(project, subject, cache);
        var behaviour = Separate.Behaviour(built.Program, subject);
        // Чистая сборка: и свой код, и основа заново. Объектные файлы пакетов остаются, их сверяет ilc:mac-cross.
        Separate.ForgetOwn(cache);
        Host.Delete(Path.Combine(cache, "bases"));
        var clean = Separate.Publish(project, subject, cache, again: true);
        // Правки кода меняют поведение, и каждую сравнивать с выпускной долго: хватает исходной программы и первой правки.
        if (edit == Daily.Edits(subject)[1])
        {
            edit.Apply(release, releaseOriginals);
            expected = Separate.Behaviour(Separate.Release(release, subject, MacTarget.Release), subject);
        }
        bool compared = edit == Daily.Edits(subject)[0] || edit == Daily.Edits(subject)[1], same = built.Hash == clean.Hash, behaves = !compared || behaviour == expected;
        bad |= !same || !behaves;
        fallback += built.Fallback + clean.Fallback;
        text.Append(CultureInfo.InvariantCulture, $"| {edit.Name} | {(same ? "yes" : "NO")} | {(!compared ? "" : behaves ? "yes" : "NO")} | {built.Seconds * 1000:0} | {MacTarget.LinkTime(built)} | {clean.Link * 1000:0} |\n");
        if (!behaves)
            text.Append(CultureInfo.InvariantCulture, $"\n```\nrelease:\n{expected}\nseparate:\n{behaviour}\n```\n\n");
    }
    if (fallback.Length > 0)
        text.Append(CultureInfo.InvariantCulture, $"\nBUILT AS A WHOLE: {fallback}\n");
    if (bad || fallback.Length > 0)
        failed.Add(subject.Title);
    return text.ToString();
}

static string Verify(string path)
{
    if (!OperatingSystem.IsMacOS())
        return "not on Linux";
    var answer = Probe.Run("codesign", ["--verify", "--strict", path]);
    return answer.Code == 0 ? "valid" : answer.Text.Trim();
}

// Что нужно подписи .app после правки: новая программа внутри старого пакета и подпись заново.
static string Bundle(string folder, string cache, bool rehearse)
{
    if (rehearse)
        return "Not on Linux.\n";
    var subject = Subject.Find("hello");
    var project = Host.At("artifacts/ilc/work/hello-mac");
    var app = Path.Combine(folder, "Hello.app");
    Host.Delete(app);
    var inside = Path.Combine(app, "Contents/MacOS/hello");
    Directory.CreateDirectory(Path.GetDirectoryName(inside)!);
    Directory.CreateDirectory(Path.Combine(app, "Contents/Resources"));
    File.WriteAllText(Path.Combine(app, "Contents/Resources/data.txt"), "resource\n");
    File.WriteAllText(Path.Combine(app, "Contents/Info.plist"), """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0"><dict>
        <key>CFBundleIdentifier</key><string>sfah.ilc.hello</string>
        <key>CFBundleExecutable</key><string>hello</string>
        <key>CFBundlePackageType</key><string>APPL</string>
        </dict></plist>

        """);
    File.Copy(Separate.Program(project, subject), inside);
    var text = new StringBuilder();
    void Say(string what, string result) => text.Append(CultureInfo.InvariantCulture, $"- {what}: {result}\n");
    string Seal()
    {
        var answer = Probe.Run("codesign", ["--force", "--sign", "-", app]);
        answer.Require();
        return $"{answer.Seconds * 1000:0} ms";
    }
    string Start() => Probe.Run(inside, [], seconds: 30) is var answer && answer.Code == 0 ? "exit 0" : $"exit {answer.Code} {answer.Text.Trim()}";
    Say("Sealing the bundle with codesign", Seal());
    Say("Bundle", Verify(app));
    var sealedStart = Start();
    Say("Program", sealedStart);
    // Консольный шаг оставил в Program.cs свою последнюю правку.
    File.Copy(Host.At($"ilc/subjects/{subject.Name}/{subject.Edited}"), Path.Combine(project, subject.Edited), overwrite: true);
    Dictionary<string, string> originals = [];
    var edit = Daily.Edits(subject)[1];
    edit.Apply(project, originals);
    var built = Separate.Publish(project, subject, cache);
    // Работающий файл не меняют, а подменяют.
    File.Copy(built.Program, inside + ".new");
    File.Move(inside + ".new", inside, overwrite: true);
    Say("Bundle with the new program and the old seal", Verify(app));
    Say("Program in it", Start());
    Say("Sealing again", Seal());
    var again = Verify(app);
    Say("Bundle", again);
    var start = Start();
    Say("Program", start);
    if (again != "valid" || start != "exit 0" || sealedStart != "exit 0")
        throw new Refusal($"подпись пакета или запуск программы из него:\n{text}");
    return text.ToString();
}
