// Воркер Kotlin: один jar для всех платформ и две библиотеки, с которыми он работает. Сам компилятор он берёт у проекта, JDK в архиве нет.
#:include Host.cs

using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

internal static class KotlinWorker
{
    /// <summary>Им собран jar. Байт-код от сборки к сборке один, только пока закреплён компилятор.</summary>
    private const string Jdk = "temurin-25.0.5.1+2.0.LTS";
    /// <summary>Самая старая Java, на которой воркер запускается. То же число в src/kotlin.rs.</summary>
    private const string Oldest = "21";
    private const string Repository = "https://maven-central.storage-download.googleapis.com/maven2/";
    private const string Folder = "kotlin/worker";

    /// <summary>Под Windows arm64 Temurin этой версии нет. Там собираются без jar: ни воркер Kotlin, ни загрузчик Gradle на Windows не работают.</summary>
    public static bool HasJdk { get; } = !(OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.Arm64);

    /// <summary>От чего зависит собранное.</summary>
    public static string State => $"{Jdk} {Oldest} {Host.Hash(Host.Root, [Host.At("scripts/lib/KotlinWorker.cs"), Host.At($"{Folder}/jars.json"), .. Sources, .. Scripts])}";

    private static string[] Sources => [.. Directory.GetFiles(Host.At($"{Folder}/src"), "*.java", SearchOption.AllDirectories).Order(StringComparer.Ordinal)];

    private static string[] Scripts => [.. Directory.GetFiles(Host.At(Folder), "*.init.gradle").Order(StringComparer.Ordinal)];

    /// <summary>Кладёт в папку всё, что нужно воркеру.</summary>
    /// <param name="downloads">Где хранятся скачанные библиотеки.</param>
    public static void Assemble(string target, string downloads)
    {
        Directory.CreateDirectory(target);
        if (!HasJdk)
        {
            // Скрипты нужны и без воркера: по ним отвечает сама Gradle.
            foreach (var script in Scripts)
                File.Copy(script, Path.Combine(target, Path.GetFileName(script)), overwrite: true);
            return;
        }
        var jars = Jars(downloads);
        foreach (var file in jars.Concat(Scripts))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        var classes = Directory.CreateTempSubdirectory("sfah-kotlin.").FullName;
        try
        {
            var mise = Host.At(OperatingSystem.IsWindows() ? "scripts/mise.cmd" : "scripts/mise");
            Host.Run(mise, ["install", "-q", $"java@{Jdk}"]);
            var javac = Path.Combine(Host.Output(mise, "where", $"java@{Jdk}").Trim(), "bin", "javac" + Host.Exe);
            Host.Run(javac, ["-nowarn", "-proc:none", "--release", Oldest, "-encoding", "UTF-8", "-d", classes, "-cp", string.Join(Path.PathSeparator, jars), .. Sources]);
            Pack(classes, Path.Combine(target, "sfah-worker-kotlin.jar"));
        }
        finally
        {
            Host.Delete(classes);
        }
    }

    /// <summary>Порядок и время файлов постоянные, чтобы одинаковые исходники давали одинаковый jar. Сжатие зависело бы от версии .NET.</summary>
    private static void Pack(string classes, string jar)
    {
        using var archive = new ZipArchive(File.Create(jar), ZipArchiveMode.Create);
        foreach (var file in Directory.GetFiles(classes, "*.class", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var entry = archive.CreateEntry(Host.Slashes(Path.GetRelativePath(classes, file)), CompressionLevel.NoCompression);
            entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
            // Иначе права в архиве зависели бы от системы.
            entry.ExternalAttributes = 0;
            using var output = entry.Open();
            output.Write(File.ReadAllBytes(file));
        }
    }

    private static string[] Jars(string folder)
    {
        Directory.CreateDirectory(folder);
        using var client = new HttpClient();
        return [.. JsonNode.Parse(File.ReadAllText(Host.At($"{Folder}/jars.json")))!.AsObject().Select(jar =>
        {
            var file = Path.Combine(folder, jar.Key);
            var expected = (string)jar.Value!["sha256"]!;
            if (File.Exists(file) && Hash(File.ReadAllBytes(file)) == expected)
                return file;
            var content = client.GetByteArrayAsync(Repository + (string)jar.Value["path"]!).GetAwaiter().GetResult();
            if (Hash(content) != expected)
                throw new Refusal($"{jar.Key}: сумма не совпала с закреплённой");
            File.WriteAllBytes(file, content);
            return file;
        })];
    }

    private static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));
}
