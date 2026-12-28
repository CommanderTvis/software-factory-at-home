// Подмена загрузчика Gradle: один jar для всех платформ, без зависимостей. Его подключает `sfah maven on`.
#:include Host.cs

internal static class MavenHook
{
    /// <summary>Им собран jar. Байт-код от сборки к сборке один, только пока закреплён компилятор.</summary>
    private const string Jdk = "temurin-25.0.5.1+2.0.LTS";
    /// <summary>Самая старая Java, с которой работает загрузчик. То же число в src/maven/link.init.gradle.</summary>
    private const string Oldest = "17";
    private static readonly string Source = Host.At("gradle/restore/hook/Hook.java");

    /// <summary>От чего зависит собранное.</summary>
    public static string State => $"{Jdk} {Oldest} {Host.Hash(Host.Root, [Host.At("scripts/lib/MavenHook.cs"), Source])}";

    /// <summary>Кладёт hook.jar в папку. Порядок и время файлов постоянные, поэтому одинаковый исходник даёт одинаковый jar.</summary>
    /// <param name="source">Исходник другого коммита: замер сравнивает с ним нынешний.</param>
    public static void Assemble(string target, string? source = null)
    {
        Directory.CreateDirectory(target);
        var classes = Directory.CreateTempSubdirectory("sfah-maven.").FullName;
        try
        {
            var mise = Host.At(OperatingSystem.IsWindows() ? "scripts/mise.cmd" : "scripts/mise");
            Host.Run(mise, ["install", "-q", $"java@{Jdk}"]);
            var bin = Path.Combine(Host.Output(mise, "where", $"java@{Jdk}").Trim(), "bin");
            Host.Run(Path.Combine(bin, "javac" + Host.Exe), ["-Xlint:all", "-Werror", "--release", Oldest, "-encoding", "UTF-8", "-d", classes, source ?? Source]);
            var names = Directory.GetFiles(classes).Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal);
            Host.Run(Path.Combine(bin, "jar" + Host.Exe),
                ["--create", "--no-manifest", "--date", "1980-01-01T00:00:02Z", "--file", Path.Combine(target, "hook.jar"), .. names.SelectMany(name => new[] { "-C", classes, name })]);
        }
        finally
        {
            Host.Delete(classes);
        }
    }
}
