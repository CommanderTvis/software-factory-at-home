// Пакеты nuget.org, из которых берутся части программы. Версию называет SDK, содержимое сверяется с закреплённым здесь или у вызывающего хешем.
#:include Host.cs

using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml.Linq;

internal static class Packages
{
    /// <summary>От чего зависит набор анализаторов.</summary>
    public static string State => Host.Hash(Host.Root, [Host.At("scripts/lib/Packages.cs")]);

    /// <summary>
    /// Пакеты с анализаторами, которые этот SDK подключает к проектам для .NET 8 и новее: ILLink для каждой версии .NET, а из пакетов со ссылочными
    /// сборками — для прежних, потому что пакеты своей версии лежат в самом SDK. Ответ — аргументы для worker/known.
    /// </summary>
    public static List<string> Analyzers(string sdk)
    {
        var bundled = XDocument.Load(Path.Combine(sdk, "Microsoft.NETCoreSdk.BundledVersions.props"));
        var major = int.Parse(Path.GetFileName(sdk).Split('.')[0]);
        var found = new List<string>();
        for (var net = major; net >= Oldest; net--)
        {
            Add("KnownILLinkPack", "Microsoft.NET.ILLink.Tasks", "ILLinkPackVersion", "");
            if (net == major)
                continue;
            Add("KnownFrameworkReference", "Microsoft.NETCore.App", "TargetingPackVersion", ".Ref");
            Add("KnownFrameworkReference", "Microsoft.AspNetCore.App", "TargetingPackVersion", ".Ref");

            void Add(string kind, string name, string attribute, string suffix)
            {
                var version = bundled.Descendants(kind).First(item => (string?)item.Attribute("Include") == name && (string?)item.Attribute("TargetFramework") == $"net{net}.0").Attribute(attribute)!.Value;
                var package = (name + suffix).ToLowerInvariant();
                if (!Hashes.TryGetValue((package, version), out var hash))
                    throw new Refusal($"SDK {Path.GetFileName(sdk)} берёт {package} {version}, а его хеша нет в scripts/lib/Packages.cs");
                found.Add("--package");
                found.Add(Fetch("artifacts/analyzers", package, version, hash, entry => entry.StartsWith("analyzers/dotnet/", StringComparison.Ordinal) && !entry.EndsWith(".resources.dll", StringComparison.Ordinal)));
            }
        }
        return found;
    }

    /// <summary>Самая старая версия .NET, чьи анализаторы компилируются вместе с воркером. У более старых поддержка кончилась.</summary>
    private const int Oldest = 8;

    /// <summary>Пакет, распакованный в папку внутри <paramref name="folder"/>, целиком или только нужные файлы.</summary>
    /// <param name="hash">SHA-512 пакета, как его называет каталог nuget.org.</param>
    public static string Fetch(string folder, string name, string version, string hash, Func<string, bool>? isNeeded = null)
    {
        var directory = Host.At($"{folder}/{name}.{version}");
        // Папка появляется целиком, поэтому прерванная загрузка начинается сначала.
        if (Directory.Exists(directory))
            return directory;
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        var address = $"https://api.nuget.org/v3-flatcontainer/{name}/{version}/{name}.{version}.nupkg";
        byte[] package;
        try
        {
            package = client.GetByteArrayAsync(address).GetAwaiter().GetResult();
        }
        catch (HttpRequestException e)
        {
            throw new Refusal($"не скачать {address}: {e.Message}");
        }
        if (Convert.ToBase64String(SHA512.HashData(package)) != hash)
            throw new Refusal($"{address}: хеш не совпал с закреплённым");
        var partial = $"{directory}.{Guid.NewGuid():N}";
        using (var archive = new ZipArchive(new MemoryStream(package)))
        {
            if (isNeeded is null)
                archive.ExtractToDirectory(partial);
            foreach (var entry in isNeeded is null ? [] : archive.Entries.Where(entry => entry.Name != "" && isNeeded(entry.FullName)))
            {
                var file = Path.GetFullPath(entry.FullName, partial);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                entry.ExtractToFile(file);
            }
        }
        Directory.Move(partial, directory);
        return directory;
    }

