using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Symbols;

namespace Sfah.Worker;

/// <summary>Чем это место отличается от других и какие входы одинаковы с точностью до места.</summary>
internal sealed partial class PlaceFinder(string directory, FileHashes hashes)
{
    private readonly ConcurrentDictionary<string, (string Hash, string Commit)> _commits = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Hash, Places Place, string Portable)> _texts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _identities = new(StringComparer.Ordinal);

    /// <summary>Это место или null, если результат такой компиляции не переносится.</summary>
    public Places? Find(CSharpCommandLineArguments parsed, Request request)
    {
        // Знаки, которые в документации записываются иначе, и слишком короткий корень, который встретится в тексте случайно.
        if (request.Root.Length < 4 || request.Root.AsSpan().IndexOfAny("&<>\"'{}") >= 0
            || !parsed.PathMap.IsEmpty || !parsed.EmitOptions.InstrumentationKinds.IsEmpty
            || parsed.CompilationOptions.OutputKind == OutputKind.NetModule || parsed.CompilationOptions.CryptoKeyContainer is not null
            || parsed.EmitPdb && parsed.EmitOptions.DebugInformationFormat == Microsoft.CodeAnalysis.Emit.DebugInformationFormat.Pdb)
            return null;
        var commit = "";
        foreach (var file in parsed.SourceFiles)
        {
            if (ResultCache.IsIntermediate(file.Path, request.Root) && file.Path.EndsWith("AssemblyInfo.cs", StringComparison.OrdinalIgnoreCase))
                commit = FindCommit(file.Path);
        }
        return new Places(request.Root, request.OutputRoot, commit);
    }

    private string FindCommit(string path)
    {
        try
        {
            var hash = hashes.Get(path).Hash;
            if (_commits.TryGetValue(path, out var known) && known.Hash == hash)
                return known.Commit;
            var commit = Version().Match(File.ReadAllText(path)).Groups[1].Value;
            _commits[path] = (hash, commit);
            return commit;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // О том, что файл не читается, скажет компиляция.
            return "";
        }
    }

    /// <summary>
    /// Называет ли директива файл за пределами worktree. Относительный путь считается от исходника, поэтому из worktree, которые лежат
    /// на разной глубине, он ведёт в разные места, а из соседнего может вести внутрь него.
    /// </summary>
    public static bool LeavesRoot(string text, string path, string root)
    {
        if (!text.Contains("..", StringComparison.Ordinal))
            return false;
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return Directive().Matches(text).Any(match => match.Groups[1].Value is var named && named.Contains("..", StringComparison.Ordinal)
            && !Path.GetFullPath(named, directory).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    [GeneratedRegex("""^[ \t]*#[ \t]*(?:line|pragma[ \t]+checksum)\b[^"\r\n]*"([^"\r\n]*)""", RegexOptions.Multiline)]
    private static partial Regex Directive();

    [GeneratedRegex("""AssemblyInformationalVersionAttribute\("[^"]*\+([0-9a-f]{40})"\)""")]
    private static partial Regex Version();

    /// <summary>Хеш входа, одинаковый во всех местах, где содержимое отличается только самим местом.</summary>
    /// <param name="isGenerated">Файл записал MSBuild, и в нём могут стоять полные пути.</param>
    public string GetIdentity(string path, string hash, bool isGenerated, Places place)
    {
        if (isGenerated)
        {
            if (_texts.TryGetValue(path, out var known) && known.Hash == hash && known.Place == place)
                return known.Portable;
            var bytes = File.ReadAllBytes(path);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != hash)
                throw new IOException($"{path} изменился во время чтения");
            var text = Encoding.UTF8.GetString(bytes);
            // Разрезанные строки сначала собираются целиком: иначе путь в них не найти.
            var portable = MovedText.Mentions(text, place) ? Digest(place.ToPortable(Engine.CodeFragment.Values(text) is null ? text : Engine.CodeFragment.Replace(text, place.ToPortable)!)) : hash;
            _texts[path] = (hash, place, portable);
            return portable;
        }
        // Сборку другого проекта этого решения записал тот же воркер, и он знает, чем она отличается от такой же в другом worktree.
        if (!path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !place.Folders.Any(folder => path.StartsWith(folder, StringComparison.Ordinal)))
            return hash;
        return IdentityOf(hash);
    }

    /// <summary>Что известно об этой сборке. Если ничего, она отличается от всех.</summary>
    public string IdentityOf(string hash) => _identities.TryGetValue(hash, out var known) ? known : File.Exists(IdentityPath(hash)) ? _identities[hash] = File.ReadAllText(IdentityPath(hash)) : hash;

    public void Remember(string hash, string identity)
    {
        _identities[hash] = identity;
        if (!File.Exists(IdentityPath(hash)))
            ResultCache.Publish(IdentityPath(hash), partial => File.WriteAllText(partial, identity));
    }

    private string IdentityPath(string hash) => Path.Combine(directory, "identities", hash[..2], hash);

    public static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public void Clear()
    {
        _commits.Clear();
        _texts.Clear();
        _identities.Clear();
    }
}

