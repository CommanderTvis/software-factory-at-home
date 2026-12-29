// Промежуточное представление прямого генератора кода: плоские массивы, значение — это номер инструкции.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using ILCompiler.DependencyAnalysis;

using Internal.TypeSystem;

namespace Sfah.Direct
{
    /// <summary>Тип значения в регистре. Struct бывает только у памяти, в регистрах таких значений нет.</summary>
    internal enum Ty : byte { Void, I32, I64, Ref, ByRef, F32, F64, V128, V256, V512, Struct }

    /// <summary>Как значение лежит в памяти. Короткие целые расширяются до I32 при чтении.</summary>
    internal enum Mem : byte { None, I8, U8, I16, U16, I32, I64, Ref, ByRef, F32, F64, V128, V256, V512 }

    /// <summary>Условия сравнений. Для дробных: обычные ложны на NaN, с окончанием U истинны.</summary>
    internal enum Cond : byte { Eq, Ne, Lt, Le, Gt, Ge, LtU, LeU, GtU, GeU, FEq, FNe, FLt, FLe, FGt, FGe, FEqU, FNeO, FLtU, FLeU, FGtU, FGeU }

    internal enum Op : byte
    {
        Nop,
        // Значения без операндов
        Const, ConstF, ConstV, SymAddr, TlsAddr, Param, LclAddr, CatchArg, Undef,
        // До построения SSA
        LdVar, StVar,
        Phi,
        // Память: адрес A + B * Scale + Imm
        Load, Store, StoreRef, CopyBlk, ZeroBlk, Lea,
        // Целые
        Add, Sub, Mul, And, Or, Xor, Shl, Shr, Sar, Rol, Ror, Neg, Not,
        Div, DivU, Rem, RemU, MulHi, MulHiU, AddOvf, SubOvf, MulOvf, AddOvfU, SubOvfU, MulOvfU,
        Popcnt, Lzcnt, Tzcnt, Bsf, Bsr, Bswap, Bswap16, BtTest, Crc32,
        // Дробные
        FAdd, FSub, FMul, FDiv, FNeg, FAbs, FSqrt, FRound, FMin, FMax,
        // Сравнения и выбор
        Cmp, Select,
        // Преобразования
        Sext8, Sext16, Sext32, Zext8, Zext16, Zext32, Trunc, I2F, L2F, U2F, UL2F, F2I, F2L, F2UI, F2UL, F2F, Bits, Mov,
        // Проверки: бросают исключение
        NullCheck, BoundsCheck, CheckOvf, CheckDivZero,
        // Вызовы
        Call, RetHi,
        // Атомарные
        Xchg, Xadd, CmpXchg, LockAnd, LockOr, LockXor, Fence, Pause,
        LocAlloc, GcPoll, KeepAlive, Hw, FramePtr, RetAddr,
        // Концы блоков
        Jump, Br, Switch, Ret, Unreachable, CallFinally, EndFinally, EndFilter, CatchRet,
        Count
    }

    [Flags]
    internal enum InsFlags : ushort
    {
        None = 0,
        Volatile = 1,
        /// <summary>Чтение, которое не может упасть: адрес точно верен.</summary>
        NonFaulting = 2,
        /// <summary>Содержимое не меняется: заголовок объекта, длина массива, словари дженериков.</summary>
        Invariant = 4,
        /// <summary>Запись ссылки в место, которое может быть и вне кучи: барьер с проверкой.</summary>
        CheckedBarrier = 8,
        /// <summary>Результат нужен только как флаги или вообще не нужен.</summary>
        Unused = 16,
        /// <summary>Инструкция поглощена соседней и сама кода не даёт.</summary>
        Folded = 32,
        /// <summary>Значение точно не null.</summary>
        NonNull = 64,
        Unaligned = 128,
        /// <summary>Запись точно в кадр: барьеры не нужны.</summary>
        Stack = 256,
        /// <summary>Адрес вектора обязан быть кратен 16, иначе исключение, как у стандартного генератора.</summary>
        Aligned = 512,
    }

