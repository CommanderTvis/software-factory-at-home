// Списки и буферы, которые анализ заводит на каждый узел и бросает сразу после прочтения. Один набор на поток.
// Годятся только при параллельной разметке: она читает зависимости узла сразу и не хранит полученные списки.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

using ILCompiler.DependencyAnalysis;
using ILCompiler.DependencyAnalysisFramework;

using Internal.TypeSystem;

using CombinedDependencyList = System.Collections.Generic.List<ILCompiler.DependencyAnalysisFramework.DependencyNodeCore<ILCompiler.DependencyAnalysis.NodeFactory>.CombinedDependencyListEntry>;

namespace ILCompiler
{
    internal static class Scratch
    {
        [ThreadStatic]
        private static CombinedDependencyList t_conditional;

        /// <summary>Пустой список условных зависимостей. Следующий вызов в том же потоке отдаст его же.</summary>
        public static CombinedDependencyList Conditional()
        {
            if (!ParallelGraph.Enabled)
                return new CombinedDependencyList();
            CombinedDependencyList list = t_conditional ??= new CombinedDependencyList(1024);
            list.Clear();
            return list;
        }

        [ThreadStatic]
        private static byte[] t_bytes;
        [ThreadStatic]
        private static Relocation[] t_relocs;

        /// <summary>Буферы для ObjectDataBuilder, от которого нужны только ссылки. Вложенный построитель получает свои.</summary>
        public static (byte[] Bytes, Relocation[] Relocs) RentBuffers()
        {
            (byte[], Relocation[]) buffers = (t_bytes ?? new byte[4096], t_relocs ?? new Relocation[256]);
            t_bytes = null;
            t_relocs = null;
            return buffers;
        }

        public static void ReturnBuffers(byte[] bytes, Relocation[] relocs)
        {
            // Огромные буферы редких узлов не держим.
            if (bytes.Length <= 1 << 20)
                t_bytes = bytes;
            if (relocs.Length <= 1 << 16)
                t_relocs = relocs;
        }
    }
}

namespace ILLink.Shared.TrimAnalysis
{
    public sealed partial class FlowAnnotations
    {
        private readonly ConcurrentDictionary<MethodDesc, bool> _callSites = new();

        /// <summary>
        /// Нужен ли анализ потока данных там, где вызывают метод. Спрашивают на каждый вызов в программе, а ответ зависит только от метода.
        /// </summary>
        internal bool RequiresDataflowAtCallSite(MethodDesc method) => _callSites.GetOrAdd(method,
            static (key, annotations) => ILCompiler.Dataflow.ReflectionMethodBodyScanner.ComputeRequiresReflectionMethodBodyScannerForCallSite(annotations, key), this);
    }
}
