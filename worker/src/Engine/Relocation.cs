using System.Text.RegularExpressions;
using System.Text;
using System.Text.Json;

namespace Sfah.Worker.Engine;

/// <summary>Замена корня одного worktree на корень другого (и коммита на коммит) в путях, строках и текстовых файлах.</summary>
internal sealed partial class Relocation
{
    private static readonly System.Buffers.SearchValues<byte> s_hexLower = System.Buffers.SearchValues.Create("0123456789abcdef"u8);
    private static readonly System.Buffers.SearchValues<byte> s_hexAny = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF"u8);

    private (byte[] From, byte[] To, bool IsPath)[] _pairs = [];
    private byte[][] _wide = [];
    private byte[][] _wideTo = [];
    private string[] _texts = [];
    private readonly string _fromPrefix, _toPrefix;

    public string From { get; }
    public string To { get; }

    public Relocation(string from, string to, string fromCommit, string toCommit)
    {
        (From, To) = (from, to);
        _fromPrefix = from + System.IO.Path.DirectorySeparatorChar;
        _toPrefix = to + System.IO.Path.DirectorySeparatorChar;
        Add(from, to, isPath: true);
        // В JSON часть символов пути записана иначе.
        static string Escape(string path) => JsonEncodedText.Encode(path).ToString();
        if (Escape(from) != from)
            Add(Escape(from), Escape(to), isPath: true);
        // DataContractJsonSerializer экранирует и косую черту.
        if (from.Contains('/'))
            Add(Escape(from).Replace("/", "\\/"), Escape(to).Replace("/", "\\/"), isPath: true);
        if (fromCommit != toCommit)
            Add(fromCommit, toCommit);
    }

    /// <summary>
    /// Назван ли в этих байтах один из двух worktree или его коммит, хотя бы внутри другого имени. Новый опасен так же, как прежний: условие
    /// на его путь у соседа не выполнялось, а здесь выполнится.
    /// </summary>
    public bool IsNamed(byte[] content)
    {
        var span = content.AsSpan();
        foreach (var (from, to, _) in _pairs)
            if (span.IndexOf(from) >= 0 || span.IndexOf(to) >= 0)
                return true;
        if (IsWide(span) || span.IndexOf((byte)0) >= 0)
            foreach (var wideTo in _wideTo)
                if (span.IndexOf(wideTo) >= 0)
                    return true;
        return IsInBinary(span);
    }

    private const int HashLength = 64;

    /// <summary>Хеши, которые здесь другие. Их сотни, и искать каждый по отдельности было бы долго.</summary>
    private readonly Dictionary<string, string> _hashes = new(StringComparer.Ordinal);

    /// <summary>Заменять ещё и этот хеш SHA-256, записанный строчными цифрами.</summary>
    public void AddHash(string from, string to)
    {
        if (from != to)
            _hashes[from] = to;
    }

    /// <summary>Заменяет хеши прямо в <paramref name="content"/> или только ищет их.</summary>
    private bool TakeHashes(ReadOnlySpan<byte> content, Span<byte> target)
    {
        var isFound = false;
        var names = _hashes.GetAlternateLookup<ReadOnlySpan<char>>();
        Span<char> name = stackalloc char[HashLength];
        for (var at = 0; _hashes.Count > 0 && at + HashLength <= content.Length;)
        {
            // Если последний знак окна не цифра, раньше следующего за ним хеш начаться не может.
            var bad = content.Slice(at, HashLength).LastIndexOfAnyExcept(s_hexLower);
            if (bad >= 0)
            {
                at += bad + 1;
                continue;
            }
            Encoding.ASCII.GetChars(content.Slice(at, HashLength), name);
            if (names.TryGetValue(name, out var moved))
            {
                isFound = true;
                if (target.IsEmpty)
                    return true;
                Encoding.ASCII.GetBytes(moved, target.Slice(at, HashLength));
            }
            at += HashLength;
        }
        return isFound;
    }

