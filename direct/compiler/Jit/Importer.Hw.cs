// Векторные методы: Vector64/128, Vector<T>. Метод, которому здесь нет замены, вызывается как обычный:
// его тело в CoreLib считает то же самое половинами. Инструкции X86 — в Importer.X86.cs.
using System;

using Internal.JitInterface;
using Internal.TypeSystem;

namespace Sfah.Direct
{
    /// <summary>Тип элемента вектора. Порядок важен: по нему берутся столбцы таблиц.</summary>
    internal enum El : byte { I8, U8, I16, U16, I32, U32, I64, U64, F32, F64, None }

    internal static class Els
    {
        public static int Size(this El el) => el switch { El.I8 or El.U8 => 1, El.I16 or El.U16 => 2, El.I32 or El.U32 or El.F32 => 4, _ => 8 };
        public static bool IsFloat(this El el) => el is El.F32 or El.F64;
        public static bool IsUnsigned(this El el) => el is El.U8 or El.U16 or El.U32 or El.U64;
        public static Mem Mem(this El el) => el switch
        {
            El.I8 => Direct.Mem.I8, El.U8 => Direct.Mem.U8, El.I16 => Direct.Mem.I16, El.U16 => Direct.Mem.U16, El.I32 or El.U32 => Direct.Mem.I32,
            El.F32 => Direct.Mem.F32, El.F64 => Direct.Mem.F64, _ => Direct.Mem.I64,
        };

        public static El Of(TypeDesc type) => type.Category switch
        {
            TypeFlags.SByte => El.I8, TypeFlags.Byte => El.U8, TypeFlags.Int16 => El.I16, TypeFlags.UInt16 => El.U16, TypeFlags.Int32 => El.I32, TypeFlags.UInt32 => El.U32,
            TypeFlags.Int64 or TypeFlags.IntPtr => El.I64, TypeFlags.UInt64 or TypeFlags.UIntPtr => El.U64, TypeFlags.Single => El.F32, TypeFlags.Double => El.F64, _ => El.None,
        };
    }

    internal sealed unsafe partial class Importer
    {
        private bool HardwareIntrinsic(string ns, string type, string name, MethodDesc method, MethodDesc body)
        {
            int before = _sp;
            // Явные реализации интерфейса называются полным именем: ISimdVector<Vector128<T>,T>.Add.
            int dot = name.LastIndexOf('.');
            if (dot >= 0 && name.StartsWith("System.Runtime.Intrinsics.ISimdVector<", StringComparison.Ordinal))
                name = name[(dot + 1)..];
            if (ns == "System.Runtime.Intrinsics.X86" && name != "get_IsSupported" && !Allowed(method))
            {
                // Исключение ставится на месте вызова, а не в теле: у тела свои проверки аргументов, и стандартный генератор до них не доходит.
                NotHere();
                return true;
            }
            bool done = ns == "System.Runtime.Intrinsics.X86" ? X86(method, name)
                : ns is "System.Runtime.Intrinsics" or "System.Numerics" && (VectorQuery(ns, type, name, method) || VectorMethod(type, name, method));
            if (done || _abort != null)
                return true;
            if (_sp != before)
                throw new InvalidOperationException("стек сдвинут: " + method);
            // Проверки IsSupported подставляет ILC: ответ сразу или чтение того, что узнала среда при запуске.
            if (name != "get_IsSupported" && IsSelfRecursive(body))
                throw new NotSupportedYet("векторный метод " + type + "." + name);
            return false;
        }

        private static TypeDesc VectorArg(TypeDesc type) => type.HasInstantiation && type.Instantiation.Length == 1 ? type.Instantiation[0] : null;

        // Vector256 и Vector512 без AVX в базовом наборе живут структурами из двух половин, как их и видит стандартный генератор.
        private bool VectorQuery(string ns, string type, string name, MethodDesc method)
        {
            switch (name)
            {
                case "get_IsHardwareAccelerated":
                {
                    bool yes = type switch
                    {
                        "Vector128" => _ee.DIsInstructionSetSupported(InstructionSet.X64_X86Base, true),
                        "Vector" when ns == "System.Numerics" => VectorOfT(),
                        "Vector64" => false,
                        "Vector256" => _ee.DIsInstructionSetSupported(InstructionSet.X64_AVX2, true),
                        "Vector512" => _ee.DIsInstructionSetSupported(InstructionSet.X64_AVX512, true),
                        _ => throw new NotSupportedYet("векторный метод " + type + "." + name),
                    };
                    if (yes && type is "Vector256" or "Vector512")
                        throw new NotSupportedYet("базовый набор с AVX");
                    PushVal(Const(yes ? 1 : 0));
                    return true;
                }
                case "get_IsSupported" or "get_Count" when method.OwningType.HasInstantiation:
                {
                    TypeDesc of = method.OwningType.Instantiation[0];
                    if (of.IsCanonicalSubtype(CanonicalFormKind.Any))
                        return false;
                    El el = Els.Of(of);
                    if (name == "get_IsSupported")
                    {
                        PushVal(Const(el != El.None ? 1 : 0));
                        return true;
                    }
                    if (ns == "System.Numerics" && !VectorOfT())
                        throw new NotSupportedYet("размер Vector<T>");
                    // Для чужого типа элемента тело бросает исключение.
                    if (el == El.None)
                        return false;
                    PushVal(Const(TypeInfo.Of(method.OwningType).Size / el.Size()));
                    return true;
                }
            }
            return false;
        }

        // Размер Vector<T> мог не определиться при сборке: тогда ответа нет, и угадывать нельзя.
        private bool VectorOfT()
        {
            if (_ee.DIsInstructionSetSupported(InstructionSet.X64_VectorT256, true) || _ee.DIsInstructionSetSupported(InstructionSet.X64_VectorT512, true))
                throw new NotSupportedYet("Vector<T> длиннее 16 байт");
            return _ee.DIsInstructionSetSupported(InstructionSet.X64_VectorT128, true);
        }

        // ---------- Кирпичи ----------

