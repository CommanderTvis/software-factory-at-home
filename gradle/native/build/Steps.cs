// Шаги сборки Gradle для образа.

internal static class Build
{
    public static string Patched => Path.Combine(Pins.Work, "patched", "gradle");
    private static string Classes => Path.Combine(Pins.Work, "patched", "classes");
    private static string Patches => Host.At("gradle/native/patches/gradle");

    /// <summary>Установка Gradle с патчами: стоковая плюс lib/native/patched.jar, который стоит в class path первым.</summary>
    public static string Home => Path.Combine(Pins.Work, "dist", $"gradle-{Pins.GradleVersion}");

    /// <summary>Все jar установки в порядке поиска: патчи, ядро, модули плагинов. Повторяются в них только package-info.</summary>
    public static string[] ClassPath(string home) =>
    [
        .. Jars(Path.Combine(home, "lib", "native")), .. Jars(Path.Combine(home, "lib")), .. Jars(Path.Combine(home, "lib", "plugins")),
    ];

    private static IEnumerable<string> Jars(string folder) => Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.jar").Order(StringComparer.Ordinal) : [];

    private static string Java(string program) => Path.Combine(Pins.LabsJdk, "bin", program);

    /// <summary>Исходники закреплённой версии с патчами. Готовая папка не трогается: в ней могут быть незаписанные правки.</summary>
    private static void Sources()
    {
        if (Directory.Exists(Patched))
            return;
        Host.Copy(Pins.GradleSources, Patched);
        string[] who = ["-c", "user.name=sfah", "-c", "user.email=sfah@localhost"];
        Host.Run("git", ["-C", Patched, "init", "-q"]);
        Host.Run("git", ["-C", Patched, "add", "-A"]);
        Host.Run("git", ["-C", Patched, .. who, "commit", "-q", "-m", "base"]);
        foreach (var patch in Directory.EnumerateFiles(Patches, "*.patch").Order(StringComparer.Ordinal))
            Host.Run("git", ["-C", Patched, "apply", "--index", patch]);
    }

