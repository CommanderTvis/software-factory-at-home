using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfah.Worker;

/// <summary>Когда связывать тела заранее.</summary>
internal enum Ahead
{
    /// <summary>Когда видно, что генераторы спросят о них сами.</summary>
    Evident,

    /// <summary>Сразу, без признаков, и <see cref="Never"/>: для тестов, где один ответ сверяется с другим.</summary>
    Always,
    Never,
}

/// <summary>
/// Генераторы работают в одном потоке, и так же по одному файлу Roslyn обходит для них проект. Генератору перехватчиков нужен символ
/// каждого вызова, поэтому на этом потоке связываются тела всего проекта: в OrchardCore.Tests это 13 секунд, пока остальные ядра стоят.
/// Когда видно, что генераторы спрашивают о телах файл за файлом, тела следующих файлов связываются заранее на свободных ядрах.
/// Код генераторов при этом выполняется, как у csc: на том же потоке и в том же порядке. Модель файла отвечает одинаково, связаны его тела
/// заранее или при вопросе, поэтому угадывать можно смело: ошибка стоит только времени.
/// </summary>
internal sealed class ModelsAhead : SemanticModelProvider, IDisposable
{
    /// <summary>Столько файлов подряд генераторы должны разобрать сами, прежде чем начнётся работа впрок.</summary>
    private const int Evidence = 3;

    /// <summary>Сколько текста связано впрок. Связанные тела во много раз больше текста.</summary>
    private const int AheadChars = 400_000;

    /// <summary>Генератор может спрашивать и о своих компиляциях. Больше стольких переходов между ними — не обход проекта.</summary>
    private const int MaxCompilations = 4;

    private sealed class Entry(SyntaxTree tree)
    {
        public SyntaxTree Tree => tree;
        public SemanticModel? Model { get; set; }
        public ManualResetEventSlim Done { get; } = new();
    }

    private readonly int _cores;
    private readonly Ahead _ahead;
    private readonly CancellationTokenSource _cancellation;
    private readonly Lock _guard = new();
    private readonly CountdownEvent _workers = new(1);

    private Compilation? _compilation;
    private SyntaxTree[] _trees = [];
    private Dictionary<SyntaxTree, int> _places = [];

    /// <summary>Начатые впрок и ещё не отданные файлы по их месту в проекте.</summary>
    private readonly Dictionary<int, Entry> _begun = [];

    private SemanticModel? _last;
    private int _compilations, _position = -1, _next, _evidence, _busy;
    private long _chars;
    private bool _isClosed;

    public ModelsAhead(int cores, Ahead ahead, CancellationToken cancellationToken)
    {
        (_cores, _ahead) = (cores, ahead);
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    }

    /// <summary>Работа впрок была: компиляция связывала и то, о чём никто не спросил.</summary>
    public bool HasWorked { get; private set; }

#pragma warning disable RSEXPERIMENTAL001 // Параметр объявлен в самом Roslyn.
    public override SemanticModel GetSemanticModel(SyntaxTree tree, Compilation compilation, SemanticModelOptions options = default)
    {
        Entry? entry = null;
        lock (_guard)
        {
            if (_isClosed || options != default || !Follow(compilation) || !_places.TryGetValue(tree, out var place))
                return compilation.CreateSemanticModel(tree, options);
            // О файле могут спросить ещё раз, когда обход уже ушёл дальше.
            if (place > _position)
            {
                if (_last is { } last && !_begun.ContainsKey(place) && !IsEvident)
                    _evidence = Judge(last) switch { true => _evidence + 1, false => 0, null => _evidence };
                foreach (var skipped in _begun.Keys.Where(key => key < place).ToList())
                {
                    // Файл с вызовами генератору не понадобился: дальше он спрашивает уже не обо всём.
                    if (_begun[skipped].Model is not null)
                        _evidence = 0;
                    Take(skipped);
                }
                _position = place;
                _next = Math.Max(_next, place + 1);
                entry = _begun.ContainsKey(place) ? Take(place) : null;
                if (IsEvident)
                    Start();
                if (entry is null)
                    return _last = compilation.CreateSemanticModel(tree, options);
                _last = null;
            }
        }
        if (entry is null)
            return compilation.CreateSemanticModel(tree, options);
        entry.Done.Wait(_cancellation.Token);
        return entry.Model ?? compilation.CreateSemanticModel(tree, options);
    }
#pragma warning restore RSEXPERIMENTAL001