        private static readonly SseOp[] s_add = [SseOp.Paddb, SseOp.Paddb, SseOp.Paddw, SseOp.Paddw, SseOp.Paddd, SseOp.Paddd, SseOp.Paddq, SseOp.Paddq, SseOp.Addps, SseOp.Addpd];
        private static readonly SseOp[] s_sub = [SseOp.Psubb, SseOp.Psubb, SseOp.Psubw, SseOp.Psubw, SseOp.Psubd, SseOp.Psubd, SseOp.Psubq, SseOp.Psubq, SseOp.Subps, SseOp.Subpd];
        private static readonly SseOp[] s_eq = [SseOp.Pcmpeqb, SseOp.Pcmpeqb, SseOp.Pcmpeqw, SseOp.Pcmpeqw, SseOp.Pcmpeqd, SseOp.Pcmpeqd, SseOp.Pcmpeqq, SseOp.Pcmpeqq];
        private static readonly SseOp[] s_gt = [SseOp.Pcmpgtb, 0, SseOp.Pcmpgtw, 0, SseOp.Pcmpgtd, 0, SseOp.Pcmpgtq, 0];
        private static readonly SseOp[] s_max = [SseOp.Pmaxsb, SseOp.Pmaxub, SseOp.Pmaxsw, SseOp.Pmaxuw, SseOp.Pmaxsd, SseOp.Pmaxud, 0, 0, SseOp.Maxps, SseOp.Maxpd];
        private static readonly SseOp[] s_min = [SseOp.Pminsb, SseOp.Pminub, SseOp.Pminsw, SseOp.Pminuw, SseOp.Pminsd, SseOp.Pminud, 0, 0, SseOp.Minps, SseOp.Minpd];
        private static readonly SseOp[] s_low = [SseOp.Punpcklbw, SseOp.Punpcklbw, SseOp.Punpcklwd, SseOp.Punpcklwd, SseOp.Punpckldq, SseOp.Punpckldq, SseOp.Punpcklqdq, SseOp.Punpcklqdq, SseOp.Unpcklps, SseOp.Unpcklpd];
        private static readonly SseOp[] s_high = [SseOp.Punpckhbw, SseOp.Punpckhbw, SseOp.Punpckhwd, SseOp.Punpckhwd, SseOp.Punpckhdq, SseOp.Punpckhdq, SseOp.Punpckhqdq, SseOp.Punpckhqdq, SseOp.Unpckhps, SseOp.Unpckhpd];

        private static bool Commutative(SseOp op) => op is SseOp.Paddb or SseOp.Paddw or SseOp.Paddd or SseOp.Paddq or SseOp.Addps or SseOp.Addpd or SseOp.Mulps or SseOp.Mulpd
            or SseOp.Pcmpeqb or SseOp.Pcmpeqw or SseOp.Pcmpeqd or SseOp.Pcmpeqq or SseOp.Pand or SseOp.Por or SseOp.Pxor
            or SseOp.Pmaxsb or SseOp.Pmaxub or SseOp.Pmaxsw or SseOp.Pmaxuw or SseOp.Pmaxsd or SseOp.Pmaxud or SseOp.Pminsb or SseOp.Pminub or SseOp.Pminsw or SseOp.Pminuw or SseOp.Pminsd or SseOp.Pminud
            or SseOp.Pmullw or SseOp.Pmulld or SseOp.Pmuludq or SseOp.Pmuldq or SseOp.Pmulhw or SseOp.Pmulhuw or SseOp.Pmaddwd
            or SseOp.Paddsb or SseOp.Paddsw or SseOp.Paddusb or SseOp.Paddusw or SseOp.Pavgb or SseOp.Pavgw or SseOp.Psadbw;

        private int HwIns(HwForm form, SseOp op, Ty ty, int a, int b = 0, int imm = -1, int extra = 0, bool commutes = false) =>
            Emit(Op.Hw, ty, a, b, imm: Hw.Pack(op, imm, commutes, extra), sub: (byte)form);

        private bool IsVec(int id, out VecConst value)
        {
            value = _f.Ins[id].Sym as VecConst;
            return _f.Ins[id].Op == Op.ConstV && _f.Ins[id].Ty == Ty.V128;
        }

        private int V2(SseOp op, int a, int b, int imm = -1)
        {
            if (IsVec(a, out VecConst x) && IsVec(b, out VecConst y))
            {
                (ulong al, ulong ah, ulong bl, ulong bh) = (x?.Low ?? 0, x?.High ?? 0, y?.Low ?? 0, y?.High ?? 0);
                switch (op)
                {
                    case SseOp.Pand: return ConstVec(al & bl, ah & bh);
                    case SseOp.Por: return ConstVec(al | bl, ah | bh);
                    case SseOp.Pxor: return ConstVec(al ^ bl, ah ^ bh);
                    case SseOp.Pandn: return ConstVec(~al & bl, ~ah & bh);
                }
            }
            bool commutes = imm < 0 && Commutative(op);
            // Константа справа читается прямо из памяти.
            if (commutes && _f.Ins[a].Op == Op.ConstV)
                (a, b) = (b, a);
            return HwIns(HwForm.Binary, op, Ty.V128, a, b, imm, commutes: commutes);
        }

        private int V1(SseOp op, int a, int imm = -1) => HwIns(HwForm.Unary, op, Ty.V128, a, imm: imm);
        private int VShift(SseOp op, int a, int count) => HwIns(HwForm.ShiftImm, op, Ty.V128, a, imm: count);
        private int ConstVec(ulong low, ulong high) => Emit(Op.ConstV, Ty.V128, sym: VecConst.Of(low, high));
        private int VecOf(byte[] bytes) => Emit(Op.ConstV, Ty.V128, sym: VecConst.Of(bytes));
        private int VZero() => ConstVec(0, 0);
        private int VOnes() => ConstVec(ulong.MaxValue, ulong.MaxValue);
        private int And(int a, int b) => V2(SseOp.Pand, a, b);
        private int Or(int a, int b) => V2(SseOp.Por, a, b);
        private int Xor(int a, int b) => V2(SseOp.Pxor, a, b);
        private int VNot(int a) => Xor(a, VOnes());

