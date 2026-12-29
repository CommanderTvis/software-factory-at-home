// Закреплённые в tools.json Gradle и JDK: скачивание со сверкой суммы.
#:include Lab.cs

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

internal static class Tools
{
    /// <summary>Ставит недостающее из того, что нужно. Папка — как в tools.json: gradle/gradle-9.9.4, jdk/25.</summary>
    public static void Install(Func<string, bool> isNeeded)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        foreach (var tool in JsonSerializer.Deserialize(File.ReadAllText(Host.At("gradle/restore/tools.json")), ToolJson.Default.ToolArray)!)
        {
            var folder = Path.Combine(Lab.Root, tool.Folder);
            if (!isNeeded(tool.Folder) || Directory.Exists(folder))
                continue;
            var temporary = folder + ".new";
            Host.Delete(temporary);
            Directory.CreateDirectory(temporary);
            var archive = Path.Combine(temporary, "archive");
            using (var file = File.Create(archive))
            using (var body = client.GetStreamAsync(tool.Url).GetAwaiter().GetResult())
                body.CopyTo(file);
            using (var file = File.OpenRead(archive))
                if (Convert.ToHexStringLower(SHA256.HashData(file)) != tool.Sha256)
                    throw new Refusal($"{tool.Url}: сумма не совпала с закреплённой");
            if (tool.Url.EndsWith(".zip", StringComparison.Ordinal))
                Host.Run("unzip", ["-q", archive, "-d", temporary]);
            else
                Host.Run("tar", ["-xzf", archive, "-C", temporary]);
            // В архиве одна папка.
            Directory.Move(Directory.GetDirectories(temporary).Single(), folder);
            Host.Delete(temporary);
            Console.WriteLine(tool.Folder);
        }
    }
}

internal sealed record Tool(string Folder, string Url, string Sha256);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Tool[]))]
internal sealed partial class ToolJson : JsonSerializerContext;
