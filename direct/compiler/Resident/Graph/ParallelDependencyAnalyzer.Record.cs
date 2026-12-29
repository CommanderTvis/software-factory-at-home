// Запись рёбер графа при первой сборке и обход по записанному после правки. Множество размеченных узлов определяется рёбрами,
// а не порядком, поэтому повторный обход по номерам узлов даёт то же множество, что чистая сборка. Настоящий код вызывается
// только для узлов, которые изменились или появились.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Threading;

namespace ILCompiler.DependencyAnalysisFramework
{
    /// <summary>Чем граф после правки отличается от прежнего.</summary>
    public sealed class GraphChange<DependencyContextType>
    {
        public List<DependencyNodeCore<DependencyContextType>> Added { get; } = new();
        public List<DependencyNodeCore<DependencyContextType>> Removed { get; } = new();
    }

    /// <summary>Номера узлов едины для всех графов процесса: один узел бывает сразу в двух. Ноль значит «номера нет».</summary>
    public static class NodeNumbers
    {
        internal const int ChunkBits = 12, ChunkSize = 1 << ChunkBits;
        private static int s_next = ChunkSize;

        /// <summary>Все выданные номера меньше этого.</summary>
        public static int Limit => Volatile.Read(ref s_next);

        internal static int TakeChunk() => Interlocked.Add(ref s_next, ChunkSize) - ChunkSize;
    }

    public abstract partial class DependencyNode
    {
        internal void ClearMark() => _mark = null;
    }

    public abstract partial class DependencyNodeCore<DependencyContextType>
    {
        internal int _number;

        internal static readonly DependencyNodeCore<DependencyContextType>[][] s_byNumber = new DependencyNodeCore<DependencyContextType>[1 << 16][];

        /// <summary>Номер в журнале постоянного компилятора, 0 если узел ни разу не встретился.</summary>
        public int ResidentNumber => _number;

        internal static DependencyNodeCore<DependencyContextType> ByNumber(int number) => s_byNumber[number >> NodeNumbers.ChunkBits]?[number & NodeNumbers.ChunkSize - 1];
    }

    public abstract partial class DependencyAnalyzerBase<DependencyContextType>
    {
        /// <summary>Постоянный компилятор: есть ли узел среди размеченных этим графом.</summary>
        public virtual bool IsMarkedHere(DependencyNodeCore<DependencyContextType> node) => throw new NotSupportedException();

        /// <summary>Постоянный компилятор: вычисляет зависимости одного узла заново; вызывается из любого потока.</summary>
        public virtual void Recompute(DependencyNodeCore<DependencyContextType> node) => throw new NotSupportedException();

        /// <summary>Постоянный компилятор: обходит граф снова, когда зависимости <paramref name="changed"/> уже вычислены.</summary>
        /// <param name="check">Бросает исключение, если узлу нельзя появляться без полной сборки.</param>
        public virtual GraphChange<DependencyContextType> Update(IReadOnlyCollection<DependencyNodeCore<DependencyContextType>> changed, Action<DependencyNodeCore<DependencyContextType>> check) => throw new NotSupportedException();
    }

    public sealed partial class ParallelDependencyAnalyzer<DependencyContextType>
    {
        // Записи лежат подряд в больших блоках: номер узла, число безусловных зависимостей, число пар, сами зависимости,
        // затем пары «узел, при каком узле». Ссылка на запись это номер блока и место в нём.
        private const int BlockBits = 18;
        private readonly int[][] _blocks = new int[1 << 31 - BlockBits][];
        private int _blockCount;
        private readonly List<int> _roots = new();
        /// <summary>Записи узлов по номеру узла; 0 если записи нет.</summary>
        private int[] _records;
        /// <summary>Динамические зависимости узла: пары «узел, из-за какого узла».</summary>
        private readonly Dictionary<int, List<int>> _dynamicRecords = new();
        /// <summary>Узлы, чьи зависимости выводятся из зависимостей другого узла.</summary>
        private readonly Dictionary<DependencyNodeCore<DependencyContextType>, List<DependencyNodeCore<DependencyContextType>>> _derived = new();
        private bool[] _isMarked;
        /// <summary>Сколько узлов в начале списка упорядочено; остальным порядок не нужен.</summary>
        private int _ordered;

        private void Compute(DependencyNodeCore<DependencyContextType> node)
        {
            object reader = Resident.Enabled ? Resident.Enter(node) : null;
            ComputeNode(node);
            if (Resident.Enabled)
                Resident.Leave(reader);
        }

        private sealed partial class Worker
        {
            private int _nextNumber, _numbersEnd;
            private int[] _block;
            private int _blockNumber, _blockUsed;
            private readonly List<int> _statics = new(), _pairs = new();
            public readonly List<(int Node, int Target, int Cause)> DynamicRecords = new();
            public readonly List<DependencyNodeCore<DependencyContextType>> Derived = new();

