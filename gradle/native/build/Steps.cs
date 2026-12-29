// Шаги сборки Gradle для образа.

internal static partial class Build
{
    /// <summary>Какую версию Gradle собирать в образ. Другую поддержанную движком, от 9.1 (первая на Java 25), задаёт SFAH_GRADLE_VERSION, как у gradle:build.</summary>
    private static string Version => Environment.GetEnvironmentVariable("SFAH_GRADLE_VERSION") is { Length: > 0 } version ? version : Pins.GradleVersion;

    private static string Classes => Path.Combine(Pins.Work, "patched", "classes");

    /// <summary>Рабочая папка движка: его установка — основа образа.</summary>
    private static string EngineWork => Path.Combine(Pins.Work, "engine");

    /// <summary>Установка движка (gradle/engine) плюс lib/native/patched.jar, который стоит в class path первым.</summary>
    public static string Home => Path.Combine(Pins.Work, "dist", $"gradle-{Version}");

    /// <summary>Все jar установки в порядке поиска: патчи, ядро, модули плагинов. Повторяются в них только package-info.</summary>
    public static string[] ClassPath(string home) =>
    [
        // patched-workers.jar нужен только рабочим процессам, они запускаются на JVM.
        .. Jars(Path.Combine(home, "lib", "native")), .. Jars(Path.Combine(home, "lib", "sfah")).Where(j => Path.GetFileName(j) != "patched-workers.jar"), .. Jars(Path.Combine(home, "lib")), .. Jars(Path.Combine(home, "lib", "plugins")),
    ];

    private static IEnumerable<string> Jars(string folder) => Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.jar").Order(StringComparer.Ordinal) : [];

    private static string Java(string program) => Path.Combine(Pins.LabsJdk, "bin", program);

