using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Sfah.Reuse;

namespace Sfah.Worker;

/// <summary>Словарь с вытеснением давно не использованных записей по суммарному весу.</summary>
internal sealed class LruCache<TKey, TValue>(long capacity) where TKey : notnull
{
    private readonly Lock _guard = new();
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value, long Weight)>> _map = [];
    private readonly LinkedList<(TKey Key, TValue Value, long Weight)> _order = new();
    private long _weight;
    private long _hits, _misses;

    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);

    public bool TryGet(TKey key, out TValue value)
    {
        lock (_guard)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _order.Remove(node);
                _order.AddFirst(node);
                value = node.Value.Value;
                _hits++;
                return true;
            }
            _misses++;
        }
        value = default!;
        return false;
    }

    /// <summary>Добавляет запись или возвращает ту, что успел добавить другой поток.</summary>
    public TValue Add(TKey key, TValue value, long weight)
    {
        lock (_guard)
        {
            if (_map.TryGetValue(key, out var existing))
                return existing.Value.Value;
            _map[key] = _order.AddFirst((key, value, weight));
            _weight += weight;
            while (_weight > capacity && _order.Last is { } last && _order.Count > 1)
            {
                _order.RemoveLast();
                _map.Remove(last.Value.Key);
                _weight -= last.Value.Weight;
            }
            return value;
        }
    }

    public void Clear()
    {
        lock (_guard)
        {
            _map.Clear();
            _order.Clear();
            _weight = 0;
        }
    }
}

/// <summary>
/// Хеши содержимого файлов. Повторно файл читается, только если изменились его размер, время записи, время изменения (ctime) или сам файл (inode):
/// ссылку могли перевести на другой, созданный в тот же миг.
/// Одного времени записи мало: его возвращают <c>touch -r</c>, <c>cp -p</c> и распаковка архивов.
/// </summary>
internal sealed class FileHashes
{
    private readonly record struct Stamp(long Length, long Written, long Changed, ulong Node);

    private readonly ConcurrentDictionary<string, (Stamp Stamp, FileContent Content)> _known = new(StringComparer.Ordinal);

    /// <param name="MayInclude">В тексте есть <c>&lt;include</c>. Элемент ли это документации, решает <see cref="IncludedFiles"/>.</param>
    /// <param name="MayNameFiles">В тексте есть директива <c>#line</c>. Файл, который она называет, компилятор может вложить в PDB.</param>
    /// <param name="MayNameKey">В тексте есть <c>AssemblyKeyFile</c>. Файл ключа, который называет этот атрибут, компилятор читает сам.</param>
    /// <param name="Changed">Время изменения до чтения, см. <see cref="Engine.FileState"/>.</param>
    public readonly record struct FileContent(string Hash, bool MayInclude, bool MayNameFiles, bool MayNameKey, long Changed);

    public FileContent Get(string path)
    {
        if (Engine.FileState.Of(path) is not { IsDirectory: false } state)
            throw new FileNotFoundException(null, path);
        var stamp = new Stamp(state.Length, state.Written, state.Changed, state.Node);
        if (_known.TryGetValue(path, out var known) && known.Stamp == stamp)
            return known.Content;

        var bytes = File.ReadAllBytes(path);
        var isCode = path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
        // В UTF-16 те же буквы записаны иначе.
        var isWide = isCode && bytes is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..];
        var content = new FileContent(
            Convert.ToHexStringLower(SHA256.HashData(bytes)), isWide || isCode && bytes.AsSpan().IndexOf("<include"u8) >= 0,
            isWide || isCode && HasLineDirective(bytes),
            isWide ? Decode(bytes).Contains("AssemblyKeyFile", StringComparison.Ordinal) : isCode && bytes.AsSpan().IndexOf("AssemblyKeyFile"u8) >= 0, stamp.Changed);

