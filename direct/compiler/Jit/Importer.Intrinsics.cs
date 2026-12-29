// Методы, которые понимает сам генератор.
using System;

using ILCompiler;
using ILCompiler.DependencyAnalysis;

using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;

namespace Sfah.Direct
{
    internal sealed unsafe partial class Importer
    {
        /// <summary>Заменяет вызов своим кодом. Ложь — обычный вызов; аргументы тогда остаются на стеке.</summary>
        private bool TryIntrinsic(MethodDesc method, MethodDesc declared, ref CORINFO_RESOLVED_TOKEN resolved, ref CORINFO_CALL_INFO info, TypeDesc constrained, int count)
        {
            if (method is ArrayMethod array)
                return ArrayAccess(array, declared);
            // У классов X86 пометка стоит на классе, а не на методах.
            if (!method.IsIntrinsic && !HardwareIntrinsicHelpers.IsHardwareIntrinsic(method))
                return false;
            MethodDesc known = declared.IsIntrinsic ? declared : method;
            if (known.OwningType is not MetadataType owner)
                return false;
            string ns = owner.GetNamespace(), type = owner.GetName(), name = known.GetName();
            // У вложенных классов вроде Sse2.X64 своего пространства имён нет.
            if (ns.Length == 0 && owner.ContainingType is MetadataType)
                ns = Outer(owner).GetNamespace();
            int before = _sp;
            if (ns.StartsWith("System.Runtime.Intrinsics", StringComparison.Ordinal) || (ns == "System.Numerics" && type.StartsWith("Vector", StringComparison.Ordinal)))
                return HardwareIntrinsic(ns, type, name, known, method);
            if (Expand(ns, type, name, known, ref resolved, ref info, count))
                return true;
            if (_sp != before && _abort == null)
                throw new InvalidOperationException("стек сдвинут: " + known);
            // Тело такого метода вызывает само себя или бросает «недостижимо»: без своей замены вызов неверен.
            if (IsSelfRecursive(method))
                throw new NotSupportedYet("intrinsic " + ns + "." + type + "." + name);
            return false;
        }

        // Длина тела ничего не значит: Avx2.GatherVector128 перебирает допустимые множители в switch и на каждый зовёт себя.
        private bool IsSelfRecursive(MethodDesc method)
        {
            if (method.IsAbstract || method.IsInternalCall || method.IsPInvoke || method.IsUnboxingThunk())
                return false;
            MethodIL il = _ee.DCompilation.GetMethodIL(method);
            if (il == null)
                return false;
            byte[] code = il.GetILBytes();
            int at = 0;
            while (at < code.Length)
            {
                int op = IlOp.Next(code, ref at, out int arg);
                if ((ILOpcode)op == ILOpcode.newobj && il.GetObject(BitConverter.ToInt32(code, arg)) is MethodDesc { OwningType: MetadataType thrown } && thrown.GetName() == "UnreachableException")
                    return true;
                if ((ILOpcode)op is ILOpcode.call or ILOpcode.callvirt && il.GetObject(BitConverter.ToInt32(code, arg)) is MethodDesc callee && callee.GetTypicalMethodDefinition() == method.GetTypicalMethodDefinition())
                    return true;
            }
            return false;
        }

        private int _nextContext;

        // ---------- Многомерные массивы ----------

        private bool ArrayAccess(ArrayMethod method, MethodDesc declared)
        {
            if (method.Kind is not (ArrayMethodKind.Get or ArrayMethodKind.Set or ArrayMethodKind.Address))
                return false;
            // Нижние границы у NativeAOT всегда ноль. Вместо массива ранга один может прийти обычный вектор, у него другой заголовок.
            // Рангом выше трёх и записи ссылок с проверкой типа занимается обычный вызов.
            var type = (ArrayType)declared.OwningType;
            TypeDesc element = type.ElementType;
            int rank = type.Rank;
            if (rank > 3 || rank == 1 || (method.Kind != ArrayMethodKind.Get && !element.IsValueType))
                return false;
            Slot value = method.Kind == ArrayMethodKind.Set ? PopSlot() : default;
            var index = new int[rank];
            for (int i = rank - 1; i >= 0; i--)
                index[i] = Narrow(PopVal());
            int array = PopVal();
            // Заголовок: длина в 8, затем rank длин и rank нижних границ.
            int linear = 0;
            for (int i = 0; i < rank; i++)
            {
                int length = Load(Mem.I32, array, 16 + 4 * i, InsFlags.Invariant);
                int at = index[i];
                Emit(Op.BoundsCheck, Ty.Void, at, length);
                linear = i == 0 ? ToNative(at, false) : Bin(Op.Add, Ty.I64, Bin(Op.Mul, Ty.I64, linear, ToNative(length, false)), ToNative(at, false));
            }
            TypeInfo info = TypeInfo.Of(element);
            (int scaled, byte scale) = Scaled(linear, info.Size);
            int address = Emit(Op.Lea, Ty.ByRef, array, scaled, imm: 16 + 8 * rank, scale: scale, flags: InsFlags.NonNull);
            if (method.Kind == ArrayMethodKind.Address)
                Push(address, TByRef);
            else if (method.Kind == ArrayMethodKind.Get)
                Push(LoadSlot(info, address, 0, InsFlags.NonFaulting));
            else
                StoreSlot(info, address, value, 0, InsFlags.NonFaulting);
            return true;
        }

