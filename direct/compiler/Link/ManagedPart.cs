using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using ILCompiler.DependencyAnalysis;
using ILCompiler.DependencyAnalysisFramework;
using ILCompiler.ObjectWriter;

using Internal.Text;
using Internal.TypeSystem;

using ObjectData = ILCompiler.DependencyAnalysis.ObjectNode.ObjectData;

namespace ILCompiler.DirectLink
{
    /// <summary>
    /// Управляемая часть программы: узлы графа ILC сразу раскладываются по окончательным адресам, без объектного файла.
    /// Ссылка на символ это номер узла и смещение в нём, имена символов не строятся.
    /// </summary>
    internal sealed partial class ManagedPart : IManagedPart
    {
        private const ulong External = 1ul << 63;
        private const int ChunkSize = 256 * 1024;

        private enum Kind : byte { Text, ManagedCode, Unbox, ReadOnly, Data, Modules, Bss, Hydrated, Thread }

        private struct Entry
        {
            public ObjectNode Node;
            public ObjectData Data;
            public Kind Section;
            /// <summary>Место внутри секции.</summary>
            public ulong Offset;
            public int Pointers;
        }

        private readonly NodeFactory _factory;
        private readonly int _parallelism;
        private readonly LinkTimer _timer;
        private readonly bool _interned;
        private readonly Entry[] _entries;
        private readonly int _count, _typeCount;
        private readonly int _firstUnordered, _firstLate;
        private int _dehydrated = -1;
        private readonly Dictionary<string, ISymbolNode> _aliases = new(StringComparer.Ordinal);
        private readonly List<string> _externals = new();
        private readonly List<ExternSymbolNode> _externalNodes = new();
        private readonly Dictionary<string, int> _externalIndex = new(StringComparer.Ordinal);
        private NodeMap _map;
        private ulong[] _addresses, _externalAddresses;
        private NativeSymbolKind[] _externalKinds;
        private readonly ProgramSection[] _bySection = new ProgramSection[9];
        private readonly ProgramSection _ehTable = new() { Name = ".dotnet_eh_table", Alignment = 8 };
        private readonly List<ProgramSection> _sections = new();
        private ElfRela[] _relative;
        private NodeMap _types;
        private readonly Dictionary<Type, Dictionary<string, ulong>> _namesByType = new();
        private Task _metadata = Task.CompletedTask;
        private NativeImage _native;
        private Dictionary<string, ulong> _allNames, _rareNames;

        public int ThreadSize { get; private set; }
        public int ThreadAlignment { get; private set; } = 1;

        private static readonly ConditionalWeakTable<NodeFactory, Task> s_metadata = new();