    private static readonly Dictionary<(string Package, string Version), string> Hashes = new()
    {
        [("microsoft.net.illink.tasks", "11.0.0")] = "RkPFHxgjzoPhOne9ujHLjGj1PnxtWTUbuntGPA0tRp4mXzvTamWNqO5h5JUj2FmPsPWlj73wY5JBUVWtWi13/A==",
        [("microsoft.net.illink.tasks", "10.0.15")] = "q/cuZxi8XPwa4dpK+7y9t3KoL7T6qQZUtIqqN96YKx1Kcgr/bhD0K3U+OaLlrWVn6R23UrsEr8FARqKYVuE3Zg==",
        [("microsoft.net.illink.tasks", "9.0.23")] = "qcTPCARQGfMZzEHzHVH5Ry8MtOmd8y0p0Yo3eRGoVaL11HW5Sxv/MAkv7jMSyzNr2FipPEkEm0Zdc+LmBAXkIg==",
        [("microsoft.net.illink.tasks", "8.0.34")] = "lInHviNuYNBhtrdVSl2qhL/fkr7WebqOWy345KB/0T2KBA00FDKbLLrBjFVBnDmip+9iFx0QSwpE7QWU2LQreQ==",
        [("microsoft.netcore.app.ref", "10.0.15")] = "fS+R/OlE7AEqsnQ5FzHYUAR5dw4l3jF4eXpmk8dCCas0BFRd4LNlpzZ4BYcLoOOY3IM7JuEoF/1gwdgr8rfF8Q==",
        [("microsoft.netcore.app.ref", "9.0.23")] = "+Ry23+CwUQr6X/qIST4CXk5gqyvHInI/MSX1oqWAF0cwHcxiZN8uJqBYwgD3JytVDw4ToAqkV4G3FwXTe55YwA==",
        [("microsoft.netcore.app.ref", "8.0.34")] = "QLps42KPNzKF1BPqXDJmCsUlImQbvXOs4J9ZaKJPAOGaH3Js0MCalnq213Hu93+meiiIu1GnajfDJb9EYOkBZg==",
        [("microsoft.aspnetcore.app.ref", "10.0.15")] = "scmS5owAPL7EYn5egcNtAU4AbuMFmOCkpf26W9m2GRgosPd6bL1KurB4jRADbfc0jOeBjuII6oxK3/EnOUBstA==",
        [("microsoft.aspnetcore.app.ref", "9.0.23")] = "tTUJLRivsRqJGITvyAYp732ZU5byuuaFOx4dbfl8sOpIkCvUckkpjL+occOQmeTVOMo0PIjE18biHqDdewwETg==",
        [("microsoft.aspnetcore.app.ref", "8.0.34")] = "U8ra1o/i+Sfb3QF30/f5MKfc7UVymmkhUd67UDxdx2cqZdMrX4mKS7ongx3mbRQmlX1YNnyUaW9IOtje/YTumw==",
    };