        /// <summary>Одно и то же число во всех элементах; bits — его двоичная запись.</summary>
        private int Fill(El el, ulong bits)
        {
            ulong wide = el.Size() switch { 1 => (byte)bits * 0x0101010101010101UL, 2 => (ushort)bits * 0x0001000100010001UL, 4 => (uint)bits * 0x0000000100000001UL, _ => bits };
            return ConstVec(wide, wide);
        }

        private static ulong SignBit(El el) => 1UL << (el.Size() * 8 - 1);

        private bool ConstBits(int id, El el, out ulong bits)
        {
            ref Ins i = ref _f.Ins[id];
            bits = (ulong)i.Imm;
            return i.Op == (el.IsFloat() ? Op.ConstF : Op.Const);
        }

        // Число в младшем элементе. clean: остальные обязаны быть нулевыми, иначе в них что угодно.
        private int FromScalar(El el, int value, bool clean)
        {
            if (ConstBits(value, el, out ulong bits))
                return ConstVec(el.Size() switch { 1 => (byte)bits, 2 => (ushort)bits, 4 => (uint)bits, _ => bits }, 0);
            switch (el)
            {
                case El.F32: return clean ? V1(SseOp.Insertps, HwIns(HwForm.Cast, 0, Ty.V128, value), 0x0E) : HwIns(HwForm.Cast, 0, Ty.V128, value);
                case El.F64: return clean ? V1(SseOp.Movq, HwIns(HwForm.Cast, 0, Ty.V128, value)) : HwIns(HwForm.Cast, 0, Ty.V128, value);
                case El.I64 or El.U64: return HwIns(HwForm.FromGpr, SseOp.Movd64, Ty.V128, value);
                case El.I8 or El.U8 when clean: value = Emit(Op.Zext8, Ty.I32, value); break;
                case El.I16 or El.U16 when clean: value = Emit(Op.Zext16, Ty.I32, value); break;
            }
            return HwIns(HwForm.FromGpr, SseOp.Movd32, Ty.V128, value);
        }

        private int Broadcast(El el, int value)
        {
            if (ConstBits(value, el, out ulong bits))
                return Fill(el, bits);
            int v = FromScalar(el, value, false);
            return el.Size() switch
            {
                1 => V2(SseOp.Pshufb, v, VZero()),
                2 => V1(SseOp.Pshufd, V1(SseOp.Pshuflw, v, 0), 0),
                4 => V1(SseOp.Pshufd, v, 0),
                _ => V1(SseOp.Pshufd, v, 0x44),
            };
        }

        /// <summary>Элемент с постоянным номером: число нужного вида.</summary>
        private int Element(El el, int v, int index)
        {
            switch (el)
            {
                case El.F32 or El.F64:
                    if (index != 0)
                        v = V1(SseOp.Pshufd, v, el == El.F64 ? 0xEE : index);
                    return HwIns(HwForm.Cast, 0, el == El.F32 ? Ty.F32 : Ty.F64, v);
                case El.I64 or El.U64:
                    return index == 0 ? HwIns(HwForm.ToGpr, SseOp.Movd64Mr, Ty.I64, v) : HwIns(HwForm.ToGpr, SseOp.Pextrq, Ty.I64, v, imm: index);
                case El.I32 or El.U32:
                    return index == 0 ? HwIns(HwForm.ToGpr, SseOp.Movd32Mr, Ty.I32, v) : HwIns(HwForm.ToGpr, SseOp.Pextrd, Ty.I32, v, imm: index);
            }
            bool small = el.Size() == 1;
            int id = HwIns(HwForm.ToGpr, small ? SseOp.Pextrb : SseOp.Pextrw, Ty.I32, v, imm: index);
            // Инструкция расширяет нулями.
            return el.IsUnsigned() ? id : Emit(small ? Op.Sext8 : Op.Sext16, Ty.I32, id);
        }

        private int Put(El el, int v, int index, int value)
        {
            switch (el)
            {
                case El.F32: return V2(SseOp.Insertps, v, HwIns(HwForm.Cast, 0, Ty.V128, value), index << 4);
                case El.F64:
                {
                    int x = HwIns(HwForm.Cast, 0, Ty.V128, value);
                    return index == 0 ? V2(SseOp.MovsdMerge, v, x) : V2(SseOp.Punpcklqdq, v, x);
                }
            }
            SseOp op = el.Size() switch { 1 => SseOp.Pinsrb, 2 => SseOp.Pinsrw, 4 => SseOp.Pinsrd, _ => SseOp.Pinsrq };
            return HwIns(HwForm.Insert, op, Ty.V128, v, value, index);
        }

        private int FromParts(El el, ReadOnlySpan<int> values)
        {
            Span<byte> known = stackalloc byte[16];
            known.Clear();
            int size = el.Size(), missing = 0;
            for (int k = 0; k < values.Length; k++)
            {
                if (!ConstBits(values[k], el, out ulong bits))
                {
                    missing++;
                    continue;
                }
                for (int b = 0; b < size; b++)
                    known[k * size + b] = (byte)(bits >> 8 * b);
            }
            int v = 0;
            if (missing != values.Length)
                v = Emit(Op.ConstV, Ty.V128, sym: VecConst.Of(known));
            for (int k = 0; k < values.Length; k++)
            {
                if (ConstBits(values[k], el, out _))
                    continue;
                v = v == 0 ? FromScalar(el, values[k], false) : Put(el, v, k, values[k]);
            }
            return v;
        }

        private int Shifted(El el, int v, int count, SseOp op, SseOp opI) =>
            IsConst(count, out long n) ? n == 0 ? v : VShift(opI, v, (int)n) : V2(op, v, HwIns(HwForm.FromGpr, SseOp.Movd32, Ty.V128, count));

