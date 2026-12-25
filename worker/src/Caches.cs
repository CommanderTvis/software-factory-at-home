using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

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

/// <summary>Хеши содержимого файлов. Повторно файл читается, только если изменились его размер или время записи.</summary>
internal sealed class FileHashes
{
    private readonly record struct Stamp(long Length, long WriteTicks);

    private readonly ConcurrentDictionary<string, (Stamp Stamp, FileContent Content)> _known = new(StringComparer.Ordinal);

    /// <param name="HasInclude">В файле есть <c>&lt;include</c>: документация может читать файлы мимо объявленных входов.</param>
    public readonly record struct FileContent(string Hash, bool HasInclude);

    public FileContent Get(string path)
    {
        var info = new FileInfo(path);
        var stamp = new Stamp(info.Length, info.LastWriteTimeUtc.Ticks);
        if (_known.TryGetValue(path, out var known) && known.Stamp == stamp)
            return known.Content;

        var bytes = File.ReadAllBytes(path);
        var content = new FileContent(
            Convert.ToHexStringLower(SHA256.HashData(bytes)),
            path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && bytes.AsSpan().IndexOf("<include"u8) >= 0);

        // Файл, записанный только что, может измениться ещё раз с той же меткой времени, такой хеш не запоминается.
        if (bytes.Length == stamp.Length && DateTime.UtcNow.Ticks - stamp.WriteTicks > TimeSpan.TicksPerSecond)
            _known[path] = (stamp, content);
        return content;
    }

    public void Clear() => _known.Clear();
}

/// <summary>
/// Синтаксические деревья по содержимому файла. Компиляция получает копию с собственным путём:
/// зелёные узлы у копий общие, а красные узлы, которые наращивает связывание, у каждой свои.
/// </summary>
internal sealed class TreeCache(long capacityChars)
{
    // Путь эталонного дерева не совпадает ни с одним файлом, поэтому WithFilePath всегда возвращает копию.
    private const string MasterPath = "\0sfah";

    private readonly record struct Key(string Checksum, SourceHashAlgorithm Algorithm, string Encoding, bool Embeddable, CSharpParseOptions Options);

    private readonly LruCache<Key, SyntaxTree> _trees = new(capacityChars);

    public long Hits => _trees.Hits;
    public long Misses => _trees.Misses;

    public SyntaxTree Get(SourceText text, CSharpParseOptions options, string path)
    {
        var checksum = Convert.ToHexString(text.GetChecksum().AsSpan());
        var key = new Key(checksum, text.ChecksumAlgorithm, text.Encoding?.WebName ?? "", text.CanBeEmbedded, options);
        if (!_trees.TryGet(key, out var master))
        {
            master = SyntaxFactory.ParseSyntaxTree(text, options, MasterPath);
            master = _trees.Add(key, master, Math.Max(text.Length, 1));
        }
        return master.WithFilePath(path);
    }

    public void Clear() => _trees.Clear();
}

/// <summary>
/// Метаданные сборок по содержимому файла. Символы фреймворка и пакетов Roslyn сам переиспользует
/// между компиляциями, которые ссылаются на один объект метаданных.
/// </summary>
internal sealed class MetadataCache(FileHashes hashes, long capacityBytes)
{
    private readonly LruCache<string, AssemblyMetadata> _assemblies = new(capacityBytes);

    public long Hits => _assemblies.Hits;
    public long Misses => _assemblies.Misses;

    public PortableExecutableReference GetReference(string path, MetadataReferenceProperties properties) =>
        new SharedReference(this, path, properties);

    private Metadata Load(string path, MetadataImageKind kind)
    {
        if (kind == MetadataImageKind.Module)
            return ModuleMetadata.CreateFromStream(File.OpenRead(path), PEStreamOptions.PrefetchEntireImage);

        var hash = hashes.Get(path).Hash;
        if (_assemblies.TryGet(hash, out var cached))
            return cached;

        var manifest = ModuleMetadata.CreateFromStream(File.OpenRead(path), PEStreamOptions.PrefetchMetadata);
        var extra = manifest.GetModuleNames();
        if (extra.Length > 0)
        {
            // Дополнительные модули лежат рядом и в хеш не входят, поэтому такая сборка не кэшируется.
            var directory = Path.GetDirectoryName(path)!;
            return AssemblyMetadata.Create([manifest, .. extra.Select(name =>
                ModuleMetadata.CreateFromStream(File.OpenRead(Path.Combine(directory, name)), PEStreamOptions.PrefetchMetadata))]);
        }
        return _assemblies.Add(hash, AssemblyMetadata.Create(manifest), new FileInfo(path).Length);
    }

    public void Clear() => _assemblies.Clear();

    private sealed class SharedReference(MetadataCache cache, string path, MetadataReferenceProperties properties)
        : PortableExecutableReference(properties, path)
    {
        protected override DocumentationProvider CreateDocumentationProvider() => DocumentationProvider.Default;

        protected override Metadata GetMetadataImpl() => cache.Load(FilePath!, Properties.Kind);

        protected override PortableExecutableReference WithPropertiesImpl(MetadataReferenceProperties properties) =>
            new SharedReference(cache, FilePath!, properties);
    }
}

/// <summary>Метаданные одной проверки без общего кэша. Освобождаются вместе с ней.</summary>
internal sealed class OwnMetadata : IDisposable
{
    private readonly Dictionary<(string Path, MetadataImageKind Kind), Metadata> _loaded = [];

    public PortableExecutableReference GetReference(string path, MetadataReferenceProperties properties) => new OwnReference(this, path, properties);

    private Metadata Load(string path, MetadataImageKind kind)
    {
        lock (_loaded)
        {
            if (!_loaded.TryGetValue((path, kind), out var metadata))
                _loaded[(path, kind)] = metadata = kind == MetadataImageKind.Module ? ModuleMetadata.CreateFromFile(path) : AssemblyMetadata.CreateFromFile(path);
            return metadata;
        }
    }

    public void Dispose()
    {
        foreach (var metadata in _loaded.Values)
            metadata.Dispose();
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
