using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Sfah.Direct
{
    internal enum Reg : byte { RAX, RCX, RDX, RBX, RSP, RBP, RSI, RDI, R8, R9, R10, R11, R12, R13, R14, R15, None = 255 }

    internal enum Xmm : byte
    {
        X0, X1, X2, X3, X4, X5, X6, X7, X8, X9, X10, X11, X12, X13, X14, X15,
        X16, X17, X18, X19, X20, X21, X22, X23, X24, X25, X26, X27, X28, X29, X30, X31, None = 255
    }

    internal enum KReg : byte { K0, K1, K2, K3, K4, K5, K6, K7 }

    /// <summary>Номер метки в пределах одного Assembler.</summary>
    internal readonly struct Label(int id)
    {
        public readonly int Id = id;
        public static readonly Label None = new(-1);
        public bool IsValid => Id >= 0;
    }

    /// <summary>Код операции в группе 80/81/83 и в основной таблице.</summary>
    internal enum AluOp : byte { Add, Or, Adc, Sbb, And, Sub, Xor, Cmp }

    internal enum ShiftOp : byte { Rol, Ror, Rcl, Rcr, Shl, Shr, Sar = 7 }

    internal enum BitOp : byte { Bt = 4, Bts, Btr, Btc }

    /// <summary>Условия процессора; значение совпадает с младшими битами кода jcc.</summary>
    internal enum Cc : byte { O, NO, B, AE, E, NE, BE, A, S, NS, P, NP, L, GE, LE, G }

    internal enum RelocKind : byte
    {
        /// <summary>32 бита относительно конца поля (IMAGE_REL_BASED_REL32).</summary>
        Rel32,
        /// <summary>Абсолютный адрес, 64 бита.</summary>
        Dir64,
        /// <summary>Общая динамическая модель TLS (R_X86_64_TLSGD).</summary>
        TlsGd,
        /// <summary>Смещение от указателя потока через GOT (R_X86_64_GOTTPOFF).</summary>
        GotTpOff
    }

    /// <summary>
    /// Ссылка на внешний символ. Поле в коде уже содержит слагаемое с учётом байтов инструкции после поля,
    /// как этого ждёт запись объектов в ILC: значение = символ + содержимое поля - (адрес поля + 4).
    /// </summary>
    internal struct Reloc
    {
        public int Offset;
        public RelocKind Kind;
        public object Target;
    }

    /// <summary>Операнд в памяти: [Base + Index * Scale + Disp], [rip + символ + Disp] или [rip + метка].</summary>
    internal readonly struct Addr
    {
        public readonly object Symbol;
        public readonly int Disp;
        internal readonly int LabelPlusOne;
        public readonly Reg Base;
        /// <summary>Номер индексного регистра: Reg, а при VectorIndex номер Xmm. 255: индекса нет.</summary>
        public readonly byte Index;
        internal readonly byte ScaleLog;
        internal readonly byte Flags;

        internal const byte FVector = 1, FFs = 2, FGs = 4;

        private Addr(Reg b, byte index, byte scaleLog, int disp, object symbol, int label, byte flags)
        {
            Base = b; Index = index; ScaleLog = scaleLog; Disp = disp; Symbol = symbol; LabelPlusOne = label; Flags = flags;
        }

        public Addr(Reg b, int disp = 0) : this(b, 255, 0, disp, null, 0, 0) { }

        /// <summary>Base может быть None: тогда [Index * Scale + Disp].</summary>
        public Addr(Reg b, Reg index, int scale = 1, int disp = 0) : this(b, (byte)index, Log(scale), disp, null, 0, 0)
        {
            if (index == Reg.RSP)
                throw new ArgumentException("rsp не бывает индексом");
        }

        /// <summary>Адрес для gather и scatter.</summary>
        public Addr(Reg b, Xmm index, int scale, int disp = 0) : this(b, (byte)index, Log(scale), disp, null, 0, FVector) { }

        public static Addr Rip(object symbol, int addend = 0) => new(Reg.None, 255, 0, addend, symbol, 0, 0);
        public static Addr Rip(Label label, int addend = 0) => new(Reg.None, 255, 0, addend, null, label.Id + 1, 0);
        /// <summary>Абсолютный адрес в младших или старших 2 ГБ.</summary>
        public static Addr Abs(int address) => new(Reg.None, 255, 0, address, null, 0, 0);

        public Addr WithFs() => new(Base, Index, ScaleLog, Disp, Symbol, LabelPlusOne, (byte)(Flags | FFs));
        public Addr WithGs() => new(Base, Index, ScaleLog, Disp, Symbol, LabelPlusOne, (byte)(Flags | FGs));
        public Addr Offset(int delta) => new(Base, Index, ScaleLog, checked(Disp + delta), Symbol, LabelPlusOne, Flags);

        public bool HasBase => Base != Reg.None;
        public bool HasIndex => Index != 255;
        internal bool IsRip => Symbol != null || LabelPlusOne != 0;
        internal bool IsVector => (Flags & FVector) != 0;

        private static byte Log(int scale) => scale switch
        {
            1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => throw new ArgumentOutOfRangeException(nameof(scale))
        };
    }

    /// <summary>Дополнения EVEX: маска, обнуление, размножение элемента из памяти, режим округления.</summary>
    internal readonly struct EvexOpt
    {
        internal readonly byte Bits;    // 0-2 маска, 3 обнуление, 4 размножение, 5 округление или sae, 6-7 режим
        private EvexOpt(int bits) => Bits = (byte)bits;

        public static EvexOpt Mask(KReg k, bool zero = false) => new((int)k | (zero ? 8 : 0));
        public static EvexOpt Broadcast => new(16);
        /// <summary>0 к ближайшему, 1 вниз, 2 вверх, 3 к нулю. Только регистровая форма: 512 бит или скаляр.</summary>
        public static EvexOpt Round(int mode) => new(32 | (mode & 3) << 6);
        /// <summary>Без исключений, для инструкций без выбора округления.</summary>
        public static EvexOpt Sae => new(32);
        public static EvexOpt operator |(EvexOpt a, EvexOpt b) => new(a.Bits | b.Bits);
    }
}
