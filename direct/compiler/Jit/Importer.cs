// Чтение IL: блоки, стек вычислений, области исключений. Встраивание идёт здесь же: тело вызываемого метода
// читается сразу в блоки вызывающего.
using System;
using System.Collections.Generic;

using ILCompiler;
using ILCompiler.DependencyAnalysis;

using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;

namespace Sfah.Direct
{
    internal enum SlotKind : byte { Value, Struct, TypeOf, MethodPtr, TypeHandle }

    /// <summary>Значение на стеке вычислений.</summary>
    internal struct Slot
    {
        /// <summary>Номер инструкции, для Struct — номер переменной.</summary>
        public int Val;
        public int Off;
        public TypeInfo T;
        /// <summary>Что известно о классе ссылки. Exact — ровно этот класс, а не наследник.</summary>
        public TypeDesc Cls;
        public bool Exact;
        /// <summary>Переменная создана ради этого значения, больше её никто не меняет.</summary>
        public bool Owned;
        public SlotKind Kind;
        public object Extra;
    }

    /// <summary>Токен, по которому собирается делегат.</summary>
    internal sealed unsafe class MethodToken
    {
        public CORINFO_RESOLVED_TOKEN Token;
        public int Constraint;
    }

    /// <summary>Тело метода, которое сейчас читается: сам метод или встроенный.</summary>
    /// <summary>Что видно по одному телу IL, кто бы его ни вызывал. Мелкие методы встраивают тысячи раз, поэтому одно на все потоки и не меняется.</summary>
    internal sealed class Shape
    {
        public MethodDesc Method;
        public byte[] Code;
        public ILExceptionRegion[] Regions;
        public TypeInfo[] LocalTypes, ArgTypes;
        public TypeInfo Ret;
        public bool InitLocals, Loops;
        public bool[] Pinned, LocalAddr, ArgAddr, ArgStored, Leader;
        public int[] LocalStores;
        /// <summary>Участки IL, замкнутые переходами назад.</summary>
        public System.Collections.Generic.List<(int From, int To)> Cycles;
    }

    internal sealed unsafe class Frame
    {
        public Frame Parent;
        public int Depth;
        public MethodDesc Method;
        public MethodIL IL;
        public Shape Shape;
        public byte[] Code;
        public ILExceptionRegion[] Regions;
        public CORINFO_CONTEXT_STRUCT* Context;
        public CORINFO_MODULE_STRUCT_* Scope;
        public bool HasEh => Regions.Length != 0;
        public int[] Locals;
        public TypeInfo[] LocalTypes => Shape.LocalTypes;
        public Slot[] Args;
        public int[] ArgVars;
        public TypeInfo[] ArgTypes => Shape.ArgTypes;
        public bool[] LocalAddr => Shape.LocalAddr;
        public bool[] ArgAddr => Shape.ArgAddr;
        public bool[] ArgStored => Shape.ArgStored;
        public bool[] Leader => Shape.Leader;
        public int[] LocalStores => Shape.LocalStores;
        public bool InitLocals => Shape.InitLocals;
        /// <summary>Встроен в цикл вызывающего.</summary>
        public bool Repeated;

        public bool InCycle(int il)
        {
            if (Shape.Cycles is { } cycles)
            {
                foreach ((int from, int to) in cycles)
                {
                    if (il >= from && il <= to)
                        return true;
                }
            }
            return Repeated;
        }
        public TypeInfo Ret => Shape.Ret;
        // Для встроенного: куда идти после return и где результат.
        public Block RetBlock;
        public int RetVar = -1, Rets;
        public Slot RetSlot;
        public bool SingleRet;
        /// <summary>Сам вызов стоял прямо перед ret, и всё вокруг тоже.</summary>
        public bool TailSite;
        public Zone Root;
        // Блоки читаются по порядку IL: к слиянию обычно уже пройдены все входы, и класс значения на стеке известен.
        public readonly PriorityQueue<BlockWork, int> Work = new();
        public TypeDesc Constraint;
    }

    /// <summary>Участок IL с собственной копией блоков: метод целиком или обработчик finally, повторённый на обычном пути.</summary>
    internal sealed class Zone
    {
        public Zone Parent;
        public int Start, End;
        /// <summary>Номер области IL, чей обработчик здесь повторён, -1 — весь метод.</summary>
        public int Clause = -1;
        public BlockWork[] BlockAt;
        /// <summary>Номера в Func.Eh для областей IL внутри участка, -1 — ещё не создана.</summary>
        public int[] ClauseMap;
        /// <summary>Самые внутренние области вокруг участка.</summary>
        public int Try = -1, Handler = -1;
        public bool InFilter;
        public Block Next;
        public Dictionary<(int, int), BlockWork> Clones;
    }

    /// <summary>Место стека на входе в блок: тип, общий для всех входов (Void — любой), и можно ли верить классу первого.</summary>
    internal readonly record struct Joint(Ty Ty, bool NoClass);

    /// <summary>
    /// Таблицы Zone.BlockAt: ячейка на байт IL, почти все пустые. Своя таблица у каждого встроенного метода занимала шестую часть памяти генератора,
    /// поэтому они служат снова. После ошибки разбора таблица не возвращается, и вместо неё появится новая.
    /// </summary>
    internal static class BlockTables
    {
        [ThreadStatic]
        private static Stack<BlockWork[]> t_free;

        public static BlockWork[] Take(int length)
        {
            if (length <= Common && (t_free ??= new()).TryPop(out BlockWork[] table))
                return table;
            return new BlockWork[Math.Max(length, Common)];
        }

        public static void Return(Zone zone)
        {
            BlockWork[] table = zone.BlockAt;
            zone.BlockAt = null;
            if (table.Length != Common)
                return;
            Array.Clear(table, 0, zone.End - zone.Start);
            t_free.Push(table);
        }

        private const int Common = 2048;
    }

    internal sealed class BlockWork
    {
        public Block Block;
        public Zone Zone;
        public int Il;
        public Slot[] Stack = [];
        public bool Seen, Done;
    }

    internal sealed unsafe partial class Importer
    {
        private readonly CorInfoImpl _ee;
        private readonly Func _f;
        private Frame _fr;
        private Block _cur;
        private BlockWork _work;
        private Slot[] _stack;
        private int _sp, _base;
        private int _il, _opStart;
        private int _ctxVar = -1, _thisVar = -1;
        private CORINFO_RUNTIME_LOOKUP_KIND _ctxKind;
        /// <summary>Встраивание не вышло: тело уже частично прочитано, вызвавший откатит его.</summary>
        private string _abort;
        private int _budget;
        private TypeDesc _constrained;
        private int _constrainedToken;
        private bool _volatile, _unaligned, _readonly, _tail;
        private bool _tailSite, _tailPrefix;
        private int _alignment;

        public Func F => _f;

        public Importer(CorInfoImpl ee, Func f, Dictionary<(int Il, int Slot), Joint> joints)
        {
            _ee = ee;
            _f = f;
            _stack = f.Stack;
            _joints = joints;
        }

        // Что прошлые чтения этого метода узнали о местах стека, общих для нескольких блоков.
        private readonly Dictionary<(int Il, int Slot), Joint> _joints;

        /// <summary>
        /// Тип места на входе в блок оказался шире, чем решил первый вход, а записи или чтения по старому типу уже выпущены.
        /// RyuJIT в этом случае читает такие блоки заново (impReimportSpillClique), мы — весь метод. Встроенный метод остаётся вызовом.
        /// </summary>
        private NotSupportedYet Widen(int il, int slot, Ty ty, string reason)
        {
            if (_fr.Parent != null)
                return new NotSupportedYet(reason);
            _joints.TryGetValue((il, slot), out Joint known);
            Joint next = ty == Ty.Void ? known with { NoClass = true } : known with { Ty = ty };
            if (next == known)
                return new NotSupportedYet(reason);
            _joints[(il, slot)] = next;
            return new NotSupportedYet(reason) { Again = true };
        }