    /// <summary>Заменять ещё и это.</summary>
    public void Add(string from, string to, bool isPath = false)
    {
        if (from == to)
            return;
        _pairs = [.. _pairs, (Encoding.UTF8.GetBytes(from), Encoding.UTF8.GetBytes(to), isPath)];
        _wide = [.. _wide, Encoding.Unicode.GetBytes(from)];
        _wideTo = [.. _wideTo, Encoding.Unicode.GetBytes(to)];
        _texts = [.. _texts, from];
    }

    /// <summary>Папки, которые здесь называются иначе.</summary>
    private (string From, string To)[] _folders = [];

    /// <summary>Заменять ещё и имя папки, в текстах и в путях.</summary>
    public void AddFolder(string from, string to)
    {
        if (from == to)
            return;
        Add(from, to);
        _folders = [.. _folders, ($"/{from}/", $"/{to}/")];
    }

    /// <summary>Путь внутри прежнего worktree становится таким же путём в новом, остальные не меняются.</summary>
    public string Path(string path)
    {
        if (path == From)
            return To;
        if (!path.StartsWith(_fromPrefix, StringComparison.Ordinal))
            return path;
        var inside = path[From.Length..];
        foreach (var (from, to) in _folders)
            inside = (inside + "/").Replace(from, to, StringComparison.Ordinal)[..^1];
        return To + inside;
    }

    /// <summary>Обратно: где этот файл лежит у соседа.</summary>
    public string Original(string path)
    {
        if (!path.StartsWith(_toPrefix, StringComparison.Ordinal))
            return path;
        var inside = path[To.Length..];
        foreach (var (from, to) in _folders)
            inside = (inside + "/").Replace(to, from, StringComparison.Ordinal)[..^1];
        return From + inside;
    }

    /// <summary>Хеши содержимого, записанные в файле: SHA-256 цифрами или в base64. В нижнем регистре и цифрами.</summary>
    public static void FindContentHashes(ReadOnlySpan<byte> content, Action<string> found)
    {
        const int Encoded = 44;
        Span<byte> bytes = stackalloc byte[HashLength / 2];
        for (var at = 0; content[at..].IndexOf((byte)'=') is >= 0 and var next; at += next + 1)
        {
            var end = at + next + 1;
            // Два знака равенства в конце бывают у хешей другой длины.
            if (end >= Encoded && System.Buffers.Text.Base64.DecodeFromUtf8(content[(end - Encoded)..end], bytes, out _, out var written) == System.Buffers.OperationStatus.Done && written == bytes.Length)
                found(Convert.ToHexStringLower(bytes));
        }
        for (var at = 0; at + HashLength <= content.Length;)
        {
            var bad = content.Slice(at, HashLength).LastIndexOfAnyExcept(s_hexAny);
            if (bad >= 0)
            {
                at += bad + 1;
                continue;
            }
            found(Encoding.ASCII.GetString(content.Slice(at, HashLength)).ToLowerInvariant());
            at += HashLength;
        }
    }

    public string Text(string text) => _texts.Any(known => text.Contains(known, StringComparison.Ordinal)) ? Encoding.UTF8.GetString(Replace(Encoding.UTF8.GetBytes(text)) ?? Encoding.UTF8.GetBytes(text)) : text;

    /// <summary>null: заменять нечего.</summary>
    public byte[]? Replace(ReadOnlySpan<byte> content)
    {
        var result = ReplaceTexts(content);
        if (IsWide(content) || !TakeHashes(result ?? content, []))
            return result;
        result ??= content.ToArray();
        TakeHashes(result, result);
        return result;
    }

    private byte[]? ReplaceTexts(ReadOnlySpan<byte> content)
    {
        if (IsWide(content))
            return Replace(Encoding.UTF8.GetBytes(Encoding.Unicode.GetString(content))) is { } text ? Encoding.Unicode.GetBytes(Encoding.UTF8.GetString(text)) : null;
        MemoryStream? result = null;
        var written = 0;
        Span<int> places = stackalloc int[_pairs.Length];
        places.Fill(-1);
        for (var at = 0; Next(content, at, places) is var (index, pair) && index >= 0;)
        {
            result ??= new MemoryStream(content.Length + 256);
            result.Write(content[written..index]);
            result.Write(_pairs[pair].To);
            at = written = index + _pairs[pair].From.Length;
        }
        if (result is null)
            return null;
        result.Write(content[written..]);
        return result.ToArray();
    }

