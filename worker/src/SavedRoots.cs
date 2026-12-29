using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Roslyn.Utilities;
using Sfah.Reuse;

namespace Sfah.Worker;

/// <summary>
/// Корни на диске: то, что иначе терялось бы при остановке воркера. В записи лежат все входы корня и всё, что проверка о них узнала,
/// поэтому новый процесс разбирает файлы, а связывает только те, что с тех пор изменились. Запись ускоряет, но верить ей слепо
/// нельзя: повреждённая, чужая или неполная означает обычную полную проверку.
/// </summary>
internal sealed class SavedRoots(string directory, string objects, string compilerVersion, string roslyn, FileHashes hashes, TreeCache trees, MetadataCache metadata)
{
    // Меняется вместе с форматом записи.
    private const string Format = "sfah-root-1";
    private const long CapacityBytes = 2_000_000_000;
    private static readonly TimeSpan s_lifetime = TimeSpan.FromDays(30);

    private int _isPruned;

    /// <summary>Входы, которых у готового корня уже не спросить. Берутся до ответа, пока известно, что файлы не изменились.</summary>
    internal sealed record Inputs(string[] Args, string Cwd, string? LibDir, IReadOnlyDictionary<string, string> References, IReadOnlyDictionary<string, string> Configs);

    /// <summary>null, если запись не собрать.</summary>
    public Inputs? Capture(Request request, string[] args, CSharpCommandLineArguments parsed)
    {
        // Язык сообщений из командной строки не совпал бы с тем, на котором записаны имена в диагностиках.
        if (args.Any(arg => arg.StartsWith("/preferreduilang", StringComparison.OrdinalIgnoreCase)))
            return null;
        try
        {
            var references = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var reference in parsed.MetadataReferences)
            {
                // Относительную ссылку компилятор ищет в нескольких папках, а модуль лежит рядом с файлом, которого в записи нет.
                if (!Path.IsPathRooted(reference.Reference) || reference.Properties.Kind == MetadataImageKind.Module)
                    return null;
                references[reference.Reference] = (request.Files?.Get(reference.Reference) ?? hashes.Get(reference.Reference)).Hash;
            }
            var configs = parsed.AnalyzerConfigPaths.Distinct(StringComparer.Ordinal)
                .ToDictionary(path => path, path => (request.Files?.GetText(path) ?? CheckedFiles.ReadText(path)).Text, StringComparer.Ordinal);
            return new Inputs(args, request.Cwd, request.LibDir, references, configs);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Save(Root root, Inputs captured)
    {
        try
        {
            if (Pack(root, captured) is not { } payload)
                return;
            var path = PathOf(root.Inputs);
            Directory.CreateDirectory(directory);
            var partial = $"{path}.{Guid.NewGuid():N}";
            using (var file = File.Create(partial))
            {
                file.Write(SHA256.HashData(payload));
                file.Write(payload);
            }
            File.Move(partial, path, overwrite: true);
            if (Interlocked.Exchange(ref _isPruned, 1) == 0)
                Prune();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Без записи следующий процесс проверит проект целиком.
        }
    }

    public void Forget(CheckInputs inputs)
    {
        try
        {
            File.Delete(PathOf(inputs));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Папки ещё нет или её запретили менять. Тогда и записать сюда было нельзя.
        }
    }

    /// <summary>Корень из записи, если он подходит этим входам. При любом сомнении — null.</summary>
    public Root? Restore(Request request, CheckInputs inputs, CancellationToken cancellationToken)
    {
        var path = PathOf(inputs);
        try
        {
            if (!File.Exists(path))
                return null;
            var content = File.ReadAllBytes(path);
            if (content.Length < SHA256.HashSizeInBytes || !SHA256.HashData(content.AsSpan(SHA256.HashSizeInBytes)).AsSpan().SequenceEqual(content.AsSpan(0, SHA256.HashSizeInBytes)))
                return null;
            var root = Unpack(content, request, inputs, cancellationToken);
            if (root is not null)
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return root;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
        {
            Console.Error.WriteLine($"запись корня не подошла: {e}");
            return null;
        }
    }

    private string PathOf(CheckInputs inputs) => Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join('\0', Format, compilerVersion, Environment.Version, CultureInfo.CurrentUICulture.Name, inputs.Gate, inputs.Identity)))));

    private byte[]? Pack(Root root, Inputs captured)
    {
        if (root.Reference.Value is not { } reference)
            return null;
        var sources = root.Input.SyntaxTrees;
        var texts = new (string Path, int Length, byte[] Packed)?[sources.Length];
        Parallel.For(0, sources.Length, (i, state) =>
        {
            if (Original(root, sources[i]) is { } bytes)
                texts[i] = (sources[i].FilePath, bytes.Length, Compress(bytes));
            else
                state.Stop();
        });
        if (texts.Contains(null))
            return null;

        using var described = new MemoryStream();
        using (var writer = new BinaryWriter(described, Encoding.UTF8, leaveOpen: true))
        {
            if (!SavedCheck.TryWrite(writer, root.Check, sources.Length))
                return null;
        }

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            var inputs = root.Inputs;
            foreach (var value in (string[])[root.Worktree, inputs.Family, inputs.Variant, inputs.Directory, inputs.Identity, inputs.Analyzers, inputs.Worktree, captured.Cwd, captured.LibDir ?? "", Path.GetFileName(reference)])
                writer.Write(value);
            WriteAll(writer, captured.Args);
            WriteAll(writer, inputs.References);
            WriteAll(writer, inputs.Files);
            WriteAll(writer, captured.References);
            WriteAll(writer, captured.Configs);
            writer.Write((int)described.Length);
            WriteBlob(writer, Compress(described.GetBuffer().AsSpan(0, (int)described.Length)));
            writer.Write(texts.Length);
            foreach (var text in texts)
            {
                writer.Write(text!.Value.Path);
                writer.Write(text.Value.Length);
                WriteBlob(writer, text.Value.Packed);
            }
        }
        return stream.ToArray();
    }

    /// <summary>
    /// Байты файла, каким его видела проверка. Файл на диске агент мог уже изменить, поэтому сначала они восстанавливаются из текста,
    /// а годится только то, у чего прежний хеш.
    /// </summary>
    private static byte[]? Original(Root root, SyntaxTree tree)
    {
        if (!root.Inputs.Files.TryGetValue(root.Inputs.Portable(tree.FilePath), out var hash))
            return null;
        var text = tree.GetText();
        if (text.Encoding is { } encoding)
        {
            byte[] bytes = [.. encoding.Preamble, .. encoding.GetBytes(text.ToString())];
            if (IsOriginal(bytes))
                return bytes;
        }
        return File.Exists(tree.FilePath) && File.ReadAllBytes(tree.FilePath) is var current && IsOriginal(current) ? current : null;

        bool IsOriginal(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes)) == hash;
    }

    private Root? Unpack(byte[] content, Request request, CheckInputs next, CancellationToken cancellationToken)
    {
        using var reader = new BinaryReader(new MemoryStream(content, SHA256.HashSizeInBytes, content.Length - SHA256.HashSizeInBytes, writable: false, publiclyVisible: true));
        var (worktree, family, variant, home, identity, analyzers, origin, cwd, libDir, reference) =
            (reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString(),
                reader.ReadString(), reader.ReadString(), reader.ReadString());
        var args = ReadAll(reader);
        var references = ReadAll(reader);
        var hashed = ReadPairs(reader);
        var linked = ReadPairs(reader);
        var configs = ReadPairs(reader);
        var library = libDir.Length == 0 ? null : libDir;
        var parsed = CSharpCommandLineParser.Default.Parse(args, cwd, sdkDirectory: roslyn, library);
        var inputs = new CheckInputs(
            family, variant, home, identity, analyzers, parsed.ParseOptions, parsed.CompilationOptions.WithCryptoKeyFile(null), [.. references], hashed)
        {
            Worktree = origin,
            // Содержимое включённых файлов входит в имя записи, поэтому и имена в них те же.
            IncludedNames = next.IncludedNames,
        };
        // Для далёкого корня полная проверка дешевле, и разбирать его файлы незачем.
        if (!Roots.IsNear(next, inputs))
            return null;

        var stored = Path.Combine(objects, reference[..2], reference);
        if (!File.Exists(stored))
            return null;
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, hash) in linked)
        {
            if (Find(path, hash, worktree, request.Root) is not { } file)
                return null;
            found[path] = file;
        }

        var described = new byte[reader.ReadInt32()];
        Decompress(ReadBlob(reader).Span, described);
        var files = new SavedFiles(configs, found);
        for (var count = reader.ReadInt32(); count > 0; count--)
        {
            var (path, length) = (reader.ReadString(), reader.ReadInt32());
            files.Add(path, length, ReadBlob(reader));
        }

        var compiler = new RoslynCompiler(
            args, new BuildPaths(roslyn, cwd, roslyn, request.TempDir), library, AnalyzerStore.Nothing,
            (path, properties) => metadata.GetReference(path, properties, found[path]), check: true, worktree)
        {
            FileSystem = files, Trees = trees, Inputs = inputs, Keys = ReadKeys(parsed, worktree, request.Root),
            Saved = (compilation, options) =>
            {
                using var saved = new BinaryReader(new MemoryStream(described, writable: false));
                return SavedCheck.Read(saved, compilation, options, cancellationToken);
            },
        };
        compiler.Run(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (compiler.Checked is not { Check.Unfit: "" } root || !root.Input.ExternalReferences.All(r => r is PortableExecutableReference { FilePath: { } path } && linked.ContainsKey(path)))
            throw new InvalidDataException($"root could not be restored: {compiler.Refusal} {compiler.Checked?.Check.Unfit} {compiler.Output}");
        // Метаданные читаются сейчас, пока содержимое файлов известно: позже под тем же путём могла бы лежать другая сборка.
        foreach (var external in root.Input.ExternalReferences)
            ((PortableExecutableReference)external).GetMetadataNoCopy();
        return linked.All(pair => hashes.Get(found[pair.Key]).Hash == pair.Value) ? root with { Reference = new(stored) } : null;
    }

    /// <summary>
    /// Ключ подписи под путём корня. Самой папки корня может уже не быть, а у того, кто спросил, ключ такой же: его хеш входит в имя записи.
    /// </summary>
    private static Dictionary<string, byte[]> ReadKeys(CSharpCommandLineArguments parsed, string from, string to)
    {
        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (CheckInputs.KeyFiles(parsed).FirstOrDefault(path => File.Exists(WorktreeFiles.Move(path, from, to))) is { } key)
            keys[key] = File.ReadAllBytes(WorktreeFiles.Move(key, from, to));
        return keys;
    }

    /// <summary>Файл с тем же содержимым: на прежнем месте, в этом worktree или в хранилище.</summary>
    private string? Find(string path, string hash, string from, string to)
    {
        foreach (var candidate in (string[])[WorktreeFiles.Move(path, from, to), path, Path.Combine(objects, hash[..2], hash)])
        {
            if (File.Exists(candidate) && hashes.Get(candidate).Hash == hash)
                return candidate;
        }
        return null;
    }

    /// <summary>Записи проектов, к которым давно не возвращались, и самые старые, если места занято слишком много.</summary>
    private void Prune()
    {
        var left = CapacityBytes;
        foreach (var file in new DirectoryInfo(directory).GetFiles().OrderByDescending(file => file.LastWriteTimeUtc))
        {
            left -= file.Length;
            if (left < 0 || DateTime.UtcNow - file.LastWriteTimeUtc > s_lifetime)
                file.Delete();
        }
    }

    private static byte[] Compress(ReadOnlySpan<byte> bytes)
    {
        var packed = new byte[BrotliEncoder.GetMaxCompressedLength(bytes.Length)];
        return BrotliEncoder.TryCompress(bytes, packed, out var written, quality: 1, window: 20) ? packed[..written] : throw new InvalidDataException("text could not be compressed");
    }

    private static void Decompress(ReadOnlySpan<byte> packed, Span<byte> bytes)
    {
        if (!BrotliDecoder.TryDecompress(packed, bytes, out var written) || written != bytes.Length)
            throw new InvalidDataException("corrupted entry");
    }

    private static void WriteBlob(BinaryWriter writer, byte[] bytes)
    {
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    /// <summary>Часть уже прочитанной записи, без копии.</summary>
    private static ReadOnlyMemory<byte> ReadBlob(BinaryReader reader)
    {
        var length = reader.ReadInt32();
        var stream = (MemoryStream)reader.BaseStream;
        stream.TryGetBuffer(out var buffer);
        var memory = buffer.AsMemory((int)stream.Position, length);
        stream.Position += length;
        return memory;
    }

    private static void WriteAll(BinaryWriter writer, IReadOnlyCollection<string> values)
    {
        writer.Write(values.Count);
        foreach (var value in values)
            writer.Write(value);
    }

    private static void WriteAll(BinaryWriter writer, IReadOnlyDictionary<string, string> values)
    {
        writer.Write(values.Count);
        foreach (var (key, value) in values)
        {
            writer.Write(key);
            writer.Write(value);
        }
    }

    private static string[] ReadAll(BinaryReader reader)
    {
        var values = new string[reader.ReadInt32()];
        for (var i = 0; i < values.Length; i++)
            values[i] = reader.ReadString();
        return values;
    }

    private static Dictionary<string, string> ReadPairs(BinaryReader reader)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var count = reader.ReadInt32(); count > 0; count--)
        {
            var key = reader.ReadString();
            values[key] = reader.ReadString();
        }
        return values;
    }

    /// <summary>Файлы корня, какими их видела проверка. С диска не читается ничего.</summary>
    private sealed class SavedFiles(Dictionary<string, string> configs, Dictionary<string, string> references) : ICommonCompilerFileSystem
    {
        private readonly Dictionary<string, (int Length, ReadOnlyMemory<byte> Packed)> _texts = new(StringComparer.Ordinal);

        public void Add(string path, int length, ReadOnlyMemory<byte> packed) => _texts[path] = (length, packed);

        public bool FileExists(string filePath) => configs.ContainsKey(filePath) || references.ContainsKey(filePath) || _texts.ContainsKey(filePath);

        public Stream OpenFile(string filePath, FileMode mode, FileAccess access, FileShare share) => OpenFileEx(filePath, mode, access, share, 1, FileOptions.None, out _);

        public Stream OpenFileEx(
            string filePath, FileMode mode, FileAccess access, FileShare share, int bufferSize, FileOptions options, out string normalizedFilePath)
        {
            normalizedFilePath = Path.GetFullPath(filePath);
            if (configs.TryGetValue(filePath, out var config))
                return new MemoryStream(Encoding.UTF8.GetBytes(config));
            if (!_texts.TryGetValue(filePath, out var text))
                throw new FileNotFoundException(filePath);
            var bytes = new byte[text.Length];
            Decompress(text.Packed.Span, bytes);
            return new MemoryStream(bytes);
        }
    }
}
