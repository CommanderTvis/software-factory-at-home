using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Sfah.Analysis;

/// <summary>Что нужно повторить анализатору после правки внутри тел.</summary>
internal enum Scope
{
    /// <summary>Отключён настройками или только подавляет.</summary>
    Nothing,

    /// <summary>Действия в конце компиляции нет: ответ о файле зависит от него самого, от объявлений и от прочитанных файлов.</summary>
    Files,

    /// <summary>В конце сообщает только о том, что другие файлы назвать не могут. См. <see cref="Reviewed"/>.</summary>
    Closed,

    /// <summary>Сообщить не о чем, пока в проекте нет нужных анализатору имён. См. <see cref="Reviewed"/>.</summary>
    Quiet,

    /// <summary>Действие в конце есть, но до него анализатор видел одни символы. Правка тел меняет ответ, только если он читал сами файлы.</summary>
    Symbols,

    /// <summary>Итог зависит от тел всех файлов.</summary>
    Everything,
}

/// <param name="Name">Полное имя типа: по нему видно, что набор анализаторов тот же.</param>
/// <param name="Reads">Правка этих файлов требует повторить анализатор целиком. <see cref="AnalyzerWatch.AllTrees"/> — правка любого.</param>
internal sealed record SavedAnalyzer(string Name, Scope Scope, int[] Reads);

internal sealed record SavedDescriptor(string Id, string Title, string Category, DiagnosticSeverity Severity, bool IsEnabled, string Link, string[] Tags);

/// <param name="Tree">Номер файла или null, если это не исходник.</param>
/// <param name="Path">Дополнительный файл. Без него и без <paramref name="Tree"/> места у сообщения нет.</param>
/// <param name="Lines">Строки и колонки начала и конца в дополнительном файле.</param>
internal sealed record SavedPlace(int? Tree, string? Path, int Start, int Length, int[]? Lines);

/// <param name="Files">Файлы, где объявлен обработанный символ, или сам обработанный файл. Пусто, если сообщение обо всей компиляции.</param>
internal sealed record SavedReport(
    int Analyzer, int[] Files, int Descriptor, DiagnosticSeverity Severity, int WarningLevel, string Message, SavedPlace Place, SavedPlace[] More,
    Dictionary<string, string?>? Properties);

/// <summary>Ответ анализаторов о компиляции, разложенный по файлам: по нему видно, что повторять после правки внутри тел.</summary>
/// <param name="Texts">Хеши текстов по порядку файлов.</param>
internal sealed record SavedAnalysis(string[] Texts, SavedAnalyzer[] Analyzers, SavedDescriptor[] Descriptors, SavedReport[] Reports)
{
    /// <summary>Порядок объявлений в созданных файлах, по номерам файлов.</summary>
    public Dictionary<int, GeneratedLayout> Layouts { get; init; } = [];

    /// <summary>
    /// Компиляция, где объявления созданных файлов стоят так же, как в сохранённой. null, если вернуть порядок нельзя или в таком файле
    /// есть сообщение: его место зависело бы от порядка.
    /// </summary>
    public CSharpCompilation? Arrange(CSharpCompilation compilation)
    {
        var trees = compilation.SyntaxTrees;
        foreach (var (index, layout) in Layouts)
        {
            if (layout.Restore(trees[index]) is not { } arranged)
                return null;
            if (arranged == trees[index])
                continue;
            if (Reports.Any(report => report.More.Append(report.Place).Any(place => place.Tree == index)))
                return null;
            compilation = compilation.ReplaceSyntaxTree(trees[index], arranged);
        }
        return compilation;
    }

    /// <summary>
    /// Прочитанное в этом процессе. Статическая память анализатора переживает проверку, и файл с тем же текстом он второй раз не прочитает,
    /// хотя зависит от него по-прежнему.
    /// </summary>
    private static readonly ConcurrentDictionary<(string Analyzer, string Text), bool> s_everRead = new();

    public static string HashOf(SyntaxTree tree) => Convert.ToHexString(tree.GetText().GetContentHash().AsSpan());

    /// <summary>Запись полного прохода или null, если по нему нельзя судить: анализатор упал или сообщил о том, что не записать.</summary>
    public static SavedAnalysis? Take(AnalyzerWatch watch, IReadOnlyDictionary<SyntaxTree, int> trees, ImmutableArray<DiagnosticAnalyzer> analyzers, bool hasApiSurface, CancellationToken cancellationToken)
    {
        if (!watch.HasCompleted || watch.HasFailed || watch.Driver is not { } driver)
            return null;
        var compilation = driver.Analyzed;
        var scope = AnalysisScope.CreateForBatchCompile(compilation, [], analyzers);
        var scopes = analyzers.Select(analyzer => ScopeOf(analyzer, driver, compilation, scope, hasApiSurface, cancellationToken)).ToArray();
        var texts = new string[trees.Count];
        foreach (var (tree, index) in trees)
            texts[index] = HashOf(tree);
        return Combine(watch, trees, analyzers, scopes, texts, (CSharpCompilation)compilation, old: null, redone: null, isWhole: static _ => true);
    }

