using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Sfah.Analysis;

/// <summary>
/// Запоминает, о чём сообщил каждый анализатор и какие файлы он прочитал, кроме обрабатываемого. Чтение через символы самим компилятором
/// не считается: оно видит только объявления, а они входят в <see cref="Skeleton"/>.
/// </summary>
/// <param name="trees">Файлы компиляции. Деревья, которые анализатор построил сам, интереса не представляют.</param>
/// <param name="ends">Какие анализаторы заканчивают работу в конце компиляции. null, если это скажет сам запуск.</param>
internal sealed class AnalyzerWatch(IReadOnlyDictionary<SyntaxTree, int> trees, Func<DiagnosticAnalyzer, bool>? ends = null) : AnalyzerObserver
{
    /// <summary>Номер вместо файла: анализатору понадобились все.</summary>
    public const int AllTrees = -1;

    private const byte Strict = 1;
    private const byte Foreign = 2;

    private readonly ConcurrentDictionary<(DiagnosticAnalyzer Analyzer, int Tree), byte> _reads = new();
    private readonly ConcurrentQueue<(DiagnosticAnalyzer Analyzer, object? Subject, Diagnostic Diagnostic)> _reports = new();

    public IEnumerable<(DiagnosticAnalyzer Analyzer, object? Subject, Diagnostic Diagnostic)> Reports => _reports;

    /// <summary>
    /// Файлы, которые анализатор читал при обработке других или мог при этом запомнить: прочитанное через символ доступно и тем, кто
    /// встретит этот символ в другом файле.
    /// </summary>
    public IEnumerable<int> ForeignReads(DiagnosticAnalyzer analyzer) => Reads(analyzer, Foreign);

    /// <summary>Все прочитанные файлы вместе с объявлением обрабатываемого символа. Ведётся только для тех, кто подводит итог в конце.</summary>
    public IEnumerable<int> AllReads(DiagnosticAnalyzer analyzer) => Reads(analyzer, Strict | Foreign);

    private IEnumerable<int> Reads(DiagnosticAnalyzer analyzer, int kind) =>
        _reads.Where(read => read.Key.Analyzer == analyzer && (read.Value & kind) != 0).Select(read => read.Key.Tree);

    protected override void OnReport(DiagnosticAnalyzer? analyzer, object? subject, Diagnostic diagnostic)
    {
        if (analyzer is null)
            Fail();
        else
            _reports.Enqueue((analyzer, subject, diagnostic));
    }

    protected override void OnRead(DiagnosticAnalyzer analyzer, object? subject, SyntaxTree? tree, TextSpan? symbolSpan)
    {
        if (tree is null)
        {
            _reads[(analyzer, AllTrees)] = Strict | Foreign;
            return;
        }
        // Обычное чтение своего файла.
        if (ReferenceEquals(subject, tree) && symbolSpan is null || !trees.TryGetValue(tree, out var index))
            return;
        var kind = (byte)(IsPrivate(subject, tree, symbolSpan) ? Strict : Strict | Foreign);
        if (kind == Strict && !(ends?.Invoke(analyzer) ?? Driver?.EndsCompilation(analyzer) ?? true))
            return;
        if (_reads.TryGetValue((analyzer, index), out var known) && (known & kind) == kind || IsAskedByCompiler())
            return;
        _reads.AddOrUpdate((analyzer, index), kind, (_, old) => (byte)(old | kind));
    }

    /// <summary>
    /// Прочитано своё, и обработка других файлов до этого места дойти не может: это объявление самого обрабатываемого символа
    /// или то, что объявлено внутри тела.
    /// </summary>
    private static bool IsPrivate(object? subject, SyntaxTree tree, TextSpan? symbolSpan)
    {
        if (subject is SyntaxTree own)
            return own == tree && (symbolSpan is not { } place || Skeleton.IsInBody(tree, place));
        if (subject is not ISymbol symbol)
            return false;
        var isOwn = false;
        foreach (var declaration in symbol.DeclaringSyntaxReferences)
        {
            if (declaration.SyntaxTree != tree)
                continue;
            isOwn = true;
            if (declaration.Span == symbolSpan)
                return true;
        }
        return isOwn && (symbolSpan is not { } span || symbol.Locations.Any(location => location.SourceTree == tree && location.SourceSpan == span) || Skeleton.IsInBody(tree, span));
    }

    private enum Caller : byte
    {
        Unclear,
        Compiler,
        Analyzer,
    }

    private static readonly ConcurrentDictionary<MethodBase, Caller> s_callers = new();