        /// <summary>Сдвиг всех элементов. Число уже взято по модулю размера элемента.</summary>
        private int ShiftAll(El el, int v, int count, char kind)
        {
            int size = el.Size();
            if (kind == 'a' && size is 1 or 8)
            {
                // Арифметического сдвига байтов и длинных нет: логический, потом знак на новом месте.
                int sign = ShiftAll(el, Fill(el, SignBit(el)), count, 'r');
                if (IsConst(count, out long c))
                    sign = Fill(el, SignBit(el) >> (int)c);
                return V2(s_sub[(int)el], Xor(ShiftAll(el, v, count, 'r'), sign), sign);
            }
            if (size == 1)
            {
                int wide = ShiftAll(El.U16, v, count, kind);
                int keep = IsConst(count, out long c)
                    ? Fill(el, kind == 'l' ? 0xFFUL << (int)c : 0xFFUL >> (int)c)
                    : Broadcast(el, Emit(kind == 'l' ? Op.Shl : Op.Shr, Ty.I32, Const(0xFF), count));
                return And(wide, keep);
            }
            return (kind, size) switch
            {
                ('l', 2) => Shifted(el, v, count, SseOp.Psllw, SseOp.PsllwI),
                ('l', 4) => Shifted(el, v, count, SseOp.Pslld, SseOp.PslldI),
                ('l', _) => Shifted(el, v, count, SseOp.Psllq, SseOp.PsllqI),
                ('r', 2) => Shifted(el, v, count, SseOp.Psrlw, SseOp.PsrlwI),
                ('r', 4) => Shifted(el, v, count, SseOp.Psrld, SseOp.PsrldI),
                ('r', _) => Shifted(el, v, count, SseOp.Psrlq, SseOp.PsrlqI),
                (_, 2) => Shifted(el, v, count, SseOp.Psraw, SseOp.PsrawI),
                _ => Shifted(el, v, count, SseOp.Psrad, SseOp.PsradI),
            };
        }

        private int Times(El el, int a, int b)
        {
            switch (el)
            {
                case El.F32: return V2(SseOp.Mulps, a, b);
                case El.F64: return V2(SseOp.Mulpd, a, b);
                case El.I32 or El.U32: return V2(SseOp.Pmulld, a, b);
                case El.I16 or El.U16: return V2(SseOp.Pmullw, a, b);
                case El.I8 or El.U8:
                {
                    int even = And(V2(SseOp.Pmullw, a, b), Fill(El.U16, 0x00FF));
                    int odd = V2(SseOp.Pmullw, VShift(SseOp.PsrlwI, a, 8), VShift(SseOp.PsrlwI, b, 8));
                    return Or(even, VShift(SseOp.PsllwI, odd, 8));
                }
                default:
                {
                    int low = V2(SseOp.Pmuludq, a, b);
                    int cross = V2(SseOp.Paddq, V2(SseOp.Pmuludq, VShift(SseOp.PsrlqI, a, 32), b), V2(SseOp.Pmuludq, a, VShift(SseOp.PsrlqI, b, 32)));
                    return V2(SseOp.Paddq, low, VShift(SseOp.PsllqI, cross, 32));
                }
            }
        }

        // Виды cmpps: 0 =, 1 <, 2 <=, 3 есть NaN, 4 !=, 5 !<, 6 !<=, 7 нет NaN.
        private int FCmp(El el, int a, int b, int kind) => V2(el == El.F32 ? SseOp.Cmpps : SseOp.Cmppd, a, b, kind);

        private int VEq(El el, int a, int b) => el.IsFloat() ? FCmp(el, a, b, 0) : V2(s_eq[(int)el], a, b);

        private int VGt(El el, int a, int b)
        {
            if (el.IsFloat())
                return FCmp(el, b, a, 1);
            if (!el.IsUnsigned())
                return V2(s_gt[(int)el], a, b);
            if (el != El.U64)
                return VNot(VEq(el, V2(s_min[(int)el], a, b), a));
            int bias = Fill(el, SignBit(el));
            return V2(SseOp.Pcmpgtq, Xor(a, bias), Xor(b, bias));
        }

        private int VGe(El el, int a, int b)
        {
            if (el.IsFloat())
                return FCmp(el, b, a, 2);
            if (el.IsUnsigned() && el != El.U64)
                return VEq(el, V2(s_max[(int)el], a, b), a);
            return VNot(VGt(el, b, a));
        }

        private int VSelect(int mask, int yes, int no) => Or(And(mask, yes), V2(SseOp.Pandn, mask, no));

        private int VMinMax(El el, int a, int b, bool max)
        {
            SseOp op = (max ? s_max : s_min)[(int)el];
            if (op != 0)
                return V2(op, a, b);
            int gt = VGt(el, a, b);
            return max ? VSelect(gt, a, b) : VSelect(gt, b, a);
        }

        /// <summary>По биту на элемент из старших битов.</summary>
        private int MaskBits(El el, int v)
        {
            switch (el.Size())
            {
                case 1: return HwIns(HwForm.ToGpr, SseOp.Pmovmskb, Ty.I32, v);
                case 2: return HwIns(HwForm.ToGpr, SseOp.Pmovmskb, Ty.I32, V2(SseOp.Packsswb, v, VZero()));
                case 4: return HwIns(HwForm.ToGpr, SseOp.Movmskps, Ty.I32, v);
                default: return HwIns(HwForm.ToGpr, SseOp.Movmskpd, Ty.I32, v);
            }
        }

        // Ответ сравнения целиком: маска, где каждый элемент — нули или единицы.
        private int AllOf(int mask) => Cmp(Cond.Eq, HwIns(HwForm.ToGpr, SseOp.Pmovmskb, Ty.I32, mask), Const(0xFFFF));
        private int AnyOf(int mask) => Cmp(Cond.Ne, HwIns(HwForm.ToGpr, SseOp.Pmovmskb, Ty.I32, mask), Const(0));

        private int VNegate(El el, int v) => el.IsFloat() ? Xor(v, Fill(el, SignBit(el))) : V2(s_sub[(int)el], VZero(), v);

        private int VAbs(El el, int v)
        {
            if (el.IsUnsigned())
                return v;
            switch (el)
            {
                case El.I8: return V1(SseOp.Pabsb, v);
                case El.I16: return V1(SseOp.Pabsw, v);
                case El.I32: return V1(SseOp.Pabsd, v);
                case El.I64:
                {
                    int sign = V2(SseOp.Pcmpgtq, VZero(), v);
                    return V2(SseOp.Psubq, Xor(v, sign), sign);
                }
                default: return And(v, Fill(el, SignBit(el) - 1));
            }
        }

