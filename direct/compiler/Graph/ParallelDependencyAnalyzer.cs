// Разметка графа зависимостей на всех ядрах. Заменяет DependencyAnalyzer, если задан ILC_DIRECT_GRAPH=1.
//
// Множество размеченных узлов не зависит от порядка обхода: зависимости узла определяются самим узлом, а условные рёбра
// срабатывают, как только размечены оба конца. Поэтому узлы обходят все потоки сразу, а разбор IL и компиляция метода стали
// такой же работой, как разметка, и друг друга не ждут. Порядок узлов восстанавливает сортировка в конце; всё, что зависит от
// порядка разметки помимо неё, должно сортировать своё само (см. direct/patches).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ILCompiler.DependencyAnalysisFramework
{
    public static class ParallelGraph
    {
        /// <summary>Сколько потоков размечают граф; 0 - работает обычный анализатор.</summary>
        public static readonly int Threads = Environment.GetEnvironmentVariable("ILC_DIRECT_GRAPH") switch
        {
            null or "" or "0" => 0,
            "1" => Environment.ProcessorCount,
            string count => int.Parse(count),
        };

        public static bool Enabled => Threads > 0;

        /// <summary>Сейчас узлы размечают несколько потоков.</summary>
        public static bool Marking { get; private set; }

        /// <summary>В чью часть общего списка пишет поток, пока подписчикам показывают размеченные узлы (см. MarkedList).</summary>
        [ThreadStatic] public static int Reporter;

        /// <summary>Разметка окончена, в том числе ошибкой.</summary>
        public static event Action MarkingEnded;

        internal static void BeginMarking() => Marking = true;

        internal static void EndMarking()
        {
            Marking = false;
            MarkingEnded?.Invoke();
        }
    }

    public abstract partial class DependencyNode
    {
        private static readonly object s_marked = new object();

        internal bool TryMark() => _mark == null && Interlocked.CompareExchange(ref _mark, s_marked, null) == null;
    }

    public abstract partial class DependencyNodeCore<DependencyContextType>
    {
        /// <summary>Узел, который станет нужен, когда разметят владельца списка.</summary>
        internal sealed class Waiting
        {
            public static readonly Waiting Closed = new Waiting();
            public DependencyNodeCore<DependencyContextType> Node;
            public Waiting Next;
        }

        internal Waiting _waiting;
        internal int _computation;

        internal const int Computing = 1, Computed = 2;

        /// <summary>Узел, чьи зависимости надо сначала вычислить дорогой работой (разбор IL, компиляция); null, если такой нет.</summary>
        public virtual DependencyNodeCore<DependencyContextType> DeferredComputation => null;

        /// <summary>То же, что GetStaticDependencies, но часть зависимостей узел может без лишнего списка сложить в direct.</summary>
        public virtual IEnumerable<DependencyListEntry> GetStaticDependencies(DependencyContextType context, List<DependencyNodeCore<DependencyContextType>> direct)
            => GetStaticDependencies(context);
    }

    public abstract partial class DependencyAnalyzerBase<DependencyContextType>
    {
        /// <summary>Вычисляет зависимости одного узла; вызывается из любого потока.</summary>
        public virtual Action<DependencyNodeCore<DependencyContextType>> ComputeNode { get; set; }

        /// <summary>Известны ли уже подписчикам NewMarkedNode все размеченные узлы.</summary>
        public virtual bool MarkedNodesReported => true;

        /// <summary>Вызывается, как только подписчики узнали все размеченные узлы: порядок узлов в это время ещё строится.</summary>
        public Action MarkedNodesKnown;
    }

    /// <summary>Порядок, у которого есть дешёвая часть: группа. Элементы без группы идут последними в любом порядке.</summary>
    public interface IGroupingComparer<T> : IComparer<T>
    {
        bool TryGetGroup(T item, out (int, int, int) group);
        int CompareInGroup(T x, T y);
    }

    public sealed partial class ParallelDependencyAnalyzer<DependencyContextType> : DependencyAnalyzerBase<DependencyContextType>
    {
        private readonly DependencyContextType _context;
        private readonly IComparer<DependencyNodeCore<DependencyContextType>> _sorter;
        private readonly Worker[] _workers;
        private readonly List<DependencyNodeCore<DependencyContextType>> _interesting = new();
        private readonly List<Dynamic> _dynamic = new();
        private readonly Dictionary<DependencyNodeCore<DependencyContextType>, List<DependencyNodeCore<DependencyContextType>>> _waitingForComputation = new();
        private ImmutableArray<DependencyNodeCore<DependencyContextType>> _final;
        private bool _reported;

        // Общая работа: порции узлов, которые отдал занятый поток.
        private readonly object _lock = new();
        private readonly Stack<DependencyNodeCore<DependencyContextType>[]> _shared = new();
        private int _sharedCount, _idle, _nextDynamic;
        private bool _drained;
        private ExceptionDispatchInfo _failure;

        private sealed class Dynamic(DependencyNodeCore<DependencyContextType> node)
        {
            public readonly DependencyNodeCore<DependencyContextType> Node = node;
            public int Next;
        }

        public ParallelDependencyAnalyzer(DependencyContextType context, IComparer<DependencyNodeCore<DependencyContextType>> sorter)
        {
            _context = context;
            _sorter = sorter;
            _workers = new Worker[ParallelGraph.Threads];
            for (int i = 0; i < _workers.Length; i++)
                _workers[i] = new Worker(this);
        }

        public override void AddRoot(DependencyNodeCore<DependencyContextType> rootNode, string reason)
        {
            if (Resident.Enabled)
                _roots.Add(_workers[0].Number(rootNode));
            _workers[0].Mark(rootNode);
        }

        public override ImmutableArray<DependencyNodeCore<DependencyContextType>> MarkedNodeList => !_final.IsDefault ? _final : throw new InvalidOperationException();

        public override event Action<DependencyNodeCore<DependencyContextType>> NewMarkedNode;

        // Списками зависимости здесь не вычисляются, фаз нет: они нужны только ReadyToRun.
        public override event Action<List<DependencyNodeCore<DependencyContextType>>> ComputeDependencyRoutine { add { } remove { } }
        public override event Action<int> ComputingDependencyPhaseChange { add { } remove { } }

        public override bool MarkedNodesReported => _reported;

        public override void VisitLogNodes(IDependencyAnalyzerLogNodeVisitor<DependencyContextType> logNodeVisitor) => throw new NotSupportedException();
        public override void VisitLogEdges(IDependencyAnalyzerLogEdgeVisitor<DependencyContextType> logEdgeVisitor) => throw new NotSupportedException();

        public override void ComputeMarkedNodes()
        {
            if (!_final.IsDefault)
                return;

            bool compiling = PhaseTimes.Stage == "compile";
            if (compiling)
                PhaseTimes.Phase("prepare");
            long start = PhaseTimes.Start();
            TimeSpan cpu = PhaseTimes.Cpu();
            long contentions = Monitor.LockContentionCount;
            ParallelGraph.BeginMarking();
            using (var barrier = new Barrier(_workers.Length))
            {
                bool more = true;
                var threads = new Thread[_workers.Length - 1];
                for (int i = 0; i < threads.Length; i++)
                {
                    Worker worker = _workers[i + 1];
                    threads[i] = new Thread(() =>
                    {
                        while (true)
                        {
                            barrier.SignalAndWait();
                            if (!more)
                                return;
                            worker.Run();
                            barrier.SignalAndWait();
                        }
                    }, 16 << 20) { IsBackground = true, Name = "graph" };
                    threads[i].Start();
                }
                do
                {
                    _idle = 0;
                    _drained = false;
                    _nextDynamic = -1;
                    barrier.SignalAndWait();
                    _workers[0].Run();
                    barrier.SignalAndWait();
                    PhaseTimes.Count(PhaseTimes.Stage + ".rounds");

                    // Все потоки стоят. Новые узлы, которые могут породить динамические зависимости, показываются следующему кругу.
                    int interesting = _interesting.Count;
                    int dynamic = _dynamic.Count;
                    foreach (Worker worker in _workers)
                    {
                        _interesting.AddRange(worker.Interesting);
                        worker.Interesting.Clear();
                        _dynamic.AddRange(worker.Dynamic);
                        worker.Dynamic.Clear();
                    }
                    more = _failure == null && (_dynamic.Count > dynamic || (_dynamic.Count > 0 && _interesting.Count > interesting));
                } while (more);
                barrier.SignalAndWait();
                foreach (Thread thread in threads)
                    thread.Join();
            }
            ParallelGraph.EndMarking();
            _failure?.Throw();
            if (compiling)
                PhaseTimes.Phase("compile");
            PhaseTimes.Stop(PhaseTimes.Stage + ".mark", start);
            PhaseTimes.StopCpu(PhaseTimes.Stage + ".mark.cpu", cpu);
            PhaseTimes.Count(PhaseTimes.Stage + ".contentions", Monitor.LockContentionCount - contentions);

            // Постоянный компилятор запоминает порядок узлов и показывает их по нему; иначе порядок никому из подписчиков не нужен.
            if (Resident.Enabled || _workers.Length == 1)
            {
                Sort();
                if (NewMarkedNode != null)
                {
                    foreach (DependencyNodeCore<DependencyContextType> node in _final)
                        NewMarkedNode(node);
                }
                _reported = true;
                MarkedNodesKnown?.Invoke();
                return;
            }

            Task sorting = Task.Run(Sort);
            start = PhaseTimes.Start();
            Action<DependencyNodeCore<DependencyContextType>> report = NewMarkedNode;
            if (report != null)
            {
                Parallel.For(0, _workers.Length, new ParallelOptions { MaxDegreeOfParallelism = _workers.Length }, i =>
                {
                    ParallelGraph.Reporter = i;
                    foreach (DependencyNodeCore<DependencyContextType> node in _workers[i].Marked)
                        report(node);
                    ParallelGraph.Reporter = 0;
                });
            }
            _reported = true;
            PhaseTimes.Stop(PhaseTimes.Stage + ".report", start);
            MarkedNodesKnown?.Invoke();
            sorting.GetAwaiter().GetResult();
        }

        private void Sort()
        {
            long start = PhaseTimes.Start();
            var nodes = Order(out _ordered);
            _final = nodes;
            if (Resident.Enabled)
                FinishRecording();
            PhaseTimes.Stop(PhaseTimes.Stage + ".sort", start);
            PhaseTimes.Count(PhaseTimes.Stage + ".nodes", _final.Length);
        }

        private ImmutableArray<DependencyNodeCore<DependencyContextType>> Order(out int ordered)
        {
            int count = 0;
            foreach (Worker worker in _workers)
                count += worker.Marked.Count;
            var nodes = new DependencyNodeCore<DependencyContextType>[count];
            if (_sorter is not IGroupingComparer<DependencyNodeCore<DependencyContextType>> sorter)
            {
                int start = 0;
                foreach (Worker worker in _workers)
                {
                    worker.Marked.CopyTo(nodes, start);
                    start += worker.Marked.Count;
                }
                if (_sorter != null)
                    nodes.MergeSortAllowDuplicates(_sorter);
                ordered = _sorter != null ? count : 0;
                return ImmutableCollectionsMarshal.AsImmutableArray(nodes);
            }

            // Больше половины узлов в файл не пишется, и порядок им не нужен. Остальные почти полностью упорядочивает вид узла,
            // поэтому дорогое сравнение имён нужно только внутри вида.
            var found = new (Dictionary<(int, int, int), List<DependencyNodeCore<DependencyContextType>>> Groups, List<DependencyNodeCore<DependencyContextType>> Others)[_workers.Length];
            Parallel.For(0, _workers.Length, new ParallelOptions { MaxDegreeOfParallelism = _workers.Length }, i =>
            {
                var own = new Dictionary<(int, int, int), List<DependencyNodeCore<DependencyContextType>>>();
                var rest = new List<DependencyNodeCore<DependencyContextType>>();
                foreach (DependencyNodeCore<DependencyContextType> node in _workers[i].Marked)
                {
                    if (!sorter.TryGetGroup(node, out var key))
                    {
                        rest.Add(node);
                        continue;
                    }
                    ref var group = ref CollectionsMarshal.GetValueRefOrAddDefault(own, key, out _);
                    (group ??= new()).Add(node);
                }
                found[i] = (own, rest);
            });
            var groups = new SortedDictionary<(int, int, int), List<DependencyNodeCore<DependencyContextType>>>();
            int last = count;
            foreach (var (own, rest) in found)
            {
                last -= rest.Count;
                rest.CopyTo(nodes, last);
                foreach (var (key, part) in own)
                {
                    if (groups.TryGetValue(key, out var group))
                        group.AddRange(part);
                    else
                        groups.Add(key, part);
                }
            }

            ordered = last;
            var parts = new List<(int Start, int Count)>();
            int position = 0;
            foreach (var group in groups.Values)
            {
                group.CopyTo(nodes, position);
                parts.Add((position, group.Count));
                position += group.Count;
            }
            parts.Sort((x, y) => y.Count - x.Count);
            var comparer = Comparer<DependencyNodeCore<DependencyContextType>>.Create(sorter.CompareInGroup);
            Parallel.ForEach(Partitioner.Create(parts, EnumerablePartitionerOptions.NoBuffering), new ParallelOptions { MaxDegreeOfParallelism = _workers.Length }, part =>
            {
                // Крупную группу делят между потоками, остальные сортируются по одной на поток.
                if (part.Count > nodes.Length / 16)
                {
                    var large = new ArraySegment<DependencyNodeCore<DependencyContextType>>(nodes, part.Start, part.Count).ToArray();
                    large.MergeSortAllowDuplicates(comparer);
                    large.CopyTo(nodes, part.Start);
                }
                else if (part.Count > 1)
                {
                    Array.Sort(nodes, part.Start, part.Count, comparer);
                }
            });
            return ImmutableCollectionsMarshal.AsImmutableArray(nodes);
        }

        private sealed partial class Worker(ParallelDependencyAnalyzer<DependencyContextType> graph)
        {
            public readonly List<DependencyNodeCore<DependencyContextType>> Marked = new();
            public readonly List<DependencyNodeCore<DependencyContextType>> Interesting = new();
            public readonly List<Dynamic> Dynamic = new();
            private DependencyNodeCore<DependencyContextType>[] _stack = new DependencyNodeCore<DependencyContextType>[1024];
            private int _count;
            private readonly List<DependencyNodeCore<DependencyContextType>> _direct = new();

            public void Mark(DependencyNodeCore<DependencyContextType> node)
            {
                if (!node.TryMark())
                    return;
                Marked.Add(node);
                object reader = Resident.Enabled ? Resident.Enter(null) : null;
                node.CallOnMarked(graph._context);
                if (Resident.Enabled)
                    Resident.Leave(reader);
                if (_count == _stack.Length)
                    Array.Resize(ref _stack, _count * 2);
                _stack[_count++] = node;
            }

            public void Run()
            {
                try
                {
                    for (int i; (i = Interlocked.Increment(ref graph._nextDynamic)) < graph._dynamic.Count && graph._failure == null;)
                        SearchDynamic(graph._dynamic[i]);
                    do
                    {
                        while (_count > 0 && Volatile.Read(ref graph._failure) == null)
                        {
                            DependencyNodeCore<DependencyContextType> node = _stack[--_count];
                            _stack[_count] = null;
                            if (_count > 0 && Volatile.Read(ref graph._idle) > Volatile.Read(ref graph._sharedCount))
                                Share();
                            Process(node);
                        }
                    } while (Take());
                }
                catch (Exception e)
                {
                    lock (graph._lock)
                    {
                        graph._failure ??= ExceptionDispatchInfo.Capture(e);
                        graph._drained = true;
                        Monitor.PulseAll(graph._lock);
                    }
                }
            }

            // Отдаёт простаивающим нижнюю половину стека: там самые старые узлы, за ними больше всего работы.
            private void Share()
            {
                int given = (_count + 1) / 2;
                var part = _stack.AsSpan(0, given).ToArray();
                Array.Copy(_stack, given, _stack, 0, _count - given);
                Array.Clear(_stack, _count - given, given);
                _count -= given;
                lock (graph._lock)
                {
                    graph._shared.Push(part);
                    graph._sharedCount++;
                    Monitor.Pulse(graph._lock);
                }
            }

            private bool Take()
            {
                long start = PhaseTimes.Start();
                bool taken = TakeCore();
                PhaseTimes.Stop(PhaseTimes.Stage + ".idle.threads", start);
                return taken;
            }

            private bool TakeCore()
            {
                Interlocked.Increment(ref graph._idle);
                // Работа появляется через микросекунды: сначала недолгое ожидание без засыпания.
                var spin = new SpinWait();
                while (spin.Count < 20 && Volatile.Read(ref graph._sharedCount) == 0 && !Volatile.Read(ref graph._drained))
                    spin.SpinOnce(sleep1Threshold: -1);
                lock (graph._lock)
                {
                    while (true)
                    {
                        if (graph._drained)
                            return false;
                        if (graph._shared.TryPop(out var part))
                        {
                            graph._sharedCount--;
                            Interlocked.Decrement(ref graph._idle);
                            if (part.Length > _stack.Length)
                                _stack = new DependencyNodeCore<DependencyContextType>[part.Length * 2];
                            part.CopyTo(_stack, 0);
                            _count = part.Length;
                            return true;
                        }
                        // Отдавать работу может только занятый поток, поэтому без занятых её больше не будет.
                        if (graph._sleeping == graph._workers.Length - 1)
                        {
                            graph._drained = true;
                            graph._sleeping = 0;
                            Monitor.PulseAll(graph._lock);
                            return false;
                        }
                        graph._sleeping++;
                        Monitor.Wait(graph._lock);
                        if (!graph._drained)
                            graph._sleeping--;
                    }
                }
            }

            private void Process(DependencyNodeCore<DependencyContextType> node)
            {
                if (node.InterestingForDynamicDependencyAnalysis)
                    Interesting.Add(node);

                // С этого места условные рёбра на узел срабатывают сразу, а накопленные срабатывают здесь.
                for (var waiting = Interlocked.Exchange(ref node._waiting, DependencyNodeCore<DependencyContextType>.Waiting.Closed); waiting != null; waiting = waiting.Next)
                    Mark(waiting.Node);

                DependencyNodeCore<DependencyContextType> source = node.DeferredComputation;
                if (source == null)
                {
                    Debug.Assert(node.StaticDependenciesAreComputed);
                    AddDependencies(node);
                }
                else if (Volatile.Read(ref source._computation) == DependencyNodeCore<DependencyContextType>.Computed)
                {
                    AddDependencies(node);
                }
                else if (Interlocked.CompareExchange(ref source._computation, DependencyNodeCore<DependencyContextType>.Computing, 0) == 0)
                {
                    graph.Compute(source);
                    List<DependencyNodeCore<DependencyContextType>> waiters;
                    lock (graph._waitingForComputation)
                    {
                        source._computation = DependencyNodeCore<DependencyContextType>.Computed;
                        graph._waitingForComputation.Remove(source, out waiters);
                    }
                    AddDependencies(node);
                    if (waiters != null)
                    {
                        foreach (DependencyNodeCore<DependencyContextType> waiter in waiters)
                            AddDependencies(waiter);
                    }
                }
                else
                {
                    // Этот метод уже вычисляет другой поток; он и продолжит.
                    lock (graph._waitingForComputation)
                    {
                        if (source._computation != DependencyNodeCore<DependencyContextType>.Computed)
                        {
                            ref var waiters = ref CollectionsMarshal.GetValueRefOrAddDefault(graph._waitingForComputation, source, out _);
                            (waiters ??= new()).Add(node);
                            return;
                        }
                    }
                    AddDependencies(node);
                }
            }

            private void AddDependencies(DependencyNodeCore<DependencyContextType> node)
            {
                if (Resident.Enabled)
                {
                    Record(node);
                    return;
                }

                IEnumerable<DependencyNodeCore<DependencyContextType>.DependencyListEntry> dependencies = node.GetStaticDependencies(graph._context, _direct);
                foreach (DependencyNodeCore<DependencyContextType> dependency in _direct)
                    Mark(dependency);
                _direct.Clear();
                if (dependencies is List<DependencyNodeCore<DependencyContextType>.DependencyListEntry> list)
                {
                    foreach (ref readonly var dependency in CollectionsMarshal.AsSpan(list))
                        Mark(dependency.Node);
                }
                else if (dependencies != null)
                {
                    foreach (var dependency in dependencies)
                        Mark(dependency.Node);
                }

                if (node.HasConditionalStaticDependencies)
                {
                    IEnumerable<DependencyNodeCore<DependencyContextType>.CombinedDependencyListEntry> conditional = node.GetConditionalStaticDependencies(graph._context);
                    if (conditional is List<DependencyNodeCore<DependencyContextType>.CombinedDependencyListEntry> conditionalList)
                    {
                        foreach (ref readonly var dependency in CollectionsMarshal.AsSpan(conditionalList))
                            AddConditional(dependency.Node, dependency.OtherReasonNode);
                    }
                    else
                    {
                        foreach (var dependency in conditional)
                            AddConditional(dependency.Node, dependency.OtherReasonNode);
                    }
                }

                if (node.HasDynamicDependencies)
                    Dynamic.Add(new Dynamic(node));
            }

            private void AddConditional(DependencyNodeCore<DependencyContextType> node, DependencyNodeCore<DependencyContextType> condition)
            {
                if (node.Marked)
                    return;
                if (condition is null || condition.Marked)
                {
                    Mark(node);
                    return;
                }

                var waiting = new DependencyNodeCore<DependencyContextType>.Waiting { Node = node };
                while (true)
                {
                    var head = Volatile.Read(ref condition._waiting);
                    if (head == DependencyNodeCore<DependencyContextType>.Waiting.Closed)
                    {
                        Mark(node);
                        return;
                    }
                    waiting.Next = head;
                    if (Interlocked.CompareExchange(ref condition._waiting, waiting, head) == head)
                        return;
                }
            }

            private void SearchDynamic(Dynamic dynamic)
            {
                object reader = Resident.Enabled ? Resident.Enter(dynamic.Node) : null;
                foreach (var dependency in dynamic.Node.SearchDynamicDependencies(graph._interesting, dynamic.Next, graph._context))
                {
                    if (Resident.Enabled)
                        RecordDynamic(dynamic.Node, dependency);
                    Mark(dependency.Node);
                }
                if (Resident.Enabled)
                    Resident.Leave(reader);
                dynamic.Next = graph._interesting.Count;
            }
        }

        private int _sleeping;
    }
}