/// <summary>Одна сборка: чем её результат может воспользоваться и что о нём нужно запомнить.</summary>
/// <param name="Entry">Готовый результат другого места или null.</param>
internal sealed record Relocation(ResultCache.Key Key, Relocator.Entry? Entry, IReadOnlyList<string> Outputs)
{
    /// <summary>Выходные файлы перенесены, а не скомпилированы.</summary>
    public bool IsMoved { get; set; }

    /// <summary>Хеш файлов генераторов с метками вместо места. Известен после успешной компиляции.</summary>
    public string? Generated { get; private set; }

    /// <summary>Номера тегов Razor в каждом файле генераторов.</summary>
    public int[][] Ids { get; private set; } = [];

    /// <summary>Пути всех файлов компиляции, как их видит Roslyn в именах file-типов.</summary>
    public IReadOnlyList<string> Paths { get; private set; } = [];

    public void Describe(CSharpCompilation compilation, int sources)
    {
        (Generated, Ids) = Relocator.Digest(compilation, sources, Key.Place!);
        Paths = [.. compilation.SyntaxTrees.Select(tree => tree.GetNormalizedPath(compilation.Options.SourceReferenceResolver)).Distinct(StringComparer.Ordinal)];
    }
}

/// <summary>
/// Переносит результат сборки из другого worktree. Без <c>PathMap</c> полные пути попадают в PDB и сборку, поэтому файлы не копируются,
/// а переписываются так, чтобы совпасть с тем, что записал бы здесь стоковый csc. Генераторы видят пути и могут зависеть от них как
/// угодно, поэтому выполняются заново, и их файлы сверяются. Что перенести точно нельзя, компилируется как обычно.
/// </summary>
internal sealed class Relocator(string directory, ResultCache results, PlaceFinder places)
{
    private long _moved;
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _running = new(StringComparer.Ordinal);

    public long Moved => Interlocked.Read(ref _moved);

    /// <param name="Files">Хеши выходных файлов на прежнем месте.</param>
    /// <param name="Output">Вывод компилятора с метками вместо места.</param>
    /// <param name="Generated">Хеш файлов генераторов с метками.</param>
    /// <param name="Ids">Номера тегов Razor в каждом файле генераторов.</param>
    /// <param name="References">Отметки сборок этого же решения.</param>
    /// <param name="HasPath">Путь worktree попал в сам код.</param>
    /// <param name="IsProven">Перенос на прежнее место уже дал те же байты.</param>
    /// <param name="Refusal">Почему результат не переносится или null.</param>
    internal sealed record Entry(string[] Files, string Output, Places Place, string Generated, int[][] Ids, ReferenceStamp[] References, bool HasPath, bool IsProven, string? Refusal);