        // ---------- Остальное ----------

        private bool Expand(string ns, string type, string name, MethodDesc method, ref CORINFO_RESOLVED_TOKEN resolved, ref CORINFO_CALL_INFO info, int count)
        {
            MethodSignature sig = method.Signature;
            switch (ns)
            {
                case "System":
                    switch (type)
                    {
                        case "Object" when name == "GetType": return ObjectGetType();
                        case "Type": return TypeMethod(name);
                        case "String":
                            if (name == "get_Length")
                            {
                                PushVal(Load(Mem.I32, PopVal(), 8, InsFlags.Invariant));
                                return true;
                            }
                            if (name == "get_Chars")
                            {
                                int at = Narrow(PopVal()), text = PopVal();
                                Emit(Op.BoundsCheck, Ty.Void, at, Load(Mem.I32, text, 8, InsFlags.Invariant));
                                PushVal(Emit(Op.Load, Ty.I32, text, ToNative(at, false), imm: 12, sub: (byte)Mem.U16, scale: 2));
                                return true;
                            }
                            return false;
                        case "Double" or "Single" when name == "ConvertToIntegerNative": return NativeConvert(method);
                        case "Math" or "MathF" or "Double" or "Single": return MathMethod(name, sig);
                        case "BitConverter": return BitCast(name);
                        case "GC" when name == "KeepAlive":
                            Emit(Op.KeepAlive, Ty.Void, PopVal());
                            return true;
                        case "Activator" when name is "AllocatorOf" or "DefaultConstructorOf": return RawHandle(ref resolved);
                    }
                    return false;
                case "Internal.Runtime" when type == "MethodTable" && name == "Of": return RawHandle(ref resolved);
                case "System.Runtime.CompilerServices" when type == "RuntimeHelpers": return Helpers(name, method, ref resolved);
                case "System.Runtime.CompilerServices" when type == "AsyncHelpers": return AsyncIntrinsic(name);
                case "System.Runtime.CompilerServices" when type == "Unsafe": return false;
                case "System.Threading" when type == "Thread" && name == "FastPollGC":
                    Emit(Op.GcPoll, Ty.Void);
                    return true;
                case "System.Runtime.InteropServices" when type == "MemoryMarshal" && name == "GetArrayDataReference" && method.HasInstantiation:
                {
                    int array = PopVal();
                    NullCheck(array);
                    Push(AddImmTyped(array, 16, Ty.ByRef), TByRef);
                    _f.Ins[Top().Val].Flags |= InsFlags.NonNull;
                    return true;
                }
                case "System.Threading" when type == "Interlocked": return Interlocked(name, sig);
                case "System.Threading" when type == "Volatile": return Volatile(name, sig);
                case "System.Numerics" when type == "BitOperations": return Bits(name, sig);
                case "System.Buffers.Binary" when type == "BinaryPrimitives" && name == "ReverseEndianness": return Swap(sig);
            }
            return false;
        }

        private bool RawHandle(ref CORINFO_RESOLVED_TOKEN resolved)
        {
            CORINFO_GENERICHANDLE_RESULT result = default;
            _ee.DExpandRawHandle(ref resolved, ref result);
            int value = LookupValue(ref result.lookup);
            if (_abort == null)
                Push(value, TNint);
            return true;
        }

