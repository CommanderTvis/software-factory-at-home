// Повторная сборка в том же процессе: сравнить сборки, заново обработать затронутое, повторить обход графов и записать программу.
// Итог обязан совпасть с чистой сборкой до байта, поэтому каждое сомнение здесь это FullBuildRequiredException.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Threading.Tasks;

using ILCompiler.DependencyAnalysis;
using ILCompiler.DependencyAnalysisFramework;

using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

using Node = ILCompiler.DependencyAnalysisFramework.DependencyNodeCore<ILCompiler.DependencyAnalysis.NodeFactory>;

namespace ILCompiler
{
    public sealed class ResidentSession
    {
        private readonly CompilerTypeSystemContext _context;
        private readonly Compilation _scanner;
        private readonly Compilation _compilation;
        private readonly string _output;
        private readonly string _exports;
        // Узлы, которые ищутся по виду: обходить ради них весь граф после каждой правки незачем.
        private readonly Dictionary<MethodDesc, DataflowAnalyzedMethodNode> _dataflow = new();
        private readonly HashSet<ReflectableCustomAttribute> _attributes = new();
        private readonly List<MetadataNode> _metadata = new();
        private readonly List<ArrayOfFrozenObjectsNode> _frozen = new();
        // Таблица строк для стека исключения и список файлов к ней.
        private readonly List<ObjectNode> _lines = new();

        /// <summary>Сколько методов скомпилировало последнее обновление.</summary>
        public int Compiled { get; private set; }

        public ResidentSession(CompilerTypeSystemContext context, IILScanner scanner, ICompilation compilation, string output, string exports)
        {
            _context = context;
            _scanner = (Compilation)scanner;
            _compilation = (Compilation)compilation;
            _output = output;
            _exports = exports;
        }

        /// <summary>Включает журнал чтений. Вызывается до первой работы со сборками.</summary>
        public static void Track() => EcmaMethodIL.Reading = Resident.Read;

        /// <summary>Готовит всё, что понадобится первой правке. Вызывается, когда ответ о сборке уже отдан.</summary>
        public void Prepare()
        {
            foreach (Node node in _scanner.Graph.MarkedNodeList)
            {
                if (node is DataflowAnalyzedMethodNode dataflow)
                    _dataflow.Add(dataflow.Method, dataflow);
                else if (node is CustomAttributeMetadataNode attribute)
                    _attributes.Add(attribute.CustomAttribute);
            }
            foreach (Node node in _compilation.Graph.MarkedNodeList)
            {
                if (node is CustomAttributeMetadataNode attribute)
                    _attributes.Add(attribute.CustomAttribute);
                else if (node is MetadataNode metadata)
                    _metadata.Add(metadata);
                else if (node is ArrayOfFrozenObjectsNode frozen)
                    _frozen.Add(frozen);
                else if (node is StackTraceLineNumbersNode or StackTraceDocumentsNode)
                    _lines.Add((ObjectNode)node);
            }
        }