    /// <summary>
    /// Управляемые сборки официального .NET SDK целевой платформы (MIT): artifacts/target-sdks/{sdk}/{rid}/sdk/{sdk}.
    /// Сборки SDK содержат ReadyToRun-код своей архитектуры и различаются по SHA-256 между платформами, поэтому для
    /// кросс-компиляции worker/known и engine/weave берут файлы SDK той платформы, на которой программа будет запускаться.
    /// </summary>
    public static string TargetSdk(string sdkVersion, string rid)
    {
        var root = Host.At($"artifacts/target-sdks/{sdkVersion}/{rid}");
        var sdkDir = Path.Combine(root, "sdk", sdkVersion);
        if (Directory.Exists(sdkDir))
            return sdkDir;
        if (!SdkArchives.TryGetValue((sdkVersion, rid), out var archive))
            throw new Refusal($"нет закреплённого архива .NET SDK {sdkVersion} для {rid} в scripts/lib/Packages.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(root)!);
        var download = $"{root}.{Guid.NewGuid():N}.tmp";
        var partial = $"{root}.{Guid.NewGuid():N}";
        var major = sdkVersion.Split('.')[0];
        try
        {
            Console.WriteLine($"скачивание .NET SDK {sdkVersion} ({rid}) для сборки NativeAOT...");
            using (var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) })
            using (var response = client.GetAsync(archive.Url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
            {
                response.EnsureSuccessStatusCode();
                using var input = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
                using var output = File.Create(download);
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    hasher.AppendData(buffer, 0, read);
                    output.Write(buffer, 0, read);
                }
                var actual = Convert.ToHexStringLower(hasher.GetHashAndReset());
                if (!actual.Equals(archive.Sha512, StringComparison.OrdinalIgnoreCase))
                    throw new Refusal($"{archive.Url}: SHA-512 не совпал с закреплённым ({actual})");
            }

            Directory.CreateDirectory(partial);
            var partialRoot = Path.GetFullPath(partial) + Path.DirectorySeparatorChar;
            if (archive.Url.EndsWith(".zip", StringComparison.Ordinal))
            {
                using var zip = ZipFile.OpenRead(download);
                foreach (var entry in zip.Entries)
                {
                    if (entry.Name.Length == 0)
                        continue;
                    var normalized = NormalizeEntry(entry.FullName);
                    if (!IsNeededSdkEntry(normalized, sdkVersion, major))
                        continue;
                    var destination = Path.GetFullPath(normalized, partial);
                    if (!destination.StartsWith(partialRoot, StringComparison.Ordinal))
                        continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, overwrite: true);
                }
            }
            else
            {
                using var file = File.OpenRead(download);
                using var gzip = new GZipStream(file, CompressionMode.Decompress);
                using var tar = new TarReader(gzip);
                while (tar.GetNextEntry() is { } entry)
                {
                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                        continue;
                    var normalized = NormalizeEntry(entry.Name);
                    if (!IsNeededSdkEntry(normalized, sdkVersion, major))
                        continue;
                    var destination = Path.GetFullPath(normalized, partial);
                    if (!destination.StartsWith(partialRoot, StringComparison.Ordinal))
                        continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, overwrite: true);
                }
            }