        private bool ObjectGetType()
        {
            ref Slot self = ref Top();
            if (self.Kind != SlotKind.Value || _f.Ins[self.Val].Ty != Ty.Ref)
                return false;
            Slot obj = PopSlot();
            int table = Load(Mem.I64, obj.Val, 0, InsFlags.Invariant);
            int id = CallHelper(CorInfoHelpFunc.CORINFO_HELP_TYPEHANDLE_TO_RUNTIMETYPE, Ty.Ref, table);
            _f.Ins[id].Flags |= InsFlags.NonNull;
            MarkPure(id);
            Push(id, TypeInfo.Of(_ee.DContext.SystemModule.GetKnownType("System"u8, "Type"u8)));
            return true;
        }

        private bool TypeMethod(string name)
        {
            TypeInfo type = TypeInfo.Of(_ee.DContext.SystemModule.GetKnownType("System"u8, "Type"u8));
            switch (name)
            {
                case "GetTypeFromHandle" when Top().Kind == SlotKind.TypeHandle:
                {
                    Slot slot = Pop();
                    Push(new Slot { Kind = SlotKind.TypeOf, T = type, Cls = type.Type, Extra = slot.Extra });
                    return true;
                }
                case "op_Equality" or "op_Inequality":
                {
                    if (TryCompareTypes(name == "op_Equality" ? 0 : 5, out int result))
                    {
                        PushVal(result);
                        return true;
                    }
                    // Типы среды существуют в одном экземпляре, сравнение ссылок верно, если одна сторона — точно тип среды.
                    if (Top(0).Kind == SlotKind.TypeOf || Top(1).Kind == SlotKind.TypeOf)
                    {
                        int b = PopVal(), a = PopVal();
                        PushVal(Cmp(name == "op_Equality" ? Cond.Eq : Cond.Ne, a, b));
                        return true;
                    }
                    return false;
                }
                case "GetEnumUnderlyingType" when Top().Kind == SlotKind.TypeOf && ((TypeToken)Top().Extra).Type is { IsEnum: true } known && !known.IsCanonicalSubtype(CanonicalFormKind.Any):
                {
                    Pop();
                    int value = _ee.DRuntimeType(known.UnderlyingType) is { } ready ? StringObject(ready) : 0;
                    if (value == 0)
                        throw new NotSupportedYet("тип значений перечисления");
                    Push(new Slot { Val = value, T = type, Cls = type.Type });
                    return true;
                }
                case "get_IsValueType" or "get_IsEnum" or "get_IsPrimitive" or "get_IsByRefLike" when Top().Kind == SlotKind.TypeOf:
                {
                    // За общим параметром __Canon всегда ссылочный тип, поэтому ответ известен и в общем коде.
                    TypeDesc of = ((TypeToken)Top().Extra).Type;
                    if (of.IsCanonicalDefinitionType(CanonicalFormKind.Universal))
                        return false;
                    bool yes = name switch
                    {
                        "get_IsValueType" => of.IsValueType, "get_IsEnum" => of.IsEnum, "get_IsByRefLike" => of.IsByRefLike,
                        _ => of.IsPrimitive && !of.IsVoid && !of.IsEnum,
                    };
                    Pop();
                    PushVal(Const(yes ? 1 : 0));
                    return true;
                }
            }
            return false;
        }

