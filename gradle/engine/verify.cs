#!/usr/bin/env dotnet
// Сверка движка со стоком. Движок строит правку за правкой в нескольких worktree, которые берут работу друг у друга, а сток той же версии
// каждый раз собирает то же состояние с нуля, без кэша. Сверяются код выхода, итоги задач, файлы, результаты тестов и сообщения.
// Нужен Linux x64 с пространствами имён пользователя: копия стока подставляется под тот же путь в своём пространстве имён, поэтому абсолютные пути в файлах равны.
// Root не нужен: монтирует root своего пространства пользователя, а сам сток идёт во вложенном пространстве под тем же пользователем, что и движок.
//
//   mise run gradle:verify                                   все проекты
//   mise run gradle:verify -- --subject sample --steps 20    один, без паспорта
//   mise run gradle:verify -- --bugs                         ошибки из bugs.json: каждую сверка обязана найти
//
// На каждый проект пишется results/verify.<проект>.tsv, об ошибках — results/bugs.tsv.
#:include lib/Runner.cs
#:include ../../scripts/lib/Options.cs
#:include kotlin/lib/Edits.cs

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options([.. args.Where(a => a is not ("--bugs" or "--kotlin"))], "mise run gradle:verify -- [--list файл] [--subject имя]... [--steps 10] [--seed 1] [--limit 20] [--out папка] [--bugs] [--bug имя]...", ["--list", "--subject", "--steps", "--seed", "--limit", "--out", "--bug"]);
    int Number(string name, int other) => options[name] is { } text ? int.Parse(text, CultureInfo.InvariantCulture) : other;
    var (steps, seed) = (Number("--steps", 10), Number("--seed", 1));
    Series.Limit = Number("--limit", Series.Limit);
    var list = options["--list"] ?? "gradle/engine/verify.json";
    var trial = options["--out"] is not null || options["--subject"] is not null && options["--steps"] is not null;
    var target = Directory.CreateDirectory(options["--out"] ?? (trial ? Path.Combine(Pins.Work, "try") : Host.At("gradle/engine/results"))).FullName;
    string[] code = ["gradle/engine/verify.cs", list, "gradle/engine/bugs.json", "gradle/engine/sample", "gradle/engine/lib", "gradle/engine/pins.json", "gradle/engine/patches", "gradle/engine/java",
        "gradle/engine/plugins", "gradle/engine/workers", "gradle/engine/compat", "gradle/engine/init", "gradle/engine/build.cs", "src", "gradle/engine/gradle"];
    if (args.Contains("--kotlin"))
    {
        Runner.PrepareHome();
        KotlinCheck.Run(options.All("--subject") ?? [], options.All("--bug") ?? [], args.Contains("--bugs") || options["--bug"] is not null, steps, seed, trial ? target : null, code);
        return;
    }
    if (!trial && Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
        throw new Refusal($"сверку на незакоммиченном коде не повторить:\n{changed}");
    Runner.PrepareHome();
    if (args.Contains("--bugs") || options["--bug"] is not null)
    {
        Bugs.Find(options.All("--bug") ?? [], Path.Combine(target, "bugs.tsv"));
        if (!trial)
            Provenance.Write([Path.Combine(target, "bugs.tsv")], "mise run gradle:verify -- --bugs", [("traps", "gradle/engine/sample")], [("gradle", Pins.GradleVersion)], code);
        return;
    }
    var wrong = 0;
    foreach (var subject in Subject.All(list).Where(s => options.All("--subject") is not { Length: > 0 } names || names.Contains(s.Name)))
    {
        Pins.Use(subject.Gradle);
        // gradle:build собирает только основную версию.
        if (Pins.GradleVersion != Pins.Primary)
            Host.Run("dotnet", ["run", "--file", Host.At("gradle/engine/build.cs"), "--", "--version", Pins.GradleVersion]);
        var file = Path.Combine(target, $"verify.{subject.Folder}.tsv");
        using var series = new Series(subject, Pins.Engine);
        List<Step> rows = [];
        File.WriteAllText(file, Step.Header + "\n");
        void Add(Step row)
        {
            rows.Add(row);
            File.AppendAllText(file, row + "\n");
            Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {row}");
        }
        foreach (var row in subject.Name == "traps" ? series.Traps() : [])
            Add(row);
        foreach (var row in series.Random(steps, seed))
            Add(row);
        wrong += rows.Count(r => r.Difference != "");
        if (series.OnJvm() is { Length: > 0 } fallbacks)
        {
            Console.WriteLine($"{subject.Name}: на JVM вместо образа: {string.Join(", ", fallbacks.CountBy(f => f).Select(f => $"{f.Key} ×{f.Value}"))}");
            // Образ умеет только свою Java. С ней откат означает, что сверен не образ.
            if ((subject.Jdk ?? Pins.DefaultJdk) == "25")
                wrong++;
        }
        if (series.Programs() is { Length: > 0 } programs)
            Console.WriteLine($"{subject.Name}: программы сборки на JVM: {string.Join(", ", programs.CountBy(p => p).Select(p => $"{p.Key} ×{p.Value}"))}");
        if (!trial)
            Provenance.Write([file], $"{Pins.Command}mise run gradle:verify -- {(options["--list"] is { } custom ? $"--list {custom} " : "")}--subject {subject.Name} --steps {steps} --seed {seed}", [(subject.Name, subject.Source)], [("gradle", Pins.GradleVersion), ("tasks", string.Join(' ', subject.Tasks)), ("steps", $"{steps}"), ("seed", $"{seed}")], code);
    }
    if (wrong > 0)
        throw new Refusal($"расхождений: {wrong}");
    Console.WriteLine("расхождений нет");
});

/// <summary>Один шаг: что сделали, чем кончилось у обоих и первое расхождение.</summary>
internal sealed record Step(string Subject, int Number, string Worktree, string Action, int Exit, int Executed, int Cached, int Current, string Configuration, int Files, int Unstable, int Lost, int Incremental, double Engine, double Stock, string Difference)
{
    public const string Header = "subject\tstep\tworktree\taction\texit\texecuted\tfrom_cache\tup_to_date\tconfiguration\tfiles\tunstable\tlost_by_cache\tincremental\tengine_s\tstock_s\tdifference";

    public override string ToString() => string.Join('\t', new object[] { Subject, Number, Worktree, Action, Exit, Executed, Cached, Current, Configuration, Files, Unstable, Lost, Incremental, Engine, Stock, Difference }
        .Select(c => c is double number ? number.ToString("0.00", CultureInfo.InvariantCulture) : $"{c}".Replace('\t', ' ').Replace('\n', ' ')));
}

internal sealed class Subject
{
    public required string Name { get; init; }
    public string? Url { get; init; }
    public string? Commit { get; init; }
    /// <summary>Папка этого репозитория вместо адреса.</summary>
    public string? Sample { get; init; }
    public required string[] Tasks { get; init; }
    /// <summary>Файл в модуле, который собирают задачи: правятся исходники рядом с ним.</summary>
    public required string Edit { get; init; }
    public string? Jdk { get; init; }
    /// <summary>Версия Gradle, которую закрепил проект; без неё сверяется основная.</summary>
    public string? Gradle { get; init; }
    public bool ConfigurationCache { get; init; } = true;

    /// <summary>Имя для файлов и папок: с версией, если она не та, что у проекта обычно.</summary>
    public string Folder => Pins.GradleVersion == (Gradle ?? Pins.Primary) ? Name : $"{Name}-{Pins.GradleVersion}";

    public string JavaHome => Pins.Jdk(Jdk ?? Pins.DefaultJdk);

    public string Source => Sample ?? $"{Url}@{Commit}";

    public static Subject[] All(string file = "gradle/engine/verify.json")
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return [.. JsonNode.Parse(File.ReadAllText(Host.At(file)))!.AsObject().Select(p =>
        {
            var node = p.Value!.DeepClone().AsObject();
            node["name"] = p.Key;
            return node.Deserialize<Subject>(options)!;
        })];
    }
}

/// <summary>Что вышло из одной команды.</summary>
internal sealed record Result(int Exit, double Seconds, Dictionary<string, string> Outcomes, Dictionary<string, string[]> Messages, string[] Failures, bool Reused, string Text);

/// <summary>worktree проекта, копия стока под теми же путями и сверка.</summary>
internal sealed partial class Series : IDisposable
{
    private readonly Subject subject;
    private readonly string engine;
    private readonly string folder;
    private readonly string copy;
    private readonly string home;
    private readonly string stockHome;
    private readonly string userHome;
    private readonly Process space;
    /// <summary>Значение TRAP у worktree, если не 1.</summary>
    private readonly Dictionary<string, string> variable = [];
    /// <summary>Файлы, которых нет и у стока, когда он берёт выходы из своего кэша.</summary>
    private readonly HashSet<string> forgotten = [];
    private int step;
    /// <summary>Если сверку прервали, её демоны уходят вместе с ней.</summary>
    private readonly PosixSignalRegistration[] signals;

    /// <summary>Главный worktree и два обычных с именами разной длины.</summary>
    private static readonly string[] Places = ["main", "feature", "fix-2"];

