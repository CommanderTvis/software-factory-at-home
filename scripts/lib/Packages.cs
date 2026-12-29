// Пакеты nuget.org, из которых берутся части программы. Версию называет SDK, содержимое сверяется с закреплённым здесь или у вызывающего хешем.
#:include Host.cs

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
}