        private int Total(El el, int v)
        {
            switch (el)
            {
                case El.I8 or El.U8:
                {
                    int sums = V2(SseOp.Psadbw, v, VZero());
                    return Extend(Narrow(Element(El.I64, V2(SseOp.Paddq, sums, V1(SseOp.Pshufd, sums, 0xEE)), 0)), el.Mem());
                }
                case El.I16 or El.U16:
                    return Extend(Total(El.I32, V2(SseOp.Pmaddwd, v, Fill(El.I16, 1))), el.Mem());
                case El.I32 or El.U32:
                    v = V2(SseOp.Paddd, v, V1(SseOp.Pshufd, v, 0x4E));
                    return Element(el, V2(SseOp.Paddd, v, V1(SseOp.Pshufd, v, 0xB1)), 0);
                case El.I64 or El.U64:
                    return Element(el, V2(SseOp.Paddq, v, V1(SseOp.Pshufd, v, 0xEE)), 0);
                case El.F32:
                    // Порядок сложения задан: (0 + 1) + (2 + 3).
                    v = V2(SseOp.Addps, v, V1(SseOp.Pshufd, v, 0xB1));
                    return Element(el, V2(SseOp.Addps, v, V1(SseOp.Pshufd, v, 0xEE)), 0);
                default:
                    return Element(el, V2(SseOp.Addpd, v, V1(SseOp.Pshufd, v, 0xEE)), 0);
            }
        }

        private int VWiden(El el, int v, bool upper)
        {
            if (upper)
                v = V1(SseOp.Pshufd, v, 0xEE);
            return V1(el switch
            {
                El.I8 => SseOp.Pmovsxbw, El.U8 => SseOp.Pmovzxbw, El.I16 => SseOp.Pmovsxwd, El.U16 => SseOp.Pmovzxwd, El.I32 => SseOp.Pmovsxdq, El.U32 => SseOp.Pmovzxdq,
                _ => SseOp.Cvtps2pd,
            }, v);
        }

        private int VNarrow(El el, int a, int b) => el switch
        {
            El.I16 or El.U16 => V2(SseOp.Packuswb, And(a, Fill(El.U16, 0x00FF)), And(b, Fill(El.U16, 0x00FF))),
            El.I32 or El.U32 => V2(SseOp.Packusdw, And(a, Fill(El.U32, 0xFFFF)), And(b, Fill(El.U32, 0xFFFF))),
            El.F64 => V2(SseOp.Punpcklqdq, V1(SseOp.Cvtpd2ps, a), V1(SseOp.Cvtpd2ps, b)),
            _ => V2(SseOp.Shufps, a, b, 0x88),
        };

        private int VNarrowSaturate(El el, int a, int b)
        {
            switch (el)
            {
                case El.I16: return V2(SseOp.Packsswb, a, b);
                case El.I32: return V2(SseOp.Packssdw, a, b);
                case El.F64: return VNarrow(el, a, b);
                case El.I64:
                {
                    int lo = Fill(el, unchecked((ulong)int.MinValue)), hi = Fill(el, int.MaxValue);
                    a = VMinMax(el, VMinMax(el, a, lo, true), hi, false);
                    b = VMinMax(el, VMinMax(el, b, lo, true), hi, false);
                    return VNarrow(el, a, b);
                }
                default:
                {
                    int top = Fill(el, el switch { El.U16 => byte.MaxValue, El.U32 => ushort.MaxValue, _ => uint.MaxValue });
                    return VNarrow(el, VMinMax(el, a, top, false), VMinMax(el, b, top, false));
                }
            }
        }

        // cvttps2dq отвечает 0x80000000 на всё, что не поместилось: NaN должен дать 0, большие — int.MaxValue.
        private int VToInt32(int v)
        {
            int raw = And(V1(SseOp.Cvttps2dq, v), FCmp(El.F32, v, v, 7));
            return Xor(raw, FCmp(El.F32, Fill(El.F32, 0x4F000000), v, 2));
        }

        // ---------- Vector64 ----------

        /// <summary>Снимает Vector64: восемь байт одним числом.</summary>
        private int Pop64()
        {
            Slot slot = PopSlot();
            if (slot.Kind == SlotKind.Struct)
                return Load(Mem.I64, StructAddr(slot), flags: InsFlags.NonFaulting);
            return _f.Ins[slot.Val].Ty == Ty.F64 ? Emit(Op.Bits, Ty.I64, slot.Val) : Coerce(slot.Val, Ty.I64);
        }

        private void Push64(int value, TypeInfo type)
        {
            int var = NewTemp(type);
            Store(Mem.I64, AddrOf(var), value, flags: InsFlags.NonFaulting);
            Push(StructSlot(var, type, true));
        }

        private static bool Is64(TypeDesc type) => TypeInfo.Of(type) is { IsStruct: true, Size: 8 } && type.IsIntrinsic && type.HasInstantiation && VectorArg(type) is { } of && Els.Of(of) != El.None;

        private static bool Is128(TypeDesc type, out El el)
        {
            el = El.None;
            if (TypeInfo.Of(type).Ty != Ty.V128)
                return false;
            el = Els.Of(type.Instantiation[0]);
            return el != El.None;
        }

        // ---------- Методы ----------

        /// <summary>Адрес для чтения или записи: указатель или ссылка и, если есть, номер элемента.</summary>
        private (int Addr, int Index, byte Scale) VecAddress(bool indexed, El el)
        {
            int index = indexed ? ToNative(PopVal(), false) : 0;
            int at = PopVal();
            return (at, index, indexed ? (byte)el.Size() : (byte)0);
        }

        private int LoadVec(in (int Addr, int Index, byte Scale) at, InsFlags flags = 0) => Emit(Op.Load, Ty.V128, at.Addr, at.Index, sub: (byte)Mem.V128, scale: at.Scale, flags: flags);

        private void StoreVec(in (int Addr, int Index, byte Scale) at, int value, InsFlags flags = 0)
        {
            SaveExposed();
            Emit(Op.Store, Ty.Void, at.Addr, at.Index, value, sub: (byte)Mem.V128, scale: at.Scale, flags: flags);
        }