    private static Scope ScopeOf(DiagnosticAnalyzer analyzer, AnalyzerDriver driver, Compilation compilation, AnalysisScope scope, bool hasApiSurface, CancellationToken cancellationToken)
    {
        if (analyzer is DiagnosticSuppressor || !driver.Running.Contains(analyzer))
            return Scope.Nothing;
        if (Reviewed.ScopeOf(analyzer, (CSharpCompilation)compilation, hasApiSurface) is { } reviewed)
            return reviewed;
        var actions = driver.GetAnalyzerActionCountsAsync(analyzer, compilation.Options, scope, cancellationToken).GetAwaiter().GetResult();
        if (driver.StartsNamespaces(analyzer))
            return Scope.Everything;
        if (actions.CompilationEndActionsCount == 0)
            return Scope.Files;
        return actions.SymbolStartActionsCount + actions.SyntaxTreeActionsCount + actions.AdditionalFileActionsCount + actions.SemanticModelActionsCount
            + actions.SyntaxNodeActionsCount + actions.CodeBlockStartActionsCount + actions.CodeBlockActionsCount + actions.CodeBlockEndActionsCount
            + actions.OperationActionsCount + actions.OperationBlockStartActionsCount + actions.OperationBlockActionsCount + actions.OperationBlockEndActionsCount == 0
            ? Scope.Symbols : Scope.Everything;
    }

    /// <summary>Что повторить, если изменились эти файлы, а скелеты у всех прежние.</summary>
    /// <param name="staysQuiet">Нечего ли по-прежнему сообщать анализатору с этим номером.</param>
    /// <returns>Анализаторы, которым нужны все файлы; те, которым хватит изменённых; и те, которым нужно ещё и действие в конце.</returns>
    public (ImmutableArray<int> Whole, ImmutableArray<int> Partial, ImmutableArray<int> Closed) Plan(IReadOnlySet<int> changed, Func<int, bool> staysQuiet)
    {
        var whole = ImmutableArray.CreateBuilder<int>();
        var partial = ImmutableArray.CreateBuilder<int>();
        var closed = ImmutableArray.CreateBuilder<int>();
        for (var index = 0; index < Analyzers.Length; index++)
        {
            var analyzer = Analyzers[index];
            if (analyzer.Scope == Scope.Nothing || (analyzer.Scope == Scope.Quiet && staysQuiet(index)))
                continue;
            if (analyzer.Scope is Scope.Everything or Scope.Quiet || analyzer.Reads.Any(tree => tree == AnalyzerWatch.AllTrees || changed.Contains(tree)))
                whole.Add(index);
            else if (analyzer.Scope == Scope.Files)
                partial.Add(index);
            else if (analyzer.Scope == Scope.Closed)
                closed.Add(index);
        }
        return (whole.ToImmutable(), partial.ToImmutable(), closed.ToImmutable());
    }

    /// <param name="redone">Файлы, повторённые остальными анализаторами.</param>
    /// <param name="isWhole">Повторён ли анализатор целиком.</param>
    public SavedAnalysis? Update(
        AnalyzerWatch watch, IReadOnlyDictionary<SyntaxTree, int> trees, ImmutableArray<DiagnosticAnalyzer> analyzers, string[] texts, CSharpCompilation compilation,
        IReadOnlySet<int> redone, Func<int, bool> isWhole) =>
        watch.HasFailed ? null : Combine(watch, trees, analyzers, [.. Analyzers.Select((analyzer, index) => analyzer.Scope == Scope.Quiet && isWhole(index) ? Scope.Everything : analyzer.Scope)], texts, compilation, this, redone, isWhole);