    /// <summary>
    /// Ждёт, пока такой же проект соберёт другой worktree. Если его никто не собирает, возвращает право собирать первым:
    /// остальные ждут, пока оно не освобождено. Ждущий ядер не занимает.
    /// </summary>
    public IDisposable? Lead(string key, CancellationToken cancellationToken)
    {
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = _running.GetOrAdd(key, mine);
        if (running == mine)
            return new Leader(this, key, mine);
        running.Task.Wait(cancellationToken);
        return null;
    }

    private sealed class Leader(Relocator owner, string key, TaskCompletionSource done) : IDisposable
    {
        public void Dispose()
        {
            if (owner._running.TryRemove(new(key, done)))
                done.SetResult();
        }
    }

    public Entry? Find(string key)
    {
        try
        {
            var path = EntryPath(key);
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllBytes(path), RelocationJson.Default.Entry) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string EntryPath(string key) => Path.Combine(directory, "movable", key[..2], key + ".json");

    private void Write(string key, Entry entry) =>
        ResultCache.Publish(EntryPath(key), partial => File.WriteAllBytes(partial, JsonSerializer.SerializeToUtf8Bytes(entry, RelocationJson.Default.Entry)));

    /// <summary>Запоминает, из чего получен результат, уже лежащий в кэше. Проверки, которым нужны сами файлы, ждут первого переноса.</summary>
    public void Store(Relocation relocation, string[] files, string output, CSharpCommandLineArguments parsed)
    {
        var key = relocation.Key;
        try
        {
            Remember(files, relocation, parsed);
            if (Find(key.Movable!) is null)
                Write(key.Movable!, new Entry(files, key.Place!.ToPortable(output), key.Place, relocation.Generated!, relocation.Ids, Stamps(parsed, key.Place),
                    MovedImage.HasPath(File.ReadAllBytes(relocation.Outputs[0]), key.Place), IsProven: false, Refusal: null));
        }
        catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
        {
            // Кэш — ускорение: другой worktree соберёт проект сам.
        }
    }

    /// <summary>По этой записи зависимые проекты других worktree узнают, что их сборка — та же самая.</summary>
    private void Remember(string[] files, Relocation relocation, CSharpCommandLineArguments parsed)
    {
        var place = relocation.Key.Place!;
        // Общее имя вместо хеша пути даёт сам путь: у одного и того же файла разных worktree он один с точностью до корня.
        var common = new Lazy<Dictionary<string, string>>(() => relocation.Paths.ToDictionary(HashOf, path => HashOf(place.ToPortable(path)), StringComparer.Ordinal));
        // Зависимые ссылаются на ссылочную сборку, а если её нет — на саму сборку. Генератор загружают целиком.
        foreach (var index in new[] { 0, IndexOfReference(parsed) }.Where(index => index >= 0).Distinct())
        {
            var image = File.ReadAllBytes(relocation.Outputs[index]);
            // Константа с путём попадёт в код зависимых, и там её не отличить от их собственного пути.
            if (MovedImage.HasConstantPlace(image, place))
                continue;
            places.Remember(files[index], MovedImage.GetIdentity(image, place, hash => common.Value.GetValueOrDefault(hash)));
        }
    }

    private static string HashOf(string path) => Convert.ToHexString(FileIdentifier.Create(path).FilePathChecksumOpt.AsSpan());

    private static int IndexOfReference(CSharpCommandLineArguments parsed) => parsed.OutputRefFilePath is null ? -1 : parsed.EmitPdbFile ? 2 : 1;

    private static IEnumerable<string> OwnReferences(CSharpCommandLineArguments parsed, Places place) => parsed.MetadataReferences
        .Select(reference => reference.Reference)
        .Where(path => place.Folders.Any(folder => path.StartsWith(folder, StringComparison.Ordinal))).Distinct(StringComparer.Ordinal);

    private static ReferenceStamp[] Stamps(CSharpCommandLineArguments parsed, Places place) => [.. OwnReferences(parsed, place).Select(MovedImage.GetStamp)];

    /// <summary>Хеш файлов генераторов, одинаковый во всех местах, где они отличаются только самим местом.</summary>
    public static (string Hash, int[][] Ids) Digest(CSharpCompilation compilation, int sources, Places place)
    {
        var trees = compilation.SyntaxTrees;
        var parts = new string[trees.Length - sources];
        var ids = new int[parts.Length][];
        Parallel.For(0, parts.Length, index =>
        {
            var tree = trees[sources + index];
            (var text, ids[index]) = RazorIds.Remove(place.ToPortable(tree.GetText().ToString()));
            parts[index] = place.ToPortable(tree.FilePath) + "\n" + tree.Encoding?.WebName + "\n" + PlaceFinder.Digest(text);
        });
        return (parts.Length == 0 ? "" : PlaceFinder.Digest(string.Join('\n', parts)), ids);
    }

    /// <summary>Записывает выходные файлы, перенеся их из другого места. Ложь, если точный перенос невозможен.</summary>
    /// <param name="compilation">Компиляция этого места с файлами генераторов.</param>
    /// <param name="sources">Сколько в ней исходников.</param>
    public bool TryMove(Relocation relocation, CSharpCommandLineArguments parsed, CSharpCompilation compilation, int sources)
    {
        var (entry, place, outputs) = (relocation.Entry!, relocation.Key.Place!, relocation.Outputs);
        try
        {
            relocation.Describe(compilation, sources);
            if (entry.Generated != relocation.Generated)
            {
                // Входы те же, значит, генератор неповторим или зависит от пути. В следующий раз будет то же самое.
                const string Reason = "генераторы создали здесь другие файлы";
                Write(relocation.Key.Movable!, entry with { Refusal = Reason });
                throw new NotMovableException(Reason);
            }
            var stamps = Stamps(parsed, place);
            if (stamps.Length != entry.References.Length || entry.Files.Length != outputs.Count)
                throw new NotMovableException("другие ссылки или выходные файлы");
            var files = entry.Files.AsParallel().AsOrdered().Select(hash => File.ReadAllBytes(results.ObjectPath(hash))).ToArray();
            var signing = compilation.Options.PublicSign ? null : compilation.StrongNameKeys.PrivateKey;
            var paths = new Lazy<Dictionary<string, string>>(() => relocation.Paths.ToDictionary(path => HashOf(place.MoveTo(entry.Place, path)), HashOf, StringComparer.Ordinal));

            if (!entry.IsProven)
            {
                var names = relocation.Paths.ToHashSet(StringComparer.Ordinal);
                Prove(relocation.Key.Movable!, entry, files, parsed, path => names.Contains(entry.Place.MoveTo(place, path)), signing);
                Write(relocation.Key.Movable!, entry with { IsProven = true });
            }
            var references = entry.References.Zip(stamps).Distinct().ToList();
            if (references.DistinctBy(pair => pair.First).Count() != references.Count)
                throw new NotMovableException("одинаковые ссылки стали разными");
            var changes = Describe(relocation, parsed, compilation, sources) with { Key = signing, FileHashes = hash => paths.Value.GetValueOrDefault(hash) };
            changes = changes with { Pdb = changes.Pdb with { References = references.ToDictionary(pair => pair.First, pair => pair.Second) } };
            var moved = MoveAll(files, parsed, changes);
            for (var index = 0; index < outputs.Count; index++)
                File.WriteAllBytes(outputs[index], moved[index]);
            Remember([.. moved.Select(content => Convert.ToHexStringLower(SHA256.HashData(content)))], relocation, parsed);
            relocation.IsMoved = true;
            Interlocked.Increment(ref _moved);
            return true;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
        {
            // Перенос ускоряет, но не обязан получиться: при любом отказе и сбое проект компилируется.
            var reason = (e as AggregateException)?.InnerException ?? e;
            Console.Error.WriteLine($"{parsed.OutputFileName}: результат другого worktree не перенесён: {(reason is NotMovableException ? reason.Message : e)}");
            return false;
        }
    }

    /// <summary>
    /// Перенос на прежнее место обязан вернуть те же байты. Иначе раскладка файлов не та, на которую рассчитан перенос, и верить ему нельзя.
    /// </summary>
    private void Prove(string key, Entry entry, byte[][] files, CSharpCommandLineArguments parsed, Func<string, bool> isSource, RSAParameters? signing)
    {
        string reason;
        try
        {
            var same = new ImageChanges(entry.Place, entry.Place, hash => hash,
                new PdbChanges(path => path, isSource, _ => null, SourceLink: null, new Dictionary<ReferenceStamp, ReferenceStamp>()),
                new Dictionary<string, string>(), new Dictionary<(string, string), Func<int, int>>(), signing);
            if (MoveAll(files, parsed, same).Zip(files).All(pair => pair.First.AsSpan().SequenceEqual(pair.Second)))
                return;
            reason = "перенос на то же место изменил файлы";
        }
        catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
        {
            reason = e.Message;
        }
        Write(key, entry with { Refusal = reason });
        throw new NotMovableException(reason);
    }

    /// <summary>Файлы идут в том же порядке, что и в <c>CompilerHost.Outputs</c>: сборка, PDB, ссылочная сборка, документация.</summary>
    private static byte[][] MoveAll(byte[][] files, CSharpCommandLineArguments parsed, ImageChanges changes)
    {
        var moved = files.ToArray();
        var reference = IndexOfReference(parsed);
        Parallel.Invoke(
            () =>
            {
                var (image, pdb) = MovedImage.Move(files[0], parsed.EmitPdbFile ? files[1] : null, changes);
                moved[0] = image;
                if (pdb is not null)
                    moved[1] = pdb;
            },
            () =>
            {
                if (reference >= 0)
                    moved[reference] = MovedImage.Move(files[reference], pdb: null, changes).Image;
            });
        if (parsed.DocumentationPath is not null)
            moved[^1] = MoveDocumentation(files[^1], changes);
        return moved;
    }

    private static byte[] MoveDocumentation(byte[] content, ImageChanges changes)
    {
        var text = Encoding.UTF8.GetString(content);
        // Путь мог написать и автор кода, а тогда он везде один. Отличить их нельзя.
        if (changes.From != changes.To && changes.From.IsMentionedIn(text) || MovedImage.FindFileHashes(content).Count > 0)
            throw new NotMovableException("документация зависит от пути");
        return content;
    }

    /// <summary>Чем тексты этого места отличаются от прежних. Исходники автора совпадают байт в байт.</summary>
    private static ImageChanges Describe(Relocation relocation, CSharpCommandLineArguments parsed, CSharpCompilation compilation, int sources)
    {
        var (entry, place) = (relocation.Entry!, relocation.Key.Place!);
        // Путь или коммит, который написал в исходнике автор, везде один, а перенос заменил бы его вместе с настоящими: в PDB после #line,
        // в тексте предупреждения, в атрибуте. Путь нового места опасен тем, что совпал бы с перенесённым.
        string[] marks = [.. new[] { entry.Place, place }.SelectMany(each => each.Folders.Append(each.Commit)).Where(mark => mark.Length > 0).Distinct(StringComparer.Ordinal)];
        if (compilation.SyntaxTrees.Take(sources).Where(tree => !ResultCache.IsIntermediate(tree.FilePath, place.Root)).AsParallel()
            .Any(tree => tree.GetText().ToString() is var text
                && (marks.Any(mark => text.Contains(mark, StringComparison.Ordinal)) || PlaceFinder.LeavesRoot(text, tree.FilePath, place.Root))))
            throw new NotMovableException("путь worktree или хеш коммита написан в исходнике");
        var embedded = parsed.EmbeddedFiles.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        var documents = compilation.SyntaxTrees.Select((tree, index) => (Tree: tree, Index: index - sources))
            .Where(source => source.Index >= 0 || ResultCache.IsIntermediate(source.Tree.FilePath, place.Root)).ToList().AsParallel()
            .Select(source =>
            {
                var text = source.Tree.GetText();
                var ids = source.Index >= 0 ? entry.Ids[source.Index] : [];
                if (ids.Length == 0 && !MovedText.Mentions(text.ToString(), place))
                    return null;
                return new MovedDocument(text.GetChecksum(), source.Index >= 0 || embedded.Contains(source.Tree.FilePath)
                    ? EmbeddedText.FromSource(source.Tree.FilePath, text).Blob : default, new MovedText(source.Tree, entry.Place, place, ids));
            }).OfType<MovedDocument>().ToList();
        CheckDirectives(compilation, [.. documents.Where(document => document.Text!.HasMovedColumns).Select(document => document.Text!.Path)]);

        var resolver = compilation.Options.SourceReferenceResolver;
        var texts = documents.ToDictionary(document => resolver?.NormalizePath(document.Text!.Path, null) ?? document.Text!.Path, StringComparer.Ordinal);
        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (entry.HasPath)
        {
            // CallerFilePath подставляет путь файла целиком.
            foreach (var path in relocation.Paths)
            {
                if (place.MoveTo(entry.Place, path) is var old && old != path)
                    strings[old] = path;
            }
        }
        foreach (var (old, moved) in documents.SelectMany(document => document.Text!.Strings))
        {
            if (!strings.TryAdd(old, moved) && strings[old] != moved)
                throw new NotMovableException("одинаковые строки стали разными");
        }
        var bodies = documents.AsParallel().SelectMany(document => document.Text!.FindBodies(compilation)).ToList();
        if (bodies.DistinctBy(body => body.Key).Count() != bodies.Count)
            throw new NotMovableException("у двух методов одно имя");
        var names = relocation.Paths.ToHashSet(StringComparer.Ordinal);
        return new ImageChanges(entry.Place, place, _ => null, new PdbChanges(
            path => entry.Place.MoveTo(place, path), names.Contains, texts.GetValueOrDefault,
            parsed.SourceLink is { } link ? File.ReadAllBytes(Path.GetFullPath(link, parsed.BaseDirectory ?? "/")) : null,
            new Dictionary<ReferenceStamp, ReferenceStamp>()), strings, bodies.ToDictionary(body => body.Key, body => body.Offset), Key: null);
    }

    /// <summary>В этих файлах сдвинулись колонки. Пересчитать их можно, только если строка в PDB — настоящая строка файла.</summary>
    private static void CheckDirectives(CSharpCompilation compilation, HashSet<string> moved)
    {
        if (moved.Count == 0)
            return;
        var isMapped = false;
        Parallel.ForEach(compilation.SyntaxTrees, tree =>
        {
            var text = tree.GetText().ToString().AsSpan();
            for (int next; (next = text.IndexOf("#line", StringComparison.Ordinal)) >= 0;)
            {
                text = text[(next + 5)..];
                var line = text[..(text.IndexOf('\n') is >= 0 and var end ? end : text.Length)].Trim();
                if (line is "default" or "hidden")
                    continue;
                var quote = line.IndexOf('"');
                var name = quote < 0 ? tree.FilePath : line[(quote + 1)..].TrimEnd('"').ToString();
                if (moved.Contains(name) || moved.Contains(Path.GetFullPath(name, Path.GetDirectoryName(tree.FilePath) is { Length: > 0 } folder ? Path.GetFullPath(folder, "/") : "/")))
                    Volatile.Write(ref isMapped, true);
            }
        });
        if (isMapped)
            throw new NotMovableException("#line называет созданный файл");
    }
}

[JsonSerializable(typeof(Relocator.Entry))]
internal sealed partial class RelocationJson : JsonSerializerContext;