            if (!File.Exists(Path.Combine(partial, "sdk", sdkVersion, "Microsoft.Build.dll")))
                throw new Refusal($"{archive.Url}: в архиве не нашлась sdk/{sdkVersion}/Microsoft.Build.dll");
            Directory.Move(partial, root);
            return sdkDir;
        }
        catch (HttpRequestException e)
        {
            throw new Refusal($"не скачать {archive.Url}: {e.Message}");
        }
        finally
        {
            if (File.Exists(download))
                File.Delete(download);
            if (Directory.Exists(partial))
                Host.Delete(partial);
        }

        static string NormalizeEntry(string raw)
        {
            var p = raw.Replace('\\', '/');
            while (p.StartsWith("./", StringComparison.Ordinal))
                p = p[2..];
            return p.TrimStart('/');
        }

        static bool IsNeededSdkEntry(string path, string version, string majorVersion)
        {
            if (path.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))
                return false;
            if (path.Equals($"sdk/{version}/Microsoft.NETCoreSdk.BundledVersions.props", StringComparison.Ordinal))
                return true;
            if (!path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return false;
            if (path.StartsWith($"sdk/{version}/", StringComparison.Ordinal))
                return !path.Contains("/FSharp/", StringComparison.Ordinal) && !path.Contains("/Templates/", StringComparison.Ordinal);
            if (path.StartsWith($"shared/Microsoft.NETCore.App/{majorVersion}.", StringComparison.Ordinal))
                return true;
            if (path.StartsWith("packs/Microsoft.NETCore.App.Ref/", StringComparison.Ordinal)
                || path.StartsWith("packs/Microsoft.AspNetCore.App.Ref/", StringComparison.Ordinal))
                return path.Contains("/analyzers/dotnet/cs/", StringComparison.Ordinal);
            return false;
        }
    }

    private static readonly Dictionary<(string Version, string Rid), (string Url, string Sha512)> SdkArchives = new()
    {
        [("10.0.404", "linux-x64")] = ("https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.404/dotnet-sdk-10.0.404-linux-x64.tar.gz", "577d0eb17fec33d029104c5c63a1ab0accc3e28776274abef2218dbac5af18d2109b5406d26b31d76f5c245215e3ba0926a94c20246c672c41847c9e1eb1dc50"),
        [("10.0.404", "linux-arm64")] = ("https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.404/dotnet-sdk-10.0.404-linux-arm64.tar.gz", "3533a3869da219cac45c567aadac3d8e96cdf1c6a04fe1c1d5fdeefea5d45af8424488f0144730d11b4a751f7ad546fb11e4c2b2725cd8401efee726711f8f11"),
        [("10.0.404", "osx-arm64")] = ("https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.404/dotnet-sdk-10.0.404-osx-arm64.tar.gz", "1c9a13f625d0c08f08ef5a53597bababe3d2473527e98db2199210940c69dd5fc599a39a4d7c30ebf297ca2334a81b2f64b9bf05ff99585de9af4a5d85215e96"),
        [("10.0.404", "osx-x64")] = ("https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.404/dotnet-sdk-10.0.404-osx-x64.tar.gz", "88ca5dac50562b619f852b1b9845f85243f00434be52d2149db18ab4dc05f527f3fca8e1dac82e87b9eeb46a98de1ba4a6d612714caf2222f37b95aeebb611b6"),
        [("10.0.404", "win-x64")] = ("https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.404/dotnet-sdk-10.0.404-win-x64.zip", "330ddd2665b43cd2e428216a0d8ea1ac7bb19b5434fdc530e62010dc3b52823a620bf95489d628e1ed6f5122401793ee4887cca4a019122361a1231497f632ee"),
        [("10.0.404", "win-arm64")] = ("https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.404/dotnet-sdk-10.0.404-win-arm64.zip", "55c041098c709c898d416eaea9a56ab1d17ee884167b2093a5b3d68935a283d15ea796a880b9cf281baccdab56eae1537fae91627f480a68dec081734f535cf5"),
        [("11.0.100", "linux-x64")] = ("https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.100/dotnet-sdk-11.0.100-linux-x64.tar.gz", "1bec9cca2ec689b1e80245b84f2b53c9441d1aa6daccf2ceb27490768bffa95954fa585bd275def31069d874d543d9ba9e6591fe9ade2dbd9f34ec5c0fd0050c"),
        [("11.0.100", "linux-arm64")] = ("https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.100/dotnet-sdk-11.0.100-linux-arm64.tar.gz", "cfa248bb1377606e868602fb5b4d66fa16b7546156593937d1982f7f2142e6ded76d71c4a26efdab99f87c46ab40c3c672ab1b57ef7fa25449efe5b140a55af4"),
        [("11.0.100", "osx-arm64")] = ("https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.100/dotnet-sdk-11.0.100-osx-arm64.tar.gz", "6c8978e0a8f24a04b69a539fe29edf0c68e3247e46e24afb4920ee479e2ce1256b17fdf0626f8835b9c743784c08b40ecb25abdd8dd49fc99d040daf1ddb4de2"),
        [("11.0.100", "osx-x64")] = ("https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.100/dotnet-sdk-11.0.100-osx-x64.tar.gz", "8e9c8835c4d1ed8e3045f1a00e5831b028fb090161d1acbeb6e8b26882cb783ff18ab04f478134bf51b538f2becbbf999737c18f17c568ef37fb94a91a03d6a5"),
        [("11.0.100", "win-x64")] = ("https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.100/dotnet-sdk-11.0.100-win-x64.zip", "5cdd9122c84873f090038548ebe8a4786e5c50a6b1b9792ca2c6dab82fd74a0d7f1d6cdf59e7dcd25e4903dd44f37af5d7ed73ecd3bca4d0cce948b5572452c3"),
        [("11.0.100", "win-arm64")] = ("https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.100/dotnet-sdk-11.0.100-win-arm64.zip", "8046f940a70c57428c09a732c9e618939af1695b06cba80fc536e2d2d23039cdc9eed314193aaa23ab20096480aa9e226d9f5fd166ea4357185f30ba31e37f7a"),
    };
}
