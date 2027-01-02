using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Sfah.Worker.Engine;

/// <summary>
/// Переносит результат компиляции в другой worktree или на другой коммит без самой компиляции. <c>Relocator</c> ради точности выполняет
/// генераторы заново. Генераторы SDK известны: путь они пишут в текст как есть, и Razor ещё нумерует теги смещением в этом тексте.
/// Поэтому их файлы получаются заменой пути в прежних, а всё, что о них спрашивает перенос, запоминается при компиляции.
/// Проект с незнакомым генератором переносится прежним способом.
/// </summary>
internal sealed partial class QuickMove(string directory, ResultCache results, PlaceFinder places, string dotnet)
{
    /// <summary>Файл генератора, в котором назван worktree или есть номера тегов.</summary>
    private sealed record Generated(string Path, string Encoding, bool HasPreamble, SourceHashAlgorithm Algorithm, string Text);

    /// <summary>Что осталось от компиляции.</summary>
    /// <param name="Names">Пути всех файлов компиляции.</param>
    /// <param name="Directives">Файлы, которые называет <c>#line</c>.</param>
    /// <param name="Unclear">Методы, которые в метаданных не узнать по имени.</param>
    private sealed record Trace(Places Place, Generated[] Files, string[] Names, string[] Directives, string[] Unclear)
    {
        public string[] Outputs { get; set; } = [];
        public string Output { get; set; } = "";
        public ReferenceStamp[] References { get; set; } = [];
        public bool HasPath { get; set; }

        /// <summary>Перенос на то же место уже вернул те же байты.</summary>
        public bool IsProven { get; set; }
    }

    private readonly ConcurrentDictionary<string, Trace> _drafts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _generators = new(StringComparer.Ordinal);

    private string PathOf(string key) => Path.Combine(directory, "moves", key[..2], key);

    // Память