    private static SavedAnalysis? Combine(
        AnalyzerWatch watch, IReadOnlyDictionary<SyntaxTree, int> trees, ImmutableArray<DiagnosticAnalyzer> analyzers, Scope[] scopes, string[] texts,
        CSharpCompilation compilation, SavedAnalysis? old, IReadOnlySet<int>? redone, Func<int, bool> isWhole)
    {
        var descriptors = new List<SavedDescriptor>(old?.Descriptors ?? []);
        var numbers = descriptors.Select((descriptor, index) => (KeyOf(descriptor), index)).ToDictionary(pair => pair.Item1, pair => pair.index);
        var places = analyzers.Select((analyzer, index) => (analyzer, index)).ToDictionary(pair => pair.analyzer, pair => pair.index);
        var reads = new HashSet<int>[analyzers.Length];
        for (var index = 0; index < reads.Length; index++)
        {
            // Прочитанное раньше остаётся: анализатор мог взять это из своей памяти.
            reads[index] = [.. old?.Analyzers[index].Reads ?? []];
            reads[index].UnionWith(scopes[index] switch
            {
                _ when Reviewed.IgnoresPlaces(analyzers[index]) => [],
                Scope.Files => watch.ForeignReads(analyzers[index]),
                Scope.Symbols => watch.AllReads(analyzers[index]),
                _ => [],
            });
        }

        var reports = new List<SavedReport>();
        foreach (var report in old?.Reports ?? [])
        {
            if (!isWhole(report.Analyzer) && !(scopes[report.Analyzer] is Scope.Files or Scope.Closed && report.Files.Any(redone!.Contains)))
                reports.Add(report);
        }
        var suppressions = new SuppressMessageAttributeState(compilation);
        // csc печатает одинаковые диагностики один раз.
        var seen = new HashSet<Diagnostic>();
        foreach (var (analyzer, subject, diagnostic) in watch.Reports)
        {
            if (!places.TryGetValue(analyzer, out var index))
                return null;
            if (diagnostic.IsSuppressed || suppressions.ApplySourceSuppressions(diagnostic).IsSuppressed || !seen.Add(diagnostic))
                continue;
            if (SavePlace(diagnostic.Location, trees) is not { } place)
                return null;
            int[] files = subject switch
            {
                SyntaxTree tree when trees.TryGetValue(tree, out var number) => [number],
                ISymbol symbol => [.. symbol.DeclaringSyntaxReferences.Select(part => part.SyntaxTree).Distinct().Select(tree => trees[tree]).Order()],
                // Действие в конце: повторится вместе с файлом, о котором сообщило.
                _ when scopes[index] == Scope.Closed && place.Tree is { } number => [number],
                _ => [],
            };
            var more = diagnostic.AdditionalLocations.Select(location => SavePlace(location, trees)).ToArray();
            if (more.Contains(null))
                return null;
            foreach (var used in more.Append(place))
            {
                // Правка сдвинет место, а повтора этого сообщения не вызовет.
                if (used!.Tree is { } tree && (scopes[index] == Scope.Symbols || !files.Contains(tree)))
                    reads[index].Add(tree);
            }
            var descriptor = diagnostic.Descriptor;
            var saved = new SavedDescriptor(
                diagnostic.Id, descriptor.Title.ToString(), descriptor.Category, descriptor.DefaultSeverity, descriptor.IsEnabledByDefault, descriptor.HelpLinkUri, [.. descriptor.CustomTags]);
            if (!numbers.TryGetValue(KeyOf(saved), out var kind))
            {
                numbers[KeyOf(saved)] = kind = descriptors.Count;
                descriptors.Add(saved);
            }
            reports.Add(new SavedReport(
                index, files, kind, diagnostic.Severity, diagnostic.WarningLevel, diagnostic.GetMessage(System.Globalization.CultureInfo.CurrentUICulture), place, more!,
                diagnostic.Properties.IsEmpty ? null : diagnostic.Properties.ToDictionary()));
        }

        Remember(analyzers, scopes, texts, reads);
        return new SavedAnalysis(
            texts, [.. analyzers.Select((analyzer, index) => new SavedAnalyzer(analyzer.GetType().FullName!, scopes[index], [.. reads[index].Order()]))], [.. descriptors],
            [.. reports.OrderBy(report => report.Place.Tree ?? -1).ThenBy(report => report.Place.Start).ThenBy(report => report.Descriptor)]);
    }

    private static void Remember(ImmutableArray<DiagnosticAnalyzer> analyzers, Scope[] scopes, string[] texts, HashSet<int>[] reads)
    {
        for (var index = 0; index < reads.Length; index++)
        {
            if (scopes[index] is not (Scope.Files or Scope.Symbols) || Reviewed.IgnoresPlaces(analyzers[index]))
                continue;
            var name = analyzers[index].GetType().FullName + " " + analyzers[index].GetType().Module.ModuleVersionId;
            foreach (var tree in reads[index].Where(tree => tree >= 0))
                s_everRead[(name, texts[tree])] = true;
            for (var tree = 0; tree < texts.Length; tree++)
            {
                if (s_everRead.ContainsKey((name, texts[tree])))
                    reads[index].Add(tree);
            }
        }
    }