        // Файл, записанный только что, может измениться ещё раз с той же меткой времени, такой хеш не запоминается.
        if (bytes.Length == stamp.Length && Engine.FileState.Now - stamp.Changed > 1_000_000_000)
            _known[path] = (stamp, content);
        return content;
    }

    /// <summary>Текст в той кодировке, которую называет метка порядка байтов. Без неё это UTF-8.</summary>
    private static string Decode(byte[] bytes) => new StreamReader(new MemoryStream(bytes)).ReadToEnd();

    private static bool HasLineDirective(ReadOnlySpan<byte> bytes)
    {
        for (int next; (next = bytes.IndexOf("line"u8)) >= 0; bytes = bytes[(next + 4)..])
        {
            if (bytes[..next].TrimEnd(" \t"u8) is [.., (byte)'#'])
                return true;
        }
        return false;
    }

    // Сколько бы раз файл ни проверяли, путь worktree в нём ищется однажды.
    private readonly ConcurrentDictionary<string, (string Hash, string Portable)> _portable = new(StringComparer.Ordinal);

    /// <summary>Хеш текста, из которого убран путь worktree.</summary>
    /// <param name="hash">Хеш самого файла.</param>
    /// <exception cref="IOException">Файл не читается или уже не тот, чей хеш передан.</exception>
    public string GetPortable(string path, string hash, Func<string, string> portable)
    {
        if (_portable.TryGetValue(path, out var known) && known.Hash == hash)
            return known.Portable;
        var bytes = File.ReadAllBytes(path);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != hash)
            throw new IOException($"{path} changed while reading");
        var text = Encoding.UTF8.GetString(bytes);
        var moved = portable(text);
        var result = moved == text ? hash : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(moved)));
        _portable[path] = (hash, result);
        return result;
    }

    private readonly ConcurrentDictionary<(string Path, string Root), (string Hash, bool Names)> _naming = new();

    /// <summary>Назвал ли автор в файле папку этого worktree или то, что лежит за её пределами.</summary>
    /// <param name="hash">Хеш самого файла.</param>
    /// <exception cref="IOException">Файл не читается или уже не тот, чей хеш передан.</exception>
    public bool NamesRoot(string path, string hash, string root)
    {
        if (_naming.TryGetValue((path, root), out var known) && known.Hash == hash)
            return known.Names;
        var bytes = File.ReadAllBytes(path);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != hash)
            throw new IOException($"{path} changed while reading");
        var text = Decode(bytes);
        var names = text.Contains(root, StringComparison.Ordinal) || PlaceFinder.LeavesRoot(text, path, root);
        _naming[(path, root)] = (hash, names);
        return names;
    }

    public void Clear()
    {
        _known.Clear();
        _portable.Clear();
        _naming.Clear();
    }
}

/// <summary>Объекты, которые живут, пока ими кто-то пользуется. Сама таблица их не держит.</summary>
internal sealed class WeakTable<TKey, TValue> where TKey : notnull where TValue : class
{
    private readonly Dictionary<TKey, WeakReference<TValue>> _entries = [];
    private int _limit = 1024;

    public TValue? Find(TKey key)
    {
        lock (_entries)
            return _entries.TryGetValue(key, out var entry) && entry.TryGetTarget(out var value) ? value : null;
    }

    /// <summary>Возвращает прежний объект, если он ещё жив, иначе запоминает новый.</summary>
    public TValue Add(TKey key, TValue value)
    {
        lock (_entries)
        {
            if (_entries.TryGetValue(key, out var entry) && entry.TryGetTarget(out var known))
                return known;
            _entries[key] = new(value);
            if (_entries.Count > _limit)
            {
                foreach (var dead in _entries.Where(pair => !pair.Value.TryGetTarget(out _)).Select(pair => pair.Key).ToList())
                    _entries.Remove(dead);
                _limit = Math.Max(1024, _entries.Count * 2);
            }
            return value;
        }
    }

    public void Clear()
    {
        lock (_entries)
            _entries.Clear();
    }
}

/// <summary>
/// Синтаксические деревья по содержимому файла. Компиляция получает копию с собственным путём:
/// зелёные узлы у копий общие, а красные узлы, которые наращивает связывание, у каждой свои.
/// </summary>
internal sealed class TreeCache(long capacityChars)
{
    // Путь эталонного дерева не совпадает ни с одним файлом, поэтому WithFilePath всегда возвращает копию.
    private const string MasterPath = "\0sfah";

    private readonly record struct Content(string Checksum, SourceHashAlgorithm Algorithm, string Encoding, bool Embeddable);

    private readonly LruCache<(Content, CSharpParseOptions), SyntaxTree> _trees = new(capacityChars);

    // Тот же текст с другими параметрами разбора: обычно зелёное дерево подходит и для них.
    private readonly WeakTable<Content, SyntaxTree> _alive = new();

    public long Hits => _trees.Hits;
    public long Misses => _trees.Misses;

    public SyntaxTree Get(SourceText text, CSharpParseOptions options, string path)
    {
        var content = ContentOf(text);
        if (!_trees.TryGet((content, options), out var master))
        {
            master = _alive.Find(content) is { } known
                ? RootTrees.Exact(RootTrees.Take(known, options, default), options).WithFilePath(MasterPath)
                : SyntaxFactory.ParseSyntaxTree(text, options, MasterPath);
            master = _trees.Add((content, options), master, Math.Max(text.Length, 1));
            _alive.Add(content, master);
        }
        return master.WithFilePath(path);
    }

    /// <summary>Деревья корня живут дольше кэша. Пока он жив, новые компиляции берут зелёные узлы у него.</summary>
    public void Remember(IEnumerable<SyntaxTree> trees)
    {
        foreach (var tree in trees)
            _alive.Add(ContentOf(tree.GetText()), tree);
    }

    public void Clear() => _trees.Clear();

    /// <summary>Забывает и деревья живых корней: после расхождения с полной проверкой им больше нет веры.</summary>
    public void Forget()
    {
        Clear();
        _alive.Clear();
    }

    private static Content ContentOf(SourceText text) =>
        new(Convert.ToHexString(text.GetChecksum().AsSpan()), text.ChecksumAlgorithm, text.Encoding?.WebName ?? "", text.CanBeEmbedded);
}