        private bool MathMethod(string name, MethodSignature sig)
        {
            if (sig.Length == 0)
                return false;
            Ty ty = TypeInfo.Of(sig[0]).Ty;
            if (!ty.IsFloat())
                return false;
            Op op = name switch { "Sqrt" => Op.FSqrt, "Abs" => Op.FAbs, "Floor" or "Ceiling" or "Truncate" => Op.FRound, "Round" when sig.Length == 1 => Op.FRound, _ => Op.Nop };
            if (op != Op.Nop && sig.Length == 1)
            {
                int a = Coerce(PopVal(), ty);
                // Режимы roundsd: 9 — вниз, 10 — вверх, 11 — к нулю, 8 — к чётному.
                PushVal(Emit(op, ty, a, sub: (byte)(name switch { "Floor" => 9, "Ceiling" => 10, "Truncate" => 11, _ => 8 })));
                return true;
            }
            if (name == "MultiplyAddEstimate" && sig.Length == 3)
            {
                // Без FMA в базовом наборе это умножение и сложение.
                int c = Coerce(PopVal(), ty), b = Coerce(PopVal(), ty), a = Coerce(PopVal(), ty);
                PushVal(Emit(Op.FAdd, ty, Emit(Op.FMul, ty, a, b), c));
                return true;
            }
            if (name is "ReciprocalEstimate" or "ReciprocalSqrtEstimate" && ty == Ty.F32)
            {
                int a = FromScalar(El.F32, Coerce(PopVal(), ty), true);
                PushVal(Element(El.F32, V2(name == "ReciprocalEstimate" ? SseOp.Rcpss : SseOp.Rsqrtss, a, a), 0));
                return true;
            }
            if (name is "ReciprocalEstimate" or "ReciprocalSqrtEstimate")
            {
                int a = Coerce(PopVal(), ty);
                if (name == "ReciprocalSqrtEstimate")
                    a = Emit(Op.FSqrt, ty, a);
                PushVal(Emit(Op.FDiv, ty, Emit(Op.ConstF, Ty.F64, imm: BitConverter.DoubleToInt64Bits(1.0)), a));
                return true;
            }
            string libm = name switch
            {
                "Acos" => "acos", "Acosh" => "acosh", "Asin" => "asin", "Asinh" => "asinh", "Atan" => "atan", "Atanh" => "atanh", "Atan2" => "atan2", "Cbrt" => "cbrt", "Cos" => "cos", "Cosh" => "cosh",
                "Exp" => "exp", "Log" when sig.Length == 1 => "log", "Log2" => "log2", "Log10" => "log10", "Pow" => "pow", "Sin" => "sin", "Sinh" => "sinh", "Tan" => "tan", "Tanh" => "tanh", _ => null,
            };
            // У самих этих методов тело — вызов среды, оно и останется.
            _ = libm;
            return false;
        }

        private bool BitCast(string name)
        {
            (Ty to, bool ok) = name switch
            {
                "DoubleToInt64Bits" or "DoubleToUInt64Bits" => (Ty.I64, true), "Int64BitsToDouble" or "UInt64BitsToDouble" => (Ty.F64, true),
                "SingleToInt32Bits" or "SingleToUInt32Bits" => (Ty.I32, true), "Int32BitsToSingle" or "UInt32BitsToSingle" => (Ty.F32, true), _ => (Ty.Void, false),
            };
            if (!ok)
                return false;
            Ty from = to switch { Ty.I64 => Ty.F64, Ty.F64 => Ty.I64, Ty.I32 => Ty.F32, _ => Ty.I32 };
            int bits = Emit(Op.Bits, to, Coerce(PopVal(), from));
            if (to == Ty.I64)
                Push(bits, TLong);
            else
                PushVal(bits);
            return true;
        }

        private bool Helpers(string name, MethodDesc method, ref CORINFO_RESOLVED_TOKEN resolved)
        {
            if (name == "SetNextCallGenericContext")
            {
                // Приказ генератору: скрытый аргумент следующего вызова. Тело метода только бросает.
                _nextContext = PopVal();
                return true;
            }
            if (name == "SetNextCallAsyncContinuation")
            {
                if (_fr.Parent != null)
                    throw new NotSupportedYet("SetNextCallAsyncContinuation во встроенном методе");
                _nextCont = PopVal();
                return true;
            }
            if (name == "IsRuntimeAsync")
            {
                PushVal(Const(_async && _fr.Parent == null ? 1 : 0));
                return true;
            }
            switch (name)
            {
                case "IsReferenceOrContainsReferences":
                {
                    TypeDesc of = method.Instantiation[0];
                    if (of.IsCanonicalDefinitionType(CanonicalFormKind.Any))
                        PushVal(Const(1));
                    else
                        PushVal(Const(!of.IsValueType || TypeInfo.Of(of).HasGc ? 1 : 0));
                    return true;
                }
                case "IsKnownConstant":
                {
                    Slot slot = Pop();
                    PushVal(Const(slot.Kind == SlotKind.Value && (_f.Ins[slot.Val].Op == Op.Const || slot.Extra is string) ? 1 : 0));
                    return true;
                }
                case "GetMethodTable":
                {
                    int obj = PopVal();
                    Push(Load(Mem.I64, obj, 0, InsFlags.Invariant), TNint);
                    return true;
                }
                case "InitializeArray":
                {
                    if (Top().Extra is not FieldDesc field || Top().Val != 0)
                        return false;
                    // Настоящий метод в NativeAOT только бросает исключение, а раскрывает ли вызов RyuJIT, зависит от вида IL перед ним.
                    // Раскрываем сразу за созданием массива с известной длиной; остальное решает он сам.
                    Pop();
                    Slot array = PopSlot();
                    int dup = _opStart - 6;
                    bool fresh = dup >= 5 && _fr.Code[dup] == (byte)ILOpcode.dup && _fr.Code[dup - 5] is (byte)ILOpcode.newarr or (byte)ILOpcode.newobj;
                    if (!fresh || array.Cls is not ArrayType { ElementType: { } element } || _f.Ins[array.Val].Sym is not CallInfo make || Elements(make) is not (> 0 and var length))
                        throw new NotSupportedYet("InitializeArray неизвестного массива");
                    TypeInfo each = TypeInfo.Of(element);
                    long size = length * each.Size;
                    ISymbolNode data = null;
                    if (!each.IsStruct && !each.HasGc && size <= int.MaxValue)
                        _ee.DArrayInitData(field, (uint)size, out data);
                    if (data == null)
                        throw new NotSupportedYet("InitializeArray без данных");
                    int skip = array.Cls.IsSzArray ? 16 : 16 + 8 * ((ArrayType)array.Cls).Rank;
                    Emit(Op.CopyBlk, Ty.Void, AddImm(array.Val, skip), Sym(data), imm: size, sym: FrameBuffer((int)size), flags: InsFlags.NonFaulting);
                    return true;
                }
                case "CreateSpan":
                {
                    if (Top().Extra is not FieldDesc field || Top().Val != 0)
                        return false;
                    TypeDesc element = method.Instantiation[0];
                    TypeInfo span = TypeInfo.Of(method.Signature.ReturnType);
                    int elementSize = TypeInfo.Of(element).Size;
                    Pop();
                    int bytes = TypeInfo.Of(field.FieldType).Size;
                    _ee.DArrayInitData(field, (uint)bytes, out ISymbolNode data);
                    if (data == null || span.Leaves is not { Length: 2 })
                        throw new NotSupportedYet("CreateSpan без данных");
                    int var = NewTemp(span);
                    Store(Mem.ByRef, AddrOf(var, span.Leaves[0].Offset), Sym(data));
                    Store(Mem.I32, AddrOf(var, span.Leaves[1].Offset), Const(bytes / elementSize));
                    Push(StructSlot(var, span, true));
                    return true;
                }
            }
            return false;
        }