        // ---------- Выпуск инструкций ----------

        internal int Emit(Op op, Ty ty, int a = 0, int b = 0, int c = 0, long imm = 0, byte sub = 0, object sym = null, InsFlags flags = 0, byte scale = 0)
        {
            int id = _f.NewIns(op, ty);
            ref Ins i = ref _f.Ins[id];
            i.A = a;
            i.B = b;
            i.C = c;
            i.Imm = imm;
            i.Sub = sub;
            i.Sym = sym;
            i.Flags = flags;
            i.Scale = scale;
            _f.Append(_cur, id);
            return id;
        }

        internal int Const(long value, Ty ty = Ty.I32) => Emit(Op.Const, ty, imm: ty == Ty.I32 ? (int)value : value);
        internal int ConstF(double value, Ty ty) => Emit(Op.ConstF, ty, imm: ty == Ty.F32 ? BitConverter.SingleToInt32Bits((float)value) : BitConverter.DoubleToInt64Bits(value));
        internal int Sym(ISymbolNode node, long offset = 0) => Emit(Op.SymAddr, Ty.I64, imm: offset, sym: node);

        internal bool IsConst(int id, out long value)
        {
            ref Ins i = ref _f.Ins[id];
            value = i.Imm;
            return i.Op == Op.Const;
        }

        internal bool IsNull(int id) => _f.Ins[id].Op == Op.Const && _f.Ins[id].Imm == 0;

        internal int AddrOf(int var, int offset = 0)
        {
            int id = Emit(Op.LclAddr, Ty.I64, a: var, imm: offset);
            return id;
        }

        internal int AddImm(int a, long imm)
        {
            if (imm == 0)
                return a;
            ref Ins i = ref _f.Ins[a];
            Ty ty = i.Ty;
            if (i.Op == Op.LclAddr)
                return Emit(Op.LclAddr, ty, a: i.A, imm: i.Imm + imm);
            if (i.Op == Op.SymAddr)
                return Emit(Op.SymAddr, ty, imm: i.Imm + imm, sym: i.Sym);
            if (i.Op == Op.Const)
                return Const(i.Imm + imm, ty);
            if (i.Op == Op.Add && _f.Ins[i.B].Op == Op.Const && ty != Ty.I32)
            {
                int from = i.A;
                long sum = imm + _f.Ins[i.B].Imm;
                return sum == 0 && _f.Ins[from].Ty == ty ? from : Emit(Op.Add, ty, from, Const(sum, Ty.I64));
            }
            return Emit(Op.Add, ty == Ty.Ref ? Ty.ByRef : ty, a, Const(imm, ty == Ty.I32 ? Ty.I32 : Ty.I64));
        }

        internal int Load(Mem mem, int addr, long offset = 0, InsFlags flags = 0) => Emit(Op.Load, mem.ToTy(), addr, imm: offset, sub: (byte)mem, flags: flags);
        internal void Store(Mem mem, int addr, int value, long offset = 0, InsFlags flags = 0) => Emit(Op.Store, Ty.Void, addr, c: value, imm: offset, sub: (byte)mem, flags: flags);

        internal bool Local(int id) => _f.Ins[id].Op == Op.LclAddr;

        /// <summary>Запись значения с барьером, если это ссылка и место может быть в куче.</summary>
        internal void StoreGc(Mem mem, int addr, int value, long offset = 0, InsFlags flags = 0)
        {
            if (mem == Mem.Ref && !Local(addr) && _f.Ins[value].Op != Op.Const && !(_f.Ins[value].Op == Op.SymAddr && _f.Ins[value].Has(InsFlags.Invariant)))
            {
                Ty at = _f.Ins[addr].Ty;
                if (at == Ty.ByRef)
                    flags |= InsFlags.CheckedBarrier;
                // Запись по голому указателю: это память вне кучи.
                if (at != Ty.I64)
                {
                    Emit(Op.StoreRef, Ty.Void, addr, c: value, imm: offset, sub: (byte)mem, flags: flags);
                    return;
                }
                flags |= InsFlags.CheckedBarrier;
                Emit(Op.StoreRef, Ty.Void, addr, c: value, imm: offset, sub: (byte)mem, flags: flags);
                return;
            }
            Store(mem, addr, value, offset, flags);
        }

        internal void Copy(int dst, int src, TypeInfo type, InsFlags flags = 0)
        {
            if (type.Size == 0)
                return;
            Emit(Op.CopyBlk, Ty.Void, dst, src, imm: type.Size, sym: type, flags: flags);
        }

        internal void Zero(int dst, TypeInfo type) => Emit(Op.ZeroBlk, Ty.Void, dst, imm: type.Size, sym: type);

        internal int NewTemp(TypeInfo type) => _f.NewVar(type.Ty, type);

        internal int LoadVar(int var)
        {
            ref Var v = ref _f.Vars[var];
            return Emit(Op.LdVar, v.Ty, a: var, sub: (byte)v.Mem);
        }

        internal void StoreVar(int var, int value)
        {
            _f.Vars[var].Stores++;
            Emit(Op.StVar, Ty.Void, a: var, c: value, sub: (byte)_f.Vars[var].Mem);
        }

        // ---------- Арифметика со сверткой ----------

        internal int Bin(Op op, Ty ty, int a, int b)
        {
            ref Ins x = ref _f.Ins[a];
            ref Ins y = ref _f.Ins[b];
            if (y.Op == Op.Const)
            {
                if (x.Op == Op.Const && Fold(op, ty, x.Imm, y.Imm, out long folded))
                    return Const(folded, ty);
                if (y.Imm == 0 && op is Op.Add or Op.Sub or Op.Or or Op.Xor or Op.Shl or Op.Shr or Op.Sar && x.Ty == ty)
                    return a;
                if (y.Imm == 1 && op is Op.Mul or Op.DivU && y.Imm == 1 && x.Ty == ty)
                    return a;
                if (op == Op.Add && ty != Ty.I32)
                    return AddImmTyped(a, y.Imm, ty);
                if (op == Op.Sub && ty != Ty.I32)
                    return AddImmTyped(a, -y.Imm, ty);
            }
            else if (x.Op == Op.Const && op is Op.Add or Op.Mul or Op.And or Op.Or or Op.Xor && x.Op == Op.Const)
            {
                return Bin(op, ty, b, a);
            }
            return Emit(op, ty, a, b);
        }

        private int AddImmTyped(int a, long imm, Ty ty)
        {
            int id = AddImm(a, imm);
            if (_f.Ins[id].Ty != ty && id != a)
                _f.Ins[id].Ty = ty;
            return _f.Ins[id].Ty == ty ? id : Emit(Op.Mov, ty, id);
        }

        internal static bool Fold(Op op, Ty ty, long a, long b, out long result)
        {
            bool wide = ty != Ty.I32;
            result = 0;
            switch (op)
            {
                case Op.Add: result = a + b; break;
                case Op.Sub: result = a - b; break;
                case Op.Mul: result = a * b; break;
                case Op.And: result = a & b; break;
                case Op.Or: result = a | b; break;
                case Op.Xor: result = a ^ b; break;
                case Op.Shl: result = wide ? a << (int)b : (int)a << (int)b; break;
                case Op.Shr: result = wide ? (long)((ulong)a >> (int)b) : (int)((uint)a >> (int)b); break;
                case Op.Sar: result = wide ? a >> (int)b : (int)a >> (int)b; break;
                case Op.Rol: result = wide ? (long)ulong.RotateLeft((ulong)a, (int)b) : (int)uint.RotateLeft((uint)a, (int)b); break;
                case Op.Ror: result = wide ? (long)ulong.RotateRight((ulong)a, (int)b) : (int)uint.RotateRight((uint)a, (int)b); break;
                case Op.Div when b != 0 && b != -1: result = a / b; break;
                case Op.Rem when b != 0 && b != -1: result = a % b; break;
                case Op.DivU when b != 0: result = wide ? (long)((ulong)a / (ulong)b) : (int)((uint)a / (uint)b); break;
                case Op.RemU when b != 0: result = wide ? (long)((ulong)a % (ulong)b) : (int)((uint)a % (uint)b); break;
                default: return false;
            }
            if (!wide)
                result = (int)result;
            return true;
        }

