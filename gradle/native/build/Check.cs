// Проверка программ с читаемыми во время работы библиотеками (Outside.java, Parts.java) на маленьком примере samples/program.

internal static partial class Build
{
    /// <summary>
    /// Какой class path берёт готовый файл, а какой нет, — за секунды и без GraalVM. С native ещё и собирает файл из примера
    /// и сверяет его вывод с JVM для каждого class path, который он принял.
    /// </summary>
    public static void Check(bool native)
    {
        var folder = Path.Combine(Pins.Work, "image", "check");
        Host.Delete(folder);
        var programs = Directory.CreateDirectory(Path.Combine(folder, "programs")).FullName;

        string Library(string name, string[] classPath, params (string File, string Text)[] files)
        {
            var (sources, classes) = (Path.Combine(folder, name, "src"), Directory.CreateDirectory(Path.Combine(folder, name, "classes")).FullName);
            foreach (var (file, text) in files)
            {
                var target = Path.Combine(file.EndsWith(".java", StringComparison.Ordinal) ? sources : classes, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllText(target, text);
            }
            if (Directory.Exists(sources))
                Host.Run(Java("javac"), ["-nowarn", "-Xlint:none", "-proc:none", "-cp", string.Join(':', [classes, .. classPath]), "-d", classes, .. Directory.EnumerateFiles(sources, "*.java", SearchOption.AllDirectories)], Clean);
            var jar = Path.Combine(folder, name + ".jar");
            var manifest = Path.Combine(classes, "MANIFEST");
            Host.Run(Java("jar"), ["--create", "--date=2000-01-01T00:00:00Z", "--file", jar, .. File.Exists(manifest) ? ["--manifest", manifest] : Array.Empty<string>(), "-C", classes, "."], Clean);
            return jar;
        }

        (string, string) Shared(string extra) => ("base/Shared.java", $$"""
            package base;
            public class Shared {
                private final String text;
                public Shared(String text) { this.text = text; }
                public String text() { return text{{extra}}; }
            }
            """);
        (string, string)[] Words(int version) =>
        [
            ("lib/Words.java", $$"""
                package lib;
                public class Words extends base.Shared {
                    public static final java.util.function.Supplier<String> VERSION_OF = () -> "lib {{version}}";
                    public Words(String text) { super(text + "{{version}}"); }
                    public static double weight() { return {{version}}000; }
                    public static String join(String a, String b) { return a + "{{new string('/', version)}}" + b; }
                    public static class Service{{version}} implements Runnable { public void run() { } }
                }
                """),
            ("META-INF/services/java.lang.Runnable", $"lib.Words$Service{version}\n"),
            .. version > 1 ? [("lib/words.txt", "")] : Array.Empty<(string, string)>(),
        ];
        const int fillers = 60;
        var first = Library("base-1", [], Shared(""));
        var second = Library("base-2", [], Shared(".trim()"));
        var one = Library("lib-1", [first], Words(1));
        var two = Library("lib-2", [first], Words(2));
        var optional = Library("optional", [], ("extra/Optional.java", "package extra; public class Optional { public static String name() { return \"here\"; } }"));
        var main = Library("tool", [first, one, optional],
        [
            ("tool/Main.java", File.ReadAllText(Host.At("gradle/native/samples/program/Main.java"))),
            ("tool/Fillers.java", $"package tool; class Fillers {{ static int sum() {{ return {string.Join(" + ", Enumerable.Range(1, fillers).Select(i => $"Filler{i}.size()"))}; }} }}"),
            .. Enumerable.Range(1, fillers).Select(i => ($"tool/Filler{i}.java", $"package tool; class Filler{i} {{ static int size() {{ return new base.Shared(\"{i}\").text().length(); }} }}")),
        ]);
        var shadow = Library("shadow", [], Shared(" + \"shadow\""));
        var pointer = Library("pointer", [], ("MANIFEST", "Class-Path: shadow.jar\n"));

        var command = Path.Combine(folder, "command");
        string? Ask(string option, params string[] jars)
        {
            File.WriteAllLines(command, ["tool.Main", string.Join(':', jars), option]);
            try
            {
                return Outside(programs, command);
            }
            catch (Refusal refusal) when (refusal.Message.Contains("Class-Path", StringComparison.Ordinal))
            {
                return "";
            }
        }

        var target = Ask("-ea", main, first, one) ?? throw new Refusal("готовый файл нашёлся в пустой папке");
        if (File.ReadLines(Path.Combine(target, "outside.txt")).Any(m => m.StartsWith("tool/Filler", StringComparison.Ordinal)))
            throw new Refusal("на границе оказался метод, которому читаемые библиотеки не нужны");
        var program = Path.Combine(target, "program");
        if (native)
        {
            var log = Path.Combine(folder, "classes-1.log");
            Host.Output(Java("java"), "-ea", $"-Xlog:class+load:file={log}", "-cp", string.Join(':', main, first, one), "tool.Main");
            CompileProgram(target, File.ReadAllLines(command), [log], quick: true);
        }
        else
        {
            // Для выбора важно только то, что файл исполняемый.
            File.CreateSymbolicLink(program, Java("java"));
        }

        (string What, bool Taken, string Option, string[] Jars)[] cases =
        [
            ("тот же class path", true, "-ea", [main, first, one]),
            ("другая версия читаемой библиотеки", true, "-ea", [main, first, two]),
            ("библиотека, которой при записи не было", true, "-ea", [optional, main, first, two]),
            ("другая версия вкомпилированной библиотеки", false, "-ea", [main, second, one]),
            ("другой порядок вкомпилированных", false, "-ea", [first, main, one]),
            ("чужой jar с вкомпилированным классом впереди", false, "-ea", [main, shadow, first, one]),
            ("чужой jar с вкомпилированным классом позади", true, "-ea", [main, first, one, shadow]),
            ("jar, который добавляет другие через Class-Path", false, "-ea", [main, first, one, pointer]),
            ("нет вкомпилированной библиотеки", false, "-ea", [main, one]),
            ("другие параметры JVM", false, "--add-exports=java.base/sun.nio.ch=ALL-UNNAMED", [main, first, one]),
        ];
        foreach (var (what, taken, option, jars) in cases)
        {
            var other = Ask(option, jars);
            if (other is null != taken)
                throw new Refusal($"{what}: готовый файл {(taken ? "не взят" : "взят, а не должен")}");
            if (other == target)
                throw new Refusal($"{what}: такой файл уже есть, и собирать его снова бесполезно");
            if (other is { Length: > 0 })
                Host.Delete(other);
            if (!taken || !native)
                continue;
            var path = string.Join(':', jars);
            var (expected, actual) = (Host.Output(Java("java"), "-ea", "-cp", path, "tool.Main"),
                Host.Output(program, $"-Dorg.graalvm.nativeimage.classFileHome={Pins.LabsJdk}", $"-Djava.home={Pins.LabsJdk}", $"-Djava.class.path={path}"));
            if (expected != actual)
                throw new Refusal($"{what}: вывод другой\n{expected}\n{actual}");
        }
        Console.WriteLine($"{cases.Length} class path проверено{(native ? ", вывод файла и JVM одинаков" : "")}");
        Host.Delete(folder);
    }
}
