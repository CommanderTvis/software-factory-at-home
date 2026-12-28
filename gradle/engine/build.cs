#!/usr/bin/env dotnet
// Собирает Gradle с патчами движка: стоковая установка плюс два jar в lib/sfah, которые стоят в class path первыми.
//
//   mise run gradle:build            собрать <работа>/engine
//   mise run gradle:build -- save    записать правки рабочей папки в patches/gradle/engine.patch
//   mise run gradle:build -- overlay вер папка   только свои файлы движка, без Gradle: то, что кладётся в выпуск
//   mise run gradle:build -- bug имя [файл] собрать <работа>/engine-bug с ошибкой из bugs.json или другого файла: на таких проверяется сама сверка
//
// Исходники с патчем лежат в <работа>/patched: правка там пропадёт, если не станет патчем.
#:include lib/Work.cs
#:include ../../scripts/lib/Options.cs

using System.Text.Json.Nodes;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:build -- [--version вер] [save | bug имя | check вер... | overlay вер папка]", ["--version"]);
    var version = options["--version"] ?? Pins.GradleVersion;
    switch (options.Rest.FirstOrDefault() ?? "all")
    {
        case "all": Engine.Build(version); break;
        case "save": Engine.Save(version); break;
        case "bug": Engine.Build(version, options.Rest.ElementAtOrDefault(1) ?? throw new Refusal("какая ошибка?"), options.Rest.ElementAtOrDefault(2) ?? "gradle/engine/bugs.json"); break;
        case "check": Engine.CheckVersions(options.Rest.Skip(1).ToArray()); break;
        case "overlay" when options.Rest is [_, var one, var target]: Engine.Overlay(one, Path.GetFullPath(target)); break;
        case var step: throw new Refusal($"нет шага {step}");
    }
});

internal static class Engine
{
    /// <summary>Серия версий с одним патчем: 9.9 и так далее. Патч новой версии сначала пробует ближайшую серию.</summary>
    private static string Line(string version) => (string?)Pins.Versions[version]?["line"] ?? string.Join('.', version.Split('.')[..2]);
    private static string Patched(string version) => Path.Combine(Pins.Work, version == Pins.Primary ? "patched" : $"patched-{version}");
    private static string Patch(string version) =>
        Host.At(Line(version) == Line(Pins.Primary) ? "gradle/engine/patches/gradle/engine.patch" : $"gradle/engine/patches/gradle/engine-{Line(version)}.patch");
    private static string Home(string version) => Pins.EngineFor(version);

    /// <summary>
    /// Свои классы. В compat/{серия} лежат замены файлов, которым эта серия не подходит: путь тот же, что в java или plugins.
    /// Замена годится и более старым сериям, пока у них нет своей.
    /// </summary>
    private static IEnumerable<string> Own(string version, string folder)
    {
        var files = Sources(Host.At("gradle/engine/" + folder));
        var line = Version.Parse(Line(version));
        foreach (var special in Directory.GetDirectories(Host.At("gradle/engine/compat")).Select(d => (Folder: Path.Combine(d, folder), Line: Version.Parse(Path.GetFileName(d))))
            .Where(d => d.Line >= line && Directory.Exists(d.Folder)).OrderByDescending(d => d.Line))
            foreach (var (name, file) in Sources(special.Folder))
                files[name] = file;
        return files.Values;

        static SortedDictionary<string, string> Sources(string root) =>
            new(Directory.EnumerateFiles(root, "*.java", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(root, f)), StringComparer.Ordinal);
    }

    private static readonly (string, string)[] Clean = [("JAVA_TOOL_OPTIONS", ""), ("_JAVA_OPTIONS", ""), ("LC_ALL", "C.UTF-8")];

    /// <summary>Самая старая Java, на которой работает демон этой версии.</summary>
    private static string Java(string program) => Path.Combine(Pins.Jdk("17"), "bin", program);

    private static string Module(string source) => source[..source.IndexOf("/src/main/", StringComparison.Ordinal)].Split('/')[^1];