        internal static bool FoldCmp(Cond cond, bool wide, long a, long b)
        {
            ulong x = wide ? (ulong)a : (uint)a, y = wide ? (ulong)b : (uint)b;
            return cond switch
            {
                Cond.Eq => a == b, Cond.Ne => a != b, Cond.Lt => a < b, Cond.Le => a <= b, Cond.Gt => a > b, Cond.Ge => a >= b,
                Cond.LtU => x < y, Cond.LeU => x <= y, Cond.GtU => x > y, Cond.GeU => x >= y,
                _ => throw new InvalidOperationException(),
            };
        }

        internal int Cmp(Cond cond, int a, int b)
        {
            ref Ins x = ref _f.Ins[a];
            ref Ins y = ref _f.Ins[b];
            if (x.Op == Op.Const && y.Op == Op.Const)
                return Const(FoldCmp(cond, x.Ty != Ty.I32, x.Imm, y.Imm) ? 1 : 0);
            if (x.Op == Op.Const && y.Op != Op.Const)
                return Cmp(cond.Swap(), b, a);
            if (y.Op == Op.Const && y.Imm == 0)
            {
                if (cond is Cond.Eq or Cond.Ne && (x.Op is Op.LclAddr or Op.SymAddr || x.Has(InsFlags.NonNull)))
                    return Const(cond == Cond.Ne ? 1 : 0);
                // Беззнаковое «больше нуля» — обычная запись проверки на null в IL.
                if (cond == Cond.GtU)
                    return Cmp(Cond.Ne, a, b);
                if (cond == Cond.LeU)
                    return Cmp(Cond.Eq, a, b);
                if (cond == Cond.GeU)
                    return Const(1);
                if (cond == Cond.LtU)
                    return Const(0);
                // Сравнение результата сравнения с нулём.
                if (x.Op == Op.Cmp && cond is Cond.Eq or Cond.Ne && x.Op == Op.Cmp)
                    return cond == Cond.Ne ? a : Emit(Op.Cmp, Ty.I32, x.A, x.B, sub: (byte)x.Cond.Negate());
            }
            if (a == b && !cond.IsFloatCond())
                return Const(cond is Cond.Eq or Cond.Le or Cond.Ge or Cond.LeU or Cond.GeU ? 1 : 0);
            return Emit(Op.Cmp, Ty.I32, a, b, sub: (byte)cond);
        }

        internal int ToNative(int id, bool signed = true)
        {
            if (_f.Ins[id].Ty != Ty.I32)
                return id;
            if (IsConst(id, out long value))
                return Const(signed ? value : (uint)value, Ty.I64);
            return Emit(signed ? Op.Sext32 : Op.Zext32, Ty.I64, id);
        }

        internal int Narrow(int id)
        {
            if (_f.Ins[id].Ty == Ty.I32)
                return id;
            if (IsConst(id, out long value))
                return Const((int)value);
            ref Ins i = ref _f.Ins[id];
            if (i.Op is Op.Sext32 or Op.Zext32)
                return i.A;
            return Emit(Op.Trunc, Ty.I32, id);
        }

        internal bool KnownNonNull(int id)
        {
            ref Ins i = ref _f.Ins[id];
            if (i.Has(InsFlags.NonNull) || i.Op is Op.LclAddr or Op.SymAddr)
                return true;
            return i.Op == Op.Add && i.Ty == Ty.ByRef && _f.Ins[i.B].Op == Op.Const && _f.Ins[i.A].Ty == Ty.Ref && _f.Ins[i.A].Has(InsFlags.NonNull);
        }

        internal void NullCheck(int id)
        {
            if (!KnownNonNull(id))
                Emit(Op.NullCheck, Ty.Void, id);
        }

        // ---------- Стек ----------

        internal void Push(int val, TypeInfo type, TypeDesc cls = null, bool exact = false)
        {
            Push(new Slot { Val = val, T = type, Cls = cls ?? (type.Ty == Ty.Ref ? type.Type : null), Exact = exact || (type.Ty == Ty.Ref && cls == null && IsExact(type.Type)) });
        }

        internal bool IsExact(TypeDesc type) => type != null && !type.IsCanonicalSubtype(CanonicalFormKind.Any) && (type.IsArray ? IsExactElement(((ArrayType)type).ElementType) : type.IsSealed());

        // Массив int[] может оказаться uint[], а массив ссылок — массивом наследников.
        private static bool IsExactElement(TypeDesc element) => element.IsValueType ? !element.IsPrimitive && !element.IsEnum && !element.IsPointer : element.IsSealed() && !element.IsArray;

        internal void Push(Slot slot)
        {
            if (_sp == _stack.Length)
                Array.Resize(ref _stack, _sp * 2);
            _stack[_sp++] = slot;
        }

        internal ref Slot Top(int depth = 0)
        {
            if (_sp - 1 - depth < _base)
                throw new NotSupportedYet("плохой стек IL");
            return ref _stack[_sp - 1 - depth];
        }

        internal Slot Pop()
        {
            Slot slot = Top();
            _sp--;
            return slot;
        }

        /// <summary>Снимает значение, которое живёт в регистре. Отложенные виды здесь вычисляются.</summary>
        internal Slot PopSlot()
        {
            Slot slot = Pop();
            Materialize(ref slot);
            return slot;
        }

        internal int PopVal()
        {
            Slot slot = PopSlot();
            if (slot.Kind != SlotKind.Value)
                return StructAsValue(ref slot);
            return slot.Val;
        }

        // Структура там, где IL ждёт число: так пишут обёртки вроде RuntimeTypeHandle вокруг одного поля.
        private int StructAsValue(ref Slot slot)
        {
            if (slot.T.Size is 8 or 4)
                return Load(slot.T.Leaves is { Length: 1 } ? slot.T.Leaves[0].Mem : slot.T.Size == 8 ? Mem.I64 : Mem.I32, AddrOf(slot.Val, slot.Off), flags: InsFlags.NonFaulting);
            throw new NotSupportedYet("структура вместо числа");
        }

        internal void Materialize(ref Slot slot)
        {
            if (slot.Kind == SlotKind.TypeOf)
            {
                slot.Val = RuntimeTypeOf((TypeToken)slot.Extra);
                slot.Kind = SlotKind.Value;
            }
            else if (slot.Kind == SlotKind.TypeHandle)
            {
                int var = NewTemp(slot.T);
                Store(Mem.I64, AddrOf(var), TokenHandle((TypeToken)slot.Extra));
                slot = new Slot { Kind = SlotKind.Struct, Val = var, T = slot.T, Owned = true };
            }
            else if (slot.Kind == SlotKind.MethodPtr)
            {
                slot.Kind = SlotKind.Value;
            }
        }

        /// <summary>Адрес структуры, снятой со стека: значение лежит в переменной.</summary>
        internal int StructAddr(in Slot slot)
        {
            if (slot.Kind != SlotKind.Struct)
                throw new NotSupportedYet("число вместо структуры");
            return AddrOf(slot.Val, slot.Off);
        }

