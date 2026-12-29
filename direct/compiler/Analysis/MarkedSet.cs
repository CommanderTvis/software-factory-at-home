// Сведения, которые MetadataManager собирает о размеченных узлах. Было SortedSet со вставкой по одному:
// дерево и сравнение типов на каждую вставку. Нужны эти множества только после разметки, поэтому здесь список,
// а порядок и поиск строятся при первом обращении.
using System;
using System.Collections;
using System.Collections.Generic;

using ILCompiler.DependencyAnalysis;
using ILCompiler.DependencyAnalysisFramework;

namespace ILCompiler
{
    /// <summary>Список, который заполняют все потоки разметки сразу, каждый в свою часть. Порядок элементов не определён.</summary>
    internal sealed class MarkedList<T> : IEnumerable<T>
    {
        private readonly List<T>[] _parts = new List<T>[ParallelGraph.Threads + 1];

        public void Add(T item) => (_parts[ParallelGraph.Reporter] ??= new()).Add(item);

        public bool Remove(T item)
        {
            foreach (List<T> part in _parts)
            {
                if (part != null && part.Remove(item))
                    return true;
            }
            return false;
        }

        public IEnumerator<T> GetEnumerator()
        {
            foreach (List<T> part in _parts)
            {
                if (part == null)
                    continue;
                foreach (T item in part)
                    yield return item;
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Множество, которое нужно упорядочить до первого чтения.</summary>
    internal interface IMarkedSet
    {
        void Prepare();
    }

    /// <summary>Размеченные сущности в порядке comparer, без повторов. Читать можно из любых потоков.</summary>
    internal sealed class MarkedSet<T> : IReadOnlyCollection<T>, IMarkedSet where T : class
    {
        private readonly IComparer<T> _comparer;
        private readonly MarkedList<T> _added = new();
        private volatile T[] _sorted;
        private volatile HashSet<T> _lookup;

        /// <summary>Чей граф заполняет множество; null, если ещё ничей.</summary>
        public DependencyAnalyzerBase<NodeFactory> Graph;

        public MarkedSet(IComparer<T> comparer) => _comparer = comparer;

        public void Add(T item)
        {
            _added.Add(item);
            // Лишняя запись в общее поле гоняла бы его между ядрами.
            if (_sorted != null)
                _sorted = null;
            if (_lookup != null)
                _lookup = null;
        }

        /// <summary>Узел ушёл из графа: так бывает только в постоянном компиляторе после правки.</summary>
        public bool Remove(T item)
        {
            _sorted = null;
            _lookup = null;
            return _added.Remove(item);
        }

        /// <summary>При параллельной разметке неполное множество прочитать нельзя: это была бы гонка и другой результат.</summary>
        private void Check()
        {
            if (Graph is { MarkedNodesReported: false })
                throw new InvalidOperationException($"MarkedSet<{typeof(T).Name}>");
        }

        /// <summary>Строит порядок заранее, пока другие ядра заняты своим.</summary>
        public void Prepare() => _ = Sorted;

        private T[] Sorted
        {
            get
            {
                if (_sorted is { } ready)
                    return ready;
                Check();
                lock (_added)
                {
                    if (_sorted is { } other)
                        return other;
                    T[] items = [.. new HashSet<T>(_added)];
                    Array.Sort(items, _comparer);
                    // SortedSet считает одинаковыми элементы, которые comparer не различает.
                    int count = 0;
                    for (int i = 0; i < items.Length; i++)
                    {
                        if (count == 0 || _comparer.Compare(items[count - 1], items[i]) != 0)
                            items[count++] = items[i];
                    }
                    Array.Resize(ref items, count);
                    return _sorted = items;
                }
            }
        }

        public bool Contains(T item)
        {
            HashSet<T> lookup = _lookup;
            if (lookup == null)
            {
                Check();
                lock (_added)
                    lookup = _lookup ??= new HashSet<T>(_added);
            }
            return lookup.Contains(item);
        }

        public int Count => Sorted.Length;
        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)Sorted).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => Sorted.GetEnumerator();
    }
}