    public Series(Subject subject, string engine)
    {
        (this.subject, this.engine) = (subject, engine);
        var all = Directory.CreateDirectory(Path.Combine(Pins.Work, "verify")).FullName;
        // Сверки разных версий Gradle могут идти рядом.
        var name = subject.Folder;
        folder = Path.Combine(all, name);
        copy = Path.Combine(all, name + ".stock");
        home = Path.Combine(all, name + ".engine-home");
        stockHome = Path.Combine(all, name + ".stock-home");
        userHome = Path.Combine(all, name + ".user-home");
        // Прошлую сверку могли убить так, что она ничего не успела: её демоны держат память и помнят прежние папки.
        End();
        Host.Delete(folder);
        Host.Delete(copy);
        Host.Delete(home);
        Directory.CreateDirectory(folder);
        Clone();
        foreach (var place in Places)
            Directory.CreateDirectory(Path.Combine(copy, place));
        // Кэш сборки каждый раз пуст: иначе прежняя серия с теми же правками ответила бы вместо движка.
        foreach (var user in new[] { userHome, stockHome })
        {
            Host.Delete(Path.Combine(user, "caches", "build-cache-1"));
            Directory.CreateDirectory(user);
            File.Delete(Path.Combine(user, "sfah-checks.txt"));
            File.Copy(Path.Combine(Runner.UserHome, "gradle.properties"), Path.Combine(user, "gradle.properties"), true);
        }
        // Своё /tmp и свои папки демона Kotlin: иначе сборки двух миров встретились бы в одном процессе.
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] hidden = [.. new[] { "/tmp", Path.Combine(profile, ".kotlin"), Path.Combine(profile, ".local", "share", "kotlin") }.Select(d => Directory.CreateDirectory(d).FullName)];
        var mounts = string.Join(" && ", [.. Places.Select(p => $"mount --bind '{Path.Combine(copy, p)}' '{Path.Combine(folder, p)}'"), .. hidden.Select(d => $"mount -t tmpfs none '{d}'")]);
        // Ждёт конца ввода, а не вечно: с гибелью сверки ввод закрывается, и держатель папок уходит сам.
        var start = new ProcessStartInfo("unshare", ["--map-root-user", "-m", "--propagation", "private", "sh", "-c", mounts + " && echo ready && exec cat"]) { RedirectStandardOutput = true, RedirectStandardInput = true };
        space = Process.Start(start)!;
        if (space.StandardOutput.ReadLine() != "ready")
            throw new Refusal("нет своего пространства имён для копии стока");
        signals = [.. new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP }.Select(signal => PosixSignalRegistration.Create(signal, _ =>
        {
            // Прерванная сборка успевает завести ещё один демон, пока кончаются прежние.
            for (var i = 0; i < 3; i++, Thread.Sleep(300))
                End();
            space.Kill();
            Environment.Exit(130);
        }))];
    }

    private string At(string place) => Path.Combine(folder, place);

    // Сток видит того же пользователя, что и движок: иначе у него были бы другие user.name и user.home.
    private static string Uid => Host.Output("id", "-u").Trim();

    private static string Gid => Host.Output("id", "-g").Trim();

    private void Clone()
    {
        var main = At("main");
        if (subject.Sample is { } sample)
        {
            // Только то, что лежит в репозитории: рядом могли собирать.
            foreach (var file in Host.Output("git", "-C", Host.Root, "ls-files", "-z", "-co", "--exclude-standard", "--", sample).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var into = Path.Combine(main, Path.GetRelativePath(sample, file));
                Directory.CreateDirectory(Path.GetDirectoryName(into)!);
                File.Copy(Host.At(file), into);
            }
            Host.Run("git", ["init", "-q", "-b", "main", main]);
            Host.Run("git", ["-C", main, "add", "-A"]);
            Host.Run("git", ["-C", main, "-c", "user.name=sfah", "-c", "user.email=sfah@localhost", "commit", "-q", "-m", "base"]);
        }
        else
        {
            var clone = Path.Combine(Pins.Work, "clones", subject.Name);
            if (!Directory.Exists(clone))
            {
                Host.Delete(clone + ".new");
                Host.Run("git", ["init", "-q", clone + ".new"]);
                Host.Run("git", ["-C", clone + ".new", "remote", "add", "origin", subject.Url!]);
                Host.Run("git", ["-C", clone + ".new", "fetch", "-q", "--depth", "1", "origin", subject.Commit!]);
                Host.Run("git", ["-C", clone + ".new", "-c", "advice.detachedHead=false", "checkout", "-q", subject.Commit!]);
                Directory.Move(clone + ".new", clone);
            }
            Download(clone);
            Host.Run("cp", ["-a", clone, main]);
        }
        foreach (var place in Places.Skip(1))
            Host.Run("git", ["-C", main, "worktree", "add", "-q", "--detach", At(place), "HEAD"]);
    }

    /// <summary>Скачанное один раз лежит в общем кэше, который оба мира только читают: на каждую серию заново качать нельзя, центральный репозиторий отвечает 429.</summary>
    private void Download(string clone)
    {
        var ready = clone + ".ready";
        if (File.Exists(ready))
            return;
        var once = clone + ".once";
        Host.Delete(once);
        Host.Run("cp", ["-a", clone, once]);
        Host.Run(Path.Combine(Pins.Gradle, "bin", "gradle"), ["--no-daemon", .. Arguments(subject.Tasks, true)], [("GRADLE_USER_HOME", Runner.UserHome), ("JAVA_HOME", subject.JavaHome)], once);
        Host.Delete(once);
        File.WriteAllText(ready, "");
    }

    [GeneratedRegex(@"\n\s*(\d+|only.*) warnings?(?=\n|$)")]
    private static partial Regex WarningCount { get; }

    private static readonly HashSet<string> Seen = [];

    private string[] Arguments(string[] tasks, bool stock) =>
        // Проекты бывают настроены отправлять отчёт о каждой сборке на gradle.com: сверка наружу ничего не посылает.
        ["--console=plain", "--parallel", "--no-scan", .. stock ? ["--no-build-cache", "-Dorg.gradle.vfs.watch=false"] : (string[])["--build-cache"], .. subject.ConfigurationCache ? ["--configuration-cache"] : (string[])[],
            "-I", Host.At("gradle/engine/gradle/repositories.init.gradle"), "-I", Host.At("gradle/engine/gradle/checks.init.gradle"), .. tasks];

    /// <summary>
    /// Проверки, итог которых движок положил на свою полку для соседей. Чистая сборка стока такого не покажет: пока необъявленный вход у всех
    /// один, невыполненный тест неотличим от выполненного.
    /// </summary>
    private IEnumerable<string> SharedChecks()
    {
        var list = Path.Combine(userHome, "sfah-checks.txt");
        if (!Directory.Exists(home) || !File.Exists(list))
            yield break;
        var checks = File.ReadLines(list).ToHashSet();
        foreach (var index in Directory.EnumerateFiles(home, "index", SearchOption.AllDirectories).Where(f => f.Contains("/outputs/", StringComparison.Ordinal)))
        {
            string task;
            try
            {
                // Начало описания (Pack.write): число строк, затем сборка, время и задача.
                using var reader = new BinaryReader(File.OpenRead(index));
                string Text() => Encoding.UTF8.GetString(reader.ReadBytes(BinaryPrimitives.ReverseEndianness(reader.ReadUInt16())));
                reader.ReadInt32();
                (_, _) = (Text(), Text());
                task = Text();
            }
            // Полку чистят и заполняют в фоне.
            catch (IOException)
            {
                continue;
            }
            if (checks.Contains(task))
                yield return $"{task} is a check, and its result is shared between worktrees";
        }
    }

    /// <summary>Причины, по которым установка с образом GraalVM запускала JVM.</summary>
    public string[] OnJvm() => File.Exists(Path.Combine(engine, "bin", "gradle-native")) ? Lines("jvm.log") : [];

    /// <summary>Компиляторы и тесты, которые образ запустил на JVM: своего исполняемого файла у них нет.</summary>
    public string[] Programs() => Lines("programs.log");

    private string[] Lines(string name) => Directory.Exists(home) ? [.. Directory.EnumerateFiles(home, name, SearchOption.AllDirectories).SelectMany(File.ReadLines)] : [];

    private Result Engine(string place, string[] tasks, (string, string)[] environment) =>
        Build(Runner.Sfah, ["gradle", .. Arguments(tasks, false)], At(place),
            [("GRADLE_USER_HOME", userHome), ("GRADLE_RO_DEP_CACHE", Path.Combine(Runner.UserHome, "caches")), ("JAVA_HOME", subject.JavaHome), ("SFAH_HOME", home), ("SFAH_GRADLE_DIST", engine), .. environment]);

    /// <summary>То же состояние файлов без единого результата сборки, под тем же путём.</summary>
    private Result Stock(string place, string[] tasks, (string, string)[] environment, bool cache = false, Action? prepare = null, bool fresh = true)
    {
        if (fresh)
        {
            Fresh(place);
            if (place != "main")
                Fresh("main", onlyGit: true);
        }
        prepare?.Invoke();
        var result = Build("nsenter", ["-t", $"{space.Id}", "-U", "-m", "--preserve-credentials", "--", "unshare", $"--map-user={Uid}", $"--map-group={Gid}", "sh", "-c", "cd \"$0\" && exec \"$@\"", At(place), Path.Combine(Pins.Gradle, "bin", "gradle"), .. Arguments(tasks, true).Select(a => cache && a == "--no-build-cache" ? "--build-cache" : a)], folder,
            [("GRADLE_USER_HOME", stockHome), ("GRADLE_RO_DEP_CACHE", Path.Combine(Runner.UserHome, "caches")), ("JAVA_HOME", subject.JavaHome), .. environment]);
        // Демоны стока и Kotlin большого проекта занимают больше 5 ГБ, и системе приходится убивать процессы. Каждая сборка стока чистая: свежий демон отвечает то же.
        if (Processes(stockHome).Sum(Resident) > 3L << 30)
            End(stockHome);
        return result;
    }

    private void Fresh(string place, bool onlyGit = false)
    {
        var target = Path.Combine(copy, place);
        foreach (var entry in new DirectoryInfo(target).GetFileSystemInfos())
            if (!onlyGit || entry.Name == ".git")
                Host.Run("rm", ["-rf", entry.FullName]);
        Host.Run("cp", ["-a", Path.Combine(At(place), ".git"), target]);
        if (onlyGit)
            return;
        foreach (var name in Host.Output("git", "-C", At(place), "ls-files", "-z", "-co", "--exclude-standard", "--deduplicate").Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var (from, into) = (new FileInfo(Path.Combine(At(place), name)), Path.Combine(target, name));
            if (from.LinkTarget is { } link)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(into)!);
                File.CreateSymbolicLink(into, link);
            }
            else if (from.Exists)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(into)!);
                from.CopyTo(into);
            }
        }
    }

    /// <summary>Сток собирает состояние последнего коммита, затем поверх него — правки этого worktree.</summary>
    private Result Edited(string place, string[] tasks, (string, string)[] environment)
    {
        string[] Names(params string[] arguments) => Host.Output("git", ["-C", At(place), .. arguments]).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var target = Path.Combine(copy, place);
        var (changed, added) = (Names("diff", "--name-only", "-z", "HEAD"), Names("ls-files", "-z", "-o", "--exclude-standard"));
        Stock(place, tasks, environment, prepare: () =>
        {
            foreach (var name in added)
                File.Delete(Path.Combine(target, name));
            foreach (var name in changed)
                Host.Run("sh", ["-c", "mkdir -p \"$(dirname \"$2\")\" && git -C \"$0\" show \"HEAD:$1\" > \"$2\"", At(place), name, Path.Combine(target, name)]);
        });
        foreach (var name in changed.Concat(added))
        {
            var (from, into) = (Path.Combine(At(place), name), Path.Combine(target, name));
            if (File.Exists(from))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(into)!);
                File.Copy(from, into, true);
            }
            else
                File.Delete(into);
        }
        return Stock(place, tasks, environment, prepare: null, fresh: false);
    }

    /// <summary>Байты класса, которые дал и инкрементальный сток, и содержимое исходника, из которого они вышли.</summary>
    private readonly Dictionary<string, string> accepted = [];

    [GeneratedRegex(@"/classes/[^/]+/[^/]+/([^$]+?)(\$.*)?\.class$")]
    private static partial Regex ClassName { get; }

    private static string Sum(byte[] bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

    private string? Origin(string place, string name)
    {
        if (ClassName.Match(name) is not { Success: true } match)
            return null;
        var found = Host.Output("git", "-C", At(place), "ls-files", "-z", "-co", "--exclude-standard", "--deduplicate", "--", $"*/{match.Groups[1].Value}.java").Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return found.Length == 1 && File.Exists(Path.Combine(At(place), found[0])) ? Sum(File.ReadAllBytes(Path.Combine(At(place), found[0]))) : null;
    }

    private void Remember(string place, IEnumerable<string> names)
    {
        foreach (var name in names)
            if (Origin(place, name) is { } origin)
                accepted[Sum(File.ReadAllBytes(Path.Combine(At(place), name)))] = origin;
    }

    /// <summary>
    /// Без расхождений, которые уже объяснены: класс с байтами инкрементального стока, пока его исходник тот же, и jar, где отличаются только такие классы.
    /// </summary>
    private Dictionary<string, string> Known(string place, Dictionary<string, string> other)
    {
        HashSet<string> good = [];
        Dictionary<string, string> left = [];
        foreach (var (name, what) in other.Where(d => !d.Key.EndsWith(".jar", StringComparison.Ordinal)))
            if (what == "different" && name.EndsWith(".class", StringComparison.Ordinal) && Sum(File.ReadAllBytes(Path.Combine(At(place), name))) is var sum && accepted.TryGetValue(sum, out var origin) && Origin(place, name) == origin)
                good.Add(sum);
            else
                left[name] = what;
        foreach (var (name, what) in other.Where(d => d.Key.EndsWith(".jar", StringComparison.Ordinal)))
            if (what != "different" || good.Count == 0 || !IsSameBut(Path.Combine(At(place), name), Path.Combine(copy, place, name), good))
                left[name] = what;
        return left;
    }

    /// <summary>
    /// Без классов, где Groovy только переставил свои копии унаследованных методов (super$N$имя), и без jar, где отличаются только такие классы.
    /// Порядок копий у перегруженного метода берётся из getDeclaredMethods, а там он зависит от адресов имён в памяти JVM, то есть от того, что процесс
    /// загрузил раньше: компилятор Groovy 2.4.21 без Gradle дал оба порядка в 40 запусках. Повтор стока может этого и не показать.
    /// </summary>
    private Dictionary<string, string> Shuffled(string place, Dictionary<string, string> other)
    {
        HashSet<string> good = [];
        string Ours(string name) => Path.Combine(At(place), name);
        string Theirs(string name) => Path.Combine(copy, place, name);
        Dictionary<string, string> left = [];
        foreach (var (name, what) in other)
            if (what == "different" && name.EndsWith(".class", StringComparison.Ordinal) && Listing(Ours(name)) is { } listing && listing == Listing(Theirs(name)))
                good.Add(Sum(File.ReadAllBytes(Ours(name))));
            else
                left[name] = what;
        return good.Count == 0 ? left : left.Where(d => d.Value != "different" || !d.Key.EndsWith(".jar", StringComparison.Ordinal) || !IsSameBut(Ours(d.Key), Theirs(d.Key), good)).ToDictionary();
    }

    /// <summary>Всё содержимое класса словами: без номеров констант, а копии унаследованных методов по порядку имён. Нет таких копий — null.</summary>
    private static string? Listing(string file)
    {
        if (!Texts(File.ReadAllBytes(file)).Any(t => GroovyCopy.IsMatch(t)))
            return null;
        var lines = Host.Output(Path.Combine(Pins.Jdk(Pins.DefaultJdk), "bin", "javap"), "-v", "-p", file).Split('\n')
            .Where(l => !l.StartsWith("Classfile ", StringComparison.Ordinal) && !l.StartsWith("  Last modified ", StringComparison.Ordinal) && !l.StartsWith("  SHA-256 checksum ", StringComparison.Ordinal))
            .Select(l => ConstantNumber.Replace(l, "#")).ToArray();
        var (from, to) = (Array.IndexOf(lines, "Constant pool:") + 1, Array.IndexOf(lines, "{"));
        if (from == 0 || to < from)
            throw new Refusal($"{file}: javap ответил неожиданно");
        // Методы отделены пустой строкой.
        var members = string.Join('\n', lines[(to + 1)..]).Split("\n\n");
        var copies = members.Where(IsCopy).Order(StringComparer.Ordinal);
        static bool IsCopy(string member) => GroovyCopy.IsMatch(member.Split('\n')[0]);
        return string.Join('\n', [.. lines[..from], .. lines[from..to].Order(StringComparer.Ordinal), .. members.Where(m => !IsCopy(m)), "", .. copies]);
    }

    [GeneratedRegex(@"(?<![\w$])super\$\d+\$")]
    private static partial Regex GroovyCopy { get; }

    /// <summary>Номер константы и отступ за ним: в столбце стоит слово, на которое номер указывает.</summary>
    [GeneratedRegex(@"\s*#\d+\s*")]
    private static partial Regex ConstantNumber { get; }

    /// <summary>Имена и строки класса: записи Utf8 его таблицы констант (JVMS 4.4).</summary>
    private static List<string> Texts(byte[] bytes)
    {
        int Two(int at) => BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at));
        List<string> texts = [];
        for (var (i, at) = (1, 10); i < Two(8); i++)
        {
            var tag = bytes[at];
            if (tag == 1)
                texts.Add(Encoding.Latin1.GetString(bytes, at + 3, Two(at + 1)));
            at += tag switch
            {
                1 => 3 + Two(at + 1),
                3 or 4 or 9 or 10 or 11 or 12 or 17 or 18 => 5,
                5 or 6 => 9,
                7 or 8 or 16 or 19 or 20 => 3,
                15 => 4,
                _ => throw new Refusal($"неизвестная константа класса: {tag}"),
            };
            // long и double занимают два номера.
            if (tag is 5 or 6)
                i++;
        }
        return texts;
    }

    /// <summary>Jar отличаются только тем, что в одной нет части записей другой.</summary>
    private static bool IsSubset(string ours, byte[] stock)
    {
        if (!ours.EndsWith(".jar", StringComparison.Ordinal))
            return false;
        static Dictionary<string, string> Entries(Stream from)
        {
            using var zip = new System.IO.Compression.ZipArchive(from);
            return zip.Entries.GroupBy(e => e.FullName).ToDictionary(g => g.Key, g => string.Join(' ', g.Select(e =>
            {
                using var stream = e.Open();
                return Convert.ToHexString(SHA256.HashData(stream));
            })));
        }
        var (one, two) = (Entries(File.OpenRead(ours)), Entries(new MemoryStream(stock)));
        return (one.Keys.All(two.ContainsKey) || two.Keys.All(one.ContainsKey)) && one.All(e => !two.TryGetValue(e.Key, out var other) || other == e.Value);
    }

    private static bool IsSameBut(string ours, string stock, HashSet<string> good)
    {
        using var one = System.IO.Compression.ZipFile.OpenRead(ours);
        using var two = System.IO.Compression.ZipFile.OpenRead(stock);
        static byte[] Read(System.IO.Compression.ZipArchiveEntry entry)
        {
            using var stream = entry.Open();
            using var into = new MemoryStream();
            stream.CopyTo(into);
            return into.ToArray();
        }
        return one.Entries.Count == two.Entries.Count && one.Entries.Zip(two.Entries).All(p => p.First.FullName == p.Second.FullName && p.First.LastWriteTime == p.Second.LastWriteTime
            && p.First.ExternalAttributes == p.Second.ExternalAttributes && (Sum(Read(p.First)) is var sum && sum == Sum(Read(p.Second)) || good.Contains(sum)));
    }

    /// <summary>Сколько минут может идти одна сборка. Меньше ставят, чтобы скорее увидеть, где она стоит.</summary>
    public static int Limit { get; set; } = 20;

    private static Result Build(string program, string[] arguments, string directory, (string Name, string Value)[] environment)
    {
        var start = new ProcessStartInfo("sh", ["-c", "exec \"$0\" \"$@\" 2>&1", program, .. arguments]) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardInput = true };
        foreach (var (name, value) in environment)
            start.Environment[name] = value;
        var clock = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        // Один поток на оба вывода: иначе порядок строк — дело случая.
        var text = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(Limit)))
        {
            // Дважды: по одному снимку не видно, стоит сборка или идёт медленно.
            var log = Path.Combine(Pins.Work, "verify", "differences", "stuck");
            Stacks(Path.Combine(log, "1"));
            Thread.Sleep(10_000);
            Stacks(Path.Combine(log, "2"));
            process.Kill(true);
            if (text.Wait(10_000))
                Console.WriteLine($"последние строки сборки:\n{string.Join('\n', text.Result.Split('\n')[^Math.Min(20, text.Result.Split('\n').Length)..])}");
            throw new Refusal($"{directory}: сборка не кончилась за {Limit} минут ({program}); стеки в {log}");
        }
        return Parse(process.ExitCode, clock.Elapsed.TotalSeconds, text.Result);
    }

    /// <summary>Стеки всех JVM и свободное место: целиком в папку, а потоки, которые ведут сборку, и на экран — на чужой машине виден только он.</summary>
    private static void Stacks(string folder)
    {
        Directory.CreateDirectory(folder);
        Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} свободно на диске {new DriveInfo(Pins.Work).AvailableFreeSpace >> 20} МБ, стеки в {folder}");
        foreach (var jvm in Process.GetProcessesByName("java"))
        {
            var used = "";
            try
            {
                used = $"{jvm.TotalProcessorTime.TotalSeconds:F1}";
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                continue;
            }
            var file = Path.Combine(folder, $"{jvm.Id}.txt");
            using var asked = Process.Start(new ProcessStartInfo("sh", ["-c", "\"$0\" \"$1\" VM.command_line > \"$2\" 2>&1; \"$0\" \"$1\" Thread.print -l >> \"$2\" 2>&1", Path.Combine(Pins.Jdk(Pins.DefaultJdk), "bin", "jcmd"), $"{jvm.Id}", file]))!;
            if (!asked.WaitForExit(30_000))
                asked.Kill(true);
            var text = File.ReadAllText(file);
            var command = text.Split('\n').FirstOrDefault(l => l.StartsWith("java_command: ", StringComparison.Ordinal)) ?? "не ответила";
            Console.WriteLine($"JVM {jvm.Id}, {used} с процессора, {command[..Math.Min(command.Length, 160)]}");
            foreach (var thread in text.Split("\n\n").Select(t => t.TrimStart('\n')).Where(t => Leading.IsMatch(t) && !t.Contains("BlockingQueue.take", StringComparison.Ordinal)))
                Console.WriteLine(string.Join('\n', thread.Split('\n').Take(30)));
        }
    }

    [GeneratedRegex(@"^""(main|Daemon worker|Execution worker|WorkerExecutor|Test worker|included builds|Build operations|build operations|sfah)")]
    private static partial Regex Leading { get; }

    [GeneratedRegex(@"^> Task (:\S+)(?: (UP-TO-DATE|FROM-CACHE|NO-SOURCE|SKIPPED|FAILED))?$")]
    private static partial Regex TaskLine { get; }

    /// <summary>Время, номера и порядок в сообщениях у каждой сборки свои, а у изменённых файлов Gradle — ещё и номера строк в стеке.</summary>
    [GeneratedRegex(@"(?<=\.)(user|stock)-home\b|\d{4}-\d\d-\d\dT\d\d-\d\d-\d\d|\b\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d+Z|(?<= (INFO|WARN) )\d+(?= --- )|(?<=\bwith PID )\d+|(?<=\(process running for )[\d.]+|\b\d\d:\d\d:\d\d\.\d{3}\b|(?<=\bjunit-platform-unique-ids-)\d+|\bbnd\d+\.bnd|\b\d+(\.\d+)?( ?ms| ?s| secs?| seconds?| mins?)\b|Gradle Test Executor \d+|@[0-9a-f]{5,8}\b|\b[0-9a-f]{8}-[0-9a-f-]{27}\b|(?<=\bat (worker\.)?org\.gradle\.[^(\n]*\(\w+\.java:)\d+")]
    private static partial Regex Noise { get; }

    private static bool IsPickedUp(string line) =>
        line.StartsWith("Picked up JAVA_TOOL_OPTIONS:", StringComparison.Ordinal) || line.StartsWith("Picked up _JAVA_OPTIONS:", StringComparison.Ordinal) || line.StartsWith("Picked up JDK_JAVA_OPTIONS:", StringComparison.Ordinal);

    private static bool IsJvmWarning(string line) =>
        (line.StartsWith("OpenJDK ", StringComparison.Ordinal) || line.StartsWith("Java HotSpot", StringComparison.Ordinal)) && line.Contains(" Server VM warning: ", StringComparison.Ordinal);

    private static Result Parse(int exit, double seconds, string text)
    {
        var (outcomes, messages, failures) = (new Dictionary<string, string>(), new Dictionary<string, List<string>>(), new List<string>());
        string? task = null;
        StringBuilder? failure = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (IsPickedUp(line))
                continue;
            // Сама JVM теста пишет мимо Gradle, и у стока строка попадает то под свою задачу, то под соседнюю.
            if (IsJvmWarning(line))
                (messages.TryGetValue("the JVM", out var jvm) ? jvm : messages["the JVM"] = []).Add(line);
            else if (TaskLine.Match(line) is { Success: true } match)
            {
                task = match.Groups[1].Value;
                if (match.Groups[2].Success || !outcomes.ContainsKey(task))
                    outcomes[task] = match.Groups[2].Value;
            }
            else if ((line.StartsWith("> Configure ", StringComparison.Ordinal) || line.StartsWith("> Transform ", StringComparison.Ordinal)) && failure is null || line.StartsWith("FAILURE: ", StringComparison.Ordinal) || line.StartsWith("BUILD ", StringComparison.Ordinal)
                || line.StartsWith("Configuration cache ", StringComparison.Ordinal) || line.StartsWith("[Incubating]", StringComparison.Ordinal) || line.Contains(" actionable task", StringComparison.Ordinal) || line.Contains("the configuration cache.", StringComparison.Ordinal))
                task = null;
            else if (line == "* What went wrong:")
                (task, failure) = (null, new StringBuilder());
            else if (line == "* Try:")
            {
                if (failure is not null)
                    // Инкрементальный компилятор переводит меньше файлов, поэтому и число предупреждений у него меньше.
                    failures.Add(Noise.Replace(WarningCount.Replace(failure.ToString(), "").Trim(), "#"));
                failure = null;
            }
            else if (failure is not null)
                failure.Append(line).Append('\n');
            else if (task is not null && line != "")
                (messages.TryGetValue(task, out var list) ? list : messages[task] = []).Add(Noise.Replace(line, "#"));
        }
        return new(exit, seconds, outcomes, messages.ToDictionary(m => m.Key, m => m.Value.ToArray()), [.. failures.Order(StringComparer.Ordinal)], text.Contains("\nReusing configuration cache.", StringComparison.Ordinal) || text.StartsWith("Reusing", StringComparison.Ordinal), text);
    }

    /// <summary>Отсюда и далее — сверка одного шага. Сток собирается ещё раз, только если файл не совпал: вдруг он и у стока каждый раз другой.</summary>
    /// <summary>Запасной процесс теста поднимается после сборки. Агент тоже думает дольше двух секунд.</summary>
    private static void Pause() => Thread.Sleep(2000);

    /// <summary>Из-за чего не удалась последняя сборка движка: сток ответил тем же, иначе шаг — расхождение.</summary>
    private string lastFailure = "";

    public Step Check(string place, string action, string[]? tasks = null)
    {
        (string, string)[] environment = [("TRAP", variable.GetValueOrDefault(place, "1"))];
        tasks ??= subject.Tasks;
        var narrow = subject.Tasks.Except(tasks).Any();
        step++;
        var ours = Engine(place, tasks, environment);
        var stock = Stock(place, tasks, environment);
        lastFailure = string.Join('\n', ours.Failures);
        List<string> differences = [];
        var (files, unstable, lost, incremental) = (0, 0, 0, 0);
        Result? second = null;
        Dictionary<string, string> other = [];
        Dictionary<string, byte[]> saved = [];
        if (ours.Exit != stock.Exit)
            differences.Add($"exit code {ours.Exit}, stock {stock.Exit}");
        if (string.Join('|', ours.Failures) is var failures && failures != string.Join('|', stock.Failures))
            differences.Add($"failure [{failures}], stock [{string.Join('|', stock.Failures)}]");
        differences.AddRange(Tasks(ours, stock));
        differences.AddRange(SharedChecks().Distinct());
                if (stock.Exit == 0 && ours.Exit == 0)
        {
            var (one, two) = (Files(At(place), isEngine: true), Files(Path.Combine(copy, place), isEngine: false));
            files = two.Count;
            other = Compare(one, two);
            // Задач просили меньше обычного: итоги остальных лежат с прошлых шагов и у стока лежали бы.
            if (narrow)
                other = other.Where(d => d.Value != "not in stock" || d.Key.Contains("/test-results/", StringComparison.Ordinal)).ToDictionary();
            // Задача кладёт рядом с выходами файлы, о которых не объявляла. Собственный кэш стока их тоже не возвращает.
            if (other.Any(d => d.Value == "missing" && !forgotten.Contains(d.Key)))
            {
                Stock(place, tasks, environment, cache: true);
                Stock(place, tasks, environment, cache: true);
                forgotten.UnionWith(two.Keys.Except(Files(Path.Combine(copy, place), isEngine: false).Keys));
            }
            lost = other.Count(d => d.Value == "missing" && forgotten.Contains(d.Key));
            other = other.Where(d => d.Value != "missing" || !forgotten.Contains(d.Key)).ToDictionary();
            // Следующие сборки стока перепишут его файлы, а разбирать придётся эти.
            saved = other.Keys.Take(5).Where(n => File.Exists(Path.Combine(copy, place, n))).ToDictionary(n => n, n => File.ReadAllBytes(Path.Combine(copy, place, n)));
            var shuffled = Shuffled(place, other);
            unstable += other.Count - shuffled.Count;
            other = shuffled;
            for (var again = 0; other.Count > 0 && again < 6; again++)
            {
                // Порядок методов класса у каждой JVM свой, и Groovy пишет его в файл. Поэтому через раз повторяет новый процесс.
                if (again % 2 == 0)
                    End(stockHome);
                Stock(place, tasks, environment);
                var third = Files(Path.Combine(copy, place), isEngine: false);
                // Не совпал сам с собой — сток этот файл не повторяет. Пропажу или лишний файл прощаем, только если файл пропадает у самого стока.
                var stockDiff = Compare(third, two);
                bool Unstable(KeyValuePair<string, string> entry) => stockDiff.TryGetValue(entry.Key, out var kind) && (kind == entry.Value || kind != "different");
                unstable += other.Count(Unstable);
                other = other.Where(d => !Unstable(d)).ToDictionary();
            }
            // Инкрементальный javac читает неизменённые классы из файлов .class, где нет имён параметров, и пишет другие байты и другие
            // заметки, чем при сборке с нуля. Правило не верит на слово: сток повторяет ту же правку поверх сборки без неё.
            // Для классов Kotlin так нельзя: у инкрементального kotlinc есть известные ошибки, от которых движок обязан беречь (Links).
            var before = other.Count;
            other = Known(place, other);
            if (other.Any(d => d.Value == "not in stock" || d.Value == "different" && (Origin(place, d.Key) is not null || d.Key.EndsWith(".jar", StringComparison.Ordinal))) || Messages(ours, stock).Any())
            {
                second = Edited(place, tasks, environment);
                var third = Files(Path.Combine(copy, place), isEngine: false);
                Remember(place, other.Keys.Where(n => third.TryGetValue(n, out var hash) && one.TryGetValue(n, out var mine) && hash == mine));
                // Правка меняет версию проекта, а с ней имя jar: прежний остаётся лежать и у стока. Принимается только файл с теми же байтами.
                // Одну и ту же jar пишут несколько задач (jar, shadowJar, своя после них): при правке сток считает последнюю готовой и оставляет
                // другой набор записей. Байты те же, что у стока после той же правки, а каждая общая запись — как у чистой сборки.
                other = Known(place, other.Where(d => !third.TryGetValue(d.Key, out var left) || left != one.GetValueOrDefault(d.Key)
                    || d.Value != "not in stock" && !(d.Value == "different" && saved.TryGetValue(d.Key, out var clean) && IsSubset(Path.Combine(At(place), d.Key), clean))).ToDictionary());
            }
            incremental = before - other.Count;
            differences.AddRange(other.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => $"{d.Key}: {d.Value}"));
        }
        differences.AddRange(Messages(ours, stock, second));
        if (differences.Count > 0)
        {
            var log = Directory.CreateDirectory(Path.Combine(Pins.Work, "verify", "differences", $"{subject.Name}-{step}")).FullName;
            File.WriteAllText(Path.Combine(log, "engine.txt"), ours.Text);
            File.WriteAllText(Path.Combine(log, "stock.txt"), stock.Text);
            File.WriteAllLines(Path.Combine(log, "differences.txt"), differences);
            // На чужой машине папка с журналами не остаётся: причина упавшей сборки должна быть на экране.
            foreach (var (side, result) in new[] { ("движок", ours), ("сток", stock) })
                if (ours.Exit != stock.Exit && result.Exit != 0)
                    Console.WriteLine($"{subject.Name}, шаг {step}, {side}: код {result.Exit}\n{string.Join('\n', result.Text.Split('\n').TakeLast(150))}");
            // Упала только сборка движка: та же ещё раз со стеком. Расхождение уже записано и от удачного повтора не исчезнет.
            if (ours.Exit != 0 && stock.Exit == 0)
            {
                var again = Engine(place, [.. tasks, "--stacktrace"], environment);
                File.WriteAllText(Path.Combine(log, "engine-again.txt"), again.Text);
                Console.WriteLine($"{subject.Name}, шаг {step}, движок ещё раз: код {again.Exit}\n{string.Join('\n', again.Text.Split('\n').TakeLast(200))}");
            }
            foreach (var name in other.Keys.Take(5))
                foreach (var (from, side) in new[] { (At(place), "engine"), (Path.Combine(copy, place), "stock") })
                    if (side == "stock" && saved.TryGetValue(name, out var bytes))
                        File.WriteAllBytes(Path.Combine(log, $"stock.{Path.GetFileName(name)}"), bytes);
                    else if (File.Exists(Path.Combine(from, name)))
                        File.Copy(Path.Combine(from, name), Path.Combine(log, $"{side}.{Path.GetFileName(name)}"), true);
        }
        int Count(params string[] outcomes) => ours.Outcomes.Values.Count(outcomes.Contains);
        return new(subject.Name, step, place, action, ours.Exit, Count("", "FAILED"), Count("FROM-CACHE"), Count("UP-TO-DATE"), ours.Reused ? "reused" : "calculated", files, unstable, lost, incremental, ours.Seconds, stock.Seconds,
            string.Join("; ", differences.Take(3).Select(d => d.Length > 300 ? d[..300] : d)) + (differences.Count > 3 ? $"; {differences.Count - 3} more" : ""));
    }

    private static IEnumerable<string> Tasks(Result ours, Result stock)
    {
        static string Kind(string outcome) => outcome is "NO-SOURCE" or "SKIPPED" or "FAILED" ? outcome : "done";
        static string First(string task) => task.Split(':')[1];
        foreach (var (task, outcome) in ours.Outcomes)
            if (!stock.Outcomes.TryGetValue(task, out var other))
            {
                // После ошибки набор успевших задач случаен.
                if (stock.Exit == 0)
                    yield return $"{task} is not in stock";
            }
            else if (Kind(other) != Kind(outcome) && (stock.Exit == 0 || Kind(other) == "FAILED" || Kind(outcome) == "FAILED"))
                yield return $"{task} {outcome}, stock {other}";
        if (stock.Exit != 0)
        {
            foreach (var (task, _) in stock.Outcomes.Where(o => o.Value == "FAILED" && !ours.Outcomes.ContainsKey(o.Key)))
                yield return $"{task} did not fail";
            yield break;
        }
        // При готовой настройке логика сборки (buildSrc, вложенные сборки) не собирается, и её задач в выводе нет.
        var present = ours.Outcomes.Keys.Select(First).ToHashSet();
        foreach (var task in stock.Outcomes.Keys.Where(t => !ours.Outcomes.ContainsKey(t)))
            if (!ours.Reused || present.Contains(First(task)))
                yield return $"{task} is missing";
    }

    /// <summary>Сообщения выполненных задач. Невыполненная молчит и у стока, а инкрементальный компилятор говорит лишь о том, что перевёл заново.</summary>
    private static IEnumerable<string> Messages(Result ours, Result stock, Result? second = null)
    {
        foreach (var (task, lines) in ours.Messages)
        {
            // Сборка упала, и сток не успел начать задачу, которая шла бы рядом с упавшей.
            if (stock.Exit != 0 && task != "the JVM" && !stock.Outcomes.ContainsKey(task))
                continue;
            var known = stock.Messages.GetValueOrDefault(task, []).Concat(second?.Messages.GetValueOrDefault(task, []) ?? []).ToHashSet();
            // Сборка упала: инкрементальный компилятор успевает предупредить о том, что перевёл первым, до ошибки в следующих файлах. Ошибки сверяются.
            if (lines.FirstOrDefault(l => !known.Contains(l) && !(stock.Exit != 0 && l.StartsWith("w: ", StringComparison.Ordinal)) && !Regex.IsMatch(l, @"^(\d+|#) (warnings?|errors?)$")) is { } extra)
                yield return $"{task} says [{extra}]";
        }
        // Тест говорит всё, что говорил бы у стока.
        var testRan = false;
        foreach (var (task, lines) in stock.Messages)
            if (ours.Outcomes.GetValueOrDefault(task) == "" && Regex.IsMatch(task, "[tT]est$") && !task.Contains(":compile", StringComparison.Ordinal))
            {
                testRan = true;
                var known = ours.Messages.GetValueOrDefault(task, []).ToHashSet();
                if (lines.FirstOrDefault(l => !known.Contains(l)) is { } lost)
                    yield return $"{task} does not say [{lost}]";
            }
        // Если тест выполнялся, предупреждения его JVM тоже не должны пропасть (например, при потере jvmArgs).
        if (!testRan)
            testRan = ours.Outcomes.Any(o => o.Value == "" && Regex.IsMatch(o.Key, "[tT]est$") && !o.Key.Contains(":compile", StringComparison.Ordinal));
        if (testRan && stock.Messages.TryGetValue("the JVM", out var stockJvm))
        {
            var known = ours.Messages.GetValueOrDefault("the JVM", []).ToHashSet();
            if (stockJvm.FirstOrDefault(l => !known.Contains(l)) is { } lost)
                yield return $"the JVM does not say [{lost}]";
        }
    }

    private static Dictionary<string, string> Compare(Dictionary<string, string> one, Dictionary<string, string> two)
    {
        Dictionary<string, string> other = [];
        foreach (var (name, hash) in one)
            if (!two.TryGetValue(name, out var known))
                other[name] = "not in stock";
            else if (known != hash)
                other[name] = "different";
        foreach (var name in two.Keys.Where(n => !one.ContainsKey(n)))
            other[name] = "missing";
        return other;
    }

    /// <summary>
    /// Все файлы, кроме служебных: история Gradle, временные папки и инкрементальные кэши компиляторов у чистой сборки другие по определению.
    /// </summary>
    private Dictionary<string, string> Files(string root, bool isEngine)
    {
        Dictionary<string, string> files = [];
        Dictionary<string, DateTime> times = [];
        void Walk(DirectoryInfo folder)
        {
            foreach (var entry in folder.GetFileSystemInfos())
            {
                var name = Path.GetRelativePath(root, entry.FullName);
                if (entry is DirectoryInfo { LinkTarget: null } inner)
                {
                    // build/intermediates/incremental — инкрементальное состояние плагина Android (merged.dir, stripped.dir, merger.xml): у инкрементального стока его состав другой, чем у чистой сборки.
                    if (inner.Name is ".git" or ".gradle" or ".kotlin" || name.EndsWith("build/tmp", StringComparison.Ordinal) || name.EndsWith("build/kotlin", StringComparison.Ordinal) || name.EndsWith("build/kotlin-build", StringComparison.Ordinal) || name.EndsWith("build/kspCaches", StringComparison.Ordinal) || name.EndsWith("build/intermediates/incremental", StringComparison.Ordinal) || name.EndsWith("build/reports/configuration-cache", StringComparison.Ordinal) || name.EndsWith("build/reports/problems", StringComparison.Ordinal))
                        continue;
                    Walk(inner);
                }
                else if (Noise.Replace(name, "#") is var plain && (!files.ContainsKey(plain) || times[plain] < entry.LastWriteTimeUtc))
                {
                    // Время сборки в имени: сверяется самый новый файл, прежние остаются и у стока.
                    times[plain] = entry.LastWriteTimeUtc;
                    files[plain] = entry.LinkTarget is { } link ? "link " + link : Hash(name, (FileInfo)entry, isEngine);
                }
            }
        }
        Walk(new DirectoryInfo(root));
        return files;
    }

    [GeneratedRegex(@"(time|timestamp|hostname|duration|started|finished|id)=""[^""]*""|\d+(\.\d+)?s\b|\d{4}-\d\d-\d\dT[\d:.+Z-]+|\b\d{1,2} [A-Z][a-z]{2} \d{4}(?: \d\d:\d\d:\d\d(?: [A-Z]{2,5})?)?|Gradle Test Executor \d+")]
    private static partial Regex Clock { get; }

    [GeneratedRegex(@"[\w-]+\.(?:(?:user|stock)-home\b(?:/caches/[^/]+/transforms/[0-9a-f]{32})?|engine-home/gradle/[0-9a-f]+)")]
    private static partial Regex Home { get; }

    [GeneratedRegex(@"[^""\s]*home/daemon/[^/]+/")]
    private static partial Regex BlameDaemon { get; }

    private string Hash(string name, FileInfo file, bool isEngine)
    {
        var mode = OperatingSystem.IsWindows() ? "" : $"{(file.UnixFileMode & UnixFileMode.UserExecute) != 0} ";
        // Отчёты и двоичные журналы тестов хранят время. Сами результаты сверяются по XML.
        if (name.Contains("/test-results/", StringComparison.Ordinal) && name.Contains("/binary/", StringComparison.Ordinal) || name.EndsWith(".exec", StringComparison.Ordinal))
            return "present";
        if (name.Contains("/test-results/", StringComparison.Ordinal) && name.EndsWith(".xml", StringComparison.Ordinal))
            // Порядок строк не сверяется: тесты, которые идут одновременно, записаны по времени конца.
            return mode + string.Join('\n', Clock.Replace(File.ReadAllText(file.FullName), "#").Replace("<![CDATA[", "<![CDATA[\n").Replace("]]>", "\n]]>").Split('\n').Where(l => !IsPickedUp(l)).Order(StringComparer.Ordinal));
        if (name.Contains("build/reports/", StringComparison.Ordinal))
            return "present";
        // Плагин Android пишет в промежуточные файлы полные пути распакованных библиотек, а папка Gradle у движка и у стока своя.
        if (name.Contains("/intermediates/", StringComparison.Ordinal) && Path.GetExtension(name) is ".txt" or ".json" or ".xml")
        {
            var text = Home.Replace(File.ReadAllText(file.FullName), "home");
            // При инкрементальном слиянии ресурсов AGP (MergingLog) приписывает рабочую папку демона к относительным именам ресурсов,
            // а собственный кэш стока переносит в другой worktree путь worktree-автора внутри blame-таблицы.
            if (name.Contains("/merged_res_blame_folder/", StringComparison.Ordinal))
            {
                text = BlameDaemon.Replace(text, "");
                foreach (var place in Places)
                    text = text.Replace(At(place) + "/", "worktree/", StringComparison.Ordinal);
            }
            // Служебные записи слияния ресурсов перечисляют одно и то же в порядке этих путей.
            return mode + (name.EndsWith("/merger.xml", StringComparison.Ordinal) || name.Contains("/merged_res_blame_folder/", StringComparison.Ordinal)
                ? string.Join('\n', text.Replace("<", "\n<", StringComparison.Ordinal).Split('\n').Order(StringComparer.Ordinal)) : text);
        }
        // Полные пути jar для TestKit. Каждая сторона заменяет только свои папки, а у движка каждый заменённый путь обязан существовать на диске.
        if (name.EndsWith("/plugin-under-test-metadata.properties", StringComparison.Ordinal))
        {
            var text = File.ReadAllText(file.FullName);
            (string Path, string Plain)[] prefixes = isEngine
                ? [(Path.Combine(home, "gradle", "instrumented") + "/", "home/caches/"), (engine + "/", "gradle/"), (userHome + "/", "home/")]
                : [(Pins.Gradle + "/", "gradle/"), (stockHome + "/", "home/")];
            var missing = new StringBuilder();
            if (isEngine)
            {
                foreach (var line in text.Split('\n'))
                    if (line.StartsWith("implementation-classpath=", StringComparison.Ordinal))
                        foreach (var raw in line["implementation-classpath=".Length..].TrimEnd().Split(@"\:", StringSplitOptions.RemoveEmptyEntries))
                        {
                            var entry = raw.Replace(@"\\", @"\", StringComparison.Ordinal);
                            if (prefixes.Any(p => entry.StartsWith(p.Path, StringComparison.Ordinal)) && !File.Exists(entry) && !Directory.Exists(entry))
                                missing.Append("\nmissing-entry:").Append(entry);
                        }
            }
            foreach (var (path, plain) in prefixes)
                text = text.Replace(path, plain, StringComparison.Ordinal);
            return mode + text + missing;
        }
        // Spring AOT нумерует репозитории и методы CGLIB в порядке обхода, а он случаен. Сверяются полные классы вместе с байт-кодом,
        // числовыми константами и порядком строк везде, кроме счётчиков AOT/CGLIB и двух методов с перестановкой блоков.
        if (AotTest.IsMatch(name))
            return mode + (name.EndsWith(".class", StringComparison.Ordinal) ? ClassForm(File.ReadAllBytes(file.FullName))
                : AotJava(name, File.ReadAllText(file.FullName)));
        using var stream = file.OpenRead();
        return mode + Convert.ToHexString(SHA256.HashData(stream));
    }

    [GeneratedRegex(@"build/(generated/aotTest(Sources|Classes)|classes/java/aotTest)/")]
    private static partial Regex AotTest { get; }

    [GeneratedRegex(@"(?<=Autowiring|BeanDefinition|InstanceSupplier|named-queries#|CGLIB\$\w+\$|CGLIB\$STATICHOOK)\d+")]
    private static partial Regex AotIndex { get; }

    private static string AotJava(string name, string text)
    {
        var clean = AotIndex.Replace(text, "");
        return name.EndsWith("_BeanFactoryRegistrations.java", StringComparison.Ordinal) || name.Contains("RepositoryComposition__", StringComparison.Ordinal)
            ? string.Join('\n', clean.Split('\n').Order(StringComparer.Ordinal))
            : clean;
    }

    /// <summary>Канонический вид класса JVM (JVMS 4): флаги, предки, поля, методы и полный байт-код с разрешёнными ссылками пула констант.</summary>
    private static string ClassForm(byte[] bytes)
    {
        int U2(int at) => BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at));
        int U4(int at) => (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));
        static string Clean(string text) => AotIndex.Replace(text, "");
        var cpCount = U2(8);
        var tags = new byte[cpCount];
        var offs = new int[cpCount];
        var pos = 10;
        for (var i = 1; i < cpCount; i++)
        {
            tags[i] = bytes[pos];
            offs[i] = pos;
            pos += tags[i] switch
            {
                1 => 3 + U2(pos + 1),
                3 or 4 or 9 or 10 or 11 or 12 or 17 or 18 => 5,
                5 or 6 => 9,
                7 or 8 or 16 or 19 or 20 => 3,
                15 => 4,
                _ => throw new Refusal($"неизвестная константа класса: {tags[i]}"),
            };
            // long и double занимают два номера.
            if (tags[i] is 5 or 6)
                i++;
        }
        string Utf8(int idx) => idx == 0 ? "" : Encoding.Latin1.GetString(bytes, offs[idx] + 3, U2(offs[idx] + 1));
        string Cp(int idx)
        {
            if (idx <= 0 || idx >= cpCount) return $"#{idx}";
            var o = offs[idx];
            return tags[idx] switch
            {
                1 => Clean(Utf8(idx)),
                3 => $"int:{U4(o + 1)}",
                4 => $"float:{BitConverter.Int32BitsToSingle(U4(o + 1)):R}",
                5 => $"long:{BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(o + 1))}",
                6 => $"double:{BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(o + 1))):R}",
                7 => $"class:{Clean(Utf8(U2(o + 1)))}",
                8 => $"str:{Clean(Utf8(U2(o + 1)))}",
                9 => $"field:{Cp(U2(o + 1))}.{Cp(U2(o + 3))}",
                10 => $"method:{Cp(U2(o + 1))}.{Cp(U2(o + 3))}",
                11 => $"imethod:{Cp(U2(o + 1))}.{Cp(U2(o + 3))}",
                12 => $"{Clean(Utf8(U2(o + 1)))}:{Clean(Utf8(U2(o + 3)))}",
                15 => $"mh:{bytes[o + 1]}:{Cp(U2(o + 2))}",
                16 => $"mt:{Clean(Utf8(U2(o + 1)))}",
                17 or 18 => $"indy:{U2(o + 1)}:{Cp(U2(o + 3))}",
                _ => $"tag{tags[idx]}",
            };
        }
        var access = U2(pos); pos += 2;
        var thisCls = Cp(U2(pos)); pos += 2;
        var superCls = Cp(U2(pos)); pos += 2;
        var ifCount = U2(pos); pos += 2;
        var ifaces = new string[ifCount];
        for (var i = 0; i < ifCount; i++) { ifaces[i] = Cp(U2(pos)); pos += 2; }
        Array.Sort(ifaces, StringComparer.Ordinal);
        var fieldCount = U2(pos); pos += 2;
        var fields = new List<string>(fieldCount);
        for (var i = 0; i < fieldCount; i++)
        {
            var fl = U2(pos); var nm = Clean(Utf8(U2(pos + 2))); var ds = Clean(Utf8(U2(pos + 4))); var ac = U2(pos + 6); pos += 8;
            var cv = "";
            for (var a = 0; a < ac; a++)
            {
                var an = Utf8(U2(pos)); var al = U4(pos + 2);
                if (an == "ConstantValue" && al == 2) cv = "=" + Cp(U2(pos + 6));
                pos += 6 + al;
            }
            fields.Add($"F {fl:X} {nm} {ds}{cv}");
        }
        fields.Sort(StringComparer.Ordinal);
        var methodCount = U2(pos); pos += 2;
        var methods = new List<string>(methodCount);
        for (var i = 0; i < methodCount; i++)
        {
            var fl = U2(pos); var nm = Clean(Utf8(U2(pos + 2))); var ds = Clean(Utf8(U2(pos + 4))); var ac = U2(pos + 6); pos += 8;
            var body = "";
            for (var a = 0; a < ac; a++)
            {
                var an = Utf8(U2(pos)); var al = U4(pos + 2);
                if (an == "Code")
                {
                    var insns = Disassemble(bytes, pos + 14, U4(pos + 10), Cp);
                    if (nm == "registerBeanDefinitions" || nm.StartsWith("CGLIB$STATICHOOK", StringComparison.Ordinal))
                        insns.Sort(StringComparer.Ordinal);
                    body = " {" + string.Join("; ", insns) + "}";
                }
                pos += 6 + al;
            }
            methods.Add($"M {fl:X} {nm} {ds}{body}");
        }
        methods.Sort(StringComparer.Ordinal);
        var sb = new StringBuilder();
        sb.Append($"C {access:X} {thisCls} < {superCls} [{string.Join(',', ifaces)}]\n");
        foreach (var f in fields) sb.Append(f).Append('\n');
        foreach (var m in methods) sb.Append(m).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static List<string> Disassemble(byte[] b, int start, int len, Func<int, string> cp)
    {
        var list = new List<string>();
        var p = 0;
        while (p < len)
        {
            var op = b[start + p];
            var o = start + p;
            switch (op)
            {
                case 0x10: list.Add($"bipush {(sbyte)b[o + 1]}"); p += 2; break;
                case 0x11: list.Add($"sipush {BinaryPrimitives.ReadInt16BigEndian(b.AsSpan(o + 1))}"); p += 3; break;
                case 0x12: list.Add($"ldc {cp(b[o + 1])}"); p += 2; break;
                case 0x13: list.Add($"ldc {cp(BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(o + 1)))}"); p += 3; break;
                case 0x14: list.Add($"ldc2 {cp(BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(o + 1)))}"); p += 3; break;
                case 0x15 or 0x16 or 0x17 or 0x18 or 0x19 or 0x36 or 0x37 or 0x38 or 0x39 or 0x3a or 0xa9 or 0xbc:
                    list.Add($"{op:X2} {b[o + 1]}"); p += 2; break;
                case 0x84: list.Add($"iinc {b[o + 1]} {(sbyte)b[o + 2]}"); p += 3; break;
                case >= 0x99 and <= 0xa8 or 0xc6 or 0xc7:
                    list.Add($"{op:X2} {BinaryPrimitives.ReadInt16BigEndian(b.AsSpan(o + 1))}"); p += 3; break;
                case 0xc8 or 0xc9:
                    list.Add($"{(op == 0xc8 ? 0xa7 : 0xa8):X2} {BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(o + 1))}"); p += 5; break;
                case >= 0xb2 and <= 0xb8 or 0xbb or 0xbd or 0xc0 or 0xc1:
                    list.Add($"{op:X2} {cp(BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(o + 1)))}"); p += 3; break;
                case 0xb9: list.Add($"b9 {cp(BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(o + 1)))} {b[o + 3]}"); p += 5; break;
                case 0xba: list.Add($"ba {cp(BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(o + 1)))}"); p += 5; break;
                case 0xc5: list.Add($"c5 {cp(BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(o + 1)))} {b[o + 3]}"); p += 4; break;
                case 0xaa:
                    var pad1 = (4 - ((p + 1) % 4)) % 4;
                    var q1 = start + p + 1 + pad1;
                    var def1 = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(q1));
                    var lo = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(q1 + 4));
                    var hi = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(q1 + 8));
                    var count = hi - lo + 1;
                    var targets = string.Join(',', Enumerable.Range(0, count).Select(k => BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(q1 + 12 + k * 4))));
                    list.Add($"tsw {def1} {lo}..{hi} [{targets}]");
                    p += 1 + pad1 + 12 + count * 4;
                    break;
                case 0xab:
                    var pad2 = (4 - ((p + 1) % 4)) % 4;
                    var q2 = start + p + 1 + pad2;
                    var def2 = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(q2));
                    var npairs = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(q2 + 4));
                    var pairs = string.Join(',', Enumerable.Range(0, npairs).Select(k => $"{BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(q2 + 8 + k * 8))}:{BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(q2 + 12 + k * 8))}"));
                    list.Add($"lsw {def2} [{pairs}]");
                    p += 1 + pad2 + 8 + npairs * 8;
                    break;
                case 0xc4:
                    var sub = b[o + 1];
                    list.Add($"wide {sub:X2}");
                    p += sub == 0x84 ? 6 : 4;
                    break;
                default:
                    list.Add($"{op:X2}"); p += 1; break;
            }
        }
        return list;
    }

    /// <summary>Ждёт, пока демон в простое докажет, что запись настройки годится соседям.</summary>
    private void Settle(int seconds)
    {
        // Проверка начинается через секунду простоя.
        Thread.Sleep(1500);
        for (var i = 0; i < seconds * 2 && !Runner.IsSettled(home); i++)
            Thread.Sleep(500);
    }

    public void Dispose()
    {
        foreach (var signal in signals)
            signal.Dispose();
        End();
        space.Kill();
        space.WaitForExit();
        space.Dispose();
        foreach (var name in new[] { copy, home, stockHome, userHome })
            Host.Delete(name);
    }

    private void End()
    {
        foreach (var name in new[] { folder, home, stockHome, userHome })
            End(name);
    }

    private static long Resident(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.WorkingSet64;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return 0;
        }
    }

    private static void End(string folder)
    {
        foreach (var pid in Processes(folder))
            try
            {
                using var process = Process.GetProcessById(pid);
                process.Kill();
                process.WaitForExit();
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                // Уже ушёл.
            }
    }

    /// <summary>JVM и демоны образа, которые завели эти сборки: их выдают папки в окружении.</summary>
    private static IEnumerable<int> Processes(string folder)
    {
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
            if (int.TryParse(Path.GetFileName(directory), out var pid) && pid != Environment.ProcessId)
            {
                var found = false;
                try
                {
                    var command = File.ReadAllText($"{directory}/cmdline");
                    found = Path.GetFileName(command.Split('\0')[0]) is "java" or "gradle-native" && (command.Contains(folder + "/", StringComparison.Ordinal) || File.ReadAllText($"{directory}/environ").Contains(folder + "\0", StringComparison.Ordinal));
                }
                catch (IOException)
                {
                    // Процесс кончился.
                }
                if (found)
                    yield return pid;
            }
    }
}