        public void Update()
        {
            if (Resident.Unsupported != null)
                throw new FullBuildRequiredException(Resident.Unsupported);
            // Список экспорта зависит только от определений: обновление его не пишет, он обязан быть на месте.
            if (_exports != null && !File.Exists(_exports))
                throw new FullBuildRequiredException("нет файла со списком экспорта");

            long start = PhaseTimes.Start();
            var changed = new HashSet<EcmaMethod>();
            var relocated = new HashSet<EcmaMethod>();
            var identities = new List<(byte[] Before, byte[] After)>();
            foreach ((string path, ResidentFiles.Stamp stamp) in ResidentFiles.Opened)
            {
                ResidentFiles.Stamp now = ResidentFiles.StampOf(path);
                if (now == stamp && !ResidentFiles.SymbolsChanged(path))
                    continue;
                if (now.Size < 0)
                    throw new FullBuildRequiredException($"нет файла {path}");
                Compare(_context.GetModuleFromPath(path), path, changed, relocated, identities);
                ResidentFiles.Update(path, now);
            }
            PhaseTimes.Stop("resident.compare", start);

            foreach (EcmaMethod method in changed.Concat(relocated))
            {
                if (Resident.HasLogged(method))
                    throw new FullBuildRequiredException($"было сообщение о методе {method}");
            }

            var scanned = new HashSet<Node>();
            var compiled = new HashSet<Node>();
            foreach (EcmaMethod method in changed)
                AddReaders(method, scanned, compiled);
            _scanner.ForgetMethodIL();
            _compilation.ForgetMethodIL();
            int logged = Resident.LogCount;
            int parallelism = ParallelGraph.Threads;

            // Разбор после правки только отвечает, остались ли верны прежние решения о всей программе. Компиляция его не ждёт:
            // если нет, результат выбрасывается вместе с процессом.
            Task scan = DeepThreads.Start(() =>
            {
                long scanStart = PhaseTimes.Start();
                Scan(changed, scanned, parallelism);
                PhaseTimes.Stop("resident.scan", scanStart);
            });
            try
            {
                start = PhaseTimes.Start();
                Compile(compiled, parallelism);
                PhaseTimes.Stop("resident.compile", start);
            }
            finally
            {
                scan.GetAwaiter().GetResult();
            }
            foreach (Node node in compiled)
                CheckLog(node);
            if (Resident.LogCount != logged)
                throw new FullBuildRequiredException("появились новые сообщения");
            if (Resident.Unsupported != null)
                throw new FullBuildRequiredException(Resident.Unsupported);

            foreach ((byte[] before, byte[] after) in identities)
                _compilation.NodeFactory.MetadataManager.ReplaceModuleIdentity(before, after);
            foreach (MetadataNode node in _metadata)
                KeptContents.Forget(node);
            RefreshLines(relocated, compiled);
            Compiled = compiled.Count;

            start = PhaseTimes.Start();
            string temporary = _output + ".tmp";
            _compilation.WriteOutput(temporary, null);
            File.Move(temporary, _output, overwrite: true);
            PhaseTimes.Stop("resident.write", start);
        }

        /// <summary>Строки сдвигаются и у методов, чей код прежний: у них меняются только сведения о строках.</summary>
        private void RefreshLines(HashSet<EcmaMethod> relocated, HashSet<Node> compiled)
        {
            var moved = new HashSet<Node>();
            foreach (EcmaMethod method in relocated)
            {
                foreach (object reader in Resident.Readers(method))
                {
                    if (reader is Node node and IResidentMethodNode && _compilation.Graph.IsMarkedHere(node) && !compiled.Contains(node))
                        moved.Add(node);
                }
            }
            foreach (Node node in moved)
            {
                CheckLog(node);
                object reader = Resident.Enter(node);
                _compilation.RefreshDebugInfo(node);
                Resident.Leave(reader);
            }
            if (moved.Count + compiled.Count == 0)
                return;
            foreach (ObjectNode node in _lines)
            {
                KeptContents.Forget(node);
                (node as StackTraceLineNumbersNode)?.Reset();
            }
        }

        private void Compare(EcmaModule module, string path, HashSet<EcmaMethod> changed, HashSet<EcmaMethod> relocated, List<(byte[], byte[])> identities)
        {
            EcmaModule before = module.Latest;
            EcmaModule after = _context.OpenVersion(module, path);
            var interceptors = new List<CustomAttributeHandle>();
            List<MethodDefinitionHandle> bodies = ModuleComparer.ChangedBodies(before, after, interceptors);
            if (interceptors.Any(handle => _attributes.Contains(new ReflectableCustomAttribute(module, handle))))
                throw new FullBuildRequiredException("изменилось значение атрибута, который видно через отражение");

            if ((before.PdbReader == null) != (after.PdbReader == null))
                throw new FullBuildRequiredException("появился или исчез файл символов");
            var methods = bodies.ToHashSet();
            foreach (MethodDefinitionHandle handle in module.MetadataReader.MethodDefinitions)
            {
                bool body = methods.Contains(handle);
                bool lines = before.PdbReader != null && !SameSymbols(before.PdbReader, after.PdbReader, System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(handle));
                if (!body && !lines)
                    continue;
                EcmaMethod method = module.GetMethod(handle);
                if (body)
                {
                    if (Resident.Readers(method).Contains(Resident.GeneratedCode) && !SameGeneratedCode(before, after, handle))
                        throw new FullBuildRequiredException($"в методе {method} другие лямбды или локальные функции");
                    changed.Add(method);
                }
                if (lines)
                    relocated.Add(method);
            }

            byte[] identityBefore = Identity(before), identityAfter = Identity(after);
            if (!identityBefore.AsSpan().SequenceEqual(identityAfter))
                identities.Add((identityBefore, identityAfter));
            module.UseVersion(after);
        }