    /// <summary>То же для исходника от WriteCodeFragment. null: он записан незнакомо.</summary>
    public byte[]? ReplaceInFragment(ReadOnlySpan<byte> content)
    {
        ReadOnlySpan<byte> preamble = content.StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble : [];
        return CodeFragment.Replace(Encoding.UTF8.GetString(content[preamble.Length..]), Text) is { } text ? [.. preamble, .. Encoding.UTF8.GetBytes(text)] : null;
    }

    /// <summary>Текст в UTF-16: так пишет WriteLinesToFile с Encoding="Unicode".</summary>
    private static bool IsWide(ReadOnlySpan<byte> content) => content is [0xFF, 0xFE, ..] && content.Length % 2 == 0;

    [GeneratedRegex("\"\\)*\\s*\\+\\s*\\(*\"")]
    private static partial Regex Joint();

    /// <summary>Путь записан в исходнике суммой строк одинаковой длины: в другом worktree и разрезан он иначе.</summary>
    public bool IsCut(ReadOnlySpan<byte> content)
    {
        if (From == To || content.IndexOf("+"u8) < 0 || content.IndexOf(Encoding.UTF8.GetBytes(System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(From)) ?? From)) < 0)
            return false;
        var text = Encoding.UTF8.GetString(content);
        if (Joint().Replace(text, "\u0001") is var joined && joined.Length == text.Length)
            return false;
        // Линия разреза видна и тогда, когда сам корень уцелел, а разрезано его продолжение.
        var pattern = string.Join("\u0001?", From.Select(c => Regex.Escape(c.ToString())));
        return Regex.Matches(joined, pattern + "[^\"\n]*").Any(match => match.Value.Contains('\u0001'));
    }

    /// <summary>Прежний корень в двоичном файле: заменить его нельзя.</summary>
    public bool IsInBinary(ReadOnlySpan<byte> content)
    {
        if (IsWide(content) || content.IndexOf((byte)0) < 0)
            return false;
        foreach (var wide in _wide)
            if (content.IndexOf(wide) >= 0)
                return true;
        return Next(content, 0).Index >= 0 || TakeHashes(content, []);
    }

    private (int Index, int Pair) Next(ReadOnlySpan<byte> content, int start)
    {
        Span<int> places = stackalloc int[_pairs.Length];
        places.Fill(-1);
        return Next(content, start, places);
    }

    /// <param name="places">Где в последний раз нашлась каждая из строк. То, чего впереди нет, второй раз не ищется: файлы бывают большими.</param>
    private (int Index, int Pair) Next(ReadOnlySpan<byte> content, int start, Span<int> places)
    {
        var best = (Index: -1, Pair: 0);
        for (var i = 0; i < _pairs.Length; i++)
        {
            if (places[i] < start)
                places[i] = Find(content, start, _pairs[i].From, _pairs[i].IsPath);
            if (places[i] < content.Length && (best.Index < 0 || places[i] < best.Index))
                best = (places[i], i);
        }
        return best;
    }

    /// <returns>Длина содержимого, если дальше этого нет.</returns>
    private static int Find(ReadOnlySpan<byte> content, int start, byte[] text, bool isPath)
    {
        while (content[start..].IndexOf(text) is >= 0 and var found)
        {
            var end = start + found + text.Length;
            // «/repo/a» не должен найтись в «/repo/ab» и «/repo/a.old».
            if (!isPath || end >= content.Length || !(char.IsAsciiLetterOrDigit((char)content[end]) || content[end] is (byte)'_' or (byte)'-' or (byte)'.' or >= 0x80))
                return start + found;
            // Не на длину имени: настоящее может начинаться внутри отвергнутого.
            start += found + 1;
        }
        return content.Length;
    }
}