        // Сколько элементов в массиве, который создаёт этот вызов, -1 — неизвестно.
        private long Elements(CallInfo make)
        {
            if (make.Helper == CorInfoHelpFunc.CORINFO_HELP_NEW_MDARR)
                return make.Elements;
            return make.NewArray && IsConst(Unwrap(make.Args[1].Val), out long length) ? length : -1;
        }

        private int Unwrap(int id)
        {
            while (_f.Ins[id].Op is Op.Sext32 or Op.Zext32 or Op.Mov)
                id = _f.Ins[id].A;
            return id;
        }

        private bool Interlocked(string name, MethodSignature sig)
        {
            if (name is "MemoryBarrier")
            {
                Emit(Op.Fence, Ty.Void);
                return true;
            }
            if (name is not ("Exchange" or "CompareExchange" or "ExchangeAdd" or "And" or "Or") || sig.Length < 2)
                return false;
            TypeInfo type = TypeInfo.Of(sig[1]);
            if (type.IsStruct || type.Ty.IsVector())
                return false;
            if (type.Ty == Ty.Ref)
            {
                // Барьер внутри помощника.
                if (name == "Exchange")
                {
                    int val = Coerce(PopVal(), Ty.Ref), at = PopVal();
                    // Сбой внутри помощника среда за NullReferenceException не примет.
                    NullCheck(at);
                    Push(DirectCall(_ee.DFactory.ExternFunctionSymbol(new Internal.Text.Utf8String("RhpCheckedXchg"u8)), Ty.Ref, at, val), type);
                    return true;
                }
                if (name == "CompareExchange")
                {
                    int old = Coerce(PopVal(), Ty.Ref), val = Coerce(PopVal(), Ty.Ref), at = PopVal();
                    // Сбой внутри помощника среда за NullReferenceException не примет.
                    NullCheck(at);
                    Push(DirectCall(_ee.DFactory.ExternFunctionSymbol(new Internal.Text.Utf8String("RhpCheckedLockCmpXchg"u8)), Ty.Ref, at, val, old), type);
                    return true;
                }
                return false;
            }
            Ty ty = type.Ty;
            if (!ty.IsInt() || (name is "And" or "Or" && type.Size < 4))
                return false;
            int comparand = name == "CompareExchange" ? Coerce(PopVal(), ty) : 0;
            int value = Coerce(PopVal(), ty), addr = PopVal();
            SaveExposed();
            int id;
            if (name is "And" or "Or")
            {
                // Прежнее значение нужно редко, но нужно: цикл сравнения с обменом.
                int var = _f.NewVar(ty, null);
                StoreVar(var, Load(type.Mem, addr, flags: InsFlags.Volatile));
                Block loop = NewBlockLike(_cur), next = NewBlockLike(_cur);
                JumpTo(loop);
                Enter(loop);
                int old = LoadVar(var);
                int seen = Emit(Op.CmpXchg, ty, addr, Emit(name == "And" ? Op.And : Op.Or, ty, old, value), old, sub: (byte)type.Mem);
                StoreVar(var, seen);
                Branch(Cmp(Cond.Eq, seen, old), next, loop);
                Enter(next);
                id = LoadVar(var);
            }
            else
            {
                id = Emit(name switch { "Exchange" => Op.Xchg, "ExchangeAdd" => Op.Xadd, _ => Op.CmpXchg }, ty, addr, value, comparand, sub: (byte)type.Mem);
                if (type.Size < 4)
                    id = Emit(type.Mem switch { Mem.I8 => Op.Sext8, Mem.U8 => Op.Zext8, Mem.I16 => Op.Sext16, _ => Op.Zext16 }, Ty.I32, id);
            }
            Push(id, type);
            return true;
        }

