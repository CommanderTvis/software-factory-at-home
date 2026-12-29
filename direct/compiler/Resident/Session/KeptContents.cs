// Содержимое узлов с прошлой записи программы. Спросить большинство узлов дорого, а часть таблиц ILC строит однократно,
// и второй раз их спрашивать нельзя. Запись программы байты узлов не меняет, поэтому копии не нужны.
using System;

using ILCompiler.DependencyAnalysis;
using ILCompiler.DependencyAnalysisFramework;

using ObjectData = ILCompiler.DependencyAnalysis.ObjectNode.ObjectData;

namespace ILCompiler
{
    internal static class KeptContents
    {
        private static ObjectData[] s_contents = [];

        /// <summary>Вызывается до первого <see cref="Get"/> каждой записи, пока другие потоки стоят.</summary>
        public static void Prepare() => Array.Resize(ref s_contents, NodeNumbers.Limit);

        /// <summary>Содержимое узла; <paramref name="ask"/> вызывается, если его ещё нет или оно забыто.</summary>
        public static ObjectData Get(ObjectNode node, NodeFactory factory, Func<ObjectNode, NodeFactory, ObjectData> ask)
        {
            // Код методов узлы хранят сами, и меняется именно он.
            if (!Resident.Enabled || node is IMethodBodyNode || node.ResidentNumber == 0)
                return ask(node, factory);
            return s_contents[node.ResidentNumber] ??= ask(node, factory);
        }

        public static void Forget(ObjectNode node)
        {
            if (node.ResidentNumber < s_contents.Length)
                s_contents[node.ResidentNumber] = null;
        }
    }
}