        private bool VectorMethod(string type, string name, MethodDesc method)
        {
            MethodSignature sig = method.Signature;
            if (!sig.IsStatic || type is not ("Vector128" or "Vector128`1" or "Vector" or "Vector`1"))
                return false;
            int count = sig.Length;
            TypeInfo ret = TypeInfo.Of(sig.ReturnType);
            bool wide = Is128(sig.ReturnType, out El to);
            if (count == 0)
                return wide && VectorConstant(name, to, ret);
            bool first = Is128(sig[0], out El el);
            // Все векторы метода должны быть теми, что мы умеем держать в регистре.
            for (int k = 0; k < count; k++)
            {
                TypeInfo t = TypeInfo.Of(sig[k]);
                if (t.Ty.IsVector() && !Is128(sig[k], out _))
                    return false;
            }
            if (ret.Ty.IsVector() && !wide)
                return false;
            if (first)
                return OverVector(name, sig, count, el, to, wide, ret);
            return MakeVector(name, sig, count, to, wide, ret);
        }

        private bool VectorConstant(string name, El el, TypeInfo ret)
        {
            int id;
            switch (name)
            {
                case "get_Zero": id = VZero(); break;
                case "get_AllBitsSet": id = VOnes(); break;
                case "get_One":
                    id = Fill(el, el == El.F32 ? BitConverter.SingleToUInt32Bits(1) : el == El.F64 ? BitConverter.DoubleToUInt64Bits(1) : 1);
                    break;
                case "get_Indices":
                {
                    Span<byte> bytes = stackalloc byte[16];
                    for (int k = 0; k < 16 / el.Size(); k++)
                    {
                        ulong bits = el == El.F32 ? BitConverter.SingleToUInt32Bits(k) : el == El.F64 ? BitConverter.DoubleToUInt64Bits(k) : (ulong)k;
                        for (int b = 0; b < el.Size(); b++)
                            bytes[k * el.Size() + b] = (byte)(bits >> 8 * b);
                    }
                    id = Emit(Op.ConstV, Ty.V128, sym: VecConst.Of(bytes));
                    break;
                }
                default: return false;
            }
            Push(id, ret);
            return true;
        }

        // Первый аргумент не вектор: создание и чтение из памяти.
        private bool MakeVector(string name, MethodSignature sig, int count, El el, bool wide, TypeInfo ret)
        {
            if (!wide)
                return false;
            switch (name)
            {
                case "Create" or "CreateScalar" or "CreateScalarUnsafe" when Els.Of(sig[0]) == el:
                {
                    if (count == 1)
                    {
                        int value = Coerce(PopVal(), el.Mem().ToTy());
                        Push(name == "Create" ? Broadcast(el, value) : FromScalar(el, value, name == "CreateScalar"), ret);
                        return true;
                    }
                    if (count != 16 / el.Size() || name != "Create")
                        return false;
                    Span<int> values = stackalloc int[count];
                    for (int k = count - 1; k >= 0; k--)
                        values[k] = Coerce(PopVal(), el.Mem().ToTy());
                    Push(FromParts(el, values), ret);
                    return true;
                }
                case "Create" when count == 2 && Is64(sig[0]) && Is64(sig[1]):
                {
                    int high = Pop64(), low = Pop64();
                    Push(FromParts(El.I64, [low, high]), ret);
                    return true;
                }
                case "Create" when count == 1 && Is64(sig[0]):
                    Push(Broadcast(El.I64, Pop64()), ret);
                    return true;
                case "Load" or "LoadUnsafe" or "LoadAligned" or "LoadAlignedNonTemporal":
                    if (sig[0] is not ParameterizedType { ParameterType: { } of } || Els.Of(of) != el || (sig[0].IsByRef != (name == "LoadUnsafe")) || (count == 2 && Els.Of(sig[1]) != El.U64) || count > 2)
                        return false;
                    Push(LoadVec(VecAddress(count == 2, el), name.StartsWith("LoadAligned", StringComparison.Ordinal) ? InsFlags.Aligned : 0), ret);
                    return true;
            }
            return false;
        }

