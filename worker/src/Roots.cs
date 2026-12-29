using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Sfah.Reuse;

namespace Sfah.Worker;

/// <summary>Входы проверки без пути worktree: по ним выбирают корень.</summary>
/// <param name="Family">Проект. У всех worktree и конфигураций он один.</param>
/// <param name="Variant">Конфигурация и целевой фреймворк.</param>
/// <param name="Identity">То, что у проверки и её корня должно совпадать.</param>
/// <param name="Analyzers">Набор анализаторов и генераторов по содержимому.</param>
/// <param name="Files">Хеши исходников и дополнительных файлов.</param>
internal sealed record CheckInputs(
    string Family, string Variant, string Directory, string Identity, string Analyzers, CSharpParseOptions Parse, CSharpCompilationOptions Options,
    ImmutableHashSet<string> References, IReadOnlyDictionary<string, string> Files)
{
    private const string RootMark = "{sfah-root}";

    // Сборки, в которых бывает System.Object. С другой базовой библиотекой у компиляций нет ничего общего.
    private static readonly HashSet<string> s_coreLibraries =
        new(["System.Private.CoreLib.dll", "System.Runtime.dll", "mscorlib.dll", "netstandard.dll"], StringComparer.OrdinalIgnoreCase);

    public string Gate => Family + "\n" + Variant;

    public string Worktree { get; init; } = "";

    /// <summary>Имена в файлах, которые включает документация. В тексте исходников их не видно.</summary>
    public ImmutableHashSet<string> IncludedNames { get; init; } = [];

    /// <summary>Путь файла без worktree.</summary>
    public string Portable(string path) => WorktreeFiles.Move(path, Worktree, RootMark);

    /// <exception cref="IOException">Файл не читается.</exception>
    public static CheckInputs Read(Request request, CSharpCommandLineArguments parsed, FileHashes hashes, IncludedFiles.Result included, string analyzers)
    {
        string Portable(string? path) => WorktreeFiles.Move(path ?? "", request.Root, RootMark);

        var options = parsed.CompilationOptions;
        var key = KeyFiles(parsed).FirstOrDefault(File.Exists);
        var identity = string.Join('\n', (string[])
        [
            parsed.CompilationName ?? "", Portable(parsed.BaseDirectory), Portable(options.CryptoKeyFile), key is null ? "" : hashes.Get(key).Hash,
            parsed.Encoding?.WebName ?? "", parsed.ChecksumAlgorithm.ToString(),
            .. parsed.PathMap.Select(pair => Portable(pair.Key) + "=" + pair.Value), "",
            .. parsed.KeyFileSearchPaths.Select(Portable), "",
            .. parsed.ReferencePaths.Select(Portable), "",
            .. parsed.MetadataReferences.Select(r => r.Reference).Where(path => s_coreLibraries.Contains(Path.GetFileName(path)))
                .Select(path => hashes.Get(Path.GetFullPath(path, request.Cwd)).Hash), "",
            .. included.Files.Select(file => Portable(file.Path) + "=" + file.Hash),
        ]);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in parsed.SourceFiles.Concat(parsed.AdditionalFiles))
            files[Portable(file.Path)] = hashes.Get(file.Path).Hash;
        return new CheckInputs(
            Portable(request.Cwd) + "\n" + parsed.OutputFileName, Portable(parsed.OutputDirectory), request.Cwd, identity,
            // Папка вывода видна генераторам в путях созданных файлов.
            string.Join('\n', analyzers, parsed.SkipAnalyzers, Portable(parsed.OutputDirectory), Portable(parsed.GeneratedFilesOutputDirectory)),
            parsed.ParseOptions, options.WithCryptoKeyFile(null),
            [.. parsed.MetadataReferences.Select(r => Portable(r.Reference))], files) { Worktree = request.Root, IncludedNames = included.Names };
    }

    /// <summary>Места, где компилятор ищет ключ подписи, по порядку.</summary>
    public static IEnumerable<string> KeyFiles(CSharpCommandLineArguments parsed) => parsed.CompilationOptions.CryptoKeyFile is { } file
        ? parsed.KeyFileSearchPaths.Prepend("").Select(directory => Path.GetFullPath(Path.Combine(directory, file), parsed.BaseDirectory ?? "/")) : [];

    /// <summary>
    /// Сколько файлов, ссылок и символов отличается. null, если общих символов у проектов не будет. Отличия в символах
    /// препроцессора касаются только файлов, которые про них спрашивают, а версия языка — всех.
    /// </summary>
    public int? DistanceTo(CheckInputs root)
    {
        if (Identity != root.Identity || !Parse.WithPreprocessorSymbols(root.Parse.PreprocessorSymbols).Equals(root.Parse)
            || OptionsImpact.Compare(root.Options, Options) == Impact.Everything)
            return null;
        var same = Files.Count(file => root.Files.TryGetValue(file.Key, out var hash) && hash == file.Value);
        return Files.Count + root.Files.Count - 2 * same + References.Except(root.References).Count
            + (Parse.Equals(root.Parse) ? 0 : 1) + (Options.Equals(root.Options) ? 0 : 1);
    }
}