            public int Number(DependencyNodeCore<DependencyContextType> node)
            {
                int number = Volatile.Read(ref node._number);
                if (number != 0)
                    return number;
                if (_nextNumber == _numbersEnd)
                {
                    _nextNumber = NodeNumbers.TakeChunk();
                    _numbersEnd = _nextNumber + NodeNumbers.ChunkSize;
                    DependencyNodeCore<DependencyContextType>.s_byNumber[_nextNumber >> NodeNumbers.ChunkBits] = new DependencyNodeCore<DependencyContextType>[NodeNumbers.ChunkSize];
                }
                number = Interlocked.CompareExchange(ref node._number, _nextNumber, 0);
                if (number != 0)
                    return number;
                DependencyNodeCore<DependencyContextType>.s_byNumber[_nextNumber >> NodeNumbers.ChunkBits][_nextNumber & NodeNumbers.ChunkSize - 1] = node;
                return _nextNumber++;
            }

            /// <summary>Спрашивает зависимости узла, записывает и размечает их.</summary>
            private void Record(DependencyNodeCore<DependencyContextType> node)
            {
                Ask(node, mark: true);
                if (node.DeferredComputation is { } source && source != node)
                    Derived.Add(node);
                if (node.HasDynamicDependencies)
                    Dynamic.Add(new Dynamic(node));
            }

            /// <summary>Возвращает ссылку на новую запись.</summary>
            public int Ask(DependencyNodeCore<DependencyContextType> node, bool mark)
            {
                object reader = Resident.Enter(node);
                _statics.Clear();
                _pairs.Clear();
                IEnumerable<DependencyNodeCore<DependencyContextType>.DependencyListEntry> dependencies = node.GetStaticDependencies(graph._context, _direct);
                foreach (DependencyNodeCore<DependencyContextType> dependency in _direct)
                    Static(dependency);
                _direct.Clear();
                if (dependencies != null)
                {
                    foreach (var dependency in dependencies)
                        Static(dependency.Node);
                }
                if (node.HasConditionalStaticDependencies)
                {
                    foreach (var dependency in node.GetConditionalStaticDependencies(graph._context))
                    {
                        if (dependency.OtherReasonNode is null)
                        {
                            Static(dependency.Node);
                            continue;
                        }
                        _pairs.Add(Number(dependency.Node));
                        _pairs.Add(Number(dependency.OtherReasonNode));
                        if (mark)
                            AddConditional(dependency.Node, dependency.OtherReasonNode);
                    }
                }
                Resident.Leave(reader);
                return Save(Number(node));

                void Static(DependencyNodeCore<DependencyContextType> dependency)
                {
                    _statics.Add(Number(dependency));
                    if (mark)
                        Mark(dependency);
                }
            }

            private int Save(int number)
            {
                int size = 3 + _statics.Count + _pairs.Count;
                if (_block == null || _blockUsed + size > _block.Length)
                {
                    // Ноль отмечает конец блока, поэтому одно место в нём лишнее. Место 0 первого блока не занято: ссылка 0 значит «нет».
                    _block = new int[Math.Max(1 << BlockBits, size + 2)];
                    _blockNumber = Interlocked.Increment(ref graph._blockCount) - 1;
                    graph._blocks[_blockNumber] = _block;
                    _blockUsed = 1;
                }
                int place = _blockUsed;
                Span<int> record = _block.AsSpan(place, size);
                record[0] = number;
                record[1] = _statics.Count;
                record[2] = _pairs.Count;
                CollectionsMarshal.AsSpan(_statics).CopyTo(record.Slice(3));
                CollectionsMarshal.AsSpan(_pairs).CopyTo(record.Slice(3 + _statics.Count));
                _blockUsed += size;
                return _blockNumber << BlockBits | place;
            }

            private void RecordDynamic(DependencyNodeCore<DependencyContextType> node, DependencyNodeCore<DependencyContextType>.CombinedDependencyListEntry dependency)
            {
                if (dependency.OtherReasonNode is null)
                    Resident.Unsupported = $"динамическая зависимость без причины у {node.GetType().Name}";
                else
                    DynamicRecords.Add((Number(node), Number(dependency.Node), Number(dependency.OtherReasonNode)));
            }
        }