        private bool OverVector(string name, MethodSignature sig, int count, El el, El to, bool wide, TypeInfo ret)
        {
            bool second = count > 1 && Is128(sig[1], out El el2) && el2 == el;
            bool same = second && wide;
            if (count == 1 && wide && name.StartsWith("As", StringComparison.Ordinal))
            {
                Push(PopVal(), ret);
                return true;
            }
            switch (name)
            {
                // ---------- Два вектора ----------
                case "op_Addition" or "Add" when same: return Two(ret, (a, b) => V2(s_add[(int)el], a, b));
                case "op_Subtraction" or "Subtract" when same: return Two(ret, (a, b) => V2(s_sub[(int)el], a, b));
                case "op_Multiply" or "Multiply" when same: return Two(ret, (a, b) => Times(el, a, b));
                case "op_Multiply" or "Multiply" when count == 2 && wide && Els.Of(sig[1]) == el:
                {
                    int by = Broadcast(el, Coerce(PopVal(), el.Mem().ToTy())), v = PopVal();
                    Push(Times(el, v, by), ret);
                    return true;
                }
                case "op_Division" or "Divide" when el.IsFloat() && same: return Two(ret, (a, b) => V2(el == El.F32 ? SseOp.Divps : SseOp.Divpd, a, b));
                case "op_Division" or "Divide" when el.IsFloat() && count == 2 && wide && Els.Of(sig[1]) == el:
                {
                    int by = Broadcast(el, Coerce(PopVal(), el.Mem().ToTy())), v = PopVal();
                    Push(V2(el == El.F32 ? SseOp.Divps : SseOp.Divpd, v, by), ret);
                    return true;
                }
                case "op_BitwiseAnd" or "BitwiseAnd" when same: return Two(ret, And);
                case "op_BitwiseOr" or "BitwiseOr" when same: return Two(ret, Or);
                case "op_ExclusiveOr" or "Xor" when same: return Two(ret, Xor);
                case "AndNot" when same: return Two(ret, (a, b) => V2(SseOp.Pandn, b, a));
                case "AddSaturate" when same && el.IsFloat(): return Two(ret, (a, b) => V2(s_add[(int)el], a, b));
                case "SubtractSaturate" when same && el.IsFloat(): return Two(ret, (a, b) => V2(s_sub[(int)el], a, b));
                case "AddSaturate" when same && el.Size() < 4:
                    return Two(ret, (a, b) => V2(el switch { El.I8 => SseOp.Paddsb, El.U8 => SseOp.Paddusb, El.I16 => SseOp.Paddsw, _ => SseOp.Paddusw }, a, b));
                case "SubtractSaturate" when same && el.Size() < 4:
                    return Two(ret, (a, b) => V2(el switch { El.I8 => SseOp.Psubsb, El.U8 => SseOp.Psubusb, El.I16 => SseOp.Psubsw, _ => SseOp.Psubusw }, a, b));
                case "Max" or "MaxNumber" or "Min" or "MinNumber" when same && !el.IsFloat(): return Two(ret, (a, b) => VMinMax(el, a, b, name[1] == 'a'));
                case "MaxNative" or "MinNative" when same: return Two(ret, (a, b) => VMinMax(el, a, b, name[1] == 'a'));
                case "ZipLower" when same: return Two(ret, (a, b) => V2(s_low[(int)el], a, b));
                case "ZipUpper" when same: return Two(ret, (a, b) => V2(s_high[(int)el], a, b));
                case "ConcatLowerLower" when same: return Two(ret, (a, b) => V2(SseOp.Punpcklqdq, a, b));
                case "ConcatUpperUpper" when same: return Two(ret, (a, b) => V2(SseOp.Punpckhqdq, a, b));
                case "ConcatLowerUpper" when same: return Two(ret, (a, b) => V2(SseOp.Shufpd, a, b, 2));
                case "ConcatUpperLower" when same: return Two(ret, (a, b) => V2(SseOp.Shufpd, a, b, 1));
                case "Narrow" when same && el.Size() > 1: return Two(ret, (a, b) => VNarrow(el, a, b));
                case "NarrowWithSaturation" when same && el.Size() > 1: return Two(ret, (a, b) => VNarrowSaturate(el, a, b));

                // ---------- Сравнения ----------
                case "Equals" when same: return Two(ret, (a, b) => VEq(el, a, b));
                case "GreaterThan" when same: return Two(ret, (a, b) => VGt(el, a, b));
                case "GreaterThanOrEqual" when same: return Two(ret, (a, b) => VGe(el, a, b));
                case "LessThan" when same: return Two(ret, (a, b) => VGt(el, b, a));
                case "LessThanOrEqual" when same: return Two(ret, (a, b) => VGe(el, b, a));
                case "op_Equality" or "EqualsAll" when second: return Two(ret, (a, b) => AllOf(VEq(el, a, b)));
                case "op_Inequality" when second: return Two(ret, (a, b) => Cmp(Cond.Eq, AllOf(VEq(el, a, b)), Const(0)));
                case "EqualsAny" when second: return Two(ret, (a, b) => AnyOf(VEq(el, a, b)));
                case "GreaterThanAll" when second: return Two(ret, (a, b) => AllOf(VGt(el, a, b)));
                case "GreaterThanAny" when second: return Two(ret, (a, b) => AnyOf(VGt(el, a, b)));
                case "GreaterThanOrEqualAll" when second: return Two(ret, (a, b) => AllOf(VGe(el, a, b)));
                case "GreaterThanOrEqualAny" when second: return Two(ret, (a, b) => AnyOf(VGe(el, a, b)));
                case "LessThanAll" when second: return Two(ret, (a, b) => AllOf(VGt(el, b, a)));
                case "LessThanAny" when second: return Two(ret, (a, b) => AnyOf(VGt(el, b, a)));
                case "LessThanOrEqualAll" when second: return Two(ret, (a, b) => AllOf(VGe(el, b, a)));
                case "LessThanOrEqualAny" when second: return Two(ret, (a, b) => AnyOf(VGe(el, b, a)));

                // ---------- Один вектор ----------
                case "op_OnesComplement" or "OnesComplement" when wide: return One(ret, VNot);
                case "op_UnaryNegation" or "Negate" when wide: return One(ret, v => VNegate(el, v));
                case "op_UnaryPlus" when wide: return One(ret, v => v);
                case "Abs" when wide: return One(ret, v => VAbs(el, v));
                case "Sqrt" when wide && el.IsFloat(): return One(ret, v => V1(el == El.F32 ? SseOp.Sqrtps : SseOp.Sqrtpd, v));
                case "Floor" or "Ceiling" or "Truncate" or "Round" when wide && el.IsFloat() && count == 1:
                    return One(ret, v => V1(el == El.F32 ? SseOp.Roundps : SseOp.Roundpd, v, name switch { "Floor" => 9, "Ceiling" => 10, "Truncate" => 11, _ => 8 }));
                case "WidenLower" when wide && el.Size() < 8: return One(ret, v => VWiden(el, v, false));
                case "WidenUpper" when wide && el.Size() < 8: return One(ret, v => VWiden(el, v, true));
                case "ConvertToSingle" when wide && el == El.I32: return One(ret, v => V1(SseOp.Cvtdq2ps, v));
                case "ConvertToInt32" when wide && el == El.F32: return One(ret, VToInt32);
                case "ConvertToInt32Native" when wide && el == El.F32: return One(ret, v => V1(SseOp.Cvttps2dq, v));
                case "ExtractMostSignificantBits" when count == 1: return One(ret, v => MaskBits(el, v));
                case "ToScalar" when count == 1: return One(ret, v => Element(el, v, 0));
                case "Sum" when count == 1: return One(ret, v => Total(el, v));
                case "GetLower" or "GetUpper" when Is64(sig.ReturnType):
                    Push64(Element(El.I64, PopVal(), name == "GetUpper" ? 1 : 0), ret);
                    return true;

                // ---------- Части ----------
                case "GetElement" when count == 2 && IsConst(Top().Val, out long index) && Top().Kind == SlotKind.Value && index >= 0 && index < 16 / el.Size():
                    Pop();
                    return One(ret, v => Element(el, v, (int)index));
                case "WithElement" when count == 3 && Top(1).Kind == SlotKind.Value && IsConst(Top(1).Val, out long index) && index >= 0 && index < 16 / el.Size():
                {
                    int value = Coerce(PopVal(), el.Mem().ToTy());
                    Pop();
                    return One(ret, v => Put(el, v, (int)index, value));
                }
                case "WithLower" or "WithUpper" when count == 2 && Is64(sig[1]):
                {
                    int part = Pop64();
                    return One(ret, v => Put(El.I64, v, name == "WithUpper" ? 1 : 0, part));
                }

                // ---------- Сдвиги ----------
                case "op_LeftShift" or "ShiftLeft" or "op_RightShift" or "ShiftRightArithmetic" or "op_UnsignedRightShift" or "ShiftRightLogical" when count == 2 && Els.Of(sig[1]) == El.I32 && !el.IsFloat() && wide:
                {
                    int by = Bin(Op.And, Ty.I32, Narrow(PopVal()), Const(el.Size() * 8 - 1));
                    char kind = name is "op_LeftShift" or "ShiftLeft" ? 'l' : name is "op_RightShift" or "ShiftRightArithmetic" && !el.IsUnsigned() ? 'a' : 'r';
                    return One(ret, v => ShiftAll(el, v, by, kind));
                }

                // ---------- Три вектора ----------
                case "ConditionalSelect" when count == 3 && wide && Is128(sig[1], out _) && Is128(sig[2], out _):
                {
                    int no = PopVal(), yes = PopVal(), mask = PopVal();
                    Push(VSelect(mask, yes, no), ret);
                    return true;
                }
                case "MultiplyAddEstimate" when count == 3 && same && Is128(sig[2], out _):
                {
                    if (_ee.DIsInstructionSetSupported(InstructionSet.X64_AVX2, true))
                        throw new NotSupportedYet("MultiplyAddEstimate с FMA");
                    int c = PopVal(), b = PopVal(), a = PopVal();
                    Push(V2(s_add[(int)el], Times(el, a, b), c), ret);
                    return true;
                }

                // ---------- Перестановки ----------
                case "Shuffle" or "ShuffleNative" when count == 2 && wide && Is128(sig[1], out _): return ShuffleVec(name, el, ret);

                // ---------- Запись ----------
                case "Store" or "StoreUnsafe" or "StoreAligned" or "StoreAlignedNonTemporal":
                {
                    if (count is not (2 or 3) || sig[1] is not ParameterizedType { ParameterType: { } of } || Els.Of(of) != el || (sig[1].IsByRef != (name == "StoreUnsafe")) || (count == 3 && Els.Of(sig[2]) != El.U64))
                        return false;
                    var at = VecAddress(count == 3, el);
                    StoreVec(at, PopVal(), name.StartsWith("StoreAligned", StringComparison.Ordinal) ? InsFlags.Aligned : 0);
                    return true;
                }
            }
            return false;
        }