/// <summary>Анализаторы и генераторы корня вместе с тем, что генераторы запомнили.</summary>
/// <param name="HasLoadFailures">Не все анализаторы загрузились. Сообщения об этом у каждого worktree свои.</param>
internal sealed record RootTools(
    GeneratorDriver? Driver, ImmutableArray<DiagnosticAnalyzer> Analyzers, ImmutableArray<ISourceGenerator> Generators, bool HasLoadFailures,
    ImmutableArray<AdditionalTextFile> Texts)
{
    /// <summary>
    /// Прошлые результаты генераторов. В OrchardCore это треть памяти корней, а восстановит их один запуск, поэтому при нехватке памяти
    /// они уходят раньше самих корней.
    /// </summary>
    public GeneratorDriver? Driver { get; set; } = Driver;
}

/// <summary>Полностью проверенный проект: основа для проверок в других worktree и после правок.</summary>
/// <param name="Worktree">Пути, под которыми корень проверен. Самой папки может уже не быть.</param>
/// <param name="Input">Компиляция до генераторов.</param>
/// <param name="Reference">Ссылочная сборка в хранилище. Если её никто не ждал, она появится при первом обращении.</param>
internal sealed record Root(string Worktree, CheckInputs Inputs, RootCheck Check, CSharpCompilation Input, Lazy<string?> Reference)
{
    /// <summary>У корня, прочитанного с диска, их нет, пока по нему не пройдёт первая проверка.</summary>
    public RootTools? Tools { get; set; }

    public IReadOnlyDictionary<string, SyntaxTree> Trees { get; } =
        Check.Compilation.SyntaxTrees.DistinctBy(tree => tree.FilePath).ToDictionary(tree => tree.FilePath, StringComparer.Ordinal);

    public long Weight { get; } = Check.Compilation.SyntaxTrees.Sum(tree => (long)tree.Length);

    /// <summary>Генераторы не обещают, что один экземпляр переживёт два одновременных запуска.</summary>
    public Lock GeneratorGate { get; } = new();
}

/// <summary>
/// Корни проектов. Worktree всегда сравнивается с корнем, а не с другим worktree, и памяти сам не занимает: сколько бы их ни было,
/// живут только корни. Корень исчезает, когда не осталось папок, которые им пользуются.
/// </summary>
internal sealed class Roots
{
    private const long PrunePauseMilliseconds = 10_000;

    /// <summary>В маленьком проекте новый корень ничего не сбережёт.</summary>
    private const int MinDebt = 100;

    public const string First = "first check of project";
    public const string Failure = "root check failed";

    private sealed class Entry(Root root, long number)
    {
        public Root Root => root;
        public long Number => number;

        /// <summary>Номер последней проверки, которой корень пригодился.</summary>
        public long Used { get; set; }