        /// <summary>Перед записью в переменную: копии её значения, ещё лежащие на стеке, надо спасти.</summary>
        private void SaveAliases(int var)
        {
            for (int i = 0; i < _sp; i++)
            {
                ref Slot slot = ref _stack[i];
                if (slot.Kind == SlotKind.Struct && slot.Val == var && !slot.Owned)
                    Detach(ref slot);
            }
        }

        private void Detach(ref Slot slot)
        {
            int temp = NewTemp(slot.T);
            Copy(AddrOf(temp), AddrOf(slot.Val, slot.Off), slot.T);
            slot.Val = temp;
            slot.Off = 0;
            slot.Owned = true;
        }

        /// <summary>Перед записью по неизвестному адресу или вызовом: спасаются копии переменных, чей адрес взят.</summary>
        internal void SaveExposed()
        {
            for (int i = 0; i < _sp; i++)
            {
                ref Slot slot = ref _stack[i];
                if (slot.Kind == SlotKind.Struct && !slot.Owned && _f.Vars[slot.Val].Escapes)
                    Detach(ref slot);
            }
        }

        internal Slot StructSlot(int var, TypeInfo type, bool owned) => new() { Kind = SlotKind.Struct, Val = var, T = type, Owned = owned };

        /// <summary>Значение по адресу: число сразу читается, структура копируется в свою переменную.</summary>
        internal Slot LoadSlot(TypeInfo type, int addr, long offset = 0, InsFlags flags = 0)
        {
            if (!type.IsStruct)
                return new Slot { Val = Load(type.Mem, addr, offset, flags), T = type, Cls = type.Ty == Ty.Ref ? type.Type : null, Exact = type.Ty == Ty.Ref && IsExact(type.Type) };
            int var = NewTemp(type);
            if (type.Size == 0)
                NullCheck(addr);
            Copy(AddrOf(var), AddImm(addr, offset), type, flags);
            return StructSlot(var, type, true);
        }

        /// <summary>Запись значения в память. Структура пишется по полям или блоком, барьеры ставит понижение.</summary>
        internal void StoreSlot(TypeInfo type, int addr, Slot value, long offset = 0, InsFlags flags = 0)
        {
            if (type.IsStruct)
            {
                if (value.Kind != SlotKind.Struct)
                {
                    // Число на месте структуры из одного поля.
                    StoreGc(type.Size == 8 ? _f.Ins[value.Val].Ty is Ty.Ref ? Mem.Ref : Mem.I64 : Mem.I32, addr, value.Val, offset, flags);
                    return;
                }
                if (type.Size == 0)
                    NullCheck(addr);
                Copy(AddImm(addr, offset), StructAddr(value), type, flags);
                return;
            }
            int val = value.Kind == SlotKind.Struct ? StructAsValue(ref value) : value.Val;
            StoreGc(type.Mem, addr, Coerce(val, type.Ty), offset, flags);
        }

        /// <summary>Приводит число к типу места: I32 к native int, F64 к F32 и обратно.</summary>
        internal int Coerce(int val, Ty ty)
        {
            Ty from = _f.Ins[val].Ty;
            if (from == ty)
                return val;
            if (ty == Ty.I32 && from.Is64())
                return Narrow(val);
            if (ty.Is64() && from == Ty.I32)
            {
                int wide = ToNative(val);
                if (ty == Ty.I64)
                    return wide;
                val = wide;
                from = Ty.I64;
            }
            if (ty.Is64() && from.Is64())
            {
                if (IsConst(val, out long value))
                    return Const(value, ty);
                // Адрес своей переменной остаётся просто числом: сборщик мусора его не двигает.
                if (_f.Ins[val].Op is Op.LclAddr or Op.SymAddr)
                    return val;
                return Emit(Op.Mov, ty, val, flags: _f.Ins[val].Flags & InsFlags.NonNull);
            }
            if (ty.IsFloat() && from.IsFloat())
                return Emit(Op.F2F, ty, val);
            throw new NotSupportedYet($"приведение {from} к {ty}");
        }

        // ---------- Блоки ----------

        /// <summary>Самый внутренний блок try и обработчик для смещения IL в участке.</summary>
        private void Regions(Zone zone, int il, out int tryIndex, out int handler, out bool filter)
        {
            ILExceptionRegion[] regions = _fr.Regions;
            tryIndex = handler = -1;
            filter = false;
            int trySize = int.MaxValue, handlerSize = int.MaxValue;
            for (int i = 0; i < regions.Length; i++)
            {
                ref ILExceptionRegion r = ref regions[i];
                if (i == zone.Clause || r.TryOffset < zone.Start || r.TryOffset + r.TryLength > zone.End)
                    continue;
                if (il >= r.TryOffset && il < r.TryOffset + r.TryLength && r.TryLength < trySize)
                {
                    trySize = r.TryLength;
                    tryIndex = i;
                }
                int start = r.Kind == ILExceptionRegionKind.Filter ? r.FilterOffset : r.HandlerOffset, end = r.HandlerOffset + r.HandlerLength;
                if (il >= start && il < end && end - start < handlerSize)
                {
                    handlerSize = end - start;
                    handler = i;
                    filter = r.Kind == ILExceptionRegionKind.Filter && il < r.HandlerOffset;
                }
            }
        }

        private static int HandlerStart(in ILExceptionRegion r) => r.Kind == ILExceptionRegionKind.Filter ? r.FilterOffset : r.HandlerOffset;

        private int ClauseOf(Zone zone, int il)
        {
            if (il < 0)
                return -1;
            if (zone.ClauseMap[il] >= 0)
                return zone.ClauseMap[il];
            ref ILExceptionRegion r = ref _fr.Regions[il];
            if (r.Kind == ILExceptionRegionKind.Catch && _fr.IL.GetObject(r.ClassToken) is TypeDesc caught && (caught.IsRuntimeDeterminedSubtype || caught.IsCanonicalSubtype(CanonicalFormKind.Any) || caught is GenericParameterDesc))
                throw new NotSupportedYet("catch по типу из словаря");
            var clause = new EhClause
            {
                Kind = r.Kind switch
                {
                    ILExceptionRegionKind.Catch => EhKind.Catch, ILExceptionRegionKind.Filter => EhKind.Filter, ILExceptionRegionKind.Finally => EhKind.Finally, _ => EhKind.Fault,
                },
                ClassToken = r.ClassToken,
                IL = _fr.IL,
                Order = il,
                ZoneId = zone,
            };
            int id = _f.Eh.Count;
            zone.ClauseMap[il] = id;
            _f.Eh.Add(clause);
            // Области вокруг: первая, чей try строго больше, или та же область try с большим номером.
            Enclosing(zone, il, out clause.EnclosingTry, out clause.EnclosingHandler, out clause.InFilter);
            clause.Funclet = _f.FuncletCount++;
            if (clause.Kind == EhKind.Filter)
                clause.FilterFunclet = _f.FuncletCount++;
            // Обработчики читаются, как только в try попал первый блок.
            BlockWork handler = BlockAt(zone, r.HandlerOffset);
            handler.Block.IsHandlerEntry = true;
            handler.Block.ReloadsFrame = true;
            clause.HandlerBlock = handler.Block.Id;
            Enqueue(handler, r.Kind is ILExceptionRegionKind.Catch or ILExceptionRegionKind.Filter);
            if (clause.Kind == EhKind.Filter)
            {
                BlockWork filter = BlockAt(zone, r.FilterOffset);
                filter.Block.IsHandlerEntry = filter.Block.ReloadsFrame = true;
                clause.FilterBlock = filter.Block.Id;
                Enqueue(filter, true);
            }
            return id;
        }