    internal struct Ins
    {
        public Op Op;
        public Ty Ty;
        /// <summary>Вид памяти, условие или номер варианта: смысл зависит от Op.</summary>
        public byte Sub;
        public InsFlags Flags;
        public int A, B, C;
        public int Next, Prev;
        public int Block;
        /// <summary>Множитель индекса B в адресе, 0 — индекса нет.</summary>
        public byte Scale;
        public byte Lanes;
        public ushort Uses;
        public long Imm;
        public object Sym;

        public readonly Mem Mem => (Mem)Sub;
        public readonly Cond Cond => (Cond)Sub;
        public readonly bool Has(InsFlags f) => (Flags & f) != 0;
    }

    internal sealed class Block
    {
        public int Id;
        public int First, Last;
        /// <summary>Преемники: для Br сначала переход при истине, потом при лжи.</summary>
        public int[] Succ = [];
        public readonly List<int> Preds = [];
        /// <summary>Самая внутренняя область try и самый внутренний обработчик, -1 — нет. Номера в Func.Eh.</summary>
        public int Try = -1, Handler = -1;
        /// <summary>Номер фанклета, 0 — тело метода.</summary>
        public int Funclet;
        public bool Reachable, Cold, IsHandlerEntry, IsFilter;
        /// <summary>Сюда приходят, минуя обычные переходы: переменные надо читать из кадра.</summary>
        public bool ReloadsFrame;
        /// <summary>LoopHead — заголовок самого внутреннего цикла вокруг блока; у самого заголовка — внешнего.</summary>
        public int IDom = -1, DomDepth, Rpo = -1, LoopDepth, LoopHead = -1;
        public bool IsLoopHead;
        public int IlOffset = -1;
        // Для распределителя регистров
        public int From, To, Order;
        public ulong[] LiveIn, LiveOut;

        public void Reset()
        {
            Preds.Clear();
            Succ = [];
            First = Last = Funclet = DomDepth = LoopDepth = From = To = Order = 0;
            Try = Handler = IDom = Rpo = LoopHead = IlOffset = -1;
            Reachable = Cold = IsHandlerEntry = IsFilter = ReloadsFrame = IsLoopHead = false;
            LiveIn = LiveOut = null;
        }
    }

    internal enum EhKind : byte { Catch, Filter, Finally, Fault }

    internal sealed class EhClause
    {
        public EhKind Kind;
        public int TryStart, TryEnd, HandlerStart, HandlerEnd, FilterStart;
        public int ClassToken;
        /// <summary>Самые внутренние области вокруг этой: try и обработчик.</summary>
        public int EnclosingTry = -1, EnclosingHandler = -1;
        public int HandlerBlock, FilterBlock;
        public int Funclet, FilterFunclet;
        /// <summary>Чей это токен класса, номер области в IL и участок: у catch одного try они общие.</summary>
        public Internal.IL.MethodIL IL;
        public int Order;
        public object ZoneId;
        public bool InFilter;
        /// <summary>Первая запись с тем же try, -1 — это она и есть.</summary>
        public int SameTryAs = -1;
    }

    /// <summary>Локальная переменная метода, временная или поле разобранной структуры.</summary>
    internal struct Var
    {
        public Ty Ty;
        public Mem Mem;
        public TypeInfo Type;
        /// <summary>Взят адрес, живёт в кадре.</summary>
        public bool InMemory;
        public bool Pinned;
        /// <summary>Адрес ушёл туда, где его не проследить.</summary>
        public bool Escapes;
        /// <summary>Нужна обработчику: каждая запись повторяется в кадр.</summary>
        public bool WriteThrough;
        public bool IsParam;
        public bool MustZero;
        /// <summary>Смещение в кадре от rbp, если есть место.</summary>
        public int Frame;
        public bool HasFrame;
        /// <summary>Аргумент, переданный в стеке: место принадлежит вызывающему.</summary>
        public bool Incoming;
        public int FirstField, FieldCount;
        /// <summary>Чьё это поле и где оно в структуре.</summary>
        public int Parent, ParentOffset;
        /// <summary>Одно присваивание на весь метод: точный тип значения переносится на чтения.</summary>
        public TypeDesc ExactType;
        public bool ExactKnown;
        public int Stores;
        /// <summary>Уже разобрана построением SSA; есть обращения; адрес виден чужому коду.</summary>
        public bool Done, Seen, Exposed, Used;
    }