        /// <summary>Кого обслуживает корень и сколько файлов сверх обычного он из-за этого связал.</summary>
        public Dictionary<(string Directory, string Variant), long> Users { get; } = [];
    }

    private readonly Lock _guard = new();
    private readonly Dictionary<string, List<Entry>> _families = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _building = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _unfit = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, long> _refusals = new(StringComparer.Ordinal);
    private long _number, _served, _pruned;

    /// <summary>
    /// Ближайший подходящий корень. Если до него слишком далеко или повторная работа уже обошлась дороже полной проверки,
    /// его нет: полная проверка создаст новый корень рядом.
    /// </summary>
    public Root? Find(CheckInputs inputs, out string refusal)
    {
        List<Entry> entries;
        lock (_guard)
        {
            Prune(force: false);
            refusal = _unfit.GetValueOrDefault(inputs.Gate, First);
            if (!_families.TryGetValue(inputs.Family, out var family))
                return null;
            entries = [.. family];
        }
        refusal = "different compiler options";
        var best = entries.Select(entry => (Entry: entry, Distance: inputs.DistanceTo(entry.Root.Inputs)))
            .Where(pair => pair.Distance is not null).OrderBy(pair => pair.Distance).ThenBy(pair => pair.Entry.Number).FirstOrDefault();
        if (best.Entry is null)
            return null;
        refusal = "changes affect more than half of the files";
        if (best.Distance > Reach(inputs))
            return null;
        lock (_guard)
        {
            var user = (inputs.Directory, inputs.Variant);
            if (best.Entry.Users.GetValueOrDefault(user) < Math.Max(MinDebt, inputs.Files.Count))
                return best.Entry.Root;
            best.Entry.Users[user] = 0;
        }
        refusal = "worktree diverged too far from the root";
        return null;
    }

    /// <summary>Насколько далёкий корень ещё полезен.</summary>
    private static int Reach(CheckInputs inputs) => Math.Max(3, inputs.Files.Count / 2);

    public static bool IsNear(CheckInputs inputs, CheckInputs root) => inputs.DistanceTo(root) <= Reach(inputs);

    /// <summary>Есть ли у проекта хоть один корень этой конфигурации.</summary>
    public bool Has(CheckInputs inputs)
    {
        lock (_guard)
            return _families.TryGetValue(inputs.Family, out var family) && family.Any(entry => entry.Root.Inputs.Variant == inputs.Variant);
    }

    /// <summary>
    /// Пока первый корень строится, остальные проверки того же проекта ждут его: восемь worktree, открытых разом, иначе построили бы восемь.
    /// </summary>
    /// <returns>null, если пришлось ждать и корень стоит поискать снова. Иначе полученное нужно освободить после проверки.</returns>
    public IDisposable? Build(CheckInputs inputs, CancellationToken cancellationToken)
    {
        Task? other;
        lock (_guard)
        {
            if (_unfit.ContainsKey(inputs.Gate) || _families.TryGetValue(inputs.Family, out var family) && family.Any(e => e.Root.Inputs.Variant == inputs.Variant))
                return Building.Nothing;
            if (!_building.TryGetValue(inputs.Gate, out other))
            {
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _building[inputs.Gate] = done.Task;
                return new Building(() =>
                {
                    lock (_guard)
                        _building.Remove(inputs.Gate);
                    done.SetResult();
                });
            }
        }
        other.Wait(cancellationToken);
        return null;
    }

    private sealed class Building(Action? done) : IDisposable
    {
        public static readonly Building Nothing = new(null);

        public void Dispose() => done?.Invoke();
    }

    /// <param name="user">Кому корень нужен. Папки, где он проверен, у прочитанного с диска может уже не быть.</param>
    public void Add(Root root, CheckInputs? user = null)
    {
        lock (_guard)
        {
            _unfit.Remove(root.Inputs.Gate);
            if (!_families.TryGetValue(root.Inputs.Family, out var family))
                _families[root.Inputs.Family] = family = [];
            var entry = new Entry(root, _number++);
            family.Add(entry);
            Assign(family, entry, user ?? root.Inputs, repeated: 0);
            Prune(force: true);
        }
    }