        private void Enclosing(Zone zone, int il, out int tryId, out int handlerId, out bool filter)
        {
            ILExceptionRegion[] regions = _fr.Regions;
            ref ILExceptionRegion me = ref regions[il];
            int bestTry = -1, bestHandler = -1, trySize = int.MaxValue, handlerSize = int.MaxValue;
            filter = false;
            for (int i = 0; i < regions.Length; i++)
            {
                ref ILExceptionRegion r = ref regions[i];
                if (i == il || i == zone.Clause || r.TryOffset < zone.Start || r.TryOffset + r.TryLength > zone.End)
                    continue;
                bool sameTry = r.TryOffset == me.TryOffset && r.TryLength == me.TryLength;
                if (!sameTry && me.TryOffset >= r.TryOffset && me.TryOffset + me.TryLength <= r.TryOffset + r.TryLength && HandlerStart(me) >= r.TryOffset && HandlerStart(me) < r.TryOffset + r.TryLength && r.TryLength < trySize)
                {
                    trySize = r.TryLength;
                    bestTry = i;
                }
                int start = HandlerStart(r), end = r.HandlerOffset + r.HandlerLength;
                if (me.TryOffset >= start && me.TryOffset < end && end - start < handlerSize)
                {
                    handlerSize = end - start;
                    bestHandler = i;
                    filter = r.Kind == ILExceptionRegionKind.Filter && me.TryOffset < r.HandlerOffset;
                }
            }
            // Внешний try за пределами обработчика, внутри которого мы стоим, в этом фанклете не действует напрямую:
            // его найдут по записи о самом обработчике.
            tryId = bestTry >= 0 ? ClauseOf(zone, bestTry) : zone.Try;
            handlerId = bestHandler >= 0 ? ClauseOf(zone, bestHandler) : zone.Handler;
            if (bestHandler < 0)
                filter = zone.InFilter;
        }

        private BlockWork BlockAt(Zone zone, int il)
        {
            while (il < zone.Start || il >= zone.End)
                zone = zone.Parent ?? throw new NotSupportedYet("переход за пределы метода");
            BlockWork work = zone.BlockAt[il - zone.Start];
            if (work != null)
                return work;
            Block block = _f.NewBlock();
            block.IlOffset = il;
            work = zone.BlockAt[il - zone.Start] = new BlockWork { Block = block, Zone = zone, Il = il };
            Regions(zone, il, out int t, out int h, out bool filter);
            block.Try = t >= 0 ? ClauseOf(zone, t) : zone.Try;
            if (t >= 0)
            {
                // У одного try бывает несколько catch: нужны все.
                ILExceptionRegion[] regions = _fr.Regions;
                for (int i = t + 1; i < regions.Length; i++)
                {
                    if (regions[i].TryOffset == regions[t].TryOffset && regions[i].TryLength == regions[t].TryLength && i != zone.Clause)
                        _f.Eh[ClauseOf(zone, i)].SameTryAs = block.Try;
                }
            }
            block.Handler = h >= 0 ? ClauseOf(zone, h) : zone.Handler;
            block.IsFilter = h >= 0 ? filter : zone.InFilter;
            block.Funclet = FuncletOf(block);
            return work;
        }

        private int FuncletOf(Block block) => block.Handler < 0 ? 0 : block.IsFilter ? _f.Eh[block.Handler].FilterFunclet : _f.Eh[block.Handler].Funclet;

        /// <summary>Новый блок в той же области, что и образец.</summary>
        internal Block NewBlockLike(Block like, bool cold = false)
        {
            Block block = _f.NewBlock();
            block.Try = like.Try;
            block.Handler = like.Handler;
            block.IsFilter = like.IsFilter;
            block.Funclet = like.Funclet;
            block.IlOffset = like.IlOffset;
            block.Cold = cold || like.Cold;
            return block;
        }

        private void Enqueue(BlockWork work, bool exception = false)
        {
            if (work.Seen)
                return;
            work.Seen = true;
            if (exception)
                work.Stack = [new Slot { T = TypeInfo.Of(_ee.DContext.GetWellKnownType(WellKnownType.Object)), Val = -1 }];
            _fr.Work.Enqueue(work, work.Il);
        }

        /// <summary>Переход в блок IL: остаток стека кладётся во временные переменные, общие для всех входов.</summary>
        private Block Goto(Zone zone, int il)
        {
            BlockWork work = BlockAt(zone, il);
            int depth = _sp - _base;
            if (!work.Seen)
            {
                work.Seen = true;
                work.Stack = depth == 0 ? [] : new Slot[depth];
                for (int i = 0; i < depth; i++)
                {
                    ref Slot from = ref _stack[_base + i];
                    Materialize(ref from);
                    Slot to = from;
                    if (from.Kind == SlotKind.Struct)
                    {
                        to.Val = NewTemp(from.T);
                        to.Off = 0;
                        to.Owned = false;
                    }
                    else
                    {
                        ref Ins value = ref _f.Ins[from.Val];
                        Ty ty = value.Ty;
                        // Константа null и адрес своей переменной сами не выбирают тип места.
                        if (from.T.Ty is Ty.Ref or Ty.ByRef && ty == Ty.I64)
                            ty = from.T.Ty;
                        if (_fr.Parent == null && _joints.TryGetValue((il, i), out Joint known))
                        {
                            if (known.Ty != Ty.Void && known.Ty != ty)
                            {
                                ty = known.Ty;
                                to.T = TOf(ty);
                                to.Cls = null;
                            }
                            if (known.NoClass)
                                to.Cls = null;
                        }
                        to.Val = _f.NewVar(ty, ty == from.T.Ty ? from.T : null);
                        _f.Vars[to.Val].Mem = TypeInfo.MemOf(ty);
                        to.Exact = false;
                    }
                    work.Stack[i] = to;
                }
                _fr.Work.Enqueue(work, work.Il);
            }
            else if (work.Stack.Length != depth)
            {
                throw new NotSupportedYet("разная глубина стека на входе в блок");
            }
            for (int i = 0; i < depth; i++)
            {
                ref Slot from = ref _stack[_base + i];
                ref Slot to = ref work.Stack[i];
                Materialize(ref from);
                if (to.Kind == SlotKind.Struct)
                {
                    if (from.Kind != SlotKind.Struct)
                        throw new NotSupportedYet("число и структура в одном месте стека");
                    Copy(AddrOf(to.Val), StructAddr(from), to.T);
                    continue;
                }
                if (from.Kind == SlotKind.Struct)
                    throw new NotSupportedYet("структура и число в одном месте стека");
                ref Var var = ref _f.Vars[to.Val];
                Ty have = _f.Ins[from.Val].Ty;
                if (var.Ty == Ty.I64 && have is Ty.Ref or Ty.ByRef && var.Ty == Ty.I64)
                {
                    if (work.Done)
                        throw Widen(il, i, have, "число и ссылка в одном месте стека");
                    var.Ty = have;
                    var.Mem = TypeInfo.MemOf(have);
                    to.T = from.T;
                }
                else if (var.Ty == Ty.Ref && have == Ty.ByRef)
                {
                    if (work.Done)
                        throw Widen(il, i, have, "ссылка на объект и внутренняя ссылка в одном месте стека");
                    var.Ty = Ty.ByRef;
                    var.Mem = Mem.ByRef;
                    to.T = from.T;
                }
                else if (var.Ty == Ty.I32 && have.Is64())
                {
                    // Прежние входы записали сюда 32 бита: их надо расширить, а не только сменить тип места.
                    throw Widen(il, i, have, "int и native int в одном месте стека");
                }
                else if (var.Ty == Ty.F32 && have == Ty.F64)
                {
                    throw Widen(il, i, have, "float и double в одном месте стека");
                }
                if (to.Cls != from.Cls && to.Cls != null)
                {
                    TypeDesc merged = Merge(to.Cls, from);
                    if (work.Done && merged != to.Cls)
                        throw Widen(il, i, Ty.Void, "класс значения на стеке меняется в цикле");
                    to.Cls = merged;
                }
                StoreVar(to.Val, Coerce(from.Val, _f.Vars[to.Val].Ty));
            }
            return work.Block;
        }