/// <summary>
/// Метаданные сборок по содержимому файла. Символы фреймворка и пакетов Roslyn сам переиспользует между компиляциями,
/// которые ссылаются на один объект метаданных. Одинаковая ссылка тоже представлена одним объектом: по нему видно,
/// что зависимости worktree те же, что у корня.
/// </summary>
internal sealed class MetadataCache(FileHashes hashes, long capacityBytes)
{
    private readonly LruCache<string, AssemblyMetadata> _assemblies = new(capacityBytes);
    private readonly WeakTable<string, AssemblyMetadata> _alive = new();
    private readonly WeakTable<(string Path, string Hash, MetadataReferenceProperties Properties), SharedReference> _references = new();

    public long Hits => _assemblies.Hits;
    public long Misses => _assemblies.Misses;

    /// <param name="path">Путь, который увидит компиляция.</param>
    /// <param name="file">Где файл лежит на самом деле.</param>
    public PortableExecutableReference GetReference(string path, MetadataReferenceProperties properties, string file)
    {
        var reference = new SharedReference(this, path, properties, file);
        try
        {
            return properties.Kind == MetadataImageKind.Module ? reference : _references.Add((path, hashes.Get(file).Hash, properties), reference);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // О том, что файл не читается, скажет сама компиляция.
            return reference;
        }
    }

    private Metadata Load(string file, MetadataImageKind kind)
    {
        if (kind == MetadataImageKind.Module)
            return ModuleMetadata.CreateFromStream(File.OpenRead(file), PEStreamOptions.PrefetchEntireImage);

        var hash = hashes.Get(file).Hash;
        if (_assemblies.TryGet(hash, out var cached))
            return cached;

        var size = new FileInfo(file).Length;
        if (_alive.Find(hash) is { } known)
            return _assemblies.Add(hash, known, size);
        var manifest = ModuleMetadata.CreateFromStream(File.OpenRead(file), PEStreamOptions.PrefetchMetadata);
        var extra = manifest.GetModuleNames();
        if (extra.Length > 0)
        {
            // Дополнительные модули лежат рядом и в хеш не входят, поэтому такая сборка не кэшируется.
            var directory = Path.GetDirectoryName(file)!;
            return AssemblyMetadata.Create([manifest, .. extra.Select(name =>
                ModuleMetadata.CreateFromStream(File.OpenRead(Path.Combine(directory, name)), PEStreamOptions.PrefetchMetadata))]);
        }
        return _assemblies.Add(hash, _alive.Add(hash, AssemblyMetadata.Create(manifest)), size);
    }

    public void Clear() => _assemblies.Clear();

    public void Forget()
    {
        Clear();
        _alive.Clear();
        _references.Clear();
    }

    private sealed class SharedReference(MetadataCache cache, string path, MetadataReferenceProperties properties, string file)
        : PortableExecutableReference(properties, path)
    {
        // Ссылкой пользуется корень, и файла к тому времени может уже не быть.
        private Metadata? _metadata;

        protected override DocumentationProvider CreateDocumentationProvider() => DocumentationProvider.Default;

        protected override Metadata GetMetadataImpl() => _metadata ??= cache.Load(file, Properties.Kind);

        protected override PortableExecutableReference WithPropertiesImpl(MetadataReferenceProperties properties) =>
            cache.GetReference(FilePath!, properties, file);
    }
}

/// <summary>Метаданные одной проверки без общего кэша. Освобождаются вместе с ней.</summary>
internal sealed class OwnMetadata : IDisposable
{
    private readonly Dictionary<(string Path, MetadataImageKind Kind), (Metadata Metadata, IDisposable Owner)> _loaded = [];

    public PortableExecutableReference GetReference(string path, MetadataReferenceProperties properties) => new OwnReference(this, path, properties);

    private Metadata Load(string path, MetadataImageKind kind)
    {
        lock (_loaded)
        {
            if (_loaded.TryGetValue((path, kind), out var known))
                return known.Metadata;
            if (kind == MetadataImageKind.Assembly && MappedImage.Open(path) is { } image)
            {
                _loaded[(path, kind)] = (image.Metadata, image);
                return image.Metadata;
            }
            Metadata metadata = kind == MetadataImageKind.Module ? ModuleMetadata.CreateFromFile(path) : AssemblyMetadata.CreateFromFile(path);
            _loaded[(path, kind)] = (metadata, metadata);
            return metadata;
        }
    }

    public void Dispose()
    {
        foreach (var (_, owner) in _loaded.Values)
            owner.Dispose();
    }

    private sealed class OwnReference(OwnMetadata owner, string path, MetadataReferenceProperties properties)
        : PortableExecutableReference(properties, path)
    {
        protected override DocumentationProvider CreateDocumentationProvider() => DocumentationProvider.Default;

        protected override Metadata GetMetadataImpl() => owner.Load(FilePath!, Properties.Kind);

        protected override PortableExecutableReference WithPropertiesImpl(MetadataReferenceProperties properties) =>
            new OwnReference(owner, FilePath!, properties);
    }
}