    /// <summary>Проект корнем не станет, ждать его незачем.</summary>
    public void Reject(CheckInputs inputs, string reason)
    {
        lock (_guard)
            _unfit[inputs.Gate] = reason;
    }

    /// <param name="repeated">Сколько файлов пришлось связать заново.</param>
    public void Serve(Root root, CheckInputs inputs, int repeated)
    {
        lock (_guard)
        {
            _served++;
            // Корень могли вытеснить, пока по нему шла проверка.
            if (_families.TryGetValue(inputs.Family, out var family) && family.Find(e => e.Root == root) is { } entry)
                Assign(family, entry, inputs, repeated > inputs.Files.Count / 8 ? repeated : 0);
        }
    }

    public void Refuse(string reason)
    {
        lock (_guard)
            _refusals[reason] = _refusals.GetValueOrDefault(reason) + 1;
    }

    /// <summary>Каждого обслуживает один корень. Прежний, если больше никому не нужен, уходит.</summary>
    private void Assign(List<Entry> family, Entry entry, CheckInputs inputs, int repeated)
    {
        var user = (inputs.Directory, inputs.Variant);
        entry.Used = _number++;
        entry.Users[user] = entry.Users.GetValueOrDefault(user) + repeated;
        foreach (var other in family)
        {
            if (other != entry)
                other.Users.Remove(user);
        }
        family.RemoveAll(e => e.Users.Count == 0);
    }

    private void Prune(bool force)
    {
        if (!force && Environment.TickCount64 - _pruned < PrunePauseMilliseconds)
            return;
        _pruned = Environment.TickCount64;
        var alive = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (key, family) in _families.ToList())
        {
            foreach (var entry in family)
            {
                foreach (var user in entry.Users.Keys.Where(user => !IsAlive(user.Directory)).ToList())
                    entry.Users.Remove(user);
            }
            family.RemoveAll(entry => entry.Users.Count == 0);
            if (family.Count == 0)
                _families.Remove(key);
        }

        bool IsAlive(string directory) => alive.TryGetValue(directory, out var known) ? known : alive[directory] = Directory.Exists(directory);
    }

    /// <summary>Корень, которым пользуются многие, дороже всего: без него каждый из них проверит проект целиком. Он уходит последним.</summary>
    private void Evict(long limit)
    {
        var weight = _families.Values.Sum(family => family.Sum(entry => entry.Root.Weight));
        if (weight <= limit)
            return;
        foreach (var entry in _families.Values.SelectMany(family => family)
                     .OrderBy(entry => entry.Users.Count).ThenBy(entry => entry.Used).ToList())
        {
            if (weight <= limit)
                break;
            weight -= entry.Root.Weight;
            var family = _families[entry.Root.Inputs.Family];
            family.Remove(entry);
            if (family.Count == 0)
                _families.Remove(entry.Root.Inputs.Family);
        }
    }

    /// <summary>Забывает результаты генераторов. Сами корни остаются.</summary>
    public void ForgetGenerated()
    {
        lock (_guard)
        {
            foreach (var entry in _families.Values.SelectMany(family => family))
            {
                if (entry.Root.Tools is { } tools)
                    tools.Driver = null;
            }
        }
    }

    /// <summary>Освобождает половину занятого.</summary>
    public void Shrink()
    {
        lock (_guard)
        {
            Prune(force: true);
            Evict(_families.Values.Sum(family => family.Sum(entry => entry.Root.Weight)) / 2);
        }
    }

    public void Clear()
    {
        lock (_guard)
            _families.Clear();
    }

    public (int Roots, int Users, long Served, Dictionary<string, long> Refusals) GetStats()
    {
        lock (_guard)
        {
            Prune(force: false);
            var entries = _families.Values.SelectMany(family => family).ToList();
            return (entries.Count, entries.Sum(entry => entry.Users.Count), _served, new(_refusals));
        }
    }
}