        // Классы с разных путей: общий предок не ищется, остаётся более широкий из двух.
        private TypeDesc Merge(TypeDesc a, in Slot b)
        {
            if (IsNull(b.Val))
                return a;
            if (b.Cls == null)
                return null;
            if (_ee.DCompareForCast(b.Cls, a) == TypeCompareState.Must)
                return a;
            return _ee.DCompareForCast(a, b.Cls) == TypeCompareState.Must ? b.Cls : null;
        }

        internal void End(Op op, Block target = null, int a = 0, int b = 0, Block other = null, int[] many = null)
        {
            Emit(op, Ty.Void, a, b);
            _cur.Succ = many ?? (other != null ? [target.Id, other.Id] : target != null ? [target.Id] : []);
            _cur.Reachable = true;
        }

        internal void JumpTo(Block target)
        {
            End(Op.Jump, target);
            _cur = null;
        }

        internal void Branch(int cond, Block yes, Block no)
        {
            if (IsConst(cond, out long value))
            {
                JumpTo(value != 0 ? yes : no);
                return;
            }
            if (yes == no)
            {
                JumpTo(yes);
                return;
            }
            // Отложенные копии структур делаются до развилки: сделанная в одной ветви не видна в другой.
            SaveExposed();
            End(Op.Br, yes, cond, other: no);
            _cur = null;
        }

        private void DeadEnd()
        {
            End(Op.Unreachable);
            _cur = null;
        }

        // ---------- Метод целиком ----------

        /// <summary>Что в теле метода берётся по адресу и что переписывается. Заодно находит циклы.</summary>
        private static bool Scan(Shape fr)
        {
            byte[] code = fr.Code;
            fr.LocalAddr = new bool[fr.LocalTypes.Length];
            fr.LocalStores = new int[fr.LocalTypes.Length];
            fr.ArgAddr = new bool[fr.ArgTypes.Length];
            fr.ArgStored = new bool[fr.ArgTypes.Length];
            fr.Leader = new bool[code.Length + 1];
            foreach (ref ILExceptionRegion r in fr.Regions.AsSpan())
            {
                fr.Leader[r.TryOffset] = fr.Leader[r.TryOffset + r.TryLength] = fr.Leader[r.HandlerOffset] = fr.Leader[r.HandlerOffset + r.HandlerLength] = true;
                if (r.Kind == ILExceptionRegionKind.Filter)
                    fr.Leader[r.FilterOffset] = true;
            }
            bool loops = false;
            int at = 0;
            while (at < code.Length)
            {
                int start = at;
                int op = IlOp.Next(code, ref at, out int operand);
                switch ((ILOpcode)op)
                {
                    case ILOpcode.endfinally: case ILOpcode.endfilter: CheckEnd(fr, (ILOpcode)op, start); break;
                    case ILOpcode.ldloca_s: fr.LocalAddr[code[operand]] = true; break;
                    case ILOpcode.ldloca: fr.LocalAddr[BitConverter.ToUInt16(code, operand)] = true; break;
                    case ILOpcode.ldarga_s: fr.ArgAddr[code[operand]] = true; break;
                    case ILOpcode.ldarga: fr.ArgAddr[BitConverter.ToUInt16(code, operand)] = true; break;
                    case ILOpcode.starg_s: fr.ArgStored[code[operand]] = true; break;
                    case ILOpcode.starg: fr.ArgStored[BitConverter.ToUInt16(code, operand)] = true; break;
                    case ILOpcode.stloc_0: case ILOpcode.stloc_1: case ILOpcode.stloc_2: case ILOpcode.stloc_3: fr.LocalStores[op - (int)ILOpcode.stloc_0]++; break;
                    case ILOpcode.stloc_s: fr.LocalStores[code[operand]]++; break;
                    case ILOpcode.stloc: fr.LocalStores[BitConverter.ToUInt16(code, operand)]++; break;
                    case >= ILOpcode.br_s and <= ILOpcode.blt_un_s: case ILOpcode.leave_s: loops |= Mark(fr, at + (sbyte)code[operand], start, op == (int)ILOpcode.leave_s); break;
                    case >= ILOpcode.br and <= ILOpcode.blt_un: case ILOpcode.leave: loops |= Mark(fr, at + BitConverter.ToInt32(code, operand), start, op == (int)ILOpcode.leave); break;
                    case ILOpcode.tail: CheckTail(code, at); break;
                    case ILOpcode.switch_:
                        for (int i = operand + 4; i < at; i += 4)
                            loops |= Mark(fr, at + BitConverter.ToInt32(code, i), start);
                        break;
                }
            }
            return loops;
        }

        // За tail. обязаны идти вызов и сразу ret, даже там, куда управление не доходит: так решает и RyuJIT.
        private static void CheckTail(byte[] code, int at)
        {
            int op = 0;
            while (at < code.Length && (op = IlOp.Next(code, ref at, out _)) is (int)ILOpcode.constrained or (int)ILOpcode.volatile_ or (int)ILOpcode.unaligned or (int)ILOpcode.readonly_ or (int)ILOpcode.tail) { }
            if ((ILOpcode)op is not (ILOpcode.call or ILOpcode.callvirt or ILOpcode.calli) || at >= code.Length || code[at] != (byte)ILOpcode.ret)
                ThrowHelper.ThrowInvalidProgramException();
        }

        private static bool Mark(Shape fr, int target, int from, bool leave = false)
        {
            if (fr.Regions.Length != 0)
                CheckFlow(fr, from, target, leave);
            fr.Leader[target] = true;
            if (target <= from)
                (fr.Cycles ??= []).Add((target, from));
            return target <= from;
        }

        // Переход мимо правил для областей исключений делает неверным весь метод, даже если до него не доходит.
        // Правила те же, что у RyuJIT в fgControlFlowPermitted; остальные нарушения видны при чтении.
        private static void CheckFlow(Shape fr, int from, int to, bool leave)
        {
            int source = Handler(fr.Regions, from, out bool filter), target = Handler(fr.Regions, to, out bool toFilter);
            bool wrong;
            if (source == target && filter == toFilter)
            {
                wrong = false;
            }
            else if (source < 0 || !leave || filter)
            {
                wrong = true;
            }
            else
            {
                ref ILExceptionRegion own = ref fr.Regions[source];
                wrong = own.Kind is ILExceptionRegionKind.Finally or ILExceptionRegionKind.Fault || toFilter && target != source
                    || target >= 0 && !(own.HandlerOffset >= fr.Regions[target].HandlerOffset && own.HandlerOffset < fr.Regions[target].HandlerOffset + fr.Regions[target].HandlerLength);
            }
            foreach (ref ILExceptionRegion r in fr.Regions.AsSpan())
            {
                bool inside = Within(from, r.TryOffset, r.TryLength), there = Within(to, r.TryOffset, r.TryLength);
                if (inside && !there)
                    wrong |= !leave;
                else if (there && !inside && to != r.TryOffset)
                    // Войти в середину можно только из catch этого же try.
                    wrong |= !leave || !FromCatch(fr.Regions, from, r.TryOffset, r.TryLength);
            }
            if (wrong)
                ThrowHelper.ThrowInvalidProgramException();
        }

        private static bool Within(int il, int start, int length) => il >= start && il < start + length;

        private static bool FromCatch(ILExceptionRegion[] regions, int il, int start, int length)
        {
            foreach (ref ILExceptionRegion r in regions.AsSpan())
            {
                if (r.TryOffset == start && r.TryLength == length && r.Kind is (ILExceptionRegionKind.Catch or ILExceptionRegionKind.Filter) && Within(il, r.HandlerOffset, r.HandlerLength))
                    return true;
            }
            return false;
        }