    private static string KeyOf(SavedDescriptor descriptor) => string.Join(
        '\n', [descriptor.Id, descriptor.Title, descriptor.Category, descriptor.Severity.ToString(), descriptor.IsEnabled.ToString(), descriptor.Link, .. descriptor.Tags]);

    private static SavedPlace? SavePlace(Location location, IReadOnlyDictionary<SyntaxTree, int> trees)
    {
        if (location.Kind == LocationKind.None)
            return new SavedPlace(null, null, 0, 0, null);
        if (location.SourceTree is { } tree)
            return trees.TryGetValue(tree, out var index) ? new SavedPlace(index, null, location.SourceSpan.Start, location.SourceSpan.Length, null) : null;
        var lines = location.GetLineSpan();
        return location.Kind == LocationKind.ExternalFile && !location.GetMappedLineSpan().HasMappedPath
            ? new SavedPlace(null, lines.Path, location.SourceSpan.Start, location.SourceSpan.Length,
                [lines.StartLinePosition.Line, lines.StartLinePosition.Character, lines.EndLinePosition.Line, lines.EndLinePosition.Character])
            : null;
    }

    /// <summary>Диагностики для печати и подавителей.</summary>
    public ImmutableArray<Diagnostic> Restore(ImmutableArray<SyntaxTree> trees)
    {
        var descriptors = Descriptors.Select(saved =>
            new DiagnosticDescriptor(saved.Id, saved.Title, "{0}", saved.Category, saved.Severity, saved.IsEnabled, description: null, saved.Link, saved.Tags)).ToArray();
        return [.. Reports.Select(report => new RestoredDiagnostic(
            descriptors[report.Descriptor], report.Severity, report.WarningLevel, report.Message, Restore(report.Place), [.. report.More.Select(Restore)],
            report.Properties?.ToImmutableDictionary() ?? ImmutableDictionary<string, string?>.Empty, isSuppressed: false))];

        Location Restore(SavedPlace place) =>
            place.Tree is { } tree ? Location.Create(trees[tree], new TextSpan(place.Start, place.Length))
            : place is { Path: { } path, Lines: { } lines }
                ? Location.Create(path, new TextSpan(place.Start, place.Length), new LinePositionSpan(new(lines[0], lines[1]), new(lines[2], lines[3])))
                : Location.None;
    }

    /// <summary>Меняет путь worktree в сообщениях.</summary>
    public SavedAnalysis Move(Func<string, string> move) => this with
    {
        Reports = [.. Reports.Select(report => report with
        {
            Message = move(report.Message), Place = Moved(report.Place, move), More = [.. report.More.Select(place => Moved(place, move))],
            Properties = report.Properties?.ToDictionary(pair => pair.Key, pair => pair.Value is null ? null : move(pair.Value)),
        })],
    };

    private static SavedPlace Moved(SavedPlace place, Func<string, string> move) => place.Path is null ? place : place with { Path = move(place.Path) };
}

/// <summary>Готовое сообщение анализатора. Равно только самому себе: повторы убраны при записи.</summary>
internal sealed class RestoredDiagnostic(
    DiagnosticDescriptor descriptor, DiagnosticSeverity severity, int warningLevel, string message, Location location, IReadOnlyList<Location> additional,
    ImmutableDictionary<string, string?> properties, bool isSuppressed) : Diagnostic
{
    public override DiagnosticDescriptor Descriptor => descriptor;
    public override string Id => descriptor.Id;
    public override DiagnosticSeverity Severity => severity;
    public override int WarningLevel => warningLevel;
    public override bool IsSuppressed => isSuppressed;
    public override Location Location => location;
    public override IReadOnlyList<Location> AdditionalLocations => additional;
    public override ImmutableDictionary<string, string?> Properties => properties;

    public override string GetMessage(IFormatProvider? formatProvider = null) => message;
    public override bool Equals(Diagnostic? obj) => ReferenceEquals(this, obj);
    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);

    public override Diagnostic WithLocation(Location moved) => new RestoredDiagnostic(descriptor, severity, warningLevel, message, moved, additional, properties, isSuppressed);

    public override Diagnostic WithSeverity(DiagnosticSeverity changed) =>
        changed == severity ? this : new RestoredDiagnostic(descriptor, changed, GetDefaultWarningLevel(changed), message, location, additional, properties, isSuppressed);

    public override Diagnostic WithIsSuppressed(bool changed) =>
        changed == isSuppressed ? this : new RestoredDiagnostic(descriptor, severity, warningLevel, message, location, additional, properties, changed);
}

[JsonSerializable(typeof(SavedAnalysis))]
internal sealed partial class AnalysisJson : JsonSerializerContext;