        private static byte[] Identity(EcmaModule module) => module.MetadataReader.GetGuid(module.MetadataReader.GetModuleDefinition().Mvid).ToByteArray();

        private static bool SameSymbols(PdbSymbolReader before, PdbSymbolReader after, int token)
            => before.GetStateMachineKickoffMethod(token) == after.GetStateMachineKickoffMethod(token)
                && before.GetSequencePointsForMethod(token).Select(p => (p.Offset, p.Document, p.LineNumber))
                    .SequenceEqual(after.GetSequencePointsForMethod(token).Select(p => (p.Offset, p.Document, p.LineNumber)))
                && (before.GetLocalVariableNamesForMethod(token) ?? []).Select(v => (v.Slot, v.Name, v.CompilerGenerated))
                    .SequenceEqual((after.GetLocalVariableNamesForMethod(token) ?? []).Select(v => (v.Slot, v.Name, v.CompilerGenerated)));

        /// <summary>Одинакова ли последовательность обращений метода к лямбдам, автоматам состояний и их классам.</summary>
        private static bool SameGeneratedCode(EcmaModule before, EcmaModule after, MethodDefinitionHandle method)
            => GeneratedCode(before, method).SequenceEqual(GeneratedCode(after, method));

        private static List<(ILOpcode, object)> GeneratedCode(EcmaModule module, MethodDefinitionHandle method)
        {
            var found = new List<(ILOpcode, object)>();
            var reader = new ILReader(module.PEReader.GetMethodBody(module.MetadataReader.GetMethodDefinition(method).RelativeVirtualAddress).GetILBytes());
            while (reader.HasNext)
            {
                ILOpcode opcode = reader.ReadILOpcode();
                if (!ModuleComparer.HasToken(opcode))
                {
                    reader.Skip(opcode);
                    continue;
                }
                int token = reader.ReadILToken();
                if (opcode is ILOpcode.ldstr or ILOpcode.calli)
                    continue;
                object target = module.GetObject(System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(token), NotFoundBehavior.ReturnNull);
                if (target == null || IsGenerated(target))
                    found.Add((opcode, target));
            }
            return found;
        }

        private static bool IsGenerated(object entity) => entity switch
        {
            MethodDesc method => method.GetName().Contains('<') || IsGenerated(method.OwningType),
            FieldDesc field => field.GetName().Contains('<') || IsGenerated(field.OwningType),
            ParameterizedType type => IsGenerated(type.ParameterType),
            MetadataType type => type.GetName().Contains('<') || (type.ContainingType is MetadataType outer && IsGenerated(outer)),
            _ => false,
        };

        private void AddReaders(EcmaMethod method, HashSet<Node> scanned, HashSet<Node> compiled)
        {
            foreach (object reader in Resident.Readers(method))
            {
                if (reader == Resident.GeneratedCode)
                    continue;
                if (reader == Resident.GenericCycles)
                {
                    // На поиск циклов влияют только обобщённые методы.
                    if ((method.HasInstantiation || method.OwningType.HasInstantiation) && !_context.GenericCyclesAreUpToDate(method.Module))
                        throw new FullBuildRequiredException($"в методе {method} изменились вложенные обобщения");
                    continue;
                }
                if (reader is not Node node)
                    throw new FullBuildRequiredException($"тело метода {method} читал {reader}");
                CheckLog(node);
                // Узел обоих графов, если такой найдётся, вычислялся первым из них.
                if (_scanner.Graph.IsMarkedHere(node))
                    scanned.Add(node);
                else if (_compilation.Graph.IsMarkedHere(node))
                    compiled.Add(node);
                else
                    throw new FullBuildRequiredException($"тело метода {method} читал узел {node.GetType().Name} не из графа");
            }
        }

        private static void CheckLog(Node node)
        {
            if (Resident.HasLogged(node))
                throw new FullBuildRequiredException($"было сообщение от узла {Describe(node)}");
        }

        private static string Describe(Node node) => node is IResidentMethodNode method ? $"{node.GetType().Name} {method.Method}" : $"{node.GetType().Name} {node}";

