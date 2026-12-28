using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.Diagnostics;
using Sfah.Reuse;

namespace Sfah.Analysis;

/// <summary>
/// Повторяет анализаторы после правки внутри тел. Объявления проекта строятся заново целиком, поэтому каждый анализатор видит настоящие
/// символы, а события о символах получает только о тех файлах, которые ему нужны.
/// </summary>
internal static class PartialAnalysis
{
    /// <summary>Изменённые файлы вместе с теми, где лежат другие части тех же типов: действие на типе видит его целиком.</summary>
    public static HashSet<SyntaxTree> WithParts(CSharpCompilation compilation, IEnumerable<SyntaxTree> changed)
    {
        var result = changed.ToHashSet();
        var parts = Surface.TopLevel(compilation).Select(type => Surface.Files(type).ToArray()).Where(files => files.Length > 1).ToList();
        while (parts.RemoveAll(files =>
        {
            if (!files.Any(result.Contains))
                return false;
            result.UnionWith(files);
            return true;
        }) > 0)
        {
        }
        return result;
    }

    /// <param name="whole">Анализаторы, которым нужны все файлы.</param>
    /// <param name="partial">Анализаторы, которым хватит файлов из <paramref name="redone"/>.</param>
    /// <param name="closed">То же, но с действием в конце компиляции.</param>
    /// <returns>Удался ли запуск. Если нет, ответ даёт полный проход csc.</returns>
    public static bool Run(
        CSharpCompilation compilation, AnalyzerOptions options, AnalyzerWatch watch, ImmutableArray<DiagnosticAnalyzer> whole, ImmutableArray<DiagnosticAnalyzer> partial,
        ImmutableArray<DiagnosticAnalyzer> closed, IReadOnlySet<SyntaxTree> redone, Worker.StageTrace? trace, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var own = (CSharpCompilation)compilation.WithSemanticModelProvider(CachingSemanticModelProvider.Instance).WithEventQueue(new AsyncQueue<CompilationEvent>());
        var runs = new List<(AnalyzerDriver Driver, AsyncQueue<CompilationEvent> Events, bool IsWhole, bool HasEnd)>();
        try
        {
            if (!whole.IsEmpty)
                Start(whole, AnalysisScope.CreateForBatchCompile(own, options.GetAdditionalFiles(), whole), isWhole: true, hasEnd: true);
            if (!partial.IsEmpty)
                Start(partial, AnalysisScope.CreateForTrees([.. own.SyntaxTrees.Where(redone.Contains)], partial), isWhole: false, hasEnd: false);
            if (!closed.IsEmpty)
                Start(closed, AnalysisScope.CreateForTrees([.. own.SyntaxTrees.Where(redone.Contains)], closed), isWhole: false, hasEnd: true);
            var pump = Task.Run(Pump, CancellationToken.None);

            if (whole.IsEmpty)
            {
                // Символы, которые спросит анализатор, достроятся сами, а события нужны только об этих файлах.
                Parallel.ForEach(redone, new ParallelOptions { CancellationToken = cancellationToken }, tree =>
                    own.GetDiagnosticsForSyntaxTree(CompilationStage.Declare, tree, filterSpanWithinTree: null, includeEarlierStages: false, cancellationToken));
                trace?.Mark("analysis declare");
                // Событие о методе приходит вместе с его телом.
                Parallel.ForEach(redone, new ParallelOptions { CancellationToken = cancellationToken }, tree =>
                    own.GetDiagnosticsForSyntaxTree(CompilationStage.Compile, tree, filterSpanWithinTree: null, includeEarlierStages: false, cancellationToken));
                own.EventQueue!.TryComplete();
            }
            else
            {
                own.GetDiagnostics(CompilationStage.Declare, includeEarlierStages: false, symbolFilter: null, cancellationToken);
                trace?.Mark("analysis declare");
                own.GetDiagnostics(CompilationStage.Compile, includeEarlierStages: false, symbolFilter: null, cancellationToken);
                own.CompleteTrees(null);
            }
            trace?.Mark("analysis bodies");
            pump.GetAwaiter().GetResult();
            foreach (var (driver, _, _, _) in runs)
                Task.WhenAny(driver.WhenCompletedTask).Wait(CancellationToken.None);
            trace?.Mark("analysis rest");
            cancellationToken.ThrowIfCancellationRequested();
            return !watch.HasFailed && runs.TrueForAll(run => run.Driver.WhenCompletedTask.Status == TaskStatus.RanToCompletion);
        }
        finally
        {
            stop.Cancel();
        }

        void Start(ImmutableArray<DiagnosticAnalyzer> analyzers, AnalysisScope scope, bool isWhole, bool hasEnd)
        {
            // Настройки те же, что у csc: Info и Hidden в вывод сборки не попадают.
            var driver = own.CreateAnalyzerDriver(analyzers, new AnalyzerManager(analyzers), SeverityFilter.Hidden | SeverityFilter.Info);
            driver.Observer = watch;
            driver.Initialize(
                own, new CompilationWithAnalyzersOptions(options, static (_, _, _) => { }, analyzerExceptionFilter: null, concurrentAnalysis: true, logAnalyzerExecutionTime: false, reportSuppressedDiagnostics: false),
                new AnalyzerDriver.CompilationData(own), scope, categorizeDiagnostics: false, trackSuppressedDiagnosticIds: false, stop.Token);
            var events = new AsyncQueue<CompilationEvent>();
            driver.AttachQueueAndStartProcessingEvents(events, scope, usingPrePopulatedEventQueue: false, stop.Token);
            runs.Add((driver, events, isWhole, hasEnd));
        }

        async Task Pump()
        {
            try
            {
                while (await own.EventQueue!.TryDequeueAsync(stop.Token).ConfigureAwait(false) is { HasValue: true, Value: var next })
                {
                    foreach (var (_, events, isWhole, _) in runs)
                    {
                        if ((isWhole ? next : Narrow(next)) is { } needed)
                            events.TryEnqueue(needed);
                    }
                }
                foreach (var (_, events, isWhole, hasEnd) in runs)
                {
                    if (hasEnd && !isWhole)
                        events.TryEnqueue(new CompilationCompletedEvent(own));
                }
            }
            catch (Exception e) when (e is OperationCanceledException)
            {
            }
            finally
            {
                runs.ForEach(run => run.Events.TryComplete());
            }
        }

        // Начало и конец компиляции относятся ко всем файлам сразу, и их сообщения уже сохранены. Пространство имён объявлено во многих файлах.
        CompilationEvent? Narrow(CompilationEvent next)
        {
            switch (next)
            {
                case CompilationUnitCompletedEvent unit:
                    return redone.Contains(unit.CompilationUnit) ? next : null;
                case SymbolDeclaredCompilationEvent symbol:
                    var declarations = symbol.DeclaringSyntaxReferences;
                    var needed = declarations.WhereAsArray(declaration => redone.Contains(declaration.SyntaxTree));
                    return needed.IsEmpty ? null : needed.Length == declarations.Length ? next : symbol.At(needed);
                default:
                    return null;
            }
        }
    }
}
