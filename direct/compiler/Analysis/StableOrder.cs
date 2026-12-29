// У обычного ILC часть вывода повторяет порядок разметки. При разметке на всех ядрах он каждый раз разный, поэтому такие места
// сортируются. ILC_DIRECT_ORDER=1 включает те же сортировки для обычной разметки: тогда файлы обязаны совпасть до байта.
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;

using ILCompiler.DependencyAnalysis;
using ILCompiler.DependencyAnalysisFramework;

using Internal.TypeSystem;

namespace ILCompiler
{
    internal static class StableOrder
    {
        public static readonly bool Enabled = ParallelGraph.Enabled || Environment.GetEnvironmentVariable("ILC_DIRECT_ORDER") == "1";

        // Статические конструкторы, которые среда выполняет до всех остальных. Порядок обычного ILC; у него самого
        // SyncTable и WaitSubsystem в разных программах меняются местами.
        private static readonly bool s_check = Environment.GetEnvironmentVariable("ILC_DIRECT_CHECK") == "1";
        private static readonly string[] s_eager = ["TypeCast", "CachedInterfaceDispatch", "SyncTable", "WaitSubsystem", "TypeLoaderExports"];

        /// <summary>При проверке (ILC_DIRECT_CHECK=1) задерживает поток там, где второй, если ему не запретить, начал бы ту же работу.</summary>
        public static void Pause()
        {
            if (s_check)
                System.Threading.Thread.Sleep(100);
        }

        public static readonly IComparer<IMethodNode> EagerConstructors = Comparer<IMethodNode>.Create((x, y) =>
        {
            int order = Rank(x).CompareTo(Rank(y));
            return order != 0 ? order : TypeSystemComparer.Instance.Compare(x.Method, y.Method);

            static int Rank(IMethodNode node)
            {
                int index = Array.IndexOf(s_eager, ((MetadataType)node.Method.OwningType).Name.ToString());
                return index < 0 ? s_eager.Length : index;
            }
        });

        /// <summary>Поля для таблицы смещений: порядок записей с одним хешем повторяет порядок добавления.</summary>
        public static IEnumerable<FieldDesc> Fields(IEnumerable<FieldDesc> fields)
        {
            if (!Enabled)
                return fields;
            FieldDesc[] sorted = [.. fields];
            Array.Sort(sorted, TypeSystemComparer.Instance.Compare);
            return sorted;
        }

        /// <summary>Вершины native layout: от порядка записи зависят их места в файле и ссылки на них.</summary>
        public static void Sort(List<NativeLayoutVertexNode> nodes, NodeFactory factory)
        {
            var items = nodes.ToArray();
            var keys = new string[items.Length];
            Parallel.For(0, items.Length, i =>
            {
                var key = new StringBuilder();
                items[i].AppendOrderKey(key, factory);
                keys[i] = key.ToString();
            });
            Array.Sort(keys, items, StringComparer.Ordinal);
            for (int i = 1; i < keys.Length; i++)
            {
                if (s_check && keys[i] == keys[i - 1])
                    throw new InvalidOperationException($"native layout: {keys[i]}");
            }
            nodes.Clear();
            nodes.AddRange(items);
        }
    }
}

namespace ILCompiler.DependencyAnalysis
{
    public abstract partial class NativeLayoutVertexNode
    {
        /// <summary>Ключ, по которому вершины одинаково упорядочены в каждом запуске.</summary>
        internal virtual void AppendOrderKey(StringBuilder key, NodeFactory factory) => key.Append(GetType().Name).Append(' ').Append(GetName(factory));

        private protected static void AppendType(StringBuilder key, TypeDesc type)
        {
            switch (type)
            {
                case SignatureTypeVariable variable:
                    key.Append('!').Append(variable.Index);
                    break;
                case SignatureMethodVariable variable:
                    key.Append("!!").Append(variable.Index);
                    break;
                case GenericParameterDesc parameter:
                    AppendParameter(key, parameter);
                    break;
                case RuntimeDeterminedType determined:
                    AppendParameter(key, determined.RuntimeDeterminedDetailsType);
                    key.Append('=');
                    AppendType(key, determined.CanonicalType);
                    break;
                case ParameterizedType parameterized:
                    AppendType(key, parameterized.ParameterType);
                    key.Append(parameterized.Category);
                    if (parameterized is ArrayType array)
                        key.Append(array.Rank);
                    break;
                case FunctionPointerType pointer:
                    AppendSignature(key, pointer.Signature);
                    break;
                case InstantiatedType instantiated:
                    AppendType(key, instantiated.GetTypeDefinition());
                    key.Append('<');
                    foreach (TypeDesc argument in instantiated.Instantiation)
                    {
                        AppendType(key, argument);
                        key.Append(',');
                    }
                    key.Append('>');
                    break;
                case MetadataType metadata:
                    key.Append('[').Append(metadata.Module).Append(']').Append(metadata);
                    break;
                default:
                    key.Append(type);
                    break;
            }
        }

        private static void AppendParameter(StringBuilder key, GenericParameterDesc parameter)
        {
            key.Append(parameter.Kind).Append(parameter.Index).Append(" of ");
            if (parameter.AssociatedTypeOrMethod is MethodDesc method)
                AppendMethod(key, method);
            else
                AppendType(key, (TypeDesc)parameter.AssociatedTypeOrMethod);
        }

        private protected static void AppendMethod(StringBuilder key, MethodDesc method)
        {
            AppendType(key, method.OwningType);
            key.Append("::").Append(method.Name.ToString()).Append(' ');
            AppendSignature(key, method.GetTypicalMethodDefinition().Signature);
            // Параметры самого определения сюда не идут: они ссылаются на метод.
            if (!method.IsMethodDefinition)
            {
                foreach (TypeDesc argument in method.Instantiation)
                    AppendType(key, argument);
            }
        }

        private protected static void AppendSignature(StringBuilder key, Internal.TypeSystem.MethodSignature signature)
        {
            key.Append((int)signature.Flags).Append('`').Append(signature.GenericParameterCount).Append(' ');
            AppendType(key, signature.ReturnType);
            key.Append('(');
            for (int i = 0; i < signature.Length; i++)
            {
                AppendType(key, signature[i]);
                key.Append(',');
            }
            key.Append(')');
        }
    }
}