        private void Scan(HashSet<EcmaMethod> changed, HashSet<Node> affected, int parallelism)
        {
            // Анализ потока данных получает тело готовым, поэтому его узел ищется по методу, а не по журналу чтений.
            var bodies = new HashSet<MethodDesc>(changed);
            foreach (Node node in affected)
            {
                if (node is ScannedMethodNode method)
                    bodies.Add(method.Method.GetTypicalMethodDefinition());
            }
            foreach (Node node in affected)
            {
                if (node is DataflowAnalyzedMethodNode dataflow)
                    bodies.Add(dataflow.Method);
            }
            foreach (MethodDesc body in bodies)
            {
                if (!_dataflow.TryGetValue(body, out DataflowAnalyzedMethodNode dataflow))
                    continue;
                CheckLog(dataflow);
                object reader = Resident.Enter(dataflow);
                dataflow.Update(_scanner.GetMethodIL(dataflow.Method));
                Resident.Leave(reader);
                affected.Add(dataflow);
            }

            var methods = new List<Node>();
            foreach (Node node in affected)
            {
                switch (node)
                {
                    case ScannedMethodNode method:
                        if (method.Exception != null)
                            throw new FullBuildRequiredException($"метод {method.Method} всегда бросает исключение");
                        method.Reset();
                        methods.Add(node);
                        break;
                    case DataflowAnalyzedMethodNode:
                        break;
                    default:
                        throw new FullBuildRequiredException($"тело метода читал узел {node.GetType().Name}");
                }
            }
            Recompute(_scanner, methods, parallelism);

            // По итогам разбора всей программы принимаются решения о других методах. Строки на них не влияют.
            GraphChange<NodeFactory> change = _scanner.Graph.Update(affected, static node =>
            {
                if (node is not FrozenStringNode)
                    throw new FullBuildRequiredException($"в программе появилось новое: {Describe(node)}");
            });
            foreach (Node node in change.Removed)
            {
                if (node is not FrozenStringNode)
                    throw new FullBuildRequiredException($"из программы ушло: {Describe(node)}");
            }
            foreach (Node node in affected)
            {
                CheckLog(node);
                if (node is ScannedMethodNode { Exception: not null } method)
                    throw new FullBuildRequiredException($"метод {method.Method} всегда бросает исключение");
                if (node is DataflowAnalyzedMethodNode { HasDynamicDependencies: true } dataflow)
                    throw new FullBuildRequiredException($"отражение в методе {dataflow.Method} зависит от параметров типа");
            }
        }

        private static void Recompute(Compilation compilation, List<Node> methods, int parallelism) =>
            DeepThreads.Run(parallelism, methods.Count, i => compilation.Graph.Recompute(methods[i]));

        private void Compile(HashSet<Node> affected, int parallelism)
        {
            bool folded = false;
            foreach (Node node in affected)
            {
                if (node is not IResidentMethodNode method)
                    throw new FullBuildRequiredException($"тело метода читал узел {node.GetType().Name}");
                method.Reset();
                folded |= _compilation.NodeFactory.ObjectInterner.MayFold(method.Method);
            }
            Recompute(_compilation, [.. affected], parallelism);

            bool strings = false;
            GraphChange<NodeFactory> change = _compilation.Graph.Update(affected, node =>
            {
                if (node is FrozenStringNode)
                    strings = true;
                else if (node is not (MethodReadOnlyDataNode or MethodReadWriteDataNode or MethodExceptionHandlingInfoNode))
                    throw new FullBuildRequiredException($"в программе появилось новое: {Describe(node)}");
            });
            foreach (Node node in change.Removed)
            {
                switch (node)
                {
                    case FrozenStringNode text:
                        strings = true;
                        _compilation.NodeFactory.MetadataManager.RemoveFrozenObject(text);
                        break;
                    case MethodReadOnlyDataNode or MethodReadWriteDataNode or MethodExceptionHandlingInfoNode:
                        KeptContents.Forget((ObjectNode)node);
                        break;
                    default:
                        throw new FullBuildRequiredException($"из программы ушло: {Describe(node)}");
                }
            }
            if (folded)
                _compilation.NodeFactory.ObjectInterner.Refresh(_compilation.NodeFactory);
            if (strings)
            {
                foreach (ArrayOfFrozenObjectsNode node in _frozen)
                    KeptContents.Forget(node);
            }
        }
    }
}