    internal enum ArgPlace : byte { Gpr, Xmm, Stack, StackCopy }

    internal struct CallArg
    {
        public int Val;
        public Ty Ty;
        public ArgPlace Place;
        /// <summary>Вид записи для Stack: у полей разобранной структуры бывают короткие.</summary>
        public Mem Mem;
        /// <summary>Номер регистра или смещение от rsp.</summary>
        public int Loc;
        /// <summary>Для StackCopy: Val — адрес структуры, Size — её размер.</summary>
        public int Size;
        public TypeInfo Type;
    }

    internal enum CallKind : byte { Direct, Indirect, IndirectMem, Tail }

    internal sealed class CallInfo
    {
        public CallKind Kind;
        public ISymbolNode Target;
        /// <summary>Адрес для Indirect, база для IndirectMem.</summary>
        public int TargetVal;
        public int TargetDisp;
        public CallArg[] Args;
        public int ArgCount;
        public int StackSize;
        public Ty Ret, RetHi;
        /// <summary>Где результат: rax/xmm0, вторая половина rdx/rax/xmm1/xmm0.</summary>
        public bool RetInXmm, RetHiInXmm;
        public bool NoReturn, NoGc;
        /// <summary>Повторный вызов с теми же аргументами даёт то же самое и ничего не меняет: базы статиков, словари, typeof.</summary>
        public bool Pure;
        /// <summary>Запуск конструктора класса: повтор лишний, но первый вызов нужен и без результата.</summary>
        public bool Init;
        /// <summary>TailSite — сразу за вызовом в IL стоит ret, MustJump — перед ним tail. или это jmp: без прыжка нельзя. Jump — вызов стал прыжком.</summary>
        public bool TailSite, MustJump, Jump;
        public bool NoSideEffects, NewArray;
        /// <summary>Число элементов нового многомерного массива, если все длины — константы, иначе -1.</summary>
        public long Elements = -1;
        /// <summary>Какие регистры портит. 0 — все несохраняемые.</summary>
        public uint KillGpr, KillXmm;
        public bool CustomKills;
        /// <summary>Неуправляемый вызов: al = число регистров xmm не нужно, но кадр перехода уже построен.</summary>
        public bool Unmanaged;
        public int XmmCount;
        /// <summary>Во время вызова сборщик ходит по кадру без сохранённых регистров: ссылки не должны лежать в регистрах.</summary>
        public bool KillAll, PInvokeBegin;
        /// <summary>Адрес ячейки интерфейсного вызова, идёт в r11.</summary>
        public int CellVal;
        /// <summary>Возвращённое короткое целое уже расширено.</summary>
        public Mem Small;
        public Internal.JitInterface.CorInfoHelpFunc Helper;
        public MethodDesc Method;
        public int IlOffset;
        /// <summary>Возвращаемое значение точно не null.</summary>
        public bool RetNonNull;
        /// <summary>Соглашение async: rcx возвращает продолжение, его берёт RetHi с Imm = 1. AsyncState — номер точки приостановки с единицы.</summary>
        public bool Async;
        public int AsyncState;
        /// <summary>Переменная, которую вызванный целиком заполняет через буфер результата.</summary>
        public int BufferVar = -1;
        /// <summary>Чьи статики готовит вызов и с какой базой он возвращается: такой вызов разворачивается в проверку на месте.</summary>
        public MetadataType StaticOf;
        public bool StaticGc;