/// <summary>Случайные правки. Половину шагов другой worktree повторяет чужую правку: тогда ему есть что взять.</summary>
internal sealed partial class Series
{
    private string[] sources = [];

    public IEnumerable<Step> Random(int steps, int seed)
    {
        var random = new System.Random(seed);
        var module = subject.Edit[..subject.Edit.IndexOf("src/", StringComparison.Ordinal)];
        sources = [.. Host.Output("git", "-C", At("main"), "ls-files", "--", module + "src").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(f => Path.GetExtension(f) is ".java" or ".kt" or ".groovy" && !f.EndsWith("-info.java", StringComparison.Ordinal) && Path.GetExtension(f) == Path.GetExtension(subject.Edit))];
        foreach (var place in Places)
            Reset(place);
        var first = Check("feature", "first build");
        yield return first;
        if (first.Exit != 0)
            throw new Refusal($"{subject.Name}: первая сборка не удалась и у стока, сверять нечего\n{lastFailure}");
        Settle(120);
        yield return Check("fix-2", "first build with a built neighbour");
        yield return Check("main", "first build with built neighbours");
        Settle(120);
        string? broken = null;
        for (var i = 0; i < steps; i++)
        {
            Pause();
            var place = Places[random.Next(Places.Length)];
            if (broken is not null)
            {
                Host.Run("git", ["-C", At(broken), "checkout", "-q", "--", "."]);
                place = broken;
                broken = null;
                yield return Check(place, "the error is taken back");
                continue;
            }
            var file = random.Next(3) == 0 ? subject.Edit : sources[random.Next(sources.Length)];
            string action;
            switch (random.Next(10))
            {
                case 0 or 1 or 2:
                    Append(place, file, $"\n// {seed}.{i}\n");
                    action = $"comment in {file}";
                    break;
                case 3 or 4:
                    var name = $"Sfah{i}";
                    var package = Regex.Match(File.ReadAllText(Path.Combine(At(place), subject.Edit)), @"^package\s+([\w.]+)", RegexOptions.Multiline).Groups[1].Value;
                    var end = Path.GetExtension(subject.Edit) == ".kt" ? "" : ";";
                    File.WriteAllText(Path.Combine(At(place), Path.GetDirectoryName(subject.Edit)!, name + Path.GetExtension(subject.Edit)), $"package {package}{end}\n\nclass {name} {{\n}}\n");
                    action = $"new class {name}";
                    break;
                case 5:
                    Host.Run("git", ["-C", At(place), "clean", "-fdq", "--", module + "src"]);
                    Host.Run("git", ["-C", At(place), "checkout", "-q", "--", "."]);
                    action = "all edits are taken back";
                    break;
                case 6:
                    Append(place, subject.Edit, "\nclass {\n");
                    broken = place;
                    action = "a syntax error";
                    break;
                case 7:
                    foreach (var build in Host.Output("git", "-C", At(place), "ls-files", "--others", "--ignored", "--exclude-standard", "--directory").Split('\n').Where(d => d == "build/" || d.EndsWith("/build/", StringComparison.Ordinal)))
                        Host.Delete(Path.Combine(At(place), build));
                    action = "the outputs are deleted";
                    break;
                case 8 when Built(place, random) is { } output:
                    File.Delete(Path.Combine(At(place), output));
                    action = $"{output} is deleted";
                    break;
                default:
                    var script = new[] { "build.gradle.kts", "build.gradle" }.SelectMany(s => new[] { module + s, s }).FirstOrDefault(s => File.Exists(Path.Combine(At(place), s)));
                    if (script is null)
                        continue;
                    Append(place, script, $"\n// {seed}.{i}\n");
                    action = $"comment in {script}";
                    break;
            }
            yield return Check(place, action);
            if (broken is null && random.Next(2) == 0)
            {
                if (random.Next(2) == 0)
                    Settle(120);
                var other = Places.Where(p => p != place).ElementAt(random.Next(Places.Length - 1));
                Same(place, other);
                yield return Check(other, $"the same files as in {place}");
            }
        }
    }