        private bool ShuffleVec(string name, El el, TypeInfo ret)
        {
            int indices = Top().Val, size = el.Size();
            if (!IsVec(indices, out VecConst known))
            {
                int by = PopVal(), v = PopVal();
                if (size != 1)
                {
                    // Номер элемента превращается в номера его байт, лишние старшие биты при этом теряются.
                    var low = new byte[16];
                    var add = new byte[16];
                    for (int k = 0; k < 16; k++)
                        (low[k], add[k]) = ((byte)(k & -size), (byte)(k & size - 1));
                    int at = VShift(size == 2 ? SseOp.PsllwI : size == 4 ? SseOp.PslldI : SseOp.PsllqI, by, size == 2 ? 1 : size == 4 ? 2 : 3);
                    at = Or(V2(SseOp.Pshufb, at, VecOf(low)), VecOf(add));
                    int moved = V2(SseOp.Pshufb, v, at);
                    if (name == "Shuffle")
                    {
                        El whole = size == 2 ? El.U16 : size == 4 ? El.U32 : El.U64;
                        moved = And(moved, VGt(whole, Fill(whole, (ulong)(16 / size)), by));
                    }
                    Push(moved, ret);
                    return true;
                }
                // pshufb смотрит на бит 7 и младшие четыре: номера от 16 до 127 надо обнулить самим.
                if (name == "Shuffle")
                    by = Or(by, V2(SseOp.Pcmpgtb, by, Fill(El.I8, 15)));
                Push(V2(SseOp.Pshufb, v, by), ret);
                return true;
            }
            Span<byte> bytes = stackalloc byte[16];
            bytes.Clear();
            known?.CopyTo(bytes);
            int imm = 0, n = 16 / size;
            bool inside = true;
            Span<byte> mask = stackalloc byte[16];
            for (int k = 0; k < n; k++)
            {
                ulong index = 0;
                for (int b = size - 1; b >= 0; b--)
                    index = index << 8 | bytes[k * size + b];
                bool ok = index < (ulong)n;
                inside &= ok;
                imm |= (int)(index & 3) << 2 * k;
                for (int b = 0; b < size; b++)
                    mask[k * size + b] = ok ? (byte)((int)index * size + b) : (byte)0x80;
            }
            // За пределами вектора ShuffleNative отвечает тем, что дадут инструкции для переменных номеров.
            if (!inside && name == "ShuffleNative")
            {
                for (int k = 0; k < 16; k++)
                    mask[k] = size == 1 ? bytes[k] : (byte)(bytes[k & -size] * size | k & size - 1);
            }
            Pop();
            int from = PopVal();
            if (inside && size == 4)
                Push(V1(SseOp.Pshufd, from, imm), ret);
            else if (inside && size == 8)
                Push(V1(SseOp.Pshufd, from, ((imm & 1) != 0 ? 0xE : 0x4) | ((imm & 4) != 0 ? 0xE0 : 0x40)), ret);
            else
                Push(V2(SseOp.Pshufb, from, Emit(Op.ConstV, Ty.V128, sym: VecConst.Of(mask))), ret);
            return true;
        }

        private bool One(TypeInfo ret, Func<int, int> make)
        {
            Push(make(PopVal()), ret);
            return true;
        }

        private bool Two(TypeInfo ret, Func<int, int, int> make)
        {
            int b = PopVal(), a = PopVal();
            Push(make(a, b), ret);
            return true;
        }
    }
}