        public CallInfo Clone()
        {
            var copy = (CallInfo)MemberwiseClone();
            copy.Args = Args?.AsSpan().ToArray();
            return copy;
        }

        public void Add(int val, Ty ty, ArgPlace place, int loc, int size = 0, TypeInfo type = null)
        {
            Args ??= new CallArg[6];
            if (ArgCount == Args.Length)
                Array.Resize(ref Args, ArgCount * 2);
            Args[ArgCount++] = new CallArg { Val = val, Ty = ty, Place = place, Loc = loc, Size = size, Type = type };
        }
    }

    /// <summary>Метод в работе. Один объект на поток, массивы переживают методы.</summary>
    internal sealed class Func
    {
        public Ins[] Ins = new Ins[4096];
        public int InsCount = 1; // Номер 0 — «нет значения».
        public readonly List<Block> Blocks = [];
        public Var[] Vars = new Var[256];
        public int VarCount;
        public readonly List<EhClause> Eh = [];
        /// <summary>Операнды Phi: у инструкции A — начало, B — число.</summary>
        public int[] PhiArgs = new int[1024];
        public int PhiArgCount;
        public int FuncletCount = 1;
        public int[] Order = [];
        public bool HasLocAlloc, HasCalls, HasPInvoke;
        public int PInvokeFrame = -1, RetBuffer = -1, ReverseFrame = -1;
        /// <summary>Метод возвращает в rcx продолжение: операнд C у Ret, без него ноль. AsyncStates — сколько у метода точек приостановки.</summary>
        public bool Async;
        public int AsyncStates;
        public Ty Ret0, Ret1;
        /// <summary>Сколько байтов аргументов лежит в кадре вызывающего.</summary>
        public int IncomingStack;
        /// <summary>Стек вычислений разбора IL: служит всем методам по очереди.</summary>
        public readonly Slot[] Stack = new Slot[64];

        public void Reset()
        {
            Array.Clear(Ins, 0, Math.Min(InsCount, Ins.Length));
            InsCount = 1;
            Blocks.Clear();
            Array.Clear(Vars, 0, VarCount);
            VarCount = 0;
            Eh.Clear();
            PhiArgCount = 0;
            FuncletCount = 1;
            HasLocAlloc = HasCalls = HasPInvoke = false;
            PInvokeFrame = RetBuffer = ReverseFrame = -1;
            Ret0 = Ret1 = Ty.Void;
            IncomingStack = 0;
            Async = false;
            AsyncStates = 0;
            Order = [];
        }

        public ref Ins this[int id] => ref Ins[id];

        /// <summary>Нужны ли номера строк в стеке исключения. Тогда у каждой инструкции записано смещение в IL самого метода; у встроенного — место его вызова.</summary>
        public bool Lined;
        public int[] Lines = [];
        public int At = -1;

        private static readonly bool s_moves = Environment.GetEnvironmentVariable("SFAH_DIRECT_MOVES") == "1";

        public int NewIns(Op op, Ty ty)
        {
            if (InsCount == Ins.Length)
                Array.Resize(ref Ins, InsCount * 2);
            else if (s_moves && InsCount < 800)
            {
                // Проверка самого генератора: ссылка, пережившая NewIns, указывает теперь в пустоту.
                Ins[] old = Ins;
                Ins = (Ins[])old.Clone();
                Array.Clear(old, 0, InsCount);
            }
            ref Ins i = ref Ins[InsCount];
            i = default;
            i.Op = op;
            i.Ty = ty;
            if (Lined)
            {
                if (InsCount >= Lines.Length)
                    Array.Resize(ref Lines, Ins.Length);
                Lines[InsCount] = At;
            }
            return InsCount++;
        }

        private readonly List<Block> _pool = [];