    /// <summary>
    /// Прочитал ли файл сам компилятор, когда отвечал на вопрос о символе или связывал код. Решает первый кадр, который об этом говорит.
    /// Если из-за хвостового вызова кадр анализатора пропал, поиск упрётся в запуск действия, и чтение засчитается анализатору.
    /// </summary>
    private static bool IsAskedByCompiler()
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
            return IsAskedByNativeCompiler();
        // OnRead, Read и тот, кто его позвал, ничего не говорят.
        for (var depth = 3; depth < 1000; depth++)
        {
            if (new StackFrame(depth, needFileInfo: false).GetMethod() is not { } method)
                return false;
            var caller = s_callers.GetOrAdd(method, Classify);
            if (caller != Caller.Unclear)
                return caller == Caller.Compiler;
        }
        return false;
    }

    /// <summary>
    /// То же в машинном коде: метод кадра там отражением не получить, но у кадра есть адрес и имя. Кадров может быть меньше, чем в IL: встроенный метод
    /// говорил бы то же, что и тот, в который он встроен, или ничего.
    /// </summary>
    private static bool IsAskedByNativeCompiler()
    {
        foreach (var frame in new StackTrace(2, fNeedFileInfo: false).GetFrames())
        {
            var caller = s_places.GetOrAdd(frame.GetNativeIP(), static (_, frame) => ClassifyName(frame), frame);
            if (caller != Caller.Unclear)
                return caller == Caller.Compiler;
        }
        return false;
    }

    private static readonly ConcurrentDictionary<nint, Caller> s_places = new();

    private static readonly HashSet<string> s_compilerTypes = [.. new[]
    {
        typeof(AnalyzerDriver), typeof(SuppressMessageAttributeState), typeof(ClsComplianceChecker), typeof(DocumentationCommentCompiler), typeof(DiagnosticAnalysisContextHelpers),
        typeof(DeclarationTreeBuilder), typeof(DeclarationTable),
    }.Select(type => type.FullName!)];

    private static Caller ClassifyName(StackFrame frame)
    {
        // Имени нет только у кода самой среды выполнения.
        if (DiagnosticMethodInfo.Create(frame) is not { DeclaringTypeName: { } type } method)
            return Caller.Unclear;
        var assembly = method.DeclaringAssemblyName.Split(',')[0];
        if (assembly is not ("Microsoft.CodeAnalysis" or "Microsoft.CodeAnalysis.CSharp"))
            return assembly == typeof(AnalyzerWatch).Assembly.GetName().Name || assembly.StartsWith("System.", StringComparison.Ordinal) || assembly == "System" ? Caller.Unclear : Caller.Analyzer;
        // Аргументы обобщённого типа к делу не относятся.
        var names = type.Split('[')[0].Split('+');
        for (var count = names.Length; count > 0; count--)
        {
            var outer = string.Join('+', names[..count]);
            if (outer == typeof(AnalyzerExecutor).FullName)
                return Caller.Analyzer;
            // Сам наблюдатель стоит между чтением и тем, кто его начал.
            if (outer == typeof(AnalyzerObserver).FullName)
                return Caller.Unclear;
            if (s_compilerTypes.Contains(outer) || outer.StartsWith("Microsoft.CodeAnalysis.CSharp.Symbols.", StringComparison.Ordinal) || names[count - 1] == "CSharpOperationFactory")
                return Caller.Compiler;
            if ((assembly == "Microsoft.CodeAnalysis" ? typeof(Compilation) : typeof(CSharpCompilation)).Assembly.GetType(outer) is { } known
                && (typeof(Microsoft.CodeAnalysis.CSharp.Symbol).IsAssignableFrom(known) || typeof(Microsoft.CodeAnalysis.CSharp.Binder).IsAssignableFrom(known) || typeof(SemanticModel).IsAssignableFrom(known)))
                return Caller.Compiler;
        }
        return Caller.Unclear;
    }

    private static Caller Classify(MethodBase method)
    {
        if (method.DeclaringType is not { } type)
            return Caller.Unclear;
        var assembly = type.Assembly;
        if (assembly != typeof(CSharpCompilation).Assembly && assembly != typeof(Compilation).Assembly)
            return assembly == typeof(AnalyzerWatch).Assembly || assembly.GetName().Name is { } name && (name.StartsWith("System.", StringComparison.Ordinal) || name == "System")
                ? Caller.Unclear : Caller.Analyzer;
        for (var outer = type; outer is not null; outer = outer.DeclaringType)
        {
            if (outer == typeof(AnalyzerObserver) || outer == typeof(AnalyzerExecutor))
                return Caller.Analyzer;
            if (typeof(Microsoft.CodeAnalysis.CSharp.Symbol).IsAssignableFrom(outer) || typeof(Microsoft.CodeAnalysis.CSharp.Binder).IsAssignableFrom(outer) || typeof(SemanticModel).IsAssignableFrom(outer)
                || outer.Namespace?.StartsWith("Microsoft.CodeAnalysis.CSharp.Symbols", StringComparison.Ordinal) == true
                // Место готового сообщения проверяют сам драйвер и подавление из исходников. Его учитывает SavedAnalysis.
                || outer == typeof(AnalyzerDriver) || outer == typeof(SuppressMessageAttributeState)
                || outer == typeof(ClsComplianceChecker) || outer == typeof(DocumentationCommentCompiler) || outer == typeof(DiagnosticAnalysisContextHelpers)
                || outer.Name == "CSharpOperationFactory"
                // Таблицу объявлений строит тот, кто первым спросил о любом типе. Анализатору она не видна.
                || outer == typeof(DeclarationTreeBuilder) || outer == typeof(DeclarationTable))
                return Caller.Compiler;
        }
        return Caller.Unclear;
    }
}