    /// <summary>Запоминает компиляцию, пока она ещё в памяти.</summary>
    /// <param name="sources">Сколько файлов в ней не от генераторов.</param>
    /// <param name="generate">Выполняет выбранные генераторы так, будто проект лежит в другом месте.</param>
    public void Learn(string key, Places place, CSharpCommandLineArguments parsed, CSharpCompilation compilation, int sources,
        Func<Func<ISourceGenerator, bool>, Func<string, string>, SyntaxTree[]> generate)
    {
        if (File.Exists(PathOf(key)))
            return;
        var unknown = parsed.AnalyzerReferences.Where(reference => !IsKnown(Path.GetFullPath(reference.FilePath, parsed.BaseDirectory ?? "/"))).Select(reference => Path.GetFileNameWithoutExtension(reference.FilePath)).ToHashSet(StringComparer.Ordinal);
        if (unknown.Count > 0 && !IsSameElsewhere(place, compilation, sources, unknown, generate))
        {
            Console.Error.WriteLine($"{parsed.OutputFileName}: в другом worktree генераторы понадобятся снова: файлы зависят от пути, {string.Join(", ", unknown)}");
            return;
        }
        var resolver = compilation.Options.SourceReferenceResolver;
        var trees = compilation.SyntaxTrees;
        var (isStrange, isOutside) = (false, false);
        var directives = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var unclear = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var files = new Generated?[trees.Length];
        Parallel.For(0, trees.Length, index =>
        {
            var tree = trees[index];
            var source = tree.GetText();
            var text = source.ToString();
            foreach (var name in Directives(text, tree.FilePath))
                directives.TryAdd(name, true);
            var isGenerated = index >= sources;
            if (!isGenerated && !ResultCache.IsIntermediate(tree.FilePath, place.Root))
            {
                isOutside |= PlaceFinder.LeavesRoot(text, tree.FilePath, place.Root);
                return;
            }
            if (!place.IsMentionedIn(text) && !(isGenerated && RazorIds.Pattern().IsMatch(text)))
                return;
            var model = compilation.GetSemanticModel(tree);
            foreach (var member in tree.GetRoot().DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax).OfType<MethodDeclarationSyntax>())
                if (model.GetDeclaredSymbol(member) is not { } method || method.ContainingType.GetMembers(method.Name).Length != 1 || method.PartialDefinitionPart is not null || method.PartialImplementationPart is not null)
                    unclear.TryAdd(member.Identifier.ValueText, true);
            if (!isGenerated)
                return;
            var file = new Generated(tree.FilePath, source.Encoding?.WebName ?? "", source.Encoding?.Preamble.Length > 0, source.ChecksumAlgorithm, text);
            isStrange |= file.Encoding.Length == 0 || !Source(file, text).GetChecksum().SequenceEqual(source.GetChecksum());
            files[index] = file;
        });
        if (isOutside)
            Console.Error.WriteLine($"{parsed.OutputFileName}: в другом worktree понадобится компиляция: #line ведёт за пределы worktree");
        else if (isStrange)
            Console.Error.WriteLine($"{parsed.OutputFileName}: в другом worktree генераторы понадобятся снова: их файлы не повторить по тексту");
        else
            _drafts[key] = new Trace(place, [.. files.OfType<Generated>()], [.. trees.Select(tree => tree.GetNormalizedPath(resolver)).Distinct(StringComparer.Ordinal)], [.. directives.Keys], [.. unclear.Keys]);
    }

    /// <summary>
    /// Незнакомый генератор проверяется опытом: в проекте, чей корень назван иначе и другой длины, он обязан написать то же самое с точностью
    /// до корня. Хеш пути, порядок по путям и всё остальное, чего замена не повторит, здесь видно. Случайные GUID не в счёт: они другие и у повторной
    /// сборки на том же месте, и прежние ничем не хуже новых.
    /// </summary>
    private static bool IsSameElsewhere(Places place, CSharpCompilation compilation, int sources, HashSet<string> unknown, Func<Func<ISourceGenerator, bool>, Func<string, string>, SyntaxTree[]> generate)
    {
        // Порядок имён относительно соседних папок тоже другой.
        var other = place with { Root = "/~" + string.Concat(place.Root.Reverse().Where(c => c != '/')) + "/elsewhere" };
        string Describe(SyntaxTree tree) => $"{other.AddMarks(place.ToPortable(tree.FilePath))}\n{tree.Encoding?.WebName}\n{other.AddMarks(place.ToPortable(tree.GetText().ToString()))}";
        string NameOf(ISourceGenerator generator) => generator.GetGeneratorType().Assembly.GetName().Name ?? "";
        try
        {
            string[] Run(Func<string, string> move) => [.. generate(generator => unknown.Contains(NameOf(generator)), move).Select(Describe)];
            var there = Run(path => place.MoveTo(other, path));
            string[] here = [.. compilation.SyntaxTrees.Skip(sources).Where(tree => unknown.Any(name => tree.FilePath.Contains($"/{name}/", StringComparison.Ordinal))).Select(Describe)];
            return there.SequenceEqual(here, StringComparer.Ordinal) || there.Length == here.Length && Run(path => path) is var again && again.Length == here.Length
                && here.Zip(again, there).All(one => IsRandom(one.First, one.Second, one.Third));
        }
        catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
        {
            return false;
        }
    }

    [GeneratedRegex("(?<![0-9A-Za-z])[0-9A-Fa-f]{8}(-?)[0-9A-Fa-f]{4}\\1[0-9A-Fa-f]{4}\\1[0-9A-Fa-f]{4}\\1[0-9A-Fa-f]{12}(?![0-9A-Za-z])")]
    private static partial Regex Guids();

    /// <summary>Отличается ли текст из другого места только теми GUID, которые и на прежнем месте получились другими.</summary>
    internal static bool IsRandom(string here, string again, string there)
    {
        if (here == there)
            return true;
        if (Guids().Replace(here, "\0") is var frame && (Guids().Replace(again, "\0") != frame || Guids().Replace(there, "\0") != frame))
            return false;
        static string[] Values(string text) => [.. Guids().Matches(text).Select(match => match.Value)];
        return Values(here).Zip(Values(again), Values(there)).All(one => one.First == one.Third || one.First != one.Second);
    }

    /// <summary>Результат этой компиляции лежит в хранилище.</summary>
    public void Store(string key, CSharpCommandLineArguments parsed, string[] files, string output, IReadOnlyList<string> outputs)
    {
        if (!_drafts.TryRemove(key, out var trace))
            return;
        try
        {
            trace.Outputs = files;
            trace.Output = trace.Place.ToPortable(output);
            trace.References = Stamps(parsed, trace.Place);
            trace.HasPath = MovedImage.HasPath(File.ReadAllBytes(outputs[0]), trace.Place);
            Write(key, trace);
            _unproven.Enqueue((key, parsed));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or NotMovableException)
        {
            // Без записи другой worktree соберёт проект сам.
        }
    }

    public void Forget(string key) => _drafts.TryRemove(key, out _);

    /// <summary>Анализатор без генераторов ничего в компиляцию не добавляет, а генераторы SDK и те же самые из пакетов известны.</summary>
    private bool IsKnown(string path) => path.StartsWith(dotnet, StringComparison.Ordinal) || _generators.GetOrAdd(path, static path =>
    {
        var name = Path.GetFileName(path);
        if (name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal) || name.StartsWith("System.Text.Json.", StringComparison.Ordinal) || name.StartsWith("Microsoft.Interop.", StringComparison.Ordinal))
            return true;
        try
        {
            using var file = File.OpenRead(path);
            using var image = new PEReader(file);
            if (!image.HasMetadata)
                return true;
            var reader = image.GetMetadataReader();
            return !reader.TypeReferences.Select(reader.GetTypeReference).Any(type => reader.StringComparer.Equals(type.Name, "GeneratorAttribute"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return false;
        }
    });

    private static IEnumerable<string> Directives(string text, string path)
    {
        for (int at = 0, next; (next = text.IndexOf("#line", at, StringComparison.Ordinal)) >= 0;)
        {
            at = next + 5;
            var end = text.IndexOf('\n', at) is >= 0 and var line ? line : text.Length;
            var rest = text[at..end].Trim();
            if (rest is "default" or "hidden")
                continue;
            var quote = rest.IndexOf('"');
            yield return quote < 0 ? path : Path.GetFullPath(rest[(quote + 1)..].TrimEnd('"'), Path.GetDirectoryName(path) is { Length: > 0 } folder ? Path.GetFullPath(folder, "/") : "/");
        }
    }

    private static ReferenceStamp[] Stamps(CSharpCommandLineArguments parsed, Places place) => [.. parsed.MetadataReferences.Select(reference => reference.Reference)
        .Where(path => place.Folders.Any(folder => path.StartsWith(folder, StringComparison.Ordinal))).Distinct(StringComparer.Ordinal).Select(MovedImage.GetStamp)];

    // Перенос

    /// <returns>Ответ компилятора или null: здесь нужна компиляция.</returns>
    public Response? TryMove(string key, Places place, CSharpCommandLineArguments parsed, IReadOnlyList<string> outputs)
    {
        try
        {
            if (Read(key) is not { } trace || trace.Outputs.Length != outputs.Count)
                return null;
            var stamps = Stamps(parsed, place);
            if (stamps.Length != trace.References.Length)
                return null;
            if (IsWritten(parsed, trace.Place, place))
                throw new NotMovableException("путь worktree или хеш коммита написал автор");
            var signing = Key(parsed);
            var files = Files(trace);
            Prove(key, trace, files, parsed, signing);
            var names = trace.Names.Select(path => trace.Place.MoveTo(place, path)).ToArray();
            var references = trace.References.Zip(stamps).Distinct().ToList();
            if (references.DistinctBy(pair => pair.First).Count() != references.Count)
                throw new NotMovableException("одинаковые ссылки стали разными");
            var hashes = new Lazy<Dictionary<string, string>>(() => trace.Names.Zip(names).ToDictionary(pair => HashOf(pair.First), pair => HashOf(pair.Second), StringComparer.Ordinal));
            var changes = Describe(trace, place, names, parsed) with { Key = signing, FileHashes = hash => hashes.Value.GetValueOrDefault(hash) };
            changes = changes with { Pdb = changes.Pdb with { References = references.ToDictionary(pair => pair.First, pair => pair.Second) } };
            var moved = MoveAll(files, parsed, changes);
            for (var index = 0; index < outputs.Count; index++)
                File.WriteAllBytes(outputs[index], moved[index]);

            var common = new Lazy<Dictionary<string, string>>(() => names.ToDictionary(HashOf, path => HashOf(place.ToPortable(path)), StringComparer.Ordinal));
            foreach (var index in new[] { 0, IndexOfReference(parsed) }.Where(index => index >= 0).Distinct())
                places.Remember(Convert.ToHexStringLower(SHA256.HashData(moved[index])), MovedImage.HidesPath(files[index], trace.Place) ? places.IdentityOf(trace.Outputs[index])
                    : MovedImage.GetIdentity(moved[index], place, hash => common.Value.GetValueOrDefault(hash)));
            return new Response { Output = place.FromPortable(trace.Output), FromCache = true };
        }
        catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
        {
            // Перенос ускоряет, но не обязан получиться: дальше решает обычный путь.
            var reason = (e as AggregateException)?.InnerException ?? e;
            Console.Error.WriteLine($"{parsed.OutputFileName}: без компиляции не перенесён: {(reason is NotMovableException ? reason.Message : e)}");
            return null;
        }
    }

    private readonly ConcurrentDictionary<(string Path, FileState State, string Marks), bool> _writtenChecks = new();

    /// <summary>
    /// Назвал ли одно из двух мест сам автор: в исходнике, в разметке Razor или в настройках анализаторов. Такой текст везде один, а перенос
    /// заменил бы его вместе с настоящими путями. Новое место опасно тем, что совпало бы с перенесённым.
    /// </summary>
    private bool IsWritten(CSharpCommandLineArguments parsed, Places from, Places to)
    {
        if (_writtenChecks.Count > 16384)
            _writtenChecks.Clear();
        string[] marks = [.. new[] { from, to }.SelectMany(place => place.Folders.Append(place.Commit).Append(place.EntryPoint)).Where(mark => mark.Length > 0).Distinct(StringComparer.Ordinal)];
        var marksKey = string.Join("\0", marks);
        var isAllAscii = marks.All(mark => mark.All(char.IsAscii));
        byte[][] utf8Forms = [.. marks.Select(Encoding.UTF8.GetBytes)];
        byte[][] wideForms = [.. marks.SelectMany(mark => new[] { Encoding.Unicode.GetBytes(mark), Encoding.BigEndianUnicode.GetBytes(mark) })];
        bool Check(string path)
        {
            var before = FileState.Of(path);
            if (before is { } state && _writtenChecks.TryGetValue((path, state, marksKey), out var cached))
                return cached;
            var content = File.ReadAllBytes(path);
            var span = content.AsSpan();
            var found = false;
            foreach (var form in utf8Forms)
                if (span.IndexOf(form) >= 0)
                {
                    found = true;
                    break;
                }
            if (!found && (!isAllAscii || span.IndexOf((byte)0) >= 0))
                foreach (var form in wideForms)
                    if (span.IndexOf(form) >= 0)
                    {
                        found = true;
                        break;
                    }
            // Файл могли править, пока он читался, а недавнюю правку время файла ещё не отличает от следующей.
            if (before is { } read && read.IsSettled(FileState.Now) && FileState.Of(path) == before)
                _writtenChecks[(path, read, marksKey)] = found;
            return found;
        }
        return parsed.SourceFiles.Concat(parsed.AdditionalFiles).Select(file => file.Path).Concat(parsed.AnalyzerConfigPaths)
            .Select(path => Path.GetFullPath(path, parsed.BaseDirectory ?? "/")).Where(path => !ResultCache.IsInIntermediate(path, to.Root))
            .Any(Check);
    }

    private static RSAParameters? Key(CSharpCommandLineArguments parsed) =>
        parsed.CompilationOptions.PublicSign || parsed.CompilationOptions.CryptoKeyFile is not { } keyFile ? null
                : StrongNameKeys.Create(parsed.GetStrongNameProvider(StrongNameFileSystem.Instance), Path.GetFullPath(keyFile, parsed.BaseDirectory ?? "/"), keyContainerName: null, hasCounterSignature: false, MessageProvider.Instance).PrivateKey;

    private byte[][] Files(Trace trace) => trace.Outputs.AsParallel().AsOrdered().Select(hash => File.ReadAllBytes(results.ObjectPath(hash))).ToArray();

    /// <summary>
    /// Перенос на прежнее место обязан вернуть те же байты. Иначе раскладка файлов не та, на которую он рассчитан, и верить ему нельзя.
    /// </summary>
    private void Prove(string key, Trace trace, byte[][] files, CSharpCommandLineArguments parsed, RSAParameters? signing)
    {
        if (trace.IsProven)
            return;
        var known = trace.Names.ToHashSet(StringComparer.Ordinal);
        var same = new ImageChanges(trace.Place, trace.Place, hash => hash, new PdbChanges(path => path, known.Contains, _ => null, SourceLink: null, new Dictionary<ReferenceStamp, ReferenceStamp>()),
            new Dictionary<string, string>(), new Dictionary<(string, string), Func<int, int>>(), signing);
        if (!MoveAll(files, parsed, same).Zip(files).All(pair => pair.First.AsSpan().SequenceEqual(pair.Second)))
            throw new NotMovableException("перенос на то же место изменил файлы");
        trace.IsProven = true;
        Write(key, trace);
    }

    private readonly ConcurrentQueue<(string Key, CSharpCommandLineArguments Parsed)> _unproven = new();
    private int _isProving;

    /// <summary>Проверяет новые результаты, когда ответа уже никто не ждёт. Первый же новый worktree получит их готовыми.</summary>
    public void ProveLater()
    {
        if (_unproven.IsEmpty || Interlocked.Exchange(ref _isProving, 1) == 1)
            return;
        new Thread(() =>
        {
            while (_unproven.TryDequeue(out var next))
            {
                try
                {
                    if (Read(next.Key) is { } trace)
                        Prove(next.Key, trace, Files(trace), next.Parsed, Key(next.Parsed));
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // Причину назовёт сам перенос, если до него дойдёт.
                }
            }
            Volatile.Write(ref _isProving, 0);
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();
    }

    private static string HashOf(string path) => Convert.ToHexString(FileIdentifier.Create(path).FilePathChecksumOpt.AsSpan());

    private static int IndexOfReference(CSharpCommandLineArguments parsed) => parsed.OutputRefFilePath is null ? -1 : parsed.EmitPdbFile ? 2 : 1;

    /// <summary>Порядок файлов тот же, что в <c>CompilerHost.Outputs</c>.</summary>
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
        if (parsed.DocumentationPath is not null && (changes.From != changes.To && changes.From.IsMentionedIn(Encoding.UTF8.GetString(files[^1])) || MovedImage.FindFileHashes(files[^1]).Count > 0))
            throw new NotMovableException("документация зависит от пути");
        return moved;
    }

    private static ImageChanges Describe(Trace trace, Places place, string[] names, CSharpCommandLineArguments parsed)
    {
        var embedded = parsed.EmbeddedFiles.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        var trees = new ConcurrentBag<SyntaxTree>();
        MovedDocument Document(string path, SourceText text, int[] ids, bool isEmbedded)
        {
            var tree = CSharpSyntaxTree.ParseText(text, parsed.ParseOptions, path);
            trees.Add(tree);
            return new(text.GetChecksum(), isEmbedded ? EmbeddedText.FromSource(path, text).Blob : default, new MovedText(tree, trace.Place, place, ids));
        }
        var generated = trace.Files.AsParallel().Select(file =>
        {
            var (text, ids) = Move(file.Text, trace.Place, place);
            return Document(trace.Place.MoveTo(place, file.Path), Source(file, text), ids, isEmbedded: true);
        });
        // Файлы, которые пишет MSBuild, уже лежат на новом месте.
        var written = parsed.SourceFiles.Where(file => ResultCache.IsIntermediate(file.Path, place.Root)).AsParallel().Select(file =>
        {
            using var stream = File.OpenRead(file.Path);
            var text = EncodedStringText.Create(stream, parsed.Encoding, parsed.ChecksumAlgorithm, canBeEmbedded: embedded.Contains(file.Path));
            return MovedText.Mentions(text.ToString(), place) ? Document(file.Path, text, [], embedded.Contains(file.Path)) : null;
        }).OfType<MovedDocument>();
        MovedDocument[] documents = [.. generated, .. written];
        var mapped = trace.Directives.Select(name => trace.Place.MoveTo(place, name)).ToHashSet(StringComparer.Ordinal);
        if (documents.Any(document => document.Text!.HasMovedColumns && mapped.Contains(document.Text.Path)))
            throw new NotMovableException("#line называет файл со сдвинутыми колонками");

        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (trace.HasPath)
        {
            // CallerFilePath подставляет путь файла целиком.
            foreach (var (old, path) in trace.Names.Zip(names))
                if (old != path)
                    strings[old] = path;
        }
        foreach (var (old, moved) in documents.SelectMany(document => document.Text!.Strings))
            if (!strings.TryAdd(old, moved) && strings[old] != moved)
                throw new NotMovableException("одинаковые строки стали разными");

        // Символы нужны только ради имён: ссылки и остальные файлы на них не влияют.
        var compilation = CSharpCompilation.Create("names", trees, options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var bodies = documents.AsParallel().SelectMany(document => document.Text!.FindBodies(compilation)).ToList();
        if (bodies.DistinctBy(body => body.Key).Count() != bodies.Count || bodies.Any(body => trace.Unclear.Contains(body.Key.Method, StringComparer.Ordinal)))
            throw new NotMovableException("у двух методов одно имя");
        var texts = documents.ToDictionary(document => document.Text!.Path, StringComparer.Ordinal);
        var all = names.ToHashSet(StringComparer.Ordinal);
        return new ImageChanges(trace.Place, place, _ => null, new PdbChanges(path => trace.Place.MoveTo(place, path), all.Contains, texts.GetValueOrDefault,
            parsed.SourceLink is { } link ? File.ReadAllBytes(Path.GetFullPath(link, parsed.BaseDirectory ?? "/")) : null, new Dictionary<ReferenceStamp, ReferenceStamp>()),
            strings, bodies.ToDictionary(body => body.Key, body => body.Offset), Key: null);
    }

    private static SourceText Source(Generated file, string text)
    {
        Encoding encoding = file.Encoding == "utf-8" ? new UTF8Encoding(file.HasPreamble) : Encoding.GetEncoding(file.Encoding);
        return SourceText.From(text, encoding, file.Algorithm);
    }

    /// <summary>
    /// Текст генератора на новом месте. Номер тега — смещение в тексте в тот миг, когда генератор его придумал, поэтому сдвигается
    /// ровно настолько же, насколько и он сам.
    /// </summary>
    /// <returns>Текст и прежние номера.</returns>
    private static (string Text, int[] Ids) Move(string text, Places from, Places to)
    {
        var matches = RazorIds.Pattern().Matches(text);
        if (matches.Count == 0)
            return (from.MoveTo(to, text), []);
        var moved = new StringBuilder(text.Length + 1024);
        var ids = new int[matches.Count];
        var at = 0;
        for (var index = 0; index < ids.Length; index++)
        {
            var id = matches[index].Groups[2];
            moved.Append(from.MoveTo(to, text[at..id.Index]));
            ids[index] = int.Parse(id.ValueSpan);
            moved.Append(ids[index] + moved.Length - id.Index);
            at = id.Index + id.Length;
        }
        return (moved.Append(from.MoveTo(to, text[at..])).ToString(), ids);
    }

    // Файл

    private void Write(string key, Trace trace) => ResultCache.Publish(PathOf(key), partial =>
    {
        using var writer = new BinaryWriter(new BrotliStream(File.Create(partial), CompressionLevel.Fastest));
        void Strings(IReadOnlyCollection<string> values)
        {
            writer.Write(values.Count);
            foreach (var value in values)
                writer.Write(value);
        }
        Strings([trace.Place.Root, trace.Place.Output, trace.Place.Commit, trace.Output, trace.Place.EntryPoint]);
        writer.Write(trace.Files.Length);
        foreach (var file in trace.Files)
        {
            Strings([file.Path, file.Encoding, file.Text]);
            writer.Write(file.HasPreamble);
            writer.Write((int)file.Algorithm);
        }
        Strings(trace.Names);
        Strings(trace.Directives);
        Strings(trace.Unclear);
        Strings(trace.Outputs);
        writer.Write(trace.References.Length);
        foreach (var stamp in trace.References)
        {
            writer.Write(stamp.Time);
            writer.Write(stamp.Size);
            writer.Write(stamp.Mvid.ToByteArray());
        }
        writer.Write(trace.HasPath);
        writer.Write(trace.IsProven);
    });

    private Trace? Read(string key)
    {
        if (!File.Exists(PathOf(key)))
            return null;
        using var reader = new BinaryReader(new BrotliStream(File.OpenRead(PathOf(key)), CompressionMode.Decompress));
        string[] Strings()
        {
            var values = new string[reader.ReadInt32()];
            for (var i = 0; i < values.Length; i++)
                values[i] = reader.ReadString();
            return values;
        }
        var place = Strings();
        var files = new Generated[reader.ReadInt32()];
        for (var i = 0; i < files.Length; i++)
        {
            var file = Strings();
            files[i] = new Generated(file[0], file[1], reader.ReadBoolean(), (SourceHashAlgorithm)reader.ReadInt32(), file[2]);
        }
        var (names, directives, unclear, outputs) = (Strings(), Strings(), Strings(), Strings());
        var references = new ReferenceStamp[reader.ReadInt32()];
        for (var i = 0; i < references.Length; i++)
            references[i] = new ReferenceStamp(reader.ReadInt32(), reader.ReadInt32(), new Guid(reader.ReadBytes(16)));
        return new Trace(new Places(place[0], place[1], place[2], place.Length > 4 ? place[4] : ""), files, names, directives, unclear)
        {
            Outputs = outputs, Output = place[3], References = references, HasPath = reader.ReadBoolean(), IsProven = reader.ReadBoolean(),
        };
    }
}