        public Block NewBlock()
        {
            // Блоки прошлых методов служат снова: их списки уже нужного размера.
            Block block;
            if (Blocks.Count < _pool.Count)
                (block = _pool[Blocks.Count]).Reset();
            else
                _pool.Add(block = new Block());
            block.Id = Blocks.Count;
            Blocks.Add(block);
            return block;
        }

        public int NewVar(Ty ty, TypeInfo type)
        {
            if (VarCount == Vars.Length)
                Array.Resize(ref Vars, VarCount * 2);
            ref Var v = ref Vars[VarCount];
            v = default;
            v.Ty = ty;
            v.Type = type;
            v.Mem = type?.Mem ?? TypeInfo.MemOf(ty);
            v.Parent = -1;
            v.InMemory = ty == Ty.Struct;
            return VarCount++;
        }

        public void Append(Block block, int id)
        {
            ref Ins i = ref Ins[id];
            i.Block = block.Id;
            i.Next = 0;
            i.Prev = block.Last;
            if (block.Last != 0)
                Ins[block.Last].Next = id;
            else
                block.First = id;
            block.Last = id;
        }

        public void InsertBefore(int at, int id)
        {
            ref Ins i = ref Ins[id];
            ref Ins next = ref Ins[at];
            i.Block = next.Block;
            i.Next = at;
            i.Prev = next.Prev;
            if (next.Prev != 0)
                Ins[next.Prev].Next = id;
            else
                Blocks[next.Block].First = id;
            next.Prev = id;
        }

        public void InsertAfter(int at, int id)
        {
            if (Ins[at].Next != 0)
                InsertBefore(Ins[at].Next, id);
            else
                Append(Blocks[Ins[at].Block], id);
        }

        /// <summary>В начало блока, но после Phi.</summary>
        public void InsertAtStart(Block block, int id)
        {
            int at = block.First;
            while (at != 0 && Ins[at].Op is Op.Phi or Op.CatchArg)
                at = Ins[at].Next;
            if (at != 0)
                InsertBefore(at, id);
            else
                Append(block, id);
        }

        public void Remove(int id, bool keep = false)
        {
            ref Ins i = ref Ins[id];
            Block block = Blocks[i.Block];
            if (i.Prev != 0)
                Ins[i.Prev].Next = i.Next;
            else
                block.First = i.Next;
            if (i.Next != 0)
                Ins[i.Next].Prev = i.Prev;
            else
                block.Last = i.Prev;
            if (!keep)
                i.Op = Op.Nop;
        }

        public Span<int> Phi(int id) => PhiArgs.AsSpan(Ins[id].A, Ins[id].B);

        public int NewPhiArgs(int count)
        {
            while (PhiArgCount + count > PhiArgs.Length)
                Array.Resize(ref PhiArgs, PhiArgs.Length * 2);
            int at = PhiArgCount;
            PhiArgs.AsSpan(at, count).Clear();
            PhiArgCount += count;
            return at;
        }

        public int NewPhi(Block block, Ty ty, int count)
        {
            int id = NewIns(Op.Phi, ty);
            Ins[id].A = NewPhiArgs(count);
            Ins[id].B = count;
            if (block.First != 0)
                InsertBefore(block.First, id);
            else
                Append(block, id);
            return id;
        }
    }