    /// <summary>Случайный файл среди итогов сборки, кроме служебных.</summary>
    private string? Built(string place, System.Random random)
    {
        var files = Files(At(place), isEngine: true).Keys.Where(f => f.Contains("build/classes/", StringComparison.Ordinal) || f.Contains("build/libs/", StringComparison.Ordinal) || f.Contains("build/resources/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        return files.Length == 0 ? null : files[random.Next(files.Length)];
    }

    private void Append(string place, string file, string text)
    {
        var path = Path.Combine(At(place), file);
        // Файл могла убрать прежняя правка.
        if (File.Exists(path))
            File.AppendAllText(path, text);
    }

    private void Reset(string place)
    {
        Host.Run("git", ["-C", At(place), "checkout", "-q", "--", "."]);
        Host.Run("git", ["-C", At(place), "clean", "-xffdq"]);
    }

    /// <summary>Приводит исходники второго worktree к состоянию первого. Итоги сборки остаются его собственные.</summary>
    private void Same(string from, string to)
    {
        Host.Run("git", ["-C", At(to), "checkout", "-q", "--", "."]);
        Host.Run("git", ["-C", At(to), "clean", "-fdq"]);
        foreach (var name in Host.Output("git", "-C", At(from), "ls-files", "-z", "-mo", "--exclude-standard").Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct())
        {
            var (source, target) = (Path.Combine(At(from), name), Path.Combine(At(to), name));
            if (!File.Exists(source))
                File.Delete(target);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target, true);
            }
        }
    }

