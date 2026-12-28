using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Sfah.Worker.Engine;

/// <summary>
/// Список файлов для сервера, который пишет задача GenerateStaticWebAssetsManifest. В нём полные пути и хеш его собственного содержимого,
/// поэтому после замены пути хеш считается заново так же, как в SDK (<c>StaticWebAssetsManifest.ComputeManifestHash</c>).
/// </summary>
internal static class AssetManifest
{
    private static readonly string[] Hashed = ["Source", "BasePath", "Mode", "ManifestType", "ReferencedProjectsConfiguration", "DiscoveryPatterns", "Assets", "Endpoints"];

    public static bool Is(ReadOnlySpan<byte> content) =>
        content.StartsWith("{\"Version\":"u8) && content[..Math.Min(content.Length, 32)].IndexOf("\"Hash\":\""u8) >= 0 && content.IndexOf("\"ManifestType\":"u8) >= 0;

    /// <summary>Хеш, который в нём записан.</summary>
    public static string? HashOf(byte[] content)
    {
        using var manifest = JsonDocument.Parse(content);
        return manifest.RootElement.TryGetProperty("Hash", out var hash) ? hash.GetString() : null;
    }

    /// <summary>Хеш, который записал бы SDK. null: такого списка мы не знаем.</summary>
    public static string? Compute(byte[] content)
    {
        using var manifest = JsonDocument.Parse(content);
        var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes, new JsonWriterOptions { SkipValidation = true }))
        {
            foreach (var name in Hashed)
            {
                if (!manifest.RootElement.TryGetProperty(name, out var value))
                    return null;
                Write(writer, value);
            }
        }
        return Convert.ToBase64String(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));
    }

    /// <summary>Тот же список после замены пути, с новым хешем. null: прежний хеш посчитан незнакомо, и нового не узнать.</summary>
    public static byte[]? Rehash(byte[] content, byte[] moved)
    {
        if (HashOf(content) is not { Length: > 0 } old || Compute(content) != old || Compute(moved) is not { } hash)
            return null;
        // Хеш стоит в начале файла, и косой черты с плюсом SDK в нём не экранирует.
        var at = moved.AsSpan().IndexOf(Encoding.ASCII.GetBytes(old));
        if (at < 0 || hash.Length != old.Length)
            return null;
        byte[] result = [.. moved];
        Encoding.ASCII.GetBytes(hash, result.AsSpan(at));
        return result;
    }

    /// <summary>В файле знаки вроде плюса стоят как есть, а для хеша SDK пишет их кодами. Только время он в обоих случаях пишет одинаково.</summary>
    private static void Write(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    if (property.Name == "LastWriteTime" && property.Value.TryGetDateTimeOffset(out var time))
                        writer.WriteStringValue(time);
                    else
                        Write(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                    Write(writer, item);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