        private bool Volatile(string name, MethodSignature sig)
        {
            switch (name)
            {
                case "Read" when sig.Length == 1:
                {
                    TypeInfo type = TypeInfo.Of(((ByRefType)sig[0]).ParameterType);
                    if (type.IsStruct || type.Ty.IsVector())
                        return false;
                    Push(LoadSlot(type, PopVal(), 0, InsFlags.Volatile));
                    return true;
                }
                case "Write" when sig.Length == 2:
                {
                    TypeInfo type = TypeInfo.Of(sig[1]);
                    if (type.IsStruct || type.Ty.IsVector())
                        return false;
                    Slot value = PopSlot();
                    int addr = PopVal();
                    SaveExposed();
                    StoreSlot(type, addr, value, 0, InsFlags.Volatile);
                    return true;
                }
                case "ReadBarrier" or "WriteBarrier":
                    // В x64 обычные чтения и записи уже упорядочены, нужен запрет только самому генератору.
                    Emit(Op.Fence, Ty.Void, sub: 1);
                    return true;
            }
            return false;
        }

        private bool Bits(string name, MethodSignature sig)
        {
            TypeInfo type = TypeInfo.Of(sig[0]);
            Ty ty = type.Ty;
            if (!ty.IsInt() || type.Size < 4)
                return false;
            switch (name)
            {
                case "PopCount" when sig.Length == 1:
                {
                    int a = Coerce(PopVal(), ty);
                    PushVal(Narrow(Emit(Op.Popcnt, ty, a)));
                    return true;
                }
                case "RotateLeft" or "RotateRight":
                {
                    int by = Narrow(PopVal()), a = Coerce(PopVal(), ty);
                    int mask = ty == Ty.I32 ? 31 : 63;
                    Op op = name == "RotateLeft" ? Op.Rol : Op.Ror;
                    Push(IsConst(by, out long v) ? Bin(op, ty, a, Const(v & mask)) : Emit(op, ty, a, by), type);
                    return true;
                }
                case "TrailingZeroCount" or "LeadingZeroCount":
                {
                    int a = Coerce(PopVal(), ty);
                    PushVal(Narrow(Emit(name == "TrailingZeroCount" ? Op.Tzcnt : Op.Lzcnt, ty, a)));
                    return true;
                }
                case "Log2":
                {
                    int a = Coerce(PopVal(), ty);
                    PushVal(Narrow(Emit(Op.Bsr, ty, Bin(Op.Or, ty, a, Const(1, ty)))));
                    return true;
                }
            }
            return false;
        }

        private bool Swap(MethodSignature sig)
        {
            TypeInfo type = TypeInfo.Of(sig[0]);
            if (type.IsStruct || !type.Ty.IsInt())
                return false;
            int a = Coerce(PopVal(), type.Ty);
            if (type.Size == 1)
                Push(a, type);
            else if (type.Size == 2)
                Push(Emit(type.Mem == Mem.I16 ? Op.Sext16 : Op.Zext16, Ty.I32, Emit(Op.Bswap16, Ty.I32, a)), type);
            else
                Push(Emit(Op.Bswap, type.Ty, a), type);
            return true;
        }
    }
}
