using System.Security.Cryptography;
using System.Text;

namespace Sfah.Worker.Engine;

/// <summary>
/// Краткий список исходников одной сборки: хеш пути и хеш содержимого. По нему прежние сборки, которые точно не подходят, отсеиваются
/// без чтения всей записи. Подходящую всё равно проверяет полная сверка.
/// </summary>
internal static class Sources
{
    public const string Suffix = ".sources";

    /// <returns>Имя, одинаковое у сборок с одинаковыми исходниками.</returns>
    public static string Of(BuildRecord record, out byte[] data)
    {
        var prefix = record.Root + Path.DirectorySeparatorChar;
        using var stream = new MemoryStream();
        foreach (var path in record.Facts.Paths.Where(path => path.StartsWith(prefix, StringComparison.Ordinal) && (record.Facts.UseOf(path) & FileUse.Output) == 0).Order(StringComparer.Ordinal))
        {
            stream.Write(Short(path));
            stream.Write(Content(record.Facts.HashOf(path)));
        }
        data = stream.ToArray();
        return Convert.ToHexStringLower(SHA256.HashData(data))[..16];
    }

    private static byte[] Short(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text))[..8];

    private static byte[] Content(string? hash) => hash is { Length: >= 16 } ? Convert.FromHexString(hash.AsSpan(0, 16)) : new byte[8];

    /// <param name="current">Запись, от которой диск отличается на <paramref name="differences"/>.</param>
    public static bool MayMatch(string file, BuildRecord current, List<Difference> differences)
    {
        if (!File.Exists(file))
            return true;
        var data = File.ReadAllBytes(file);
        var known = new Dictionary<ulong, ulong>(data.Length / 16);
        for (var at = 0; at + 16 <= data.Length; at += 16)
            known[BitConverter.ToUInt64(data, at)] = BitConverter.ToUInt64(data, at + 8);
        foreach (var (path, kind) in differences)
        {
            if (!path.StartsWith(current.Root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || (current.Facts.UseOf(path) & FileUse.Output) != 0)
                continue;
            var name = BitConverter.ToUInt64(Short(path));
            if (kind == Change.Edited ? File.Exists(path) && known.TryGetValue(name, out var hash) && hash != BitConverter.ToUInt64(Content(Facts.Hash(path))) : kind == Change.Removed && known.ContainsKey(name))
                return false;
        }
        return true;
    }
}