    /// <summary>Идёт ли обход той же компиляции. У новой он начинается заново.</summary>
    private bool Follow(Compilation compilation)
    {
        if (ReferenceEquals(compilation, _compilation))
            return true;
        if (_ahead == Ahead.Never || _compilations == MaxCompilations || _cores < 2)
            return false;
        _compilations++;
        _compilation = compilation;
        _trees = [.. compilation.SyntaxTrees];
        _places = _trees.Select((tree, place) => (tree, place)).ToDictionary(pair => pair.tree, pair => pair.place);
        foreach (var place in _begun.Keys.ToList())
            Take(place);
        (_last, _position, _next, _evidence) = (null, -1, 0, 0);
        return true;
    }

    private bool IsEvident => _ahead == Ahead.Always || _evidence >= Evidence;

    private Entry Take(int place)
    {
        _begun.Remove(place, out var entry);
        _chars -= entry!.Tree.Length;
        return entry;
    }

    /// <summary>Связал ли генератор большую часть тел с вызовами. null, если вызовов в файле нет и судить не по чему.</summary>
    private static bool? Judge(SemanticModel model)
    {
        var members = Calls(model.SyntaxTree).Select(call => call.FirstAncestorOrSelf<SyntaxNode>(node => node is MemberDeclarationSyntax or AccessorDeclarationSyntax)).Distinct().Count();
        return members == 0 ? null : model is SyntaxTreeSemanticModel { TestOnlyMemberModels.Count: var bound } && bound * 2 >= members;
    }

    /// <summary>Внешние вызовы: вложенные связываются вместе с ними.</summary>
    private static IEnumerable<SyntaxNode> Calls(SyntaxTree tree) =>
        tree.GetRoot().DescendantNodes(static node => node is not InvocationExpressionSyntax).Where(static node => node is InvocationExpressionSyntax);

    private void Start()
    {
        while (_busy < _cores && HasNext())
        {
            _busy++;
            HasWorked = true;
            _workers.AddCount();
            ThreadPool.UnsafeQueueUserWorkItem(static self => self.Work(), this, preferLocal: false);
        }
    }

    private bool HasNext() => !_isClosed && IsEvident && _next < _trees.Length && _chars < AheadChars;

    private void Work()
    {
        try
        {
            while (true)
            {
                Entry entry;
                Compilation compilation;
                lock (_guard)
                {
                    if (!HasNext())
                    {
                        _busy--;
                        return;
                    }
                    entry = new Entry(_trees[_next]);
                    compilation = _compilation!;
                    _begun[_next++] = entry;
                    _chars += entry.Tree.Length;
                }
                Bind(entry, compilation);
            }
        }
        finally
        {
            _workers.Signal();
        }
    }

    private void Bind(Entry entry, Compilation compilation)
    {
        try
        {
            var model = compilation.CreateSemanticModel(entry.Tree, default);
            var hasCalls = false;
            foreach (var call in Calls(entry.Tree))
            {
                hasCalls = true;
                model.GetSymbolInfo(call, _cancellation.Token);
            }
            // О файле без вызовов генератор не спросит, и это ничего не говорит об остальных.
            if (hasCalls)
                entry.Model = model;
        }
        catch (Exception)
        {
            // Генератор спросит о том же сам и получит то же исключение там, где его ждёт Roslyn.
        }
        finally
        {
            entry.Done.Set();
        }
    }

    /// <summary>Ждёт начатую работу: после генераторов она никому не нужна, а метаданные проекта могут освободить.</summary>
    public void Dispose()
    {
        lock (_guard)
            _isClosed = true;
        _cancellation.Cancel();
        _workers.Signal();
        _workers.Wait();
        // Компиляция держит этот объект и дальше.
        (_compilation, _trees, _places, _last) = (null, [], [], null);
        _begun.Clear();
        _cancellation.Dispose();
        _workers.Dispose();
    }
}