    /// <summary>Постоянная часть для sample: каждый шаг ставит ловушку, в которую попадает своя ошибка.</summary>
    public IEnumerable<Step> Traps()
    {
        var all = subject.Tasks;
        void Write(string place, string file, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(At(place), file))!);
            File.WriteAllText(Path.Combine(At(place), file), text);
        }
        void Answer(string place, string value) => Replace(place, "lib/src/main/java/lib/Numbers.java", @"return .*;", $"return {value};");
        foreach (var place in Places)
            Reset(place);
        yield return Check("feature", "first build", all);
        Settle(60);
        yield return Check("fix-2", "first build with a built neighbour", all);
        // О необъявленной переменной сток тоже не узнаёт, пока итог на месте. Зато без итога он выполнит задачу.
        variable["fix-2"] = "2";
        Host.Delete(Path.Combine(At("fix-2"), "app/build/surroundings"));
        yield return Check("fix-2", "another value of a variable", all);
        yield return Check("main", "first build with built neighbours", all);
        Answer("feature", "2");
        yield return Check("feature", "a line in another module", all);
        Pause();
        Answer("feature", "3");
        yield return Check("feature", "a line in another module, a waiting test process", all);
        Write("feature", "app/names.txt", "one\nthree\n");
        yield return Check("feature", "a file fewer in a folder", all);
        Write("fix-2", "app/names.txt", "one\nthree\n");
        yield return Check("fix-2", "a file fewer in a folder, a neighbour has it", all);
        Settle(60);
        Write("fix-2", "greeting.txt", "bye\n");
        yield return Check("fix-2", "a file read by the configuration", all);
        Write("feature", "greeting.txt", "bye\n");
        Settle(60);
        yield return Check("feature", "a file read by the configuration, a neighbour has it", all);
        yield return Check("feature", "the folder's name in the configuration", [.. all, "-Pfolder"]);
        Settle(60);
        yield return Check("fix-2", "the folder's name in the configuration, a neighbour has it", [.. all, "-Pfolder"]);
        Replace("feature", "buildSrc/src/main/java/traps/Launcher.java", "echo ", "echo -n ");
        yield return Check("feature", "the code of a task", all);
        yield return Check("fix-2", "the code of a task, a neighbour has a newer one", all);
        Same("feature", "fix-2");
        Settle(60);
        yield return Check("fix-2", "the code of a task, a neighbour has it", all);
        yield return Check("feature", "one test by a pattern", [":app:test", "--tests", "*Main*"]);
        yield return Check("feature", "one method by a pattern", [":app:test", "--tests", "*Test.is*tive"]);
        yield return Check("feature", "a pattern without tests", [":app:test", "--tests", "*NoSuch*"]);
        Write("feature", "app/src/main/resources/extra.properties", "x=1\n");
        yield return Check("feature", "a new resource", all);
        Answer("feature", "-3");
        yield return Check("feature", "a test fails", all);
        Answer("feature", "x");
        yield return Check("feature", "the code does not compile", all);
        Answer("feature", "4");
        yield return Check("feature", "the code is right again", [.. all, "-Pcoverage"]);
        Pause();
        // Длина класса тоже другая: jar переписывается на месте, и при прежней раскладке старое оглавление ещё годится.
        Answer("feature", "Integer.parseInt(\"5\") + Integer.bitCount(7)");
        yield return Check("feature", "a line in another module with coverage", [.. all, "-Pcoverage"]);
        foreach (var time in new[] { "", " again", " a third time" })
        {
            foreach (var build in new[] { "app/build", "lib/build", "build", "buildSrc/build" })
                Host.Delete(Path.Combine(At("feature"), build));
            yield return Check("feature", "the outputs are deleted" + time, all);
        }
        // Файл вне проекта, о котором никто не объявил. Два worktree дали один итог, затем файл меняется: третий обязан проверить сам.
        foreach (var place in Places)
            Host.Delete(Path.Combine(At(place), "app/build"));
        var outside = Path.Combine(folder, "outside.txt");
        File.WriteAllText(outside, "one\n");
        yield return Check("feature", "checks that read a file outside", [":app:outside"]);
        yield return Check("fix-2", "checks that read a file outside, a neighbour ran them", [":app:outside"]);
        Settle(60);
        File.WriteAllText(outside, "two\n");
        yield return Check("main", "the file outside has changed, two neighbours ran the checks", [":app:outside"]);
        // Без кэша сборки сток выполнил бы их и после удаления итогов.
        File.WriteAllText(outside, "three\n");
        Host.Delete(Path.Combine(At("main"), "app/build"));
        yield return Check("main", "the same without a build cache", [":app:outside", "--no-build-cache"]);
        foreach (var place in Places)
            Host.Delete(Path.Combine(At(place), "app/build"));
        yield return Check("feature", "a task that does not exist", ["nothing"]);
        yield return Check("feature", "an option that does not exist", ["--nothing"]);
    }

    private void Replace(string place, string file, string pattern, string text)
    {
        var path = Path.Combine(At(place), file);
        var old = File.ReadAllText(path);
        var changed = new Regex(pattern).Replace(old, text, 1);
        if (changed == old)
            throw new Refusal($"{file}: нечего менять по «{pattern}»");
        File.WriteAllText(path, changed);
    }
}

/// <summary>Ошибки, посаженные в движок: сверка с ловушками обязана заметить каждую.</summary>
internal static class Bugs
{
    public static void Find(string[] names, string target)
    {
        var subject = Subject.All().Single(s => s.Name == "traps");
        List<string> rows = ["bug\twhat\tfound_at\tdifference"];
        foreach (var (name, bug) in JsonNode.Parse(File.ReadAllText(Host.At("gradle/engine/bugs.json")))!.AsObject().Where(b => names.Length == 0 || names.Contains(b.Key)))
        {
            Host.Run("dotnet", ["run", "--file", Host.At("gradle/engine/build.cs"), "--", "bug", name]);
            using var series = new Series(subject, Pins.Engine + "-bug");
            var found = series.Traps().FirstOrDefault(row => row.Difference != "");
            rows.Add($"{name}\t{bug!["what"]}\t{found?.Action ?? "-"}\t{found?.Difference ?? "NOT FOUND"}");
            Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {rows[^1]}");
        }
        File.WriteAllLines(target, rows);
        if (rows.Any(r => r.EndsWith("NOT FOUND", StringComparison.Ordinal)))
            throw new Refusal("сверка заметила не все ошибки");
    }
}
