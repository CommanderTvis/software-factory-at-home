// Что генератору нужно знать о типе: размер, вид в регистре, поля до примитивов, как передаётся в вызовах SysV.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

using ILCompiler;

using Internal.JitInterface;
using Internal.TypeSystem;

namespace Sfah.Direct
{
    internal struct Leaf
    {
        public int Offset;
        public Mem Mem;
    }

    internal sealed class TypeInfo
    {
        public TypeDesc Type;
        public Ty Ty;
        public Mem Mem;
        public int Size, Align;
        /// <summary>Примитивные поля по возрастанию смещений. null, если их больше предела или они перекрываются.</summary>
        public Leaf[] Leaves;
        /// <summary>Смещения ссылок и внутренних ссылок.</summary>
        public int[] GcRefs = [], GcByRefs = [];
        /// <summary>Структура идёт в регистрах: число восьмибайтников и какие из них в xmm.</summary>
        public bool InRegs;
        public int EightBytes;
        public Mem Reg0, Reg1;
        public int Off1;

        public bool IsStruct => Ty == Ty.Struct;
        public bool HasGc => GcRefs.Length + GcByRefs.Length > 0;

        private const int MaxLeaves = 32;
        private static readonly ConcurrentDictionary<TypeDesc, TypeInfo> s_cache = new();

        public static TypeInfo Of(TypeDesc type) => s_cache.TryGetValue(type, out TypeInfo info) ? info : s_cache.GetOrAdd(type, Create);

        public static Mem MemOf(Ty ty) => ty switch
        {
            Ty.I32 => Mem.I32, Ty.I64 => Mem.I64, Ty.Ref => Mem.Ref, Ty.ByRef => Mem.ByRef, Ty.F32 => Mem.F32, Ty.F64 => Mem.F64,
            Ty.V128 => Mem.V128, Ty.V256 => Mem.V256, Ty.V512 => Mem.V512, _ => Mem.None,
        };

        /// <summary>Вид примитива в памяти, None для структур.</summary>
        public static Mem Primitive(TypeDesc type)
        {
            switch (type.UnderlyingType.Category)
            {
                case TypeFlags.Boolean: case TypeFlags.Byte: return Mem.U8;
                case TypeFlags.SByte: return Mem.I8;
                case TypeFlags.Char: case TypeFlags.UInt16: return Mem.U16;
                case TypeFlags.Int16: return Mem.I16;
                case TypeFlags.Int32: case TypeFlags.UInt32: return Mem.I32;
                case TypeFlags.Int64: case TypeFlags.UInt64: case TypeFlags.IntPtr: case TypeFlags.UIntPtr: case TypeFlags.Pointer: case TypeFlags.FunctionPointer: return Mem.I64;
                case TypeFlags.Single: return Mem.F32;
                case TypeFlags.Double: return Mem.F64;
                case TypeFlags.ByRef: return Mem.ByRef;
                case TypeFlags.Void: case TypeFlags.ValueType: case TypeFlags.Nullable: return Mem.None;
                default: return Mem.Ref;
            }
        }

        private static Mem VectorMem(TypeDesc type)
        {
            if (type is not InstantiatedType inst || !type.IsIntrinsic)
                return Mem.None;
            if (!VectorFieldLayoutAlgorithm.IsVectorType(inst) && !VectorOfTFieldLayoutAlgorithm.IsVectorOfTType(inst))
                return Mem.None;
            // Vector64 живёт как структура из одного длинного целого: аппаратных операций над ним в x64 нет.
            // Vector256 и Vector512 без AVX в базовом наборе — структуры из половин: их методы идут по телам из CoreLib.
            return type.GetElementSize().AsInt == 16 ? Mem.V128 : Mem.None;
        }