    public static void Save()
    {
        // В клоне форка патчи лежат незакоммиченными поверх закреплённого коммита.
        Host.Run("git", ["-C", GraalSources, "add", "-A", "substratevm/src"]);
        var diff = Host.Output("git", "-C", GraalSources, "diff", "--cached", "--no-color", "--full-index", (string)Pins.All["graal"]!["commit"]!);
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Host.At("gradle/native/patches/graal")).FullName, "gradle.patch"), diff);
        Console.WriteLine($"{diff.Split('\n').Count(l => l.StartsWith("diff --git", StringComparison.Ordinal))} файлов в patches/graal/gradle.patch");
    }

    /// <summary>
    /// Собирает движок и дополняет его классами, которые Gradle меняет при загрузке модулей: у образа такого загрузчика нет.
    /// Патчи к самому Gradle лежат у движка, второго набора нет.
    /// </summary>
    public static void Install()
    {
        Host.Run("dotnet", ["run", "--file", Host.At("gradle/engine/build.cs"), "--", "all"], [("SFAH_GRADLE_WORK", EngineWork), ("SFAH_GRADLE_VERSION", Version)]);
        Host.Delete(Home);
        Directory.CreateDirectory(Path.GetDirectoryName(Home)!);
        // Папка основной версии движка без номера.
        Host.Copy(Path.Combine(EngineWork, Version == Pins.GradleVersion ? "engine" : $"engine-{Version}"), Home);
        Host.Delete(Classes);
        Directory.CreateDirectory(Classes);
        var jars = string.Join(Path.PathSeparator, [.. ClassPath(Home), .. Jars(Path.Combine(Home, "lib", "agents"))]);
        Host.Run(Java("javac"), ["-nowarn", "-Xlint:none", "-proc:none", "-cp", jars, "-d", Classes, Host.At("gradle/native/java/prepare/Prepare.java")], Clean);
        Host.Run(Java("java"), ["-cp", $"{Classes}{Path.PathSeparator}{jars}", "Prepare", Classes], Clean);
        File.Delete(Path.Combine(Classes, "Prepare.class"));
        var native = Directory.CreateDirectory(Path.Combine(Home, "lib", "native")).FullName;
        Host.Run(Java("jar"), ["--create", "--no-manifest", "--date=2000-01-01T00:00:00Z", "--file", Path.Combine(native, "patched.jar"), "-C", Classes, "."], Clean);
        Console.WriteLine(Home);
    }

    /// <summary>Параметры JVM этой машины напечатали бы лишнее в вывод и изменили бы сборку.</summary>
    private static readonly (string, string)[] Clean = [("JAVA_TOOL_OPTIONS", ""), ("_JAVA_OPTIONS", ""), ("LC_ALL", "C.UTF-8")];

    /// <summary>GraalVM из форка, собранный mx.</summary>
    private static string Graal => Directory.EnumerateDirectories(Path.Combine(GraalSources, "sdk", "mxbuild"), "GRAALVM_*_STAGE1", SearchOption.AllDirectories)
        .SelectMany(Directory.EnumerateDirectories).FirstOrDefault(d => File.Exists(Path.Combine(d, "bin", "native-image"))) ?? throw new Refusal("GraalVM ещё не собран: mise run gradle:native:build -- graal");

    /// <summary>Клон форка. Другое место задаёт SFAH_GRAAL.</summary>
    private static string GraalSources => Environment.GetEnvironmentVariable("SFAH_GRAAL") is { Length: > 0 } sources ? sources : Path.Combine(Pins.Work, "graal", "graal");

    /// <summary>Команда sfah этого репозитория.</summary>
    private static string Program => Host.At("target/release/sfah") is var program && File.Exists(program) ? program : throw new Refusal("нужна команда sfah: mise run build");

    /// <summary>Один список на все версии Gradle: имена, которых в версии нет, сборка образа пропускает.</summary>
    private static string ClassList => Host.At("gradle/native/classes.txt");

    /// <summary>Установка с образом: bin/gradle-native — образ, bin/gradle — движок на JVM для сборок, которым нужен другой JDK.</summary>
    public static string Image => Path.Combine(Pins.Work, "image", $"gradle-{Version}");

    /// <summary>Собирает закреплённый коммит форка с патчами из patches/graal. Меняет только свой клон.</summary>
    public static void GraalVm()
    {
        var mx = Path.Combine(Pins.Work, "graal", "mx");
        foreach (var (folder, pin) in new[] { (mx, "mx"), (GraalSources, "graal") })
            if (!Directory.Exists(folder))
            {
                Host.Run("git", ["init", "-q", folder]);
                Host.Run("git", ["-C", folder, "fetch", "-q", "--depth", "1", (string)Pins.All[pin]!["url"]!, (string)Pins.All[pin]!["commit"]!]);
                Host.Run("git", ["-C", folder, "-c", "advice.detachedHead=false", "checkout", "-q", "FETCH_HEAD"]);
                foreach (var patch in pin == "graal" ? Directory.GetFiles(Host.At("gradle/native/patches/graal"), "*.patch").Order(StringComparer.Ordinal).ToArray() : [])
                    Host.Run("git", ["-C", folder, "apply", "--index", patch]);
            }
        // Maven Central отвечает этой машине отказом 429, а это его официальное зеркало.
        Host.Run(Path.Combine(mx, "mx"), ["--java-home", Pins.LabsJdk, "--native-images=lib:native-image-agent", "build"],
            [.. Clean, ("MX_MAVEN_REPO_URLS", "https://maven-central.storage-download.googleapis.com/maven2/")], Path.Combine(GraalSources, "substratevm"));
    }

    /// <summary>
    /// Какие классы Gradle и JDK загружаются в сборках: они и будут скомпилированы в образ. Список снимается с той же установки на JVM,
    /// поэтому имён плагинов в нём нет. Классы плагинов и скриптов отбрасываются: их образ загружает во время работы.
    /// </summary>
    public static void TrainClasses()
    {
        var logs = Path.Combine(Pins.Work, "image", "class-load");
        Host.Delete(logs);
        Directory.CreateDirectory(logs);
        Runner.PrepareHome(Runner.UserHome);
        var home = Path.Combine(Pins.Work, "image", "train-home");
        // Удаляются только в начале: после остановки демона рядом ещё дописывается его AOT-кэш.
        var states = Path.Combine(Pins.Work, "image", "train-sfah");
        Host.Delete(states);
        foreach (var name in new[] { "empty", "library", "java", "service", "boot", "java-modules", "kotlin-modules" })
        {
            var project = Project.All()[name];
            project.Prepare(2);
            Runner.Ready(project);
            // Домашняя папка каждый раз новая, из прежней только скачанное: иначе скрипты сборки взялись бы из кэша готовыми, и их компиляторов в списке не было бы.
            Host.Delete(home);
            Runner.PrepareHome(home);
            Host.Run("cp", ["-a", "--reflink=auto", Path.Combine(Runner.UserHome, "caches", "modules-2"), Directory.CreateDirectory(Path.Combine(home, "caches")).FullName]);
            // Новая и папка sfah: демон, взявший классы из AOT-кэша, не назвал бы их jar.
            var state = Path.Combine(states, name);
            // Сборки идут через вход движка в двух worktree: в список попадают и перенос настройки, и повторное использование задач.
            void Build(int worktree, string[] tasks)
            {
                string log(string process) => $"-Xlog:class+load:file={logs}/{process}-%p.log";
                List<string> arguments = ["--offline", "--console=plain", "--no-scan", "--build-cache", "--configuration-cache", $"-Dorg.gradle.jvmargs=-Xmx2g {log("daemon")}"];
                if (project.Url is not null)
                    arguments.AddRange(["-I", Host.At("kotlin/gradle/repositories.init.gradle"), "-I", Host.At("gradle/native/repositories.init.gradle")]);
                Host.Run(Program, ["gradle", .. arguments, .. tasks],
                    [("GRADLE_USER_HOME", home), ("SFAH_HOME", state), ("SFAH_GRADLE_DIST", Home), ("JAVA_HOME", Pins.LabsJdk), ("JAVA_OPTS", log("client")), ("JAVA_TOOL_OPTIONS", ""), ("_JAVA_OPTIONS", "")], project.At(worktree));
            }
            // Зависимости уже скачал замер, задача tasks захотела бы и другие.
            Build(1, ["help"]);
            Build(1, project.Url is null ? ["tasks"] : ["help", "-q"]);
            Build(1, project.Tasks);
            Build(2, project.Tasks);
            if (project.File is not null)
                project.Edit(2, 1);
            Build(2, project.Tasks);
            // Доказательство переносимости настройки идёт в простое.
            Thread.Sleep(TimeSpan.FromSeconds(20));
            Build(1, project.Tasks);
            Host.Run(Program, ["gradle", "--stop"], [("GRADLE_USER_HOME", home), ("SFAH_HOME", state), ("SFAH_GRADLE_DIST", Home), ("JAVA_HOME", Pins.LabsJdk), ("JAVA_TOOL_OPTIONS", ""), ("_JAVA_OPTIONS", "")], project.At(1));
        }
        Host.Delete(home);
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var log in Directory.EnumerateFiles(logs))
            foreach (var line in File.ReadLines(log))
            {
                if (Loaded(line, source => source.Contains(Home + "/", StringComparison.Ordinal)) is { } name)
                    names.Add(name);
            }
        if (names.Count < 5000)
            throw new Refusal($"{ClassList}: в журналах только {names.Count} классов");
        File.WriteAllLines(ClassList, names);
        Console.WriteLine($"{names.Count} классов в {ClassList}");
    }

    /// <summary>Имя класса из строки журнала, если он из нужного места или из JDK. java.base попадает в образ целиком и без списка.</summary>
    private static string? Loaded(string line, Func<string, bool> ours)
    {
        // [0.123s][info][class,load] org.gradle.Имя source: jar:file:/…  или  source: jrt:/модуль. У скрытых классов в имени адрес.
        var parts = line[(line.IndexOf("load] ", StringComparison.Ordinal) + 6)..].Split(" source: ");
        return parts.Length == 2 && !parts[0].Contains('/') && !parts[0].Contains("$$Lambda", StringComparison.Ordinal)
            && (ours(parts[1]) || parts[1].StartsWith("jrt:/", StringComparison.Ordinal) && parts[1] != "jrt:/java.base") ? parts[0] : null;
    }

    private static readonly string[] Opens =
    [
        // То же, что JpmsConfiguration.forDaemonProcesses даёт демону на JVM.
        "java.base/java.lang", "java.base/java.lang.invoke", "java.base/java.util", "java.prefs/java.util.prefs", "java.base/java.nio.charset", "java.base/java.net",
        "java.base/java.util.concurrent", "java.base/java.util.concurrent.atomic", "java.xml/javax.xml.namespace", "java.base/java.time",
    ];

    /// <summary>Сборщику образа — не больше 13 ГБ вместе с памятью вне кучи: иначе он роняет всю машину, а не себя.</summary>
    private static void LimitMemory()
    {
        const string root = "/sys/fs/cgroup/memory", group = root + "/sfah-native-image";
        if (!File.Exists(root + "/memory.limit_in_bytes") || Environment.UserName != "root")
            return;
        Directory.CreateDirectory(group);
        File.WriteAllText(group + "/memory.limit_in_bytes", "13G");
        File.WriteAllText(group + "/memory.max_usage_in_bytes", "0");
        File.WriteAllText(group + "/cgroup.procs", $"{Environment.ProcessId}");
    }

    /// <summary>Собирает образ Gradle.</summary>
    /// <param name="quick">-Ob: быстрая сборка с менее оптимизированным кодом, чтобы искать ошибки, а не мерить.</param>
    /// <param name="symbols">Имена функций и указатели кадров для perf и gdb, снимки кучи.</param>
    public static void NativeImage(bool quick, bool symbols = false)
    {
        var jars = ClassPath(Home);
        var feature = CompileFeature();
        Host.Delete(Image);
        Host.Copy(Home, Image);
        Directory.CreateSymbolicLink(Path.Combine(Image, "jdk"), Pins.LabsJdk);
        Directory.CreateDirectory(ProgramsFolder);
        Directory.CreateSymbolicLink(Path.Combine(Image, "programs"), ProgramsFolder);
        Compile(Path.Combine(Image, "bin", "gradle-native"), "org.gradle.launcher.NativeMain", [.. jars, feature], ClassList, quick,
        [
            // Старые версии компилятора Kotlin несут настройки JLine, а файлов, на которые те ссылаются, в перепакованном jar нет.
            "--exclude-config", @".*kotlin-compiler-embeddable.*\.jar", "META-INF/native-image/.*",
            .. symbols ? ["-H:-DeleteLocalSymbols", "-H:+PreserveFramePointer", "--enable-monitoring=heapdump"] : Array.Empty<string>(),
            "--features=GradleFeature", "--initialize-at-build-time=HomeHook,ServicesHook,Profile",
            .. Opens.Select(o => $"--add-opens={o}=ALL-UNNAMED"), "--add-exports=java.base/jdk.internal.module=ALL-UNNAMED", "--add-exports=java.base/jdk.internal.access=ALL-UNNAMED", "--add-exports=jdk.compiler/com.sun.tools.javac.api=ALL-UNNAMED", "--add-exports=jdk.compiler/com.sun.tools.javac.util=ALL-UNNAMED",
        ]);
    }

    /// <summary>Что обязано лежать рядом с образом: лицензии частей, наши патчи к GraalVM и адрес его исходников (раздел README о выпуске).</summary>
    private static void Licences(string folder)
    {
        File.Copy(Path.Combine(Graal, "LICENSE_NATIVEIMAGE.txt"), Path.Combine(folder, "graalvm.txt"));
        File.Copy(Path.Combine(Home, "LICENSE"), Path.Combine(folder, "gradle-LICENSE.txt"));
        File.Copy(Path.Combine(Home, "NOTICE"), Path.Combine(folder, "gradle-NOTICE.txt"));
        Host.Copy(Host.At("gradle/native/patches/graal"), Path.Combine(folder, "graalvm-patches"));
        // Библиотеки Gradle входят в образ, а их jar с уведомлениями внутри — нет.
        foreach (var jar in Directory.EnumerateFiles(Path.Combine(Home, "lib"), "*.jar", SearchOption.AllDirectories).Where(f => !Path.GetFileName(f).StartsWith("gradle-", StringComparison.Ordinal)))
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(jar);
            foreach (var entry in zip.Entries.Where(e => e.Length > 0 && Path.GetFileNameWithoutExtension(e.Name).ToUpperInvariant() is "LICENSE" or "NOTICE" or "COPYING"))
            {
                var into = Directory.CreateDirectory(Path.Combine(folder, "libraries", Path.GetFileNameWithoutExtension(jar))).FullName;
                System.IO.Compression.ZipFileExtensions.ExtractToFile(entry, Path.Combine(into, entry.FullName.Replace('/', '.')), true);
            }
        }
        File.WriteAllText(Path.Combine(folder, "README.txt"), $"""
            gradle-native is Gradle {Version}, changed, and compiled to native code. It is not an official Gradle.

            Gradle: Apache License 2.0, gradle-LICENSE.txt and gradle-NOTICE.txt. The changed files are in the patches of
            Software Factory at Home, folder gradle/engine/patches.
            Libraries of Gradle: the notices from their jars are in the folder libraries.
            GraalVM: GPL version 2 with the Classpath Exception, graalvm.txt. Source: {Pins.All["graal"]!["url"]} at commit
            {Pins.All["graal"]!["commit"]}, with the patches of the folder graalvm-patches applied.
            JDK: GPL version 2 with the Classpath Exception, ../jdk/legal. Build: {Pins.All["labsjdk"]!["url"]}

            """);
    }

    private static string Sum(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
    }

    /// <summary>Номер jar движка, как в выпуске (gradle:build -- overlay): образ годится только к jar с тем же номером.</summary>
    private static string EngineId(string work)
    {
        var folder = Path.Combine(Pins.Work, "overlay");
        Host.Run("dotnet", ["run", "--file", Host.At("gradle/engine/build.cs"), "--", "overlay", Version, folder], [("SFAH_GRADLE_WORK", work), ("SFAH_GRADLE_VERSION", Version)]);
        return File.ReadAllText(Path.Combine(folder, "id")).Trim();
    }

    private static string Platform => $"linux-{(System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64")}";

    /// <summary>
    /// Архив с папкой native, которая в выпуске лежит рядом с jar движка (libexec/sfah/gradle/версия): образ, классы только для него и классы JDK.
    /// Файлов самого Gradle в нём нет.
    /// </summary>
    public static void Pack()
    {
        var program = Path.Combine(Image, "bin", "gradle-native");
        if (!File.Exists(program))
            throw new Refusal("образа нет: mise run gradle:native:build -- image");
        var folder = Path.Combine(Pins.Work, "pack");
        Host.Delete(folder);
        var native = Path.Combine(folder, Version, "native");
        var jdk = Directory.CreateDirectory(Path.Combine(native, "jdk")).FullName;
        Host.Run("cp", ["-a", "--reflink=auto", program, native]);
        File.Copy(Path.Combine(Image, "lib", "native", "patched.jar"), Path.Combine(native, "patched.jar"));
        // Образ читает отсюда тела классов JDK. Программ JDK, HotSpot и исходников ему не надо.
        foreach (var name in new[] { "conf", "legal", "lib", "release" })
            Host.Run("cp", ["-aL", Path.Combine(Pins.LabsJdk, name), jdk]);
        foreach (var name in new[] { "src.zip", "static", "server" })
            Host.Run("rm", ["-rf", Path.Combine(jdk, "lib", name)]);
        Licences(Directory.CreateDirectory(Path.Combine(native, "licenses")).FullName);
        var (jars, image) = (EngineId(EngineWork), Sum(program)[..12]);
        File.WriteAllText(Path.Combine(native, "id"), $"{jars} {image}\n");
        // Номер образа в имени: файлы разных сборок могут лежать в одном выпуске.
        var archive = Path.Combine(folder, $"sfah-gradle-native-{Version}-{image}-{Platform}.tar.zst");
        Host.Run("tar", ["-C", folder, "--use-compress-program=zstd -T0 -12", "--owner=0", "--group=0", "-cf", archive, Version]);
        // Закладка для выпуска: release.cs кладёт её рядом с jar и дописывает адрес, по ней sfah скачивает образ (src/gradle/fetch.rs).
        File.WriteAllText(archive + ".pin", $"{jars} {image} {Sum(archive)} {new FileInfo(archive).Length}\n");
        Console.WriteLine($"{archive}: {new FileInfo(archive).Length / 1048576} МБ");
    }

    /// <summary>Собирает установку из движка этой машины и архива шага pack, как это делает sfah: для проверок образа, собранного в другом месте.</summary>
    public static void Unpack(string archive)
    {
        var folder = Path.Combine(Pins.Work, "unpacked");
        Host.Delete(folder);
        Directory.CreateDirectory(folder);
        Host.Run("tar", ["-C", folder, "--zstd", "-xf", archive]);
        var native = Path.Combine(folder, Version, "native");
        // Сначала сам движок: шаг overlay убирает за собой папку неглавной версии, если она до него не существовала.
        Host.Run("dotnet", ["run", "--file", Host.At("gradle/engine/build.cs"), "--", "all"], [("SFAH_GRADLE_WORK", EngineWork), ("SFAH_GRADLE_VERSION", Version)]);
        var (wanted, own) = (File.ReadAllText(Path.Combine(native, "id")).Split(' ')[0], EngineId(EngineWork));
        if (wanted != own)
            throw new Refusal($"образ собран из jar {wanted}, а здесь {own}: сборка движка не повторяется или исходники другие");
        var home = Path.Combine(folder, $"gradle-{Version}");
        Host.Copy(Path.Combine(EngineWork, Version == Pins.GradleVersion ? "engine" : $"engine-{Version}"), home);
        File.Move(Path.Combine(native, "gradle-native"), Path.Combine(home, "bin", "gradle-native"));
        Directory.CreateDirectory(Path.Combine(home, "lib", "native"));
        File.Move(Path.Combine(native, "patched.jar"), Path.Combine(home, "lib", "native", "patched.jar"));
        Directory.Move(Path.Combine(native, "jdk"), Path.Combine(home, "jdk"));
        Console.WriteLine(home);
    }

    /// <summary>
    /// Программы, которые сборки запускали на JVM (Programs.java): для каждой записаны команда и загруженные классы. Готовые лежат рядом
    /// в папках core-* (Parts.java).
    /// </summary>
    private static string ProgramsFolder => Path.Combine(Pins.Work, "programs");

    /// <summary>
    /// Собирает исполняемые файлы для записанных программ. Один файл служит всем записям с тем же ядром: библиотеки, которые от проекта
    /// к проекту разные, он читает во время работы (Outside.java), а классы для него называют журналы всех таких записей.
    /// </summary>
    public static void Programs(bool quick, string key)
    {
        var failed = new List<string>();
        var ready = new SortedDictionary<string, (string[] Command, List<string> Logs)>(StringComparer.Ordinal);
        foreach (var folder in Directory.EnumerateDirectories(ProgramsFolder, key + "*").Where(f => !Path.GetFileName(f).StartsWith("core-", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            var logs = Directory.GetFiles(folder, "classes-*.log");
            if (logs.Length == 0)
                continue;
            // Строки: главный класс, class path, параметры JVM, от которых зависит поведение.
            var command = File.ReadAllLines(Path.Combine(folder, "command"));
            if (!command[1].Split(':').All(File.Exists))
            {
                // Домашнюю папку Gradle с этими jar удалили. Следующая сборка запишет ту же программу заново.
                Host.Delete(folder);
                continue;
            }
            try
            {
                if (Outside(ProgramsFolder, Path.Combine(folder, "command")) is { } target)
                {
                    if (!ready.TryGetValue(target, out var record))
                        ready[target] = record = (command, []);
                    record.Logs.AddRange(logs);
                }
            }
            catch (Refusal refusal)
            {
                failed.Add($"{command[0]} ({folder}): {refusal.Message}");
            }
        }
        foreach (var (target, (command, logs)) in ready)
            try
            {
                CompileProgram(target, command, logs, quick);
            }
            catch (Refusal refusal)
            {
                failed.Add($"{command[0]} ({target}): {refusal.Message}");
            }
        if (failed.Count > 0)
            throw new Refusal("эти программы собрать не вышло, сборки запускают их на JVM:\n" + string.Join('\n', failed));
    }

    private static string? tools;

    /// <summary>Делит class path записи на части. Возвращает папку, где файл ещё надо собрать, или null, если уже есть годный.</summary>
    public static string? Outside(string programs, string command)
    {
        if (tools is null)
        {
            var folder = Path.Combine(Pins.Work, "image", "outside");
            Host.Delete(folder);
            Directory.CreateDirectory(folder);
            Host.Run(Java("javac"), ["-nowarn", "-Xlint:none", "-proc:none", "-d", folder, Host.At("gradle/native/java/prepare/Outside.java"), Host.At("gradle/native/java/feature/Parts.java")], Clean);
            tools = folder;
        }
        var lines = Host.Output(Java("java"), "-Xmx3g", "-Dstdout.encoding=UTF-8", "-cp", tools, "Outside", programs, command).Split('\n');
        foreach (var line in lines.Where(l => l.Length > 0))
            Console.WriteLine(line);
        if (lines.Any(l => l.StartsWith("ready ", StringComparison.Ordinal)))
            return null;
        if (lines.FirstOrDefault(l => l.StartsWith("never ", StringComparison.Ordinal)) is { } reason)
            throw new Refusal(reason[6..]);
        return lines.FirstOrDefault(l => l.StartsWith("build ", StringComparison.Ordinal))?[6..] ?? throw new Refusal($"Outside не ответил про {command}");
    }

    private static void CompileProgram(string target, string[] command, List<string> logs, bool quick)
    {
        var program = Path.Combine(target, "program");
        var jars = Jars(Path.Combine(target, "jars")).ToArray();
        var own = command[1].Split(':');
        // JVM дописывает журнал, пока живёт, поэтому последняя строка может быть неполной.
        var names = logs.SelectMany(File.ReadLines).Where(l => l.Contains("load] ", StringComparison.Ordinal)).Select(l => Loaded(l, source => own.Any(j => source.Contains(Path.GetFileName(j), StringComparison.Ordinal))))
            .OfType<string>().Distinct().Order(StringComparer.Ordinal).ToArray();
        var list = Path.Combine(target, "classes.txt");
        File.WriteAllLines(list, names);
        Console.WriteLine($"{command[0]}: {names.Length} классов из {logs.Count} записей");
        Compile(program + ".part", command[0], [.. jars, CompileFeature()], list, quick,
        [
            "--features=RecordedClasses", $"-J-Dimage.members={Path.Combine(target, "members.txt")}", $"-J-Dimage.signatures={Path.Combine(target, "signatures.txt")}",
            "-J--add-opens=org.graalvm.nativeimage.builder/com.oracle.svm.interpreter.metadata=ALL-UNNAMED",
            // Конструктор на границе отдаёт this до вызова super: его тело, как и вызов super, выполнит интерпретатор.
            "-J-XX:+UnlockDiagnosticVMOptions", "-J-XX:-BytecodeVerificationRemote",
            .. command[2..],
        ]);
        File.Move(program + ".part", program);
        Host.Delete(Path.Combine(target, "jars"));
    }

    private static readonly string[] Internals =
    [
        "java.base/jdk.internal.module", "java.base/jdk.internal.access", "org.graalvm.nativeimage.guest.staging/com.oracle.svm.guest.staging.core.metaspace",
        "org.graalvm.nativeimage.builder/com.oracle.svm.hosted", "org.graalvm.nativeimage.builder/com.oracle.svm.core.jdk.buildtimeinit", "org.graalvm.nativeimage.guest.staging/com.oracle.svm.guest.staging",
        "org.graalvm.nativeimage.guest.staging/com.oracle.svm.guest.staging.jdk", "org.graalvm.nativeimage.pointsto/com.oracle.graal.pointsto", "org.graalvm.nativeimage.pointsto/com.oracle.graal.pointsto.meta",
        "org.graalvm.nativeimage.base/com.oracle.svm.common.meta",
        "org.graalvm.nativeimage.builder/com.oracle.svm.core.hub", "org.graalvm.nativeimage.guest.staging/com.oracle.svm.guest.staging.core.hub",
        "org.graalvm.nativeimage.builder/com.oracle.svm.interpreter", "org.graalvm.nativeimage.builder/com.oracle.svm.interpreter.metadata", "org.graalvm.nativeimage.builder/com.oracle.svm.interpreter.hosted", "org.graalvm.espresso.shared.svm/com.oracle.svm.espresso.classfile.descriptors",
        "jdk.internal.vm.ci/jdk.vm.ci.meta",
        // Profile.java
        "org.graalvm.nativeimage.builder/com.oracle.svm.core.code", "org.graalvm.nativeimage.builder/com.oracle.svm.core.heap", "org.graalvm.nativeimage.builder/com.oracle.svm.core.interpreter", "org.graalvm.nativeimage.builder/com.oracle.svm.core.stack", "org.graalvm.nativeimage.builder/com.oracle.svm.core.thread", "org.graalvm.nativeimage.builder/com.oracle.svm.interpreter.ristretto", "org.graalvm.nativeimage.builder/com.oracle.svm.interpreter.ristretto.meta",
        "org.graalvm.nativeimage.guest.staging/com.oracle.svm.guest.staging.core.heap", "org.graalvm.nativeimage.guest.staging/com.oracle.svm.guest.staging.core.thread", "org.graalvm.nativeimage.guest.staging/com.oracle.svm.guest.staging.log", "org.graalvm.nativeimage.guest.staging/com.oracle.svm.guest.staging.option",
    ];

    /// <summary>Компилирует java/feature: то, что сборщик образа выполняет сам и чем заменяет методы JDK.</summary>
    private static string CompileFeature()
    {
        var feature = Path.Combine(Pins.Work, "image", "feature");
        Host.Delete(feature);
        Directory.CreateDirectory(feature);
        Host.Run(Path.Combine(Graal, "bin", "javac"), ["-nowarn", "-Xlint:none", "-proc:none", "--module-path", Path.Combine(Graal, "lib", "svm", "builder"), "--add-modules", "ALL-MODULE-PATH",
            .. Internals.SelectMany(i => new[] { "--add-exports", i + "=ALL-UNNAMED" }),
            // Классы сборщика образа сами выражены через эти типы, а JDK открывает их только компилятору.
            .. new[] { "jdk.vm.ci.meta", "jdk.vm.ci.meta.annotation" }.SelectMany(p => new[] { "--add-exports", $"jdk.internal.vm.ci/{p}=org.graalvm.nativeimage.builder,org.graalvm.nativeimage.pointsto,org.graalvm.nativeimage.base,org.graalvm.nativeimage.guest.staging,org.graalvm.nativeimage.shared,org.graalvm.nativeimage.jvmci.shared,org.graalvm.nativeimage.jvmci.guest.staging,org.graalvm.espresso.shared.svm,jdk.graal.compiler" }),
            "-cp", string.Join(':', ClassPath(Home)), "-d", feature, .. Directory.EnumerateFiles(Host.At("gradle/native/java/feature"), "*.java")], Clean);
        return feature;
    }

    /// <summary>Один запуск native-image. Настройки памяти сборщика — из intellij-mvp/builder-memory форка.</summary>
    /// <param name="quick">-Ob: быстрая сборка с менее оптимизированным кодом, чтобы искать ошибки, а не мерить.</param>
    private static void Compile(string output, string main, string[] classPath, string classes, bool quick, string[] own)
    {
        var folder = Path.Combine(Pins.Work, "image");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        LimitMemory();
        Host.Run(Path.Combine(Graal, "bin", "native-image"),
        [
            "-cp", string.Join(':', classPath),
            "-H:+UnlockExperimentalVMOptions", $"-J-Dimage.classes={classes}", .. own,
            .. Internals.Select(i => $"-J--add-exports={i}=ALL-UNNAMED"),
            "-J--add-opens=java.base/java.nio.file.spi=ALL-UNNAMED",
            "--add-modules", "jdk.compiler,java.prefs,java.sql,jdk.unsupported,jdk.zipfs,jdk.httpserver,java.net.http,java.management,jdk.jfr",
            "--enable-native-access=ALL-UNNAMED", "--enable-url-protocols=http,https,jar", "-H:+AddAllCharsets", "--enable-monitoring=threaddump,jfr", "-H:+ReportExceptionStackTraces",
            "-H:+RuntimeClassLoading", "-H:+GraalJITCompileAtRuntime", "-H:+JDKBodiesFromClassFile", "-H:+AllowJRTFileSystem", "-H:+JNIRegistrationFallback",
            "-H:MaxMetaspaceSize=128m",
            "-H:Preserve=module=java.base,module=java.management,module=jdk.jfr",
            // Параллельный сборщик форка в оптимизированном коде изредка портит кучу (гонка: с одним потоком сборки ошибки нет), поэтому последовательный.
            // JIT по умолчанию работает одним потоком, и код плагинов остаётся в интерпретаторе минутами.
            "--gc=serial", "-R:JITCompilerThreadCount=4", "--parallelism=4", "-J-Xmx10g", $"-J-Xlog:gc:file={Path.Combine(folder, "builder-gc.log")}", "-J-Xmn1g", "-J-XX:+UseCompactObjectHeaders", "-J-XX:+UseStringDeduplication", "-J-XX:SoftRefLRUPolicyMSPerMB=0", "-J-XX:MarkSweepDeadRatio=0",
            .. quick ? ["-Ob"] : Array.Empty<string>(),
            "-o", output, main,
        ], Clean, folder);
        Console.WriteLine($"{output}: {new FileInfo(output).Length / 1048576} МБ за {clock.Elapsed.TotalSeconds:0} с");
        if (!own.Contains("-H:-DeleteLocalSymbols"))
            WriteSize(output, main, classPath, classes, quick, clock.Elapsed.TotalSeconds);
    }

    /// <summary>Размер и время сборки образа в results/sizes.tsv, по строке на программу. На незакоммиченном коде не пишутся: паспорт был бы неверен.</summary>
    private static void WriteSize(string output, string main, string[] classPath, string classes, bool quick, double seconds)
    {
        string[] code = ["gradle/engine", "gradle/native/build", "gradle/native/java", "gradle/native/patches", "gradle/native/pins.json"];
        if (Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]).Length > 0)
            return;
        var file = Host.At("gradle/native/results/sizes.tsv");
        // Версию программы знает только имя её jar.
        var version = main == "org.gradle.launcher.NativeMain" ? $"gradle-{Version}" : classPath.Select(Path.GetFileNameWithoutExtension).Select(n => System.Text.RegularExpressions.Regex.Replace(n!, @"^\d\d-", "")).ToArray() is var names && names.FirstOrDefault(n => n.Contains("compiler-embeddable", StringComparison.Ordinal)) is { } compiler ? compiler : names[0];
        var key = $"{version}\t{(quick ? "quick" : "optimized")}\t";
        var rows = File.Exists(file) ? File.ReadLines(file).Skip(1).Where(l => !l.StartsWith(key, StringComparison.Ordinal)).ToList() : [];
        rows.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{key}{new FileInfo(output).Length / 1048576.0:0}\t{seconds:0}\t{File.ReadLines(classes).Count()}"));
        File.WriteAllLines(file, ["program\tbuild\tsize_mb\tseconds\tclasses", .. rows.Order(StringComparer.Ordinal)]);
        Provenance.Write([file], "mise run gradle:native:build -- image; mise run gradle:native:build -- programs", [("gradle", Version)], [("jdk", Path.GetFileName(Pins.LabsJdk))], code, append: File.Exists(Provenance.PathOf(file)));
    }
}