    public static void Save()
    {
        Host.Run("git", ["-C", Patched, "add", "-A"]);
        var diff = Host.Output("git", "-C", Patched, "diff", "--cached", "--no-color", "--full-index");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Patches).FullName, "native.patch"), diff);
        Console.WriteLine($"{diff.Split('\n').Count(l => l.StartsWith("diff --git", StringComparison.Ordinal))} файлов в patches/gradle/native.patch");
        // В клоне форка патчи лежат незакоммиченными поверх закреплённого коммита.
        Host.Run("git", ["-C", GraalSources, "add", "-A", "substratevm/src"]);
        diff = Host.Output("git", "-C", GraalSources, "diff", "--cached", "--no-color", "--full-index", (string)Pins.All["graal"]!["commit"]!);
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Host.At("gradle/native/patches/graal")).FullName, "gradle.patch"), diff);
        Console.WriteLine($"{diff.Split('\n').Count(l => l.StartsWith("diff --git", StringComparison.Ordinal))} файлов в patches/graal/gradle.patch");
    }

    /// <summary>Компилирует только изменённые файлы: остальные классы берутся из закреплённого архива как есть.</summary>
    public static void Flat()
    {
        Sources();
        Host.Delete(Classes);
        Directory.CreateDirectory(Classes);
        Host.Run("git", ["-C", Patched, "add", "-A"]);
        var changed = Host.Output("git", "-C", Patched, "diff", "--cached", "--name-only", "--diff-filter=AM").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (changed.FirstOrDefault(f => !f.EndsWith(".java", StringComparison.Ordinal)) is { } other)
            throw new Refusal($"{other}: патчи поддерживаются только к файлам Java");
        var stock = string.Join(Path.PathSeparator, [.. ClassPath(Pins.Gradle), .. Jars(Path.Combine(Pins.Gradle, "lib", "agents"))]);
        Host.Run(Java("javac"), ["-nowarn", "-Xlint:none", "-proc:none", "-parameters", "-g", "-cp", stock, "-d", Classes, .. changed.Select(f => Path.Combine(Patched, f)), Host.At("gradle/native/java/prepare/Prepare.java")], Clean);
        Host.Run(Java("java"), ["-cp", $"{Classes}{Path.PathSeparator}{stock}", "Prepare", Classes], Clean);
        File.Delete(Path.Combine(Classes, "Prepare.class"));

        Host.Delete(Home);
        Host.Copy(Pins.Gradle, Home);
        var native = Directory.CreateDirectory(Path.Combine(Home, "lib", "native")).FullName;
        Host.Run(Java("jar"), ["--create", "--no-manifest", "--file", Path.Combine(native, "patched.jar"), "-C", Classes, "."], Clean);
        // Тот же скрипт запуска, но с одним загрузчиком и без агента.
        var script = Path.Combine(Home, "bin", "gradle");
        var text = File.ReadAllText(script);
        foreach (var (from, to) in new[]
        {
            ($"-jar \"$APP_HOME/lib/gradle-gradle-cli-main-{Pins.GradleVersion}.jar\"", $"--enable-native-access=ALL-UNNAMED \"-Dorg.gradle.native.home=$APP_HOME\" -cp \"{string.Join(':', ClassPath(Home).Select(j => "$APP_HOME" + j[Home.Length..]))}\" org.gradle.launcher.GradleMain"),
            ($"\" \\\"-javaagent:$APP_HOME/lib/agents/gradle-instrumentation-agent-{Pins.GradleVersion}.jar\\\"\"", "''"),
        })
            text = text.Split(from).Length == 2 ? text.Replace(from, to) : throw new Refusal($"{script}: не найдено «{from}»");
        File.WriteAllText(script, text);
        Console.WriteLine(Home);
    }

    /// <summary>Параметры JVM этой машины напечатали бы лишнее в вывод и изменили бы сборку.</summary>
    private static readonly (string, string)[] Clean = [("JAVA_TOOL_OPTIONS", ""), ("_JAVA_OPTIONS", ""), ("LC_ALL", "C.UTF-8")];

    /// <summary>GraalVM из форка, собранный mx.</summary>
    private static string Graal => Directory.EnumerateDirectories(Path.Combine(GraalSources, "sdk", "mxbuild"), "GRAALVM_*_STAGE1", SearchOption.AllDirectories)
        .SelectMany(Directory.EnumerateDirectories).FirstOrDefault(d => File.Exists(Path.Combine(d, "bin", "native-image"))) ?? throw new Refusal("GraalVM ещё не собран: mise run gradle:native:build -- graal");

    /// <summary>Клон форка. Другое место задаёт SFAH_GRAAL.</summary>
    private static string GraalSources => Environment.GetEnvironmentVariable("SFAH_GRAAL") is { Length: > 0 } sources ? sources : Path.Combine(Pins.Work, "graal", "graal");

    private static string ClassList => Path.Combine(Pins.Work, "image", "classes.txt");

    /// <summary>Установка с образом: bin/gradle — образ, bin/gradle-jvm — обычный Gradle для сборок, которым нужен другой JDK.</summary>
    public static string Image => Path.Combine(Pins.Work, "image", $"gradle-{Pins.GradleVersion}");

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
        foreach (var name in new[] { "empty", "library", "java", "service", "boot", "java-modules", "kotlin-modules" })
        {
            var project = Project.All()[name];
            project.Prepare(1);
            Runner.Ready(project);
            // Домашняя папка каждый раз новая, из прежней только скачанное: иначе скрипты сборки взялись бы из кэша готовыми, и их компиляторов в списке не было бы.
            Host.Delete(home);
            Runner.PrepareHome(home);
            Host.Run("cp", ["-a", "--reflink=auto", Path.Combine(Runner.UserHome, "caches", "modules-2"), Directory.CreateDirectory(Path.Combine(home, "caches")).FullName]);
            // Зависимости уже скачал замер, задача tasks захотела бы и другие.
            foreach (var tasks in new[] { ["help"], project.Url is null ? ["tasks"] : ["help", "-q"], project.Tasks, project.Tasks })
            {
                string log(string process) => $"-Xlog:class+load:file={logs}/{process}-%p.log";
                List<string> arguments = ["--offline", "--console=plain", "--no-build-cache", "--configuration-cache", $"-Dorg.gradle.jvmargs=-Xmx2g {log("daemon")}"];
                if (project.Url is not null)
                    arguments.AddRange(["-I", Host.At("kotlin/gradle/repositories.init.gradle"), "-I", Host.At("gradle/native/repositories.init.gradle")]);
                Host.Run(Path.Combine(Home, "bin", "gradle"), [.. arguments, .. tasks],
                    [("GRADLE_USER_HOME", home), ("JAVA_HOME", Pins.LabsJdk), ("JAVA_OPTS", log("client")), ("JAVA_TOOL_OPTIONS", ""), ("_JAVA_OPTIONS", "")], project.At(1));
            }
            Host.Run(Path.Combine(Home, "bin", "gradle"), ["--stop"], [("GRADLE_USER_HOME", home), ("JAVA_HOME", Pins.LabsJdk), ("JAVA_TOOL_OPTIONS", ""), ("_JAVA_OPTIONS", "")], project.At(1));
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
    public static void NativeImage(bool quick)
    {
        if (!File.Exists(ClassList))
            TrainClasses();
        var jars = ClassPath(Home);
        var feature = CompileFeature();
        Host.Delete(Image);
        Host.Copy(Home, Image);
        var script = Path.Combine(Image, "bin", "gradle-jvm");
        File.WriteAllText(script, File.ReadAllText(Path.Combine(Pins.Gradle, "bin", "gradle")).Replace("APP_BASE_NAME=${0##*/}", "APP_BASE_NAME=gradle"));
        File.SetUnixFileMode(script, (UnixFileMode)0b111_101_101);
        File.Delete(Path.Combine(Image, "bin", "gradle"));
        Directory.CreateSymbolicLink(Path.Combine(Image, "jdk"), Pins.LabsJdk);
        Directory.CreateDirectory(ProgramsFolder);
        Directory.CreateSymbolicLink(Path.Combine(Image, "programs"), ProgramsFolder);
        Compile(Path.Combine(Image, "bin", "gradle"), "org.gradle.launcher.NativeMain", [.. jars, feature], ClassList, quick,
        [
            "--features=GradleFeature", "--initialize-at-build-time=HomeHook,ServicesHook",
            .. Opens.Select(o => $"--add-opens={o}=ALL-UNNAMED"), "--add-exports=java.base/jdk.internal.module=ALL-UNNAMED", "--add-exports=jdk.compiler/com.sun.tools.javac.api=ALL-UNNAMED", "--add-exports=jdk.compiler/com.sun.tools.javac.util=ALL-UNNAMED",
        ]);
    }

    /// <summary>Программы, которые сборки запускали на JVM (Programs.java): для каждой записаны команда и загруженные классы.</summary>
    private static string ProgramsFolder => Path.Combine(Pins.Work, "programs");

    /// <summary>Собирает исполняемые файлы для записанных программ, у которых их ещё нет.</summary>
    public static void Programs(bool quick)
    {
        var feature = CompileFeature();
        var failed = new List<string>();
        foreach (var folder in Directory.EnumerateDirectories(ProgramsFolder).Order(StringComparer.Ordinal))
        {
            var (program, logs) = (Path.Combine(folder, "program"), Directory.GetFiles(folder, "classes-*.log"));
            if (File.Exists(program) || logs.Length == 0)
                continue;
            // Строки: главный класс, class path, параметры JVM, от которых зависит поведение.
            var command = File.ReadAllLines(Path.Combine(folder, "command"));
            var jars = command[1].Split(':');
            if (!jars.All(File.Exists))
            {
                // Домашнюю папку Gradle с этими jar удалили. Следующая сборка запишет ту же программу заново.
                Host.Delete(folder);
                continue;
            }
            // JVM дописывает журнал, пока живёт, поэтому последняя строка может быть неполной.
            var names = logs.SelectMany(File.ReadLines).Where(l => l.Contains("load] ", StringComparison.Ordinal)).Select(l => Loaded(l, source => jars.Any(j => source.Contains(j, StringComparison.Ordinal))))
                .OfType<string>().Distinct().Order(StringComparer.Ordinal).ToArray();
            var list = Path.Combine(folder, "classes.txt");
            File.WriteAllLines(list, names);
            Console.WriteLine($"{command[0]}: {names.Length} классов");
            try
            {
                // Настройки native-image внутри чужих jar не нужны: список классов уже есть. В перепакованных jar они к тому же ссылаются на файлы, которых там нет.
                Compile(program + ".part", command[0], [.. jars, feature], list, quick, ["--features=RecordedClasses", .. jars.SelectMany(j => new[] { "--exclude-config", System.Text.RegularExpressions.Regex.Escape(j), "META-INF/native-image/.*" }), .. command[2..]]);
                File.Move(program + ".part", program);
            }
            catch (Refusal refusal)
            {
                failed.Add($"{command[0]} ({folder}): {refusal.Message}");
            }
        }
        if (failed.Count > 0)
            throw new Refusal("эти программы собрать не вышло, сборки запускают их на JVM:\n" + string.Join('\n', failed));
    }

    private static readonly string[] Internals =
    [
        "java.base/jdk.internal.module",
        "org.graalvm.nativeimage.builder/com.oracle.svm.hosted", "org.graalvm.nativeimage.builder/com.oracle.svm.core.jdk.buildtimeinit", "org.graalvm.nativeimage.guest.staging/com.oracle.svm.guest.staging",
        "org.graalvm.nativeimage.guest.staging/com.oracle.svm.guest.staging.jdk", "org.graalvm.nativeimage.pointsto/com.oracle.graal.pointsto", "org.graalvm.nativeimage.pointsto/com.oracle.graal.pointsto.meta",
        "org.graalvm.nativeimage.base/com.oracle.svm.common.meta",
    ];

    /// <summary>Компилирует java/feature: то, что сборщик образа выполняет сам и чем заменяет методы JDK.</summary>
    private static string CompileFeature()
    {
        var feature = Path.Combine(Pins.Work, "image", "feature");
        Host.Delete(feature);
        Directory.CreateDirectory(feature);
        Host.Run(Path.Combine(Graal, "bin", "javac"), ["-nowarn", "-Xlint:none", "-proc:none", "--module-path", Path.Combine(Graal, "lib", "svm", "builder"), "--add-modules", "ALL-MODULE-PATH",
            .. Internals.SelectMany(i => new[] { "--add-exports", i + "=ALL-UNNAMED" }), "-cp", string.Join(':', ClassPath(Home)), "-d", feature, .. Directory.EnumerateFiles(Host.At("gradle/native/java/feature"), "*.java")], Clean);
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
            "--gc=serial", "-R:JITCompilerThreadCount=4", "--parallelism=4", "-J-Xmx9g", $"-J-Xlog:gc:file={Path.Combine(folder, "builder-gc.log")}", "-J-Xmn1g", "-J-XX:+UseCompactObjectHeaders", "-J-XX:+UseStringDeduplication", "-J-XX:SoftRefLRUPolicyMSPerMB=0", "-J-XX:MarkSweepDeadRatio=0",
            .. quick ? ["-Ob"] : Array.Empty<string>(),
            "-o", output, main,
        ], Clean, folder);
        Console.WriteLine($"{output}: {new FileInfo(output).Length / 1048576} МБ за {clock.Elapsed.TotalSeconds:0} с");
        WriteSize(output, main, classPath, classes, quick, clock.Elapsed.TotalSeconds);
    }

    /// <summary>Размер и время сборки образа в results/sizes.tsv, по строке на программу. На незакоммиченном коде не пишутся: паспорт был бы неверен.</summary>
    private static void WriteSize(string output, string main, string[] classPath, string classes, bool quick, double seconds)
    {
        string[] code = ["gradle/native/build", "gradle/native/java", "gradle/native/patches", "gradle/native/pins.json"];
        if (Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]).Length > 0)
            return;
        var file = Host.At("gradle/native/results/sizes.tsv");
        // Версию программы знает только имя её jar.
        var version = main == "org.gradle.launcher.NativeMain" ? $"gradle-{Pins.GradleVersion}" : classPath.Select(Path.GetFileNameWithoutExtension).FirstOrDefault(n => n!.Contains("compiler-embeddable", StringComparison.Ordinal)) ?? Path.GetFileNameWithoutExtension(classPath[0]);
        var key = $"{version}\t{(quick ? "quick" : "optimized")}\t";
        var rows = File.Exists(file) ? File.ReadLines(file).Skip(1).Where(l => !l.StartsWith(key, StringComparison.Ordinal)).ToList() : [];
        rows.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{key}{new FileInfo(output).Length / 1048576.0:0}\t{seconds:0}\t{File.ReadLines(classes).Count()}"));
        File.WriteAllLines(file, ["program\tbuild\tsize_mb\tseconds\tclasses", .. rows.Order(StringComparer.Ordinal)]);
        Provenance.Write([file], "mise run gradle:native:build -- image; mise run gradle:native:build -- programs", [("gradle", Pins.GradleVersion)], [("jdk", Path.GetFileName(Pins.LabsJdk))], code, append: File.Exists(Provenance.PathOf(file)));
    }
}