        private static TypeInfo Create(TypeDesc type)
        {
            var info = new TypeInfo { Type = type };
            if (type.IsVoid)
                return info;
            info.Mem = Primitive(type);
            if (info.Mem != Mem.None)
            {
                info.Ty = info.Mem.ToTy();
                info.Size = info.Align = info.Mem.Size();
                info.Leaves = [new Leaf { Mem = info.Mem }];
                info.SetGc();
                return info;
            }
            info.Size = type.GetElementSize().AsInt;
            info.Align = Math.Max(1, ((DefType)type).InstanceFieldAlignment.AsInt);
            Mem vector = VectorMem(type);
            if (vector != Mem.None)
            {
                info.Mem = vector;
                info.Ty = vector.ToTy();
                info.Leaves = [new Leaf { Mem = vector }];
                return info;
            }
            info.Ty = Ty.Struct;
            var leaves = new List<Leaf>();
            bool full = Collect((DefType)type, 0, leaves);
            leaves.Sort((x, y) => x.Offset - y.Offset);
            for (int i = 1; i < leaves.Count && full; i++)
                full = leaves[i].Offset >= leaves[i - 1].Offset + leaves[i - 1].Mem.Size();
            info.Leaves = [.. leaves];
            info.SetGc();
            // Дыры в структуре с явной раскладкой или заданным размером значимы: туда могли писать через указатель.
            int covered = 0;
            foreach (Leaf leaf in leaves)
                covered += leaf.Mem.Size();
            if (!full || leaves.Count > MaxLeaves || (covered != info.Size && SignificantPadding(type)))
                info.Leaves = null;

            SystemVStructClassificator.GetSystemVAmd64PassStructInRegisterDescriptor(type, out SYSTEMV_AMD64_CORINFO_STRUCT_REG_PASSING_DESCRIPTOR d);
            // Пустая структура после классификации не имеет ни одного восьмибайтника и в регистры не идёт.
            info.InRegs = d.passedInRegisters && d.eightByteCount > 0;
            info.EightBytes = d.eightByteCount;
            if (info.InRegs)
            {
                info.Reg0 = RegMem(d.eightByteClassifications0, d.eightByteSizes0);
                if (d.eightByteCount > 1)
                {
                    info.Reg1 = RegMem(d.eightByteClassifications1, d.eightByteSizes1);
                    info.Off1 = d.eightByteOffsets1;
                }
            }
            return info;
        }

        private static bool SignificantPadding(TypeDesc type)
        {
            if (type is MetadataType md && (md.IsExplicitLayout || (md.IsSequentialLayout && md.GetClassLayout().Size != 0)))
                return true;
            foreach (FieldDesc field in type.GetFields())
            {
                if (!field.IsStatic && Primitive(field.FieldType) == Mem.None && field.FieldType.IsValueType && VectorMem(field.FieldType) == Mem.None && SignificantPadding(field.FieldType))
                    return true;
            }
            return false;
        }

        private static Mem RegMem(SystemVClassificationType kind, int size) => kind switch
        {
            SystemVClassificationType.SystemVClassificationTypeIntegerReference => Mem.Ref,
            SystemVClassificationType.SystemVClassificationTypeIntegerByRef => Mem.ByRef,
            SystemVClassificationType.SystemVClassificationTypeSSE => size <= 4 ? Mem.F32 : Mem.F64,
            _ => size <= 4 ? Mem.I32 : Mem.I64,
        };

        private void SetGc()
        {
            var refs = new List<int>();
            var byrefs = new List<int>();
            // У объединений одно место могло попасть в список дважды.
            int last = -1;
            foreach (Leaf leaf in Leaves)
            {
                if (leaf.Offset != last && leaf.Mem == Mem.Ref)
                    refs.Add(last = leaf.Offset);
                else if (leaf.Offset != last && leaf.Mem == Mem.ByRef)
                    byrefs.Add(last = leaf.Offset);
            }
            GcRefs = [.. refs];
            GcByRefs = [.. byrefs];
        }

        // Ложь, если поля перекрываются по правилам типа: тогда структура остаётся в памяти.
        private static bool Collect(DefType type, int offset, List<Leaf> leaves)
        {
            bool clean = true;
            int start = leaves.Count;
            FieldDesc only = null;
            foreach (FieldDesc field in type.GetFields())
            {
                if (field.IsStatic)
                    continue;
                only = field;
                int at = offset + field.Offset.AsInt;
                Mem mem = Primitive(field.FieldType);
                if (mem == Mem.None)
                    mem = VectorMem(field.FieldType);
                if (mem != Mem.None)
                    leaves.Add(new Leaf { Offset = at, Mem = mem });
                else
                    clean &= Collect((DefType)field.FieldType, at, leaves);
            }
            if (only != null && type is MetadataType md && md.HasImpliedRepeatedFields())
            {
                int step = only.FieldType.GetElementSize().AsInt, size = type.GetElementSize().AsInt, count = leaves.Count - start;
                bool gc = false;
                for (int i = 0; i < count; i++)
                    gc |= leaves[start + i].Mem is Mem.Ref or Mem.ByRef;
                // Большие массивы без ссылок не перечисляются: разбирать их всё равно незачем.
                if (!gc && size / Math.Max(step, 1) * count > MaxLeaves)
                    return false;
                for (int at = step; at < size; at += step)
                {
                    for (int i = 0; i < count; i++)
                        leaves.Add(new Leaf { Offset = leaves[start + i].Offset + at, Mem = leaves[start + i].Mem });
                }
            }
            return clean;
        }
    }
}