        /// <summary>Работа, которой не нужен порядок узлов.</summary>
        public static void Begin(NodeFactory factory)
        {
            MetadataManager manager = factory.MetadataManager;
            if (factory.ObjectInterner != ObjectDataInterner.Null)
                _ = Task.Run(() => factory.ObjectInterner.EnsureMap(factory)).ContinueWith(static task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            s_metadata.Add(factory, Task.Run(() => manager.GetMetadataBlob(factory)));
            // Порядок таблиц каждый читатель построит и сам, просто позже: ошибка отсюда повторится у него.
            _ = Task.Run(() => manager.PrepareTables(factory)).ContinueWith(static task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        /// <summary>Отбирает узлы, которые попадут в программу, и имена, которые они ждут от собственной части.</summary>
        public ManagedPart(IReadOnlyCollection<DependencyNode> nodes, NodeFactory factory, int parallelism, IObjectDumper dumper, LinkTimer timer)
        {
            _factory = factory;
            _parallelism = parallelism;
            _timer = timer;
            _interned = factory.ObjectInterner != ObjectDataInterner.Null;
            _entries = new Entry[nodes.Count];
            if (Resident.Enabled)
                KeptContents.Prepare();
            bool dehydrate = factory.MetadataManager.IsDataDehydrated;
            int phase = 0;
            if (_interned)
                factory.ObjectInterner.EnsureMap(factory);
            timer.Mark("одинаковые тела");
            // Метаданные ILC строит при первом обращении и заполняет поля по одному, поэтому до Build к ним никто не обращается.
            if (s_metadata.TryGetValue(factory, out Task begun))
                _metadata = begun;
            else if (parallelism > 1)
                _metadata = Task.Run(() => factory.MetadataManager.GetMetadataBlob(factory));
            // Вопросы к узлам только читают граф, а таблицы ILC рассчитаны на многопоточность: спрашиваем на всех ядрах, собираем по порядку.
            DependencyNode[] all = [.. nodes];
            var kinds = new Kind[all.Length];
            var twins = new ISymbolNode[all.Length];
            var skipped = new bool[all.Length];
            ForAll(0, all.Length, i =>
            {
                if (all[i] is not ObjectNode node || node.ShouldSkipEmittingObjectNode(factory))
                    skipped[i] = true;
                else if (_interned && node is ISymbolNode symbol && factory.ObjectInterner.GetDeduplicatedSymbol(factory, symbol) is { } folded && folded != symbol)
                    twins[i] = folded;
                else
                    kinds[i] = SectionOf(node);
            });
            for (int index = 0; index < all.Length; index++)
            {
                DependencyNode dependency = all[index];
                if (dependency is ExternSymbolNode external)
                {
                    AddExternal(external.ToString());
                    _externalNodes.Add(external);
                    continue;
                }
                if (dependency is ISymbolRangeNode)
                    throw new LinkRefusal($"узел-диапазон {dependency} не поддержан");
                if (skipped[index])
                    continue;
                var node = (ObjectNode)dependency;
                if (twins[index] != null)
                {
                    dumper?.ReportFoldedNode(factory, node, twins[index]);
                    continue;
                }

                int nodePhase = node.Phase;
                if (nodePhase < phase)
                    throw new LinkRefusal("узлы графа пришли не по порядку");
                while (phase < nodePhase)
                {
                    phase++;
                    if (phase == (int)SortableDependencyNode.ObjectNodePhase.Unordered)
                        _firstUnordered = _count;
                    else
                        _firstLate = _count;
                }
                if (dehydrate && node is DehydratedDataNode)
                    _dehydrated = _count;
                ref Entry entry = ref _entries[_count++];
                entry.Node = node;
                if (node is EETypeNode)
                    _typeCount++;
                entry.Section = kinds[index];
                if (entry.Section == Kind.Thread)
                {
                    entry.Data = Contents(node, entry.Section);
                    ThreadAlignment = Math.Max(ThreadAlignment, entry.Data.Alignment);
                    entry.Offset = Elf.Align((ulong)ThreadSize, (ulong)entry.Data.Alignment);
                    ThreadSize = (int)entry.Offset + entry.Data.Data.Length;
                }
            }
            for (; phase < 2; phase++)
            {
                if (phase == 0)
                    _firstUnordered = _count;
                _firstLate = _count;
            }

            foreach ((ISymbolNode node, (Utf8String name, bool _)) in factory.NodeAliases)
            {
                if (node is DependencyNodeCore<NodeFactory> { Marked: true })
                    _aliases[name.ToString()] = node;
            }
            _externals.Sort(StringComparer.Ordinal);
            for (int i = 0; i < _externals.Count; i++)
                _externalIndex[_externals[i]] = i;
        }

        private void AddExternal(string name)
        {
            if (_externalIndex.TryAdd(name, _externals.Count))
                _externals.Add(name);
        }

        /// <summary>Имена, которые управляемая часть даёт собственной.</summary>
        public string[] Defined => [.. _aliases.Keys.Concat(["__start___managedcode", "__stop___managedcode", "__start___unbox", "__stop___unbox", "__start___modules", "__stop___modules"]).Order(StringComparer.Ordinal)];

        /// <summary>Имена, которые управляемая часть ждёт от собственной.</summary>
        public string[] Wanted => [.. _externals.Where(name => !_aliases.ContainsKey(name))];

        private Kind SectionOf(ObjectNode node)
        {
            ObjectNodeSection section = node.GetSection(_factory);
            return section.Name switch
            {
                "text" => Kind.Text,
                "__managedcode" => Kind.ManagedCode,
                "__unbox" => Kind.Unbox,
                "rdata" => Kind.ReadOnly,
                "data" => Kind.Data,
                "__modules" => Kind.Modules,
                "bss" => Kind.Bss,
                "hydrated" => Kind.Hydrated,
                "tdata" => Kind.Thread,
                _ => throw new LinkRefusal($"узел {node} хочет в неизвестную секцию {section.Name}"),
            };
        }

        /// <summary>Содержимое узлов, адреса внутри секций, размеры всех таблиц.</summary>
        public void Build(IObjectDumper dumper)
        {
            // Таблицы типов не читают ничего, что меняют узлы по порядку, поэтому их готовят остальные ядра, пока первое занято метаданными и этими узлами.
            int nextType = _firstUnordered;
            void Types()
            {
                const int Batch = 256;
                int from;
                while ((from = Interlocked.Add(ref nextType, Batch) - Batch) < _firstLate)
                    for (int i = from; i < Math.Min(from + Batch, _firstLate); i++)
                        if (_entries[i].Node is EETypeNode)
                            Fetch(i);
            }
            Task types = _parallelism > 1 ? Task.Run(() => ProgramWriter.RunWorkers(_parallelism - 1, Types)) : Task.CompletedTask;
            try
            {
                _metadata.GetAwaiter().GetResult();
                _timer.Mark("метаданные");
                FetchOrdered();
                Types();
            }
            finally
            {
                types.GetAwaiter().GetResult();
            }
            _timer.Mark("узлы по порядку");
            ForAll(_firstUnordered, _firstLate, Fetch);
            _timer.Mark("узлы параллельно");
            for (int i = _firstLate; i < _count; i++)
                if (i != _dehydrated)
                    Fetch(i);

            int symbols = _externalNodes.Count;
            for (int i = 0; i < _count; i++)
                symbols += i == _dehydrated ? 1 : _entries[i].Data.DefinedSymbols.Length;
            _map = new NodeMap(symbols + 1024);
            _types = new NodeMap(_typeCount);
            foreach (ExternSymbolNode external in _externalNodes)
                _map.Add(external, External | (uint)_externalIndex[external.ToString()]);
            if (_dehydrated >= 0)
                _map.Add(_entries[_dehydrated].Node, Key(_dehydrated, 0));
            ForAll(0, _count, Define);
            _timer.Mark("символы");
            ResolveAll();
            _timer.Mark("ссылки");
            BuildUnwind();
            _timer.Mark("размотка");
            if (_dehydrated >= 0)
                Dehydrate();
            _timer.Mark("сжатие данных");
            LayOut();
            if (dumper != null)
            {
                for (int i = 0; i < _count; i++)
                    dumper.DumpObjectNode(_factory, _entries[i].Node, _entries[i].Data);
            }
            _timer.Mark("раскладка");
        }

        /// <summary>
        /// Узлы, которые обязаны идти по порядку: они дописывают общие таблицы внешних ссылок. Таблиц две, и от порядка зависят только записи
        /// в одну и ту же, поэтому узлы первой и второй идут одновременно. Первым нужны от вторых места вершин native layout,
        /// а самим таблицам и секциям ячеек вызова - все остальные.
        /// </summary>
        private void FetchOrdered()
        {
            if (_parallelism == 1 || Resident.Enabled)
            {
                for (int i = 0; i < _firstUnordered; i++)
                    Fetch(i);
                return;
            }

            using var layout = new ManualResetEventSlim();
            Task second = Task.Run(() =>
            {
                try
                {
                    for (int i = 0; i < _firstUnordered; i++)
                    {
                        if (!IsSecond(_entries[i].Node))
                            continue;
                        if (_entries[i].Node is not NativeLayoutInfoNode && !layout.IsSet)
                            throw new LinkRefusal("узлы native layout пришли не по порядку");
                        Fetch(i);
                        if (_entries[i].Node is NativeLayoutInfoNode)
                            layout.Set();
                    }
                }
                finally
                {
                    layout.Set();
                }
            });
            try
            {
                for (int i = 0; i < _firstUnordered; i++)
                {
                    ObjectNode node = _entries[i].Node;
                    if (IsSecond(node) || IsLast(node))
                        continue;
                    if (node.ClassCode > (int)SortableDependencyNode.ObjectNodeOrder.NativeLayoutInfoNode)
                        layout.Wait();
                    Fetch(i);
                }
            }
            finally
            {
                second.GetAwaiter().GetResult();
            }
            for (int i = 0; i < _firstUnordered; i++)
                if (IsLast(_entries[i].Node))
                    Fetch(i);

            static bool IsSecond(ObjectNode node) => node is NativeLayoutInfoNode or ExactMethodInstantiationsNode or GenericTypesHashtableNode
                or GenericMethodsHashtableNode or StaticsInfoHashtableNode or InterfaceDispatchCellInfoSectionNode or GvmDispatchCellInfoSectionNode;
            static bool IsLast(ObjectNode node) => node is ExternalReferencesTableNode or DispatchCellSectionNode;
        }

        private static ulong Key(int node, int offset) => (ulong)(uint)node << 32 | (uint)offset;

        private void Fetch(int index)
        {
            ref Entry entry = ref _entries[index];
            if (entry.Data != null)
                return;
            entry.Data = Contents(entry.Node, entry.Section);
        }

        // У узла, который восстанавливает среда, запоминается именно восстановленное содержимое: вид секции у узла один навсегда.
        private ObjectData Contents(ObjectNode node, Kind section) => section == Kind.Hydrated
            ? KeptContents.Get(node, _factory, static (node, factory) => ((DehydratableObjectNode)node).GetHydratedData(factory))
            : KeptContents.Get(node, _factory, static (node, factory) => node.GetData(factory));

        private void Define(int index)
        {
            if (index == _dehydrated)
                return;
            foreach (ISymbolDefinitionNode symbol in _entries[index].Data.DefinedSymbols)
            {
                if (!_map.Add(symbol, Key(index, symbol.Offset)))
                    throw new LinkRefusal($"символ {symbol} определён дважды");
                if (symbol == _entries[index].Node && symbol is EETypeNode type && !_types.Add(type.Type, Key(index, symbol.Offset)))
                    throw new LinkRefusal($"таблица типа {symbol} определена дважды");
            }
        }

        /// <summary>Обход узлов пачками на всех ядрах.</summary>
        private void ForAll(int start, int end, Action<int> action)
        {
            int next = start;
            ProgramWriter.RunWorkers(_parallelism, () =>
            {
                const int Batch = 64;
                int from;
                while ((from = Interlocked.Add(ref next, Batch) - Batch) < end)
                    for (int i = from; i < Math.Min(from + Batch, end); i++)
                        action(i);
            });
        }

        /// <summary>Номер узла и смещение, на которые указывает ссылка.</summary>
        private bool TryFind(ISymbolNode target, out ulong key)
        {
            if (_interned)
                target = _factory.ObjectInterner.GetDeduplicatedSymbol(_factory, target);
            if (_map.TryGet(target, out key))
                return true;
            if (target is ISymbolNodeWithLinkage linkage && _map.TryGet(linkage.NodeForLinkage(_factory), out key))
                return true;
            // У таблицы типа несколько видов узлов с одним именем, в программу попадает один из них.
            return target is EETypeNode type && _types.TryGet(type.Type, out key);
        }

        private ulong Find(ISymbolNode target) => TryFind(target, out ulong key) ? key : throw new LinkRefusal($"не определён символ {Name(target)}");

        private string Name(ISymbolNode node)
        {
            var builder = new Utf8StringBuilder();
            node.AppendMangledName(_factory.NameMangler, builder);
            return builder.ToString();
        }

        /// <summary>Считает указатели и находит все внешние ссылки до раскладки: после неё места уже не хватит.</summary>
        private void ResolveAll()
        {
            var missing = new ConcurrentDictionary<ISymbolNode, bool>();
            ForAll(0, _count, i =>
            {
                ref Entry entry = ref _entries[i];
                if (i == _dehydrated)
                    return;
                int pointers = 0;
                foreach (ref readonly Relocation relocation in entry.Data.Relocs.AsSpan())
                {
                    if (relocation.RelocType == RelocType.IMAGE_REL_BASED_DIR64)
                        pointers++;
                    if (!TryFind(relocation.Target, out _))
                        missing.TryAdd(relocation.Target, true);
                }
                if (entry.Data.Relocs.Length > 0 && entry.Section is Kind.Bss or Kind.Thread)
                    throw new LinkRefusal($"у узла {entry.Node} в секции {entry.Section} есть ссылки");
                if (entry.Section != Kind.Hydrated)
                    entry.Pointers = pointers;
            });

            foreach ((ISymbolNode target, string name) in missing.Keys.Select(target => (target, Name(target))).OrderBy(pair => pair.Item2, StringComparer.Ordinal))
            {
                ulong key;
                if (_aliases.TryGetValue(name, out ISymbolNode alias) && TryFind(alias, out key))
                    _map.Add(target, key);
                else if (target is ExternSymbolNode)
                {
                    AddExternal(name);
                    _map.Add(target, External | (uint)_externalIndex[name]);
                }
                else if (target is IMethodNode method && _factory.MethodEntrypoint(method.Method) is var entry && entry != target && Name(entry) == name && TryFind(entry, out key))
                    _map.Add(target, key);
                else if (NamesOf(target.GetType()).TryGetValue(name, out key) || RareNames().TryGetValue(name, out key) || AllNames().TryGetValue(name, out key))
                    _map.Add(target, key);
                else
                    throw new LinkRefusal($"не определён символ {name} ({target.GetType().Name})");
            }
        }

        /// <summary>Имена узлов одного вида: ILC может завести два узла с одним именем и записать в программу только один.</summary>
        private Dictionary<string, ulong> NamesOf(Type type)
        {
            if (_namesByType.TryGetValue(type, out Dictionary<string, ulong> names))
                return names;
            _namesByType[type] = names = new Dictionary<string, ulong>(StringComparer.Ordinal);
            for (int i = 0; i < _count; i++)
            {
                if (i == _dehydrated || _entries[i].Node.GetType() != type)
                    continue;
                foreach (ISymbolDefinitionNode symbol in _entries[i].Data.DefinedSymbols)
                    names.Add(Name(symbol), Key(i, symbol.Offset));
            }
            return names;
        }

        private Dictionary<string, ulong> AllNames()
        {
            if (_allNames != null)
                return _allNames;
            _allNames = new Dictionary<string, ulong>(StringComparer.Ordinal);
            for (int i = 0; i < _count; i++)
            {
                if (i == _dehydrated)
                    continue;
                foreach (ISymbolDefinitionNode symbol in _entries[i].Data.DefinedSymbols)
                    _allNames.Add(Name(symbol), Key(i, symbol.Offset));
            }
            return _allNames;
        }

        /// <summary>Имена узлов редких видов: среди них настройки среды и прочие узлы, видимые собственной части. Имена всех узлов строить дорого.</summary>
        private Dictionary<string, ulong> RareNames()
        {
            if (_rareNames != null)
                return _rareNames;
            const int Rare = 16;
            _rareNames = new Dictionary<string, ulong>(StringComparer.Ordinal);
            foreach (IGrouping<Type, int> group in Enumerable.Range(0, _count).GroupBy(i => _entries[i].Node.GetType()))
            {
                if (group.Take(Rare + 1).Count() > Rare)
                    continue;
                foreach (int i in group)
                    if (i != _dehydrated && _entries[i].Data.DefinedSymbols is [var symbol, ..])
                        _rareNames.TryAdd(Name(symbol), Key(i, symbol.Offset));
            }
            return _rareNames;
        }

        private void LayOut()
        {
            ProgramSection Section(Kind kind, string name, ulong flags, uint type = Elf.SHT_PROGBITS) => _bySection[(int)kind] = new ProgramSection { Name = name, Flags = Elf.SHF_ALLOC | flags, Type = type };
            Section(Kind.ManagedCode, "__managedcode", Elf.SHF_EXECINSTR);
            Section(Kind.Text, ".text.managed", Elf.SHF_EXECINSTR);
            Section(Kind.Unbox, "__unbox", Elf.SHF_EXECINSTR);
            Section(Kind.ReadOnly, ".rodata.managed", 0);
            Section(Kind.Modules, "__modules", Elf.SHF_WRITE);
            Section(Kind.Data, ".data.managed", Elf.SHF_WRITE);
            Section(Kind.Hydrated, ".hydrated", Elf.SHF_WRITE, Elf.SHT_NOBITS);
            Section(Kind.Bss, ".bss.managed", Elf.SHF_WRITE, Elf.SHT_NOBITS);

            var open = new (ulong Start, int Pointers)[_bySection.Length];
            Array.Fill(open, (0ul, 0));
            int total = 0;
            var chunkNodes = new List<int>[_bySection.Length];
            for (int i = 0; i < _count; i++)
            {
                ref Entry entry = ref _entries[i];
                if (entry.Section == Kind.Thread)
                    continue;
                ProgramSection section = _bySection[(int)entry.Section];
                section.Alignment = Math.Max(section.Alignment, (ulong)entry.Data.Alignment);
                entry.Offset = Elf.Align(section.Size, (ulong)entry.Data.Alignment);
                section.Size = entry.Offset + (ulong)entry.Data.Data.Length;
                if (section.Type == Elf.SHT_NOBITS)
                {
                    if (entry.Section == Kind.Bss && entry.Data.Data.AsSpan().ContainsAnyExcept((byte)0))
                        throw new LinkRefusal($"у узла {entry.Node} в .bss есть содержимое");
                    continue;
                }
                List<int> nodes = chunkNodes[(int)entry.Section] ??= new List<int>();
                nodes.Add(i);
                ref (ulong Start, int Pointers) chunk = ref open[(int)entry.Section];
                chunk.Pointers += entry.Pointers;
                if (section.Size - chunk.Start >= ChunkSize)
                    Close(entry.Section);
            }
            for (int kind = 0; kind < _bySection.Length; kind++)
                if (chunkNodes[kind] != null)
                    Close((Kind)kind);
            _relative = new ElfRela[total];

            _ehTable.Size = (ulong)_lsdaSize;
            for (int start = 0; start < _lsdas.Count;)
            {
                int first = start, offset = _lsdas[first].Offset;
                while (start < _lsdas.Count && _lsdas[start].Offset - offset < ChunkSize)
                    start++;
                int end = start < _lsdas.Count ? _lsdas[start].Offset : _lsdaSize, last = start;
                _ehTable.Chunks.Add(new SectionChunk((ulong)offset, end - offset, (bytes, address) => RenderLsda(bytes, address, first, last)));
            }
            _sections.AddRange([_bySection[(int)Kind.ManagedCode], _bySection[(int)Kind.Text], _bySection[(int)Kind.Unbox], _bySection[(int)Kind.ReadOnly], _ehTable, _bySection[(int)Kind.Modules],
                _bySection[(int)Kind.Data], _bySection[(int)Kind.Hydrated], _bySection[(int)Kind.Bss]]);

            void Close(Kind kind)
            {
                List<int> nodes = chunkNodes[(int)kind];
                if (nodes.Count == 0)
                    return;
                ProgramSection section = _bySection[(int)kind];
                ref (ulong Start, int Pointers) chunk = ref open[(int)kind];
                int[] members = nodes.ToArray();
                int firstPointer = total, count = chunk.Pointers;
                ulong start = chunk.Start;
                section.Chunks.Add(new SectionChunk(start, checked((int)(section.Size - start)), (bytes, address) => Render(bytes, address, start, members, firstPointer, count)));
                total += chunk.Pointers;
                nodes.Clear();
                chunk = (section.Size, 0);
            }
        }

        public void SetNative(NativeImage native)
        {
            _native = native;
            _externalAddresses = new ulong[_externals.Count];
            _externalKinds = new NativeSymbolKind[_externals.Count];
            for (int i = 0; i < _externals.Count; i++)
            {
                if (!native.Wanted.TryGetValue(_externals[i], out NativeSymbol symbol) || symbol.Kind == NativeSymbolKind.Missing)
                {
                    // Имя может быть и у обычного узла, без псевдонима.
                    if (!_aliases.ContainsKey(_externals[i]) && (RareNames().TryGetValue(_externals[i], out ulong key) || AllNames().TryGetValue(_externals[i], out key)))
                        _externalNodeKeys.Add(i, key);
                    continue;
                }
                _externalAddresses[i] = symbol.Address;
                _externalKinds[i] = symbol.Kind;
            }
        }

        IReadOnlyList<ProgramSection> IManagedPart.Sections => _sections;
        int IManagedPart.RelativeCount => _relative.Length;

        private readonly Dictionary<int, ulong> _externalNodeKeys = new();

        void IManagedPart.Placed()
        {
            _addresses = new ulong[_count];
            for (int i = 0; i < _count; i++)
                _addresses[i] = _entries[i].Offset + (_entries[i].Section == Kind.Thread ? _native.ManagedTlsAddress : _bySection[(int)_entries[i].Section].Address);
            for (int i = 0; i < _externals.Count; i++)
                if (_aliases.TryGetValue(_externals[i], out ISymbolNode alias))
                    (_externalAddresses[i], _externalKinds[i]) = (Address(Find(alias)), NativeSymbolKind.Local);
            foreach ((int external, ulong key) in _externalNodeKeys)
                (_externalAddresses[external], _externalKinds[external]) = (Address(key), NativeSymbolKind.Local);
        }

        private ulong Address(ulong key)
        {
            if ((key & External) == 0)
                return _addresses[(int)(key >> 32)] + (uint)key;
            int index = (int)(uint)key;
            NativeSymbolKind kind = _externalKinds[index];
            if (kind is NativeSymbolKind.Local or NativeSymbolKind.ImportedFunction or NativeSymbolKind.ImportedData)
                return _externalAddresses[index];
            throw new LinkRefusal(kind == NativeSymbolKind.Missing ? $"не определён символ {_externals[index]}: его нет ни в одной из переданных библиотек" : $"символ {_externals[index]} вида {kind} не годится для обычной ссылки");
        }

        private ulong ThreadOffset(ulong key)
        {
            if ((key & External) == 0)
            {
                if (_entries[(int)(key >> 32)].Section != Kind.Thread)
                    throw new LinkRefusal($"обращение как к поточной переменной к {_entries[(int)(key >> 32)].Node}");
                return Address(key) - _native.TlsAddress - Elf.Align(_native.TlsMemorySize, _native.TlsAlignment);
            }
            int index = (int)(uint)key;
            return _externalKinds[index] == NativeSymbolKind.Tls ? _externalAddresses[index]
                : throw new LinkRefusal($"не определена поточная переменная {_externals[index]}");
        }

        private int SizeOf(ulong key) => (key & External) == 0 && (uint)key == 0 ? _entries[(int)(key >> 32)].Data.Data.Length : 0;

        private static int Checked(long value) => value == (int)value ? (int)value : throw new LinkRefusal("ссылка дальше двух гигабайт");

        private void Render(Span<byte> bytes, ulong address, ulong start, int[] nodes, int pointer, int pointers)
        {
            int end = pointer + pointers;
            foreach (int index in nodes)
            {
                ref Entry entry = ref _entries[index];
                Span<byte> place = bytes.Slice((int)(entry.Offset - start), entry.Data.Data.Length);
                entry.Data.Data.CopyTo(place);
                ulong nodeAddress = address + (entry.Offset - start);
                if (index == _dehydrated)
                {
                    RenderDehydrated(place, nodeAddress);
                    continue;
                }
                Relocation[] relocations = entry.Data.Relocs;
                for (int i = 0; i < relocations.Length; i++)
                {
                    ref readonly Relocation relocation = ref relocations[i];
                    ulong key = Find(relocation.Target);
                    long target = relocation.Target.Offset;
                    Span<byte> field = place.Slice(relocation.Offset);
                    long from = (long)nodeAddress + relocation.Offset;
                    switch (relocation.RelocType)
                    {
                        case RelocType.IMAGE_REL_BASED_DIR64:
                            target += (long)Address(key) + MemoryMarshal.Read<long>(field);
                            MemoryMarshal.Write(field, target);
                            _relative[pointer++] = new ElfRela { Offset = (ulong)from, Info = Elf.R_RELATIVE, Addend = target };
                            break;
                        case RelocType.IMAGE_REL_BASED_REL32:
                            MemoryMarshal.Write(field, Checked(target + (long)Address(key) + MemoryMarshal.Read<int>(field) - from - 4));
                            break;
                        case RelocType.IMAGE_REL_BASED_RELPTR32:
                            MemoryMarshal.Write(field, Checked(target + (long)Address(key) + MemoryMarshal.Read<int>(field) - from));
                            break;
                        case RelocType.IMAGE_REL_SYMBOL_SIZE:
                            MemoryMarshal.Write(field, Checked(target + SizeOf(key) + MemoryMarshal.Read<int>(field)));
                            break;
                        case RelocType.IMAGE_REL_TPOFF:
                            MemoryMarshal.Write(field, Checked(target + (long)ThreadOffset(key) + MemoryMarshal.Read<int>(field)));
                            break;
                        case RelocType.IMAGE_REL_TLSGD:
                            // Последовательность из 16 байт с вызовом __tls_get_addr заменяется прямым чтением fs.
                            long addend = MemoryMarshal.Read<int>(field);
                            if (addend is not (0 or -4) || !NativeLinker.RelaxGeneralDynamic(place, relocation.Offset) || i + 1 >= relocations.Length || relocations[i + 1].Offset != relocation.Offset + 8)
                                throw new LinkRefusal($"{entry.Node}: неизвестная последовательность обращения к поточной переменной");
                            MemoryMarshal.Write(field.Slice(8), Checked(target + (long)ThreadOffset(key)));
                            i++;
                            break;
                        default:
                            throw new LinkRefusal($"{entry.Node}: неизвестная релокация {relocation.RelocType}");
                    }
                }
            }
            if (pointer != end)
                throw new LinkRefusal("число указателей изменилось между раскладкой и записью");
        }

        bool IManagedPart.TryResolve(string name, out ulong address, out ulong size, out ProgramSection section)
        {
            size = 0;
            address = 0;
            section = null;
            foreach (Kind kind in new[] { Kind.ManagedCode, Kind.Unbox, Kind.Modules })
            {
                ProgramSection bounded = _bySection[(int)kind];
                if (name.EndsWith(bounded.Name, StringComparison.Ordinal) && name.Length > bounded.Name.Length)
                {
                    section = bounded;
                    if (name.AsSpan(0, name.Length - bounded.Name.Length) is "__start_")
                        address = bounded.Address;
                    else if (name.AsSpan(0, name.Length - bounded.Name.Length) is "__stop_")
                        address = bounded.Address + bounded.Size;
                    else
                        break;
                    return true;
                }
            }
            ulong key;
            if (_aliases.TryGetValue(name, out ISymbolNode alias) ? !TryFind(alias, out key) || (key & External) != 0 : !RareNames().TryGetValue(name, out key) && !AllNames().TryGetValue(name, out key))
                return false;
            address = Address(key);
            size = (ulong)SizeOf(key);
            section = _bySection[(int)_entries[(int)(key >> 32)].Section];
            return section != null;
        }

        void IManagedPart.RenderThreadData(Span<byte> destination)
        {
            for (int i = 0; i < _count; i++)
                if (_entries[i].Section == Kind.Thread)
                    _entries[i].Data.Data.CopyTo(destination.Slice((int)_entries[i].Offset));
        }

        void IManagedPart.CopyRelocations(Span<ElfRela> relative) => _relative.CopyTo(relative);

        IEnumerable<SymbolInfo> IManagedPart.Symbols()
        {
            for (int i = 0; i < _count; i++)
            {
                if (_entries[i].Section == Kind.Thread)
                    continue;
                ProgramSection section = _bySection[(int)_entries[i].Section];
                byte type = (section.Flags & Elf.SHF_EXECINSTR) != 0 ? Elf.STT_FUNC : Elf.STT_OBJECT;
                if (i == _dehydrated)
                {
                    yield return new SymbolInfo(Name((ISymbolNode)_entries[i].Node), type, _addresses[i], (ulong)_entries[i].Data.Data.Length, section.Index);
                    continue;
                }
                foreach (ISymbolDefinitionNode symbol in _entries[i].Data.DefinedSymbols)
                    yield return new SymbolInfo(Name(symbol), type, _addresses[i] + (ulong)symbol.Offset, symbol.Offset == 0 ? (ulong)_entries[i].Data.Data.Length : 0, section.Index);
            }
        }
    }
}
