// Папки проверки, загрузка исходников тестов и пакетов. Подключается через #:include.
#:include ../../lib/Direct.cs

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

internal static class Store
{
    /// <summary>Всё, что можно построить заново: исходники тестов, IL, эталонные программы.</summary>
    public static string Root => Host.At("artifacts/direct/tests");

    public static string At(string path) => Path.Combine(Root, path);

    /// <summary>src/tests репозитория runtime того же коммита, что и компилятор.</summary>
    public static string Tests => Host.At("artifacts/direct/tests-src/src/runtime/src/tests");
    public static string Extensions => Host.At("artifacts/direct/tests-src/src/arcade/src/Microsoft.DotNet.XUnitExtensions.Shared");

    public static readonly string Commit = File.ReadLines(Host.At("roslyn/versions.txt")).First(line => line.StartsWith(Direct.Sdk + " ", StringComparison.Ordinal)).Split(' ')[1];

    public static void FetchTests()
    {
        var folder = Host.At("artifacts/direct/tests-src");
        var stamp = Path.Combine(folder, ".git/sfah-fetched");
        if (File.Exists(stamp) && File.ReadAllText(stamp) == Commit)
            return;
        Host.Delete(folder);
        Host.Run("git", ["init", "-q", folder]);
        void Git(params string[] arguments) => Host.Run("git", ["-C", folder, .. arguments]);
        Git("config", "core.autocrlf", "false");
        Git("remote", "add", "origin", "https://github.com/dotnet/dotnet");
        Git("sparse-checkout", "set", "--cone", "src/runtime/src/tests", "src/arcade/src/Microsoft.DotNet.XUnitExtensions.Shared");
        Git("fetch", "-q", "--depth", "1", "--filter=blob:none", "origin", Commit);
        Git("checkout", "-q", "FETCH_HEAD");
        File.WriteAllText(stamp, Commit);
    }

    /// <summary>Папка распакованного пакета NuGet.</summary>
    public static string Package(string name, string version)
    {
        var folder = At($"packages/{name}.{version}");
        lock (s_packages)
        {
            if (Directory.Exists(folder))
                return folder;
            using var client = new HttpClient();
            var bytes = client.GetByteArrayAsync($"https://api.nuget.org/v3-flatcontainer/{name}/{version}/{name}.{version}.nupkg").Result;
            var fresh = folder + ".new";
            Host.Delete(fresh);
            Directory.CreateDirectory(fresh);
            using (var zip = new ZipArchive(new MemoryStream(bytes)))
                zip.ExtractToDirectory(fresh);
            Directory.Move(fresh, folder);
        }
        return folder;
    }

    private static readonly Lock s_packages = new();

    private static readonly Lazy<string> s_ilasm = new(() =>
    {
        var file = Path.Combine(Package("runtime.linux-x64.microsoft.netcore.ilasm", Direct.Version), "runtimes/linux-x64/native/ilasm");
#pragma warning disable CA1416
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return file;
    });

    public static string Ilasm => s_ilasm.Value;

    public static string DotnetRoot { get; } = Path.GetFullPath("../../..", System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());

    /// <summary>Набор ссылок, с которым компилирует SDK.</summary>
    public static string Pack(string name) => Directory.GetDirectories(Path.Combine(DotnetRoot, "packs", name), "11.*").Order(StringComparer.Ordinal).Last();

    public static string Hash(params IEnumerable<string> parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in parts)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(part));
            hash.AppendData([0]);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..24];
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> s_files = new();

    /// <summary>Хеш содержимого. Файлы за один запуск не меняются.</summary>
    public static string HashFile(string file) => s_files.GetOrAdd(file, f => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(f))));

    /// <summary>Хеш папки: имена и содержимое всех файлов.</summary>
    public static string HashFolder(string folder) => Hash(Host.Files(folder).Order(StringComparer.Ordinal).SelectMany(f => new[] { Path.GetRelativePath(folder, f), HashFile(f) }));
}