        // Самая внутренняя область обработчика или фильтра. Порядку областей в таблице не верим: неверный IL ставит внешние раньше.
        private static int Handler(ILExceptionRegion[] regions, int il, out bool filter)
        {
            int best = -1, least = int.MaxValue;
            filter = false;
            for (int i = 0; i < regions.Length; i++)
            {
                ref ILExceptionRegion r = ref regions[i];
                bool inFilter = r.Kind == ILExceptionRegionKind.Filter && il >= r.FilterOffset && il < r.HandlerOffset;
                int size = inFilter ? r.HandlerOffset - r.FilterOffset : r.HandlerLength;
                if ((inFilter || il >= r.HandlerOffset && il < r.HandlerOffset + r.HandlerLength) && size < least)
                    (best, least, filter) = (i, size, inFilter);
            }
            return best;
        }

        private static void CheckEnd(Shape fr, ILOpcode op, int il)
        {
            int own = Handler(fr.Regions, il, out bool filter);
            bool right = own >= 0 && (op == ILOpcode.endfilter ? filter : !filter && fr.Regions[own].Kind is ILExceptionRegionKind.Finally or ILExceptionRegionKind.Fault);
            if (!right)
                ThrowHelper.ThrowInvalidProgramException();
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<MethodIL, Shape> s_shapes = new();

        /// <summary>Забывает всё, что запомнено о телах методов: они принадлежат одной сборке.</summary>
        internal static void Forget()
        {
            s_shapes.Clear();
            s_noReturn.Clear();
        }

        private static Shape ShapeOf(MethodIL il, MethodDesc method)
        {
            if (s_shapes.TryGetValue(il, out Shape known) && known.Method == method)
                return known;
            LocalVariableDefinition[] locals = il.GetLocals();
            MethodSignature sig = method.Signature;
            int hasThis = sig.IsStatic ? 0 : 1;
            var shape = new Shape { Method = method, Code = il.GetILBytes(), Regions = il.GetExceptionRegions(), InitLocals = il.IsInitLocals, LocalTypes = new TypeInfo[locals.Length], Pinned = new bool[locals.Length], ArgTypes = new TypeInfo[sig.Length + hasThis] };
            if (hasThis != 0)
                shape.ArgTypes[0] = TypeInfo.Of(method.OwningType.IsValueType ? method.OwningType.MakeByRefType() : method.OwningType);
            for (int i = 0; i < sig.Length; i++)
                shape.ArgTypes[i + hasThis] = TypeInfo.Of(sig[i]);
            shape.Ret = TypeInfo.Of(sig.ReturnType);
            for (int i = 0; i < locals.Length; i++)
            {
                shape.LocalTypes[i] = TypeInfo.Of(locals[i].Type);
                shape.Pinned[i] = locals[i].IsPinned;
            }
            shape.Loops = Scan(shape);
            s_shapes[il] = shape;
            return shape;
        }

        private Frame NewFrame(MethodIL il, Shape shape, CORINFO_CONTEXT_STRUCT* context)
        {
            var fr = new Frame { IL = il, Method = shape.Method, Shape = shape, Context = context, Code = shape.Code, Regions = shape.Regions, Scope = _ee.DScope(il), Parent = _fr, Depth = _fr == null ? 0 : _fr.Depth + 1 };
            int args = shape.ArgTypes.Length;
            fr.Locals = shape.LocalTypes.Length == 0 ? [] : new int[shape.LocalTypes.Length];
            fr.ArgVars = args == 0 ? [] : new int[args];
            fr.Args = args == 0 ? [] : new Slot[args];
            Array.Fill(fr.ArgVars, -1);
            fr.Root = new Zone { End = fr.Code.Length, BlockAt = BlockTables.Take(fr.Code.Length), ClauseMap = fr.Regions.Length == 0 ? [] : new int[fr.Regions.Length] };
            Array.Fill(fr.Root.ClauseMap, -1);
            for (int i = 0; i < fr.Locals.Length; i++)
            {
                int var = fr.Locals[i] = NewTemp(shape.LocalTypes[i]);
                _f.Vars[var].Pinned = shape.Pinned[i];
            }
            return fr;
        }

        private void ZeroLocals(Frame fr)
        {
            for (int i = 0; i < fr.Locals.Length; i++)
            {
                TypeInfo type = fr.LocalTypes[i];
                int var = fr.Locals[i];
                _f.Vars[var].Escapes = fr.LocalAddr[i];
                if (type.IsStruct)
                {
                    if (fr.InitLocals)
                        Zero(AddrOf(var), type);
                }
                else if (type.Ty.IsVector())
                {
                    StoreVar(var, Emit(Op.ConstV, type.Ty));
                }
                else
                {
                    StoreVar(var, type.Ty.IsFloat() ? ConstF(0, type.Ty) : Const(0, type.Ty));
                }
                _f.Vars[var].Stores = 0;
            }
        }

        // Метод просил не оптимизировать себя: вызовы в нём остаются такими, как записаны.
        private bool _plain;

        /// <summary>Читает весь метод. Возвращённая структура — в _f.</summary>
        public void ImportRoot(MethodIL il)
        {
            MethodDesc method = _ee.DMethod;
            PrepareAsync(method);
            _plain = method.IsNoOptimization;
            // Продолжение после приостановки могло бы отпустить монитор в чужом потоке.
            if (_async && method.IsSynchronized)
                throw new NotSupportedYet("synchronized и async сразу");
            _budget = 4000;
            _nextContext = 0;
            Frame fr = NewFrame(il, ShapeOf(il, method), CorInfoImpl.DRootContext);
            _fr = fr;
            _cur = _f.NewBlock();
            _cur.Reachable = true;
            Prologue(fr);
            if (method.IsUnmanagedCallersOnly)
                EnterFromNative();
            if (_async)
                EnterAsync(fr);
            ZeroLocals(fr);
            // Монитор раньше статического конструктора: так выходит и у RyuJIT, и конструктор может это увидеть.
            if (method.IsSynchronized)
                EnterLock(fr, method);
            InitClass(method, CorInfoImpl.DRootContext);
            JumpTo(Goto(fr.Root, 0));
            Drain(fr);
            FinishAsync(fr);
            BlockTables.Return(fr.Root);
        }

        private void Drain(Frame fr)
        {
            while (fr.Work.TryDequeue(out BlockWork work, out _))
            {
                ImportBlock(work);
                if (_abort != null)
                    return;
            }
        }

        private void ImportBlock(BlockWork work)
        {
            _work = work;
            work.Done = true;
            _cur = work.Block;
            _cur.Reachable = true;
            _sp = _base;
            foreach (Slot slot in work.Stack)
            {
                Slot s = slot;
                if (s.Val == -1)
                {
                    s.Val = Emit(Op.CatchArg, Ty.Ref, flags: InsFlags.NonNull);
                    s.Cls = null;
                }
                else if (s.Kind == SlotKind.Value)
                {
                    s.Val = LoadVar(s.Val);
                }
                Push(s);
            }
            _il = work.Il;
            byte[] code = _fr.Code;
            Zone zone = work.Zone;
            while (true)
            {
                if (_il >= code.Length)
                    throw new NotSupportedYet("IL кончился без перехода");
                _opStart = _il;
                if (_fr.Parent == null)
                    _f.At = _il;
                Step();
                if (_abort != null || _cur == null)
                    return;
                if (_volatile | _unaligned | _readonly | _tail || _constrained != null)
                    continue;
                // Дальше начинается другой блок: туда уже кто-то переходит или там граница области.
                if (IsLeader(zone, _il))
                {
                    JumpTo(Goto(zone, _il));
                    return;
                }
            }
        }

        private bool IsLeader(Zone zone, int il)
        {
            if (il < zone.Start || il >= zone.End)
                return true;
            if (zone.BlockAt[il - zone.Start] != null)
                return true;
            return _fr.Leader[il];
        }

        // ---------- leave и finally ----------

        private void Leave(int target)
        {
            _sp = _base;
            Zone zone = _work.Zone;
            int from = _opStart;
            // Цепочка выходов изнутри наружу: finally повторяются, из catch выходит сам фанклет.
            var steps = new List<(Zone Zone, int Clause, bool Catch)>();
            Zone z = zone;
            while (true)
            {
                CollectSteps(z, from, target, steps);
                if (target >= z.Start && target < z.End)
                    break;
                // Из повторённого finally выйти через leave нельзя, но цель может быть за его пределами только по ошибке.
                throw new NotSupportedYet("leave из finally");
            }
            Block next = null;
            for (int i = steps.Count - 1; i >= 0; i--)
            {
                (Zone at, int clause, bool isCatch) = steps[i];
                next ??= Goto(zone, target);
                if (!isCatch)
                {
                    next = CloneFinally(at, clause, next);
                    continue;
                }
                // Посадочная площадка после catch: регистры не сохранились, переменные читаются из кадра.
                EhClause eh = _f.Eh[ClauseOf(at, clause)];
                Block landing = _f.NewBlock();
                landing.Try = eh.EnclosingTry;
                landing.Handler = eh.EnclosingHandler;
                landing.IsFilter = eh.InFilter;
                landing.Funclet = FuncletOf(landing);
                landing.ReloadsFrame = true;
                landing.Reachable = true;
                Block cur = _cur;
                _cur = landing;
                JumpTo(next);
                _cur = cur;
                next = landing;
                if (i > 0)
                    next = CatchExit(eh, landing);
                else
                {
                    End(Op.CatchRet, landing);
                    _cur = null;
                    return;
                }
            }
            JumpTo(next ?? Goto(zone, target));
        }

        // Между finally внутри catch и выходом из самого catch нужен блок в фанклете.
        private Block CatchExit(EhClause eh, Block landing)
        {
            Block exit = _f.NewBlock();
            HandlerRegion(eh, exit);
            exit.Reachable = true;
            Block cur = _cur;
            _cur = exit;
            End(Op.CatchRet, landing);
            _cur = cur;
            return exit;
        }

        private void HandlerRegion(EhClause eh, Block block)
        {
            block.Handler = _f.Eh.IndexOf(eh);
            block.Try = eh.EnclosingTry;
            block.Funclet = eh.Funclet;
        }

        private void CollectSteps(Zone zone, int from, int target, List<(Zone, int, bool)> steps)
        {
            ILExceptionRegion[] regions = _fr.Regions;
            var found = new List<(int Size, int Clause, bool Catch)>();
            for (int i = 0; i < regions.Length; i++)
            {
                ref ILExceptionRegion r = ref regions[i];
                if (i == zone.Clause || r.TryOffset < zone.Start || r.TryOffset + r.TryLength > zone.End)
                    continue;
                int tryEnd = r.TryOffset + r.TryLength, handlerEnd = r.HandlerOffset + r.HandlerLength;
                if (r.Kind == ILExceptionRegionKind.Finally && from >= r.TryOffset && from < tryEnd && !(target >= r.TryOffset && target < tryEnd))
                    found.Add((r.TryLength, i, false));
                if (r.Kind is ILExceptionRegionKind.Catch or ILExceptionRegionKind.Filter && from >= r.HandlerOffset && from < handlerEnd && !(target >= r.HandlerOffset && target < handlerEnd))
                    found.Add((r.HandlerLength, i, true));
            }
            found.Sort((a, b) => a.Size - b.Size);
            foreach ((_, int clause, bool isCatch) in found)
                steps.Add((zone, clause, isCatch));
        }

        /// <summary>Повторяет тело finally на обычном пути. Вызов фанклета остаётся только для исключений.</summary>
        private Block CloneFinally(Zone zone, int clause, Block next)
        {
            zone.Clones ??= [];
            if (zone.Clones.TryGetValue((clause, next.Id), out BlockWork ready))
                return ready.Block;
            ref ILExceptionRegion r = ref _fr.Regions[clause];
            EhClause eh = _f.Eh[ClauseOf(zone, clause)];
            var copy = new Zone
            {
                Parent = zone, Start = r.HandlerOffset, End = r.HandlerOffset + r.HandlerLength, Clause = clause, BlockAt = new BlockWork[r.HandlerLength], ClauseMap = new int[_fr.Regions.Length],
                Try = eh.EnclosingTry, Handler = eh.EnclosingHandler, InFilter = eh.InFilter, Next = next,
            };
            Array.Fill(copy.ClauseMap, -1);
            _budget -= r.HandlerLength;
            BlockWork work = BlockAt(copy, copy.Start);
            Enqueue(work);
            zone.Clones[(clause, next.Id)] = work;
            return work.Block;
        }

        private void EndFinally()
        {
            Zone zone = _work.Zone;
            if (zone.Next != null)
            {
                Regions(zone, _opStart, out _, out int handler, out _);
                if (handler < 0)
                {
                    _sp = _base;
                    JumpTo(zone.Next);
                    return;
                }
            }
            End(Op.EndFinally);
            _cur = null;
        }
    }