        private void FinishRecording()
        {
            _records = new int[NodeNumbers.Limit];
            for (int b = 0; b < _blockCount; b++)
            {
                int[] block = _blocks[b];
                for (int place = 1; place < block.Length && block[place] != 0; place += 3 + block[place + 1] + block[place + 2])
                    _records[block[place]] = b << BlockBits | place;
            }
            _isMarked = new bool[_records.Length];
            _interesting.Clear();
            _interesting.Capacity = 0;
            _dynamic.Clear();
            _dynamic.Capacity = 0;
            foreach (Worker worker in _workers)
            {
                foreach (DependencyNodeCore<DependencyContextType> node in worker.Marked)
                    _isMarked[worker.Number(node)] = true;
                worker.Marked.Clear();
                worker.Marked.Capacity = 0;
                foreach ((int node, int target, int cause) in worker.DynamicRecords)
                {
                    ref List<int> pairs = ref CollectionsMarshal.GetValueRefOrAddDefault(_dynamicRecords, node, out _);
                    (pairs ??= new()).AddRange([target, cause]);
                }
                worker.DynamicRecords.Clear();
                worker.DynamicRecords.Capacity = 0;
                foreach (DependencyNodeCore<DependencyContextType> node in worker.Derived)
                    AddDerived(node);
                worker.Derived.Clear();
            }
        }

        private void AddDerived(DependencyNodeCore<DependencyContextType> node)
        {
            ref List<DependencyNodeCore<DependencyContextType>> derived = ref CollectionsMarshal.GetValueRefOrAddDefault(_derived, node.DeferredComputation, out _);
            (derived ??= new()).Add(node);
        }

        public override bool IsMarkedHere(DependencyNodeCore<DependencyContextType> node) => (uint)node._number < (uint)_isMarked.Length && _isMarked[node._number];

        public override void Recompute(DependencyNodeCore<DependencyContextType> node) => Compute(node);

        public override GraphChange<DependencyContextType> Update(IReadOnlyCollection<DependencyNodeCore<DependencyContextType>> changed, Action<DependencyNodeCore<DependencyContextType>> check)
        {
            Worker worker = _workers[0];
            var change = new GraphChange<DependencyContextType>();
            bool same = true;
            foreach (DependencyNodeCore<DependencyContextType> node in changed)
            {
                Ask(node);
                if (_derived.TryGetValue(node, out var derived))
                {
                    foreach (DependencyNodeCore<DependencyContextType> other in derived)
                        Ask(other);
                }
            }
            if (same)
                return change;

            bool[] marked = Walk(check, change);
            Array.Resize(ref _isMarked, marked.Length);
            for (int number = 0; number < marked.Length; number++)
            {
                if (!_isMarked[number] || marked[number])
                    continue;
                DependencyNodeCore<DependencyContextType> node = DependencyNodeCore<DependencyContextType>.ByNumber(number);
                node.ClearMark();
                change.Removed.Add(node);
            }
            _isMarked = marked;
            if (change.Added.Count + change.Removed.Count > 0)
                _final = Merge(change);
            foreach (DependencyNodeCore<DependencyContextType> node in change.Added)
                NewMarkedNode?.Invoke(node);
            return change;

            void Ask(DependencyNodeCore<DependencyContextType> node)
            {
                if (node.HasDynamicDependencies && !_dynamicRecords.ContainsKey(node._number))
                    throw new FullBuildRequiredException($"у {node.GetType().Name} появились динамические зависимости");
                int before = Record(node._number), after = worker.Ask(node, mark: false);
                same &= before != 0 && RecordAt(before).SequenceEqual(RecordAt(after));
                SetRecord(node._number, after);
            }
        }

        private int Record(int number) => number < _records.Length ? _records[number] : 0;

        private void SetRecord(int number, int record)
        {
            if (number >= _records.Length)
                Array.Resize(ref _records, NodeNumbers.Limit);
            _records[number] = record;
        }

        private ReadOnlySpan<int> RecordAt(int record)
        {
            ReadOnlySpan<int> block = _blocks[record >>> BlockBits].AsSpan(record & (1 << BlockBits) - 1);
            return block.Slice(0, 3 + block[1] + block[2]);
        }