    private static IEnumerable<string> Jars(string folder) => Directory.EnumerateFiles(folder, "*.jar").Order(StringComparer.Ordinal);

    /// <summary>Какой патч лежит в папке исходников.</summary>
    private static string Applied(string version) => Path.Combine(Patched(version), ".git", "sfah-patch");

    private static string Sum(string file) => File.Exists(file) ? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))) : "";

    /// <summary>Готовая папка заменяется, только если патч с тех пор другой, а незаписанных правок в ней нет.</summary>
    private static void Sources(string version)
    {
        var patched = Patched(version);
        if (Directory.Exists(patched))
        {
            if (File.Exists(Applied(version)) && File.ReadAllText(Applied(version)) == Sum(Patch(version)))
                return;
            // Наложенный патч лежит в индексе, поэтому правка руками видна как отличие от индекса или как новый файл.
            if (Host.Output("git", "-C", patched, "diff", "--name-only") + Host.Output("git", "-C", patched, "ls-files", "-o", "--exclude-standard") is { Length: > 0 } edited)
                throw new Refusal($"патч {Path.GetRelativePath(Host.Root, Patch(version))} новее папки {patched}, а в ней есть незаписанные правки:\n{edited}");
            Host.Delete(patched);
        }
        var draft = patched + ".new";
        Host.Delete(draft);
        Host.Copy(Pins.GradleSourcesFor(version), draft);
        (string, string)[] noGitConfig = [("GIT_CONFIG_GLOBAL", "/dev/null"), ("GIT_CONFIG_SYSTEM", "/dev/null")];
        Host.Run("git", ["-C", draft, "init", "-q"], noGitConfig);
        Host.Run("git", ["-C", draft, "add", "-A"], noGitConfig);
        Host.Run("git", ["-C", draft, "-c", "user.name=sfah", "-c", "user.email=sfah@localhost", "commit", "-q", "-m", "base"], noGitConfig);
        var patch = Patch(version);
        if (File.Exists(patch))
            Host.Run("git", ["-C", draft, "apply", "--index", patch]);
        Directory.Move(draft, patched);
        File.WriteAllText(Applied(version), Sum(patch));
    }

    public static void Save(string version)
    {
        var patched = Patched(version);
        var patch = Patch(version);
        Host.Run("git", ["-C", patched, "add", "-A"]);
        var diff = Host.Output("git", "-C", patched, "diff", "--cached", "--no-color", "--full-index");
        File.WriteAllText(patch, diff);
        File.WriteAllText(Applied(version), Sum(patch));
        Console.WriteLine($"{diff.Split('\n').Count(l => l.StartsWith("diff --git", StringComparison.Ordinal))} файлов в {Path.GetRelativePath(Host.Root, patch)}");
    }

    /// <summary>
    /// Компилируются только изменённые файлы, остальные классы берутся из закреплённого архива. Kotlin идёт первым и видит исходники Java,
    /// имя модуля у него то же, что у стока: от него зависят имена методов internal.
    /// </summary>
    public static void Build(string version, string? bug = null, string bugs = "gradle/engine/bugs.json")
    {
        var patched = Patched(version);
        var home = bug is null ? Home(version) : Home(version) + "-bug";
        var gradle = Pins.GradleFor(version);
        Sources(version);
        Host.Run("git", ["-C", patched, "add", "-A"]);
        var changed = Host.Output("git", "-C", patched, "diff", "--cached", "--name-only", "--diff-filter=AM").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var classes = Path.Combine(Pins.Work, Path.GetFileName(Home(version)) + (bug is null ? "-classes" : "-bug-classes"));
        Host.Delete(classes);
        var planted = bug is null ? null : JsonNode.Parse(File.ReadAllText(Host.At(bugs)))![bug] ?? throw new Refusal($"нет ошибки {bug} в {bugs}");
        string? Place(string name) => (string?)planted?[name] is { } place ? Host.At(place.Replace("patched:", patched + "/")) : null;
        var victim = Place("file");
        // В старых версиях это же место в другом файле.
        if (!File.Exists(victim))
            victim = Place("file-older") ?? victim;
        // Файл с ошибкой собирается из копии, сам исходник не меняется.
        string Source(string file)
        {
            if (file != victim)
                return file;
            var (text, from) = (File.ReadAllText(file), (string)planted!["from"]!);
            if (text.Split(from).Length != 2)
                throw new Refusal($"{bug}: в {file} должно быть ровно одно место «{from}»");
            var copy = Path.Combine(Directory.CreateDirectory(Path.Combine(classes, "bug")).FullName, Path.GetFileName(file));
            File.WriteAllText(copy, text.Replace(from, (string)planted["to"]!));
            return copy;
        }
        // Эти модули работают в рабочих процессах, у проекта на Java 8 — на ней.
        string[] workerModules = ["worker-main", "testing-base-infrastructure"];
        var workers = changed.Where(f => workerModules.Contains(Module(f))).ToArray();
        var java = changed.Except(workers).Where(f => f.EndsWith(".java", StringComparison.Ordinal)).ToArray();
        var kotlin = changed.Where(f => f.EndsWith(".kt", StringComparison.Ordinal)).ToArray();
        if (changed.Length != java.Length + kotlin.Length + workers.Length)
            throw new Refusal("патчи поддерживаются только к файлам Java и Kotlin");
        string[] lib = [.. Jars(Path.Combine(gradle, "lib")), .. Jars(Path.Combine(gradle, "lib", "plugins")), .. Jars(Path.Combine(gradle, "lib", "agents"))];
        // Эти аннотации нужны только компилятору, а в Gradle 8 их ещё нет.
        string[] seen = lib.Any(j => Path.GetFileName(j).StartsWith("jspecify-", StringComparison.Ordinal)) ? lib
            : [.. lib, .. Jars(Path.Combine(Pins.GradleFor(Pins.Primary), "lib")).Where(j => Path.GetFileName(j).StartsWith("jspecify-", StringComparison.Ordinal))];
        // Язык Kotlin тот же, что в сборке самого Gradle этой версии.
        string[] language = Old(version) ? ["-language-version", "1.8", "-api-version", "1.8"] : ["-Xcontext-parameters"];
        string Jar(string module) => lib.Single(j => Path.GetFileName(j) == $"gradle-{module}-{version}.jar");
        bool InPlugins(string source) => Path.GetFileName(Path.GetDirectoryName(Jar(Module(source))))! == "plugins";
        // Для демона два jar по числу загрузчиков: модули из lib/plugins ядру не видны.
        var core = Classes("core", [], [], [.. java.Where(f => !InPlugins(f)).Select(f => Source(Path.Combine(patched, f))), .. Own(version, "java").Select(Source)]);
        if (kotlin.FirstOrDefault(f => !InPlugins(f)) is { } early)
            throw new Refusal($"{early}: Kotlin в ядре не собирается");
        var plugins = Classes("plugins", [core], kotlin, [.. java.Where(InPlugins).Select(f => Source(Path.Combine(patched, f))), .. Own(version, "plugins").Select(Source)]);

        var forked = Classes("workers", [], [], [.. workers.Select(f => Source(Path.Combine(patched, f)))], "8");
        File.Copy(Host.At("gradle/engine/workers/sfah-worker-classes.txt"), Path.Combine(forked, "sfah-worker-classes.txt"));

        string Classes(string name, string[] before, string[] kotlin, string[] java, string release = "17")
        {
            var output = Path.Combine(classes, name);
            Directory.CreateDirectory(output);
            // Файлом, а не строкой: иначе сообщение об ошибке тонет в сотнях путей.
            var path = Path.Combine(classes, name + ".path");
            File.WriteAllText(path, $"-cp {string.Join(':', [output, .. before, .. seen])}\n");
            foreach (var module in kotlin.GroupBy(Module))
                Host.Run(Java("java"), ["-Xmx1g", "-cp", string.Join(':', lib.Where(j => Path.GetFileName(j) is var n && (n.StartsWith("kotlin", StringComparison.Ordinal) || n.StartsWith("annotations", StringComparison.Ordinal) || n.StartsWith("trove4j", StringComparison.Ordinal)))),
                    "org.jetbrains.kotlin.cli.jvm.K2JVMCompiler", "-no-stdlib", "-no-reflect", "-nowarn", "-jvm-target", "17", "-java-parameters", "-module-name", $"org.gradle_{module.Key}",
                    $"-Xfriend-paths={Jar(module.Key)}", .. language, "-Xjsr305=ignore", "-Xjspecify-annotations=ignore", "-Xlambdas=class", "-Xsam-conversions=class", $"@{path}", "-d", output,
                    .. module.Select(f => Source(Path.Combine(patched, f))), .. java], Clean);
            Host.Run(Java("javac"), ["-nowarn", "-Xlint:none", "-proc:none", "-parameters", "-g", "--release", release, $"@{path}", "-d", output, .. java], Clean);
            Host.Delete(Path.Combine(output, "META-INF"));
            return output;
        }

        // Установка из жёстких ссылок (или клонов APFS на macOS): jar те же, что у стока, места на диске они не занимают.
        var draft = home + ".new";
        Host.Delete(draft);
        // Копируется содержимое, а не сама папка: будь она ссылкой, запись попала бы в стоковый Gradle.
        Directory.CreateDirectory(draft);
        Host.Run("cp", [OperatingSystem.IsMacOS() ? "-cR" : "-al", gradle + "/.", draft]);
        var own = Directory.CreateDirectory(Path.Combine(draft, "lib", "sfah")).FullName;
        foreach (var (name, content) in new[] { ("patched.jar", core), ("patched-plugins.jar", plugins), ("patched-workers.jar", forked) })
            Host.Run(Java("jar"), ["--create", "--no-manifest", "--date=2000-01-01T00:00:00Z", "--file", Path.Combine(own, name), "-C", content, "."], Clean);
        if (!OperatingSystem.IsWindows())
            Script(Path.Combine(draft, "bin", "gradle"), version);
        // Скрипт из установки выполняется раньше настроек сборки, поэтому загрузчик действует и на плагины.
        File.Copy(Host.At("gradle/engine/init/sfah.gradle"), Path.Combine(draft, "init.d", "sfah.gradle"));
        Host.Delete(home);
        Directory.Move(draft, home);
        Console.WriteLine($"{home}: изменённых файлов {changed.Length}");
    }

    /// <summary>
    /// Наши jar, скрипт запуска, скрипт загрузчика зависимостей и список размеров стоковых jar, против которых они собраны. Установку из них и Gradle, который уже есть
    /// на машине, складывает src/gradle/install.rs. Промежуточное для неглавной версии убирается: оно занимает полгигабайта.
    /// </summary>
    public static void Overlay(string version, string target)
    {
        string[] temporary = version == Pins.Primary ? [] : [.. new[] { Patched(version), Home(version), Home(version) + "-classes", Path.Combine(Pins.Work, $"gradle-{version}"), Path.Combine(Pins.Work, "src", $"gradle-{version}") }.Where(f => !Directory.Exists(f))];
        Build(version);
        Host.Delete(target);
        Directory.CreateDirectory(target);
        var home = Home(version);
        foreach (var jar in Jars(Path.Combine(home, "lib", "sfah")))
            File.Copy(jar, Path.Combine(target, Path.GetFileName(jar)));
        File.Copy(Path.Combine(home, "bin", "gradle"), Path.Combine(target, "gradle"));
        File.Copy(Path.Combine(home, "init.d", "sfah.gradle"), Path.Combine(target, "sfah.gradle"));
        var gradle = Pins.GradleFor(version);
        File.WriteAllLines(Path.Combine(target, "stock"), Directory.EnumerateFiles(Path.Combine(gradle, "lib"), "*.jar", SearchOption.AllDirectories)
            .Append(Path.Combine(gradle, "bin", "gradle"))
            .Select(f => $"{new FileInfo(f).Length} {Path.GetRelativePath(gradle, f)}").Order(StringComparer.Ordinal));
        File.WriteAllText(Path.Combine(target, "id"), Host.Hash(target, Host.Files(target))[..12]);
        foreach (var folder in temporary)
            Host.Delete(folder);
    }

    /// <summary>Проверяет наложение патча и компиляцию на списке версий Gradle; промежуточные файлы убирает.</summary>
    public static void CheckVersions(string[] versions)
    {
        if (versions.Length == 0)
            versions = [.. Pins.Versions.Select(v => v.Key)];
        List<(string Version, string Status, string Detail)> results = [];
        foreach (var version in versions)
        {
            Console.WriteLine($"=== checking Gradle {version} ===");
            try
            {
                if (version != Pins.Primary)
                {
                    Host.Delete(Patched(version));
                    Host.Delete(Home(version));
                }
                Build(version);
                results.Add((version, "OK", "patch applied and compiled"));
            }
            catch (Exception error)
            {
                var msg = error.Message.Split('\n').FirstOrDefault()?.Trim() ?? error.GetType().Name;
                results.Add((version, "FAIL", msg));
                Console.Error.WriteLine($"FAIL {version}: {msg}");
            }
            finally
            {
                if (version != Pins.Primary)
                {
                    Host.Delete(Patched(version));
                    Host.Delete(Patched(version) + ".new");
                    Host.Delete(Path.Combine(Pins.Work, $"engine-{version}-classes"));
                }
            }
        }
        Console.WriteLine("\nVersion\tStatus\tDetail");
        foreach (var (v, s, d) in results)
            Console.WriteLine($"{v}\t{s}\t{d}");
    }

    /// <summary>Gradle 8 и старше.</summary>
    private static bool Old(string version) => int.Parse(version.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture) < 9;

    /// <summary>Скрипт запуска клиента: классы патча впереди и свой реестр демонов. Переменная реестра в сборку не попадает.</summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void Script(string file, string version)
    {
        var text = File.ReadAllText(file);
        var mode = File.GetUnixFileMode(file);
        // Перед -jar у Gradle 8.14 стоит ещё пустой -classpath, а прежние запускают класс из -classpath.
        var start = text.IndexOf("set -- \\\n        \"-Dorg.gradle.appname=$APP_BASE_NAME\"", StringComparison.Ordinal);
        const string End = "        \"$@\"\n";
        var end = start < 0 ? -1 : text.IndexOf(End, start, StringComparison.Ordinal) + End.Length;
        const string Main = "        org.gradle.launcher.GradleMain \\\n";
        var jar = text.Contains(Main) ? Main : $"        -jar \"$APP_HOME/lib/gradle-gradle-cli-main-{version}.jar\" \\\n";
        if (end < start + End.Length || !text[start..end].Contains(jar))
            throw new Refusal($"{file}: не найдена строка запуска");
        var stock = text[start..end];
        var patched = stock.Replace(jar, $"        \"-Dorg.gradle.daemon.registry.base=${{SFAH_GRADLE_REGISTRY:?start it with sfah gradle}}\" \\\n        --enable-native-access=ALL-UNNAMED -cp \"$APP_HOME/lib/sfah/patched.jar:$APP_HOME/lib/gradle-gradle-cli-main-{version}.jar\" org.gradle.launcher.GradleMain \\\n");
        // Gradle 8 работает и на Java 8, а классы патча собраны для 17: на старой Java это обычный Gradle.
        if (Old(version))
            patched = $$"""
                sfah_java=$( sed -n 's/^JAVA_VERSION="\([0-9]*\).*/\1/p' "${JAVACMD%/bin/java}/release" 2>/dev/null )
                [ -n "$sfah_java" ] || sfah_java=$( "$JAVACMD" -version 2>&1 | sed -n 's/.* version "\([0-9]*\).*/\1/p' )
                if [ "${sfah_java:-0}" -ge 17 ]
                then
                {{patched}}else
                {{stock}}fi

                """;
        text = text[..start] + patched + "unset SFAH_GRADLE_REGISTRY\n" + text[end..];
        // Жёсткая ссылка на стоковый файл рвётся, сам он не меняется.
        File.Delete(file);
        File.WriteAllText(file, text);
        File.SetUnixFileMode(file, mode);
    }
}