    /// <summary>Разбор потока байтов IL.</summary>
    internal static class IlOp
    {
        // Размер операнда: 0, 1, 2, 4, 8; 15 — таблица switch.
        private static readonly byte[] s_size = Build();

        private static byte[] Build()
        {
            var size = new byte[0x200];
            foreach (ILOpcode op in Enum.GetValues<ILOpcode>())
            {
                size[(int)op] = op switch
                {
                    ILOpcode.ldarg_s or ILOpcode.ldarga_s or ILOpcode.starg_s or ILOpcode.ldloc_s or ILOpcode.ldloca_s or ILOpcode.stloc_s or ILOpcode.ldc_i4_s or ILOpcode.leave_s or ILOpcode.unaligned or ILOpcode.no => 1,
                    >= ILOpcode.br_s and <= ILOpcode.blt_un_s => 1,
                    ILOpcode.ldarg or ILOpcode.ldarga or ILOpcode.starg or ILOpcode.ldloc or ILOpcode.ldloca or ILOpcode.stloc => 2,
                    ILOpcode.ldc_i8 or ILOpcode.ldc_r8 => 8,
                    ILOpcode.switch_ => 15,
                    >= ILOpcode.br and <= ILOpcode.blt_un => 4,
                    ILOpcode.ldc_i4 or ILOpcode.ldc_r4 or ILOpcode.jmp or ILOpcode.call or ILOpcode.calli or ILOpcode.callvirt or ILOpcode.cpobj or ILOpcode.ldobj or ILOpcode.ldstr or ILOpcode.newobj or ILOpcode.castclass
                        or ILOpcode.isinst or ILOpcode.unbox or ILOpcode.ldfld or ILOpcode.ldflda or ILOpcode.stfld or ILOpcode.ldsfld or ILOpcode.ldsflda or ILOpcode.stsfld or ILOpcode.stobj or ILOpcode.box or ILOpcode.newarr
                        or ILOpcode.ldelema or ILOpcode.ldelem or ILOpcode.stelem or ILOpcode.unbox_any or ILOpcode.refanyval or ILOpcode.mkrefany or ILOpcode.ldtoken or ILOpcode.leave or ILOpcode.ldftn or ILOpcode.ldvirtftn
                        or ILOpcode.initobj or ILOpcode.constrained or ILOpcode.sizeof_ => 4,
                    _ => 0,
                };
            }
            return size;
        }

        public static int Next(byte[] code, ref int at, out int operand)
        {
            int op = code[at++];
            if (op == 0xfe)
                op = 0x100 + code[at++];
            operand = at;
            int size = s_size[op];
            at += size == 15 ? 4 + 4 * BitConverter.ToInt32(code, at) : size;
            return op;
        }
    }
}