        /// <summary>Разметка по записанным рёбрам. Узлы, которых раньше не было, спрашиваются по-настоящему.</summary>
        private bool[] Walk(Action<DependencyNodeCore<DependencyContextType>> check, GraphChange<DependencyContextType> change)
        {
            var marked = new bool[Math.Max(NodeNumbers.Limit, _isMarked.Length)];
            // Условные рёбра, чьё условие ещё не размечено: односвязный список у каждого условия.
            var waiting = new int[marked.Length];
            var waiters = new (int Target, int Next)[1 << 16];
            int waiterCount = 1, count = 0;
            var stack = new int[1 << 16];

            foreach (int root in _roots)
                Mark(root);
            while (count > 0)
            {
                int number = stack[--count];
                for (int waiter = waiting[number]; waiter != 0; waiter = waiters[waiter].Next)
                    Mark(waiters[waiter].Target);

                int record = Record(number);
                if (record == 0)
                {
                    DependencyNodeCore<DependencyContextType> node = DependencyNodeCore<DependencyContextType>.ByNumber(number);
                    SetRecord(number, record = _workers[0].Ask(node, mark: false));
                    if (NodeNumbers.Limit > marked.Length)
                    {
                        Array.Resize(ref marked, NodeNumbers.Limit);
                        Array.Resize(ref waiting, NodeNumbers.Limit);
                    }
                }
                ReadOnlySpan<int> edges = RecordAt(record);
                int statics = edges[1];
                foreach (int target in edges.Slice(3, statics))
                    Mark(target);
                Conditional(edges.Slice(3 + statics));
                if (_dynamicRecords.TryGetValue(number, out List<int> pairs))
                    Conditional(CollectionsMarshal.AsSpan(pairs));
            }
            return marked;

            void Conditional(ReadOnlySpan<int> pairs)
            {
                for (int i = 0; i < pairs.Length; i += 2)
                {
                    int target = pairs[i], cause = pairs[i + 1];
                    if (marked[target])
                        continue;
                    if (marked[cause])
                    {
                        Mark(target);
                        continue;
                    }
                    if (waiterCount == waiters.Length)
                        Array.Resize(ref waiters, waiterCount * 2);
                    waiters[waiterCount] = (target, waiting[cause]);
                    waiting[cause] = waiterCount++;
                }
            }

            void Mark(int number)
            {
                if (marked[number])
                    return;
                marked[number] = true;
                if (count == stack.Length)
                    Array.Resize(ref stack, count * 2);
                stack[count++] = number;
                if (number < _isMarked.Length && _isMarked[number])
                    return;

                DependencyNodeCore<DependencyContextType> node = DependencyNodeCore<DependencyContextType>.ByNumber(number);
                check(node);
                if (node.InterestingForDynamicDependencyAnalysis || node.HasDynamicDependencies || node.DeferredComputation != null)
                    throw new FullBuildRequiredException($"появился узел {node.GetType().Name}, а с ним и динамические зависимости");
                node.TryMark();
                object reader = Resident.Enter(null);
                node.CallOnMarked(_context);
                Resident.Leave(reader);
                change.Added.Add(node);
            }
        }

        /// <summary>Прежний список без ушедших узлов и с новыми на их местах.</summary>
        private ImmutableArray<DependencyNodeCore<DependencyContextType>> Merge(GraphChange<DependencyContextType> change)
        {
            var before = _final.AsSpan();
            var grouping = _sorter as IGroupingComparer<DependencyNodeCore<DependencyContextType>>;
            var places = new List<(int Place, DependencyNodeCore<DependencyContextType> Node)>();
            var rest = new List<DependencyNodeCore<DependencyContextType>>();
            foreach (DependencyNodeCore<DependencyContextType> node in change.Added)
            {
                if (_sorter == null || grouping != null && !grouping.TryGetGroup(node, out _))
                {
                    rest.Add(node);
                    continue;
                }
                int low = 0, high = _ordered;
                while (low < high)
                {
                    int middle = (low + high) / 2;
                    if (Compare(before[middle], node) <= 0)
                        low = middle + 1;
                    else
                        high = middle;
                }
                places.Add((low, node));
            }
            places.Sort((x, y) => x.Place != y.Place ? x.Place.CompareTo(y.Place) : Compare(x.Node, y.Node));

            var result = new DependencyNodeCore<DependencyContextType>[before.Length + change.Added.Count - change.Removed.Count];
            int position = 0, next = 0, ordered = 0;
            for (int i = 0; i < before.Length; i++)
            {
                for (; next < places.Count && places[next].Place == i; next++)
                    result[position++] = places[next].Node;
                if (i == _ordered)
                    ordered = position;
                if (before[i].Marked)
                    result[position++] = before[i];
            }
            for (; next < places.Count; next++)
                result[position++] = places[next].Node;
            if (_ordered == before.Length)
                ordered = position;
            rest.CopyTo(result, position);
            if (position + rest.Count != result.Length)
                throw new InvalidOperationException("список узлов не сошёлся с обходом");
            _ordered = ordered;
            return ImmutableCollectionsMarshal.AsImmutableArray(result);

            int Compare(DependencyNodeCore<DependencyContextType> x, DependencyNodeCore<DependencyContextType> y)
            {
                if (grouping == null)
                    return _sorter.Compare(x, y);
                grouping.TryGetGroup(x, out var first);
                grouping.TryGetGroup(y, out var second);
                int order = first.CompareTo(second);
                return order != 0 ? order : grouping.CompareInGroup(x, y);
            }
        }
    }
}