    internal static class Types
    {
        public static bool IsGc(this Ty ty) => ty is Ty.Ref or Ty.ByRef;
        public static bool IsInt(this Ty ty) => ty is Ty.I32 or Ty.I64 or Ty.Ref or Ty.ByRef;
        public static bool IsFloat(this Ty ty) => ty is Ty.F32 or Ty.F64;
        public static bool IsVector(this Ty ty) => ty is Ty.V128 or Ty.V256 or Ty.V512;
        public static bool IsXmm(this Ty ty) => ty is >= Ty.F32 and <= Ty.V512;
        public static bool Is64(this Ty ty) => ty is Ty.I64 or Ty.Ref or Ty.ByRef;
        public static int Size(this Ty ty) => ty switch { Ty.I32 or Ty.F32 => 4, Ty.V128 => 16, Ty.V256 => 32, Ty.V512 => 64, Ty.Void or Ty.Struct => 0, _ => 8 };
        public static int Size(this Mem mem) => mem switch
        {
            Mem.I8 or Mem.U8 => 1, Mem.I16 or Mem.U16 => 2, Mem.I32 or Mem.F32 => 4, Mem.V128 => 16, Mem.V256 => 32, Mem.V512 => 64, Mem.None => 0, _ => 8,
        };
        public static Ty ToTy(this Mem mem) => mem switch
        {
            Mem.I8 or Mem.U8 or Mem.I16 or Mem.U16 or Mem.I32 => Direct.Ty.I32, Mem.I64 => Direct.Ty.I64, Mem.Ref => Direct.Ty.Ref, Mem.ByRef => Direct.Ty.ByRef,
            Mem.F32 => Direct.Ty.F32, Mem.F64 => Direct.Ty.F64, Mem.V128 => Direct.Ty.V128, Mem.V256 => Direct.Ty.V256, Mem.V512 => Direct.Ty.V512, _ => Direct.Ty.Struct,
        };

        public static Cond Negate(this Cond c) => c switch
        {
            Cond.Eq => Cond.Ne, Cond.Ne => Cond.Eq, Cond.Lt => Cond.Ge, Cond.Ge => Cond.Lt, Cond.Gt => Cond.Le, Cond.Le => Cond.Gt,
            Cond.LtU => Cond.GeU, Cond.GeU => Cond.LtU, Cond.GtU => Cond.LeU, Cond.LeU => Cond.GtU,
            // Отрицание дробного сравнения меняет ответ на NaN.
            Cond.FEq => Cond.FNe, Cond.FNe => Cond.FEq, Cond.FLt => Cond.FGeU, Cond.FGeU => Cond.FLt, Cond.FLe => Cond.FGtU, Cond.FGtU => Cond.FLe,
            Cond.FGt => Cond.FLeU, Cond.FLeU => Cond.FGt, Cond.FGe => Cond.FLtU, Cond.FLtU => Cond.FGe, Cond.FEqU => Cond.FNeO, Cond.FNeO => Cond.FEqU,
            _ => throw new InvalidOperationException(),
        };

        /// <summary>То же сравнение без знака.</summary>
        public static Cond Unsigned(this Cond c) => c switch { Cond.Lt => Cond.LtU, Cond.Le => Cond.LeU, Cond.Gt => Cond.GtU, Cond.Ge => Cond.GeU, _ => c };

        public static Cond Swap(this Cond c) => c switch
        {
            Cond.Lt => Cond.Gt, Cond.Gt => Cond.Lt, Cond.Le => Cond.Ge, Cond.Ge => Cond.Le,
            Cond.LtU => Cond.GtU, Cond.GtU => Cond.LtU, Cond.LeU => Cond.GeU, Cond.GeU => Cond.LeU,
            Cond.FLt => Cond.FGt, Cond.FGt => Cond.FLt, Cond.FLe => Cond.FGe, Cond.FGe => Cond.FLe,
            Cond.FLtU => Cond.FGtU, Cond.FGtU => Cond.FLtU, Cond.FLeU => Cond.FGeU, Cond.FGeU => Cond.FLeU,
            _ => c,
        };

        public static bool IsFloatCond(this Cond c) => c >= Cond.FEq;
    }

    /// <summary>Метод этим генератором пока не собрать. Причина идёт в журнал, метод собирает RyuJIT или сборка открыто отказывает.</summary>
    internal sealed class NotSupportedYet(string reason) : Exception(reason)
    {
        /// <summary>Чтение IL узнало новое о типах на стеке: со вторым чтением метод соберётся.</summary>
        public bool Again { get; init; }
    }
}
