// Выпуск машинного кода: отдельные инструкции.
using System;
using System.Collections.Generic;

using ILCompiler.DependencyAnalysis;

using Internal.JitInterface;

namespace Sfah.Direct
{
    internal sealed partial class Emitter
    {
        private enum Kind : byte { Reg, Mem, Imm }

        /// <summary>Операнд в том виде, в каком его возьмёт инструкция.</summary>
        private readonly struct Opnd
        {
            public readonly Kind Kind;
            public readonly int Reg, Imm;
            public readonly Addr Addr;
            /// <summary>Сколько байтов можно читать, если это память.</summary>
            public readonly int Size;
            public Opnd(int reg) { Kind = Kind.Reg; Reg = reg; }
            public Opnd(in Addr a, int size) { Kind = Kind.Mem; Addr = a; Size = size; Reg = -1; }
            public Opnd(int imm, bool _) { Kind = Kind.Imm; Imm = imm; Reg = -1; }
        }

        private int _lastReturn = -1;

        private static int S(Ty ty) => ty is Ty.I32 or Ty.F32 ? 4 : 8;

        private int Loc(int id)
        {
            int loc = _ra.At(id, _pos);
            _watcher?.Read(_pos, id);
            if (loc == RegAlloc.None)
                throw new InvalidOperationException("у значения нет места: " + _f.Ins[id].Op);
            return loc;
        }

        private int DstLoc(int id) => _ra.At(id, _pos + 2);

        private Reg D(int id)
        {
            int loc = DstLoc(id);
            return loc is >= 0 and < 16 ? (Reg)loc : throw new InvalidOperationException("результат не в регистре: " + _f.Ins[id].Op);
        }

        private Xmm DX(int id)
        {
            int loc = DstLoc(id);
            return loc is >= 16 and < 32 ? (Xmm)(loc - 16) : throw new InvalidOperationException("результат не в xmm: " + _f.Ins[id].Op);
        }

        /// <summary>Значение в целом регистре; если оно в памяти или это константа, читается в запасной.</summary>
        private Reg R(int id, Reg spare = Scratch)
        {
            ref Ins i = ref _f.Ins[id];
            if (i.Has(InsFlags.Folded))
            {
                if (i.Op == Op.Load)
                {
                    LoadTo((int)spare, i);
                    return spare;
                }
                LeafTo((int)spare, id, true);
                return spare;
            }
            int loc = Loc(id);
            if (loc < 16)
                return (Reg)loc;
            MoveLoc((int)spare, loc, i.Ty);
            return spare;
        }

        private Xmm X(int id, Xmm spare = ScratchX)
        {
            ref Ins i = ref _f.Ins[id];
            if (i.Has(InsFlags.Folded))
            {
                if (i.Op == Op.Load)
                    LoadTo(16 + (int)spare, i);
                else
                    LeafTo(16 + (int)spare, id, true);
                return spare;
            }
            int loc = Loc(id);
            if (loc is >= 16 and < 32)
                return (Xmm)(loc - 16);
            MoveLoc(16 + (int)spare, loc, i.Ty);
            return spare;
        }

        private Opnd O(int id)
        {
            ref Ins i = ref _f.Ins[id];
            if (i.Has(InsFlags.Folded))
            {
                if (i.Op == Op.Load)
                    return new Opnd(At(i), i.Mem.Size());
                if (i.Op == Op.ConstF)
                    return new Opnd(FloatConst(i), S(i.Ty));
                if (Lowering.IsImm(i))
                    return new Opnd((int)i.Imm, true);
                throw new InvalidOperationException("константа не помещается в инструкцию: " + i.Op);
            }
            int loc = Loc(id);
            return loc < 32 ? new Opnd(loc) : new Opnd(SlotAddr(loc), i.Ty.Size());
        }

        /// <summary>Адрес A + B * Scale + Imm.</summary>
        private Addr At(in Ins i)
        {
            ref Ins a = ref _f.Ins[i.A];
            if (a.Has(InsFlags.Folded))
            {
                if (a.Op == Op.LclAddr)
                {
                    Addr v = VarAddr(a.A, a.Imm + i.Imm);
                    return i.B == 0 ? v : new Addr(Reg.RBP, InReg(i.B), i.Scale, v.Disp);
                }
                if (a.Op == Op.SymAddr && i.B == 0)
                    return Addr.Rip(a.Sym, checked((int)(a.Imm + i.Imm)));
                throw new InvalidOperationException("адрес из " + a.Op);
            }
            Reg b = InReg(i.A);
            return i.B == 0 ? new Addr(b, checked((int)i.Imm)) : new Addr(b, InReg(i.B), i.Scale, checked((int)i.Imm));
        }

        // Части адреса распределитель обязан держать в регистрах.
        private Reg InReg(int id)
        {
            int loc = Loc(id);
            return loc < 16 ? (Reg)loc : throw new InvalidOperationException("часть адреса не в регистре: " + _f.Ins[id].Op);
        }

        /// <summary>Адрес из одного операнда A, который может быть местом в кадре.</summary>
        private Addr AtA(int id, int offset = 0)
        {
            ref Ins a = ref _f.Ins[id];
            if (a.Has(InsFlags.Folded))
                return a.Op == Op.LclAddr ? VarAddr(a.A, a.Imm + offset) : a.Op == Op.SymAddr ? Addr.Rip(a.Sym, checked((int)(a.Imm + offset))) : throw new InvalidOperationException("адрес из " + a.Op);
            return new Addr(InReg(id), offset);
        }

        private void LoadTo(int to, in Ins i)
        {
            Addr at = At(i);
            switch (i.Mem)
            {
                case Mem.I8: _a.Movsx(1, 4, (Reg)to, at); return;
                case Mem.U8: _a.Movzx(1, (Reg)to, at); return;
                case Mem.I16: _a.Movsx(2, 4, (Reg)to, at); return;
                case Mem.U16: _a.Movzx(2, (Reg)to, at); return;
                case Mem.I32: _a.Mov(4, (Reg)to, at); return;
                case Mem.I64: case Mem.Ref: case Mem.ByRef: _a.Mov(8, (Reg)to, at); return;
                case Mem.V128 when i.Has(InsFlags.Aligned): _a.Vec(SseOp.Movaps, 16, (Xmm)(to - 16), at); return;
                default: LoadX((Xmm)(to - 16), at, i.Mem.ToTy()); return;
            }
        }

        private void AluTo(AluOp op, int size, Reg d, in Opnd b)
        {
            switch (b.Kind)
            {
                case Kind.Reg: _a.Alu(op, size, d, (Reg)b.Reg); return;
                case Kind.Mem: _a.Alu(op, size, d, b.Addr); return;
                default: _a.Alu(op, size, d, b.Imm); return;
            }
        }

        private static bool Uses(in Addr a, Reg r) => a.HasBase && a.Base == r || a.HasIndex && a.Index == (byte)r;

        /// <summary>d = a op b для операций, где операнды можно менять местами, и для вычитания.</summary>
        // После арифметики флаги уже показывают, нулевой ли результат: где это верно, в каком регистре и какой ширины.
        private int _flagsAt = -1, _flagsSize;
        private Reg _flagsReg;

        private void Alu(AluOp op, int id)
        {
            Arithmetic(op, id);
            (_flagsAt, _flagsReg, _flagsSize) = (_a.Position, D(id), S(_f.Ins[id].Ty));
        }

        private void Arithmetic(AluOp op, int id)
        {
            ref Ins i = ref _f.Ins[id];
            int size = S(i.Ty);
            Reg d = D(id);
            ref Ins left = ref _f.Ins[i.A];
            if (left.Op == Op.Const && left.Has(InsFlags.Folded) && !Lowering.IsImm(left))
            {
                // Длинная константа слева идёт прямо в регистр результата.
                Opnd right = O(i.B);
                if (right.Kind == Kind.Reg ? (Reg)right.Reg == d : right.Kind == Kind.Mem && Uses(right.Addr, d))
                    throw new InvalidOperationException("результат затирает правый операнд: " + i.Op);
                To(d, i.A);
                AluTo(op, size, d, right);
                return;
            }
            Opnd a = O(i.A), b = O(i.B);
            bool commutes = op is not AluOp.Sub;
            if (a.Kind == Kind.Reg && (Reg)a.Reg == d)
            {
                AluTo(op, size, d, b);
                return;
            }
            bool inB = b.Kind == Kind.Reg ? (Reg)b.Reg == d : b.Kind == Kind.Mem && Uses(b.Addr, d);
            if (commutes && (inB || (a.Kind == Kind.Mem && b.Kind == Kind.Reg)))
            {
                To(d, b, size);
                AluTo(op, size, d, a);
                return;
            }
            if (inB)
                throw new InvalidOperationException("результат затирает правый операнд: " + i.Op);
            To(d, a, size);
            AluTo(op, size, d, b);
        }

        private void To(Reg d, in Opnd o, int size)
        {
            switch (o.Kind)
            {
                case Kind.Reg:
                    if ((Reg)o.Reg != d)
                        _a.Mov(size, d, (Reg)o.Reg);
                    return;
                case Kind.Mem: _a.Mov(size, d, o.Addr); return;
                default: _a.MovImm(d, size == 4 ? (uint)o.Imm : o.Imm); return;
            }
        }

        private void Add(int id)
        {
            ref Ins i = ref _f.Ins[id];
            Reg d = D(id);
            ref Ins right = ref _f.Ins[i.B];
            if (!_f.Ins[i.A].Has(InsFlags.Folded) && Loc(i.A) is < 16 and var a && a != (int)d)
            {
                if (right.Has(InsFlags.Folded) && Lowering.IsImm(right))
                {
                    _a.Lea(S(i.Ty), d, new Addr((Reg)a, (int)right.Imm));
                    return;
                }
                if (!right.Has(InsFlags.Folded) && Loc(i.B) is < 16 and var b && b != (int)d)
                {
                    _a.Lea(S(i.Ty), d, new Addr((Reg)a, (Reg)b, 1, 0));
                    return;
                }
            }
            Alu(AluOp.Add, id);
        }

        private void Mul(int id)
        {
            ref Ins i = ref _f.Ins[id];
            int size = S(i.Ty);
            Reg d = D(id);
            Opnd a = O(i.A), b = O(i.B);
            if (a.Kind == Kind.Imm)
                (a, b) = (b, a);
            if (b.Kind == Kind.Imm)
            {
                if (a.Kind == Kind.Reg)
                    _a.Imul(size, d, (Reg)a.Reg, b.Imm);
                else
                    _a.Imul(size, d, a.Addr, b.Imm);
                return;
            }
            // Множители равноправны: тот, чей регистр совпал с результатом, становится левым.
            if (!(a.Kind == Kind.Reg && (Reg)a.Reg == d) && (b.Kind == Kind.Reg ? (Reg)b.Reg == d || a.Kind == Kind.Mem : Uses(b.Addr, d)))
                (a, b) = (b, a);
            To(d, a, size);
            if (b.Kind == Kind.Reg)
                _a.Imul(size, d, (Reg)b.Reg);
            else
                _a.Imul(size, d, b.Addr);
        }

        private void Shift(ShiftOp op, int id)
        {
            ref Ins i = ref _f.Ins[id];
            int size = S(i.Ty);
            Reg d = D(id);
            ref Ins count = ref _f.Ins[i.B];
            if (count.Op == Op.Const && count.Has(InsFlags.Folded))
            {
                To(d, i.A);
                int n = (int)count.Imm & (size * 8 - 1);
                if (n != 0)
                    _a.Shift(op, size, d, n);
                return;
            }
            _pending.Clear();
            Pend(i.B, (int)Reg.RCX);
            Pend(i.A, (int)d);
            Shuffle();
            _a.Shift(op, size, d);
        }

        private void To(Reg d, int id)
        {
            ref Ins i = ref _f.Ins[id];
            if (i.Has(InsFlags.Folded))
            {
                if (i.Op == Op.Load)
                    LoadTo((int)d, i);
                else
                    LeafTo((int)d, id, true);
                return;
            }
            MoveLoc((int)d, Loc(id), i.Ty);
        }

        private void ToX(Xmm d, int id)
        {
            ref Ins i = ref _f.Ins[id];
            if (i.Has(InsFlags.Folded))
            {
                if (i.Op == Op.Load)
                    LoadTo(16 + (int)d, i);
                else
                    LeafTo(16 + (int)d, id, true);
                return;
            }
            MoveLoc(16 + (int)d, Loc(id), i.Ty);
        }

        /// <summary>Заказывает пересылку значения в место; выполнит Shuffle.</summary>
        private void Pend(int id, int to)
        {
            ref Ins i = ref _f.Ins[id];
            if (i.Has(InsFlags.Folded))
                _pending.Add(new Move { From = RegAlloc.None, To = to, Leaf = id, Ty = i.Ty });
            else
                _pending.Add(new Move { From = Loc(id), To = to, Ty = i.Ty });
        }

        private void Divide(int id, bool signed, bool high)
        {
            ref Ins i = ref _f.Ins[id];
            int size = S(i.Ty);
            To(Reg.RAX, i.A);
            Opnd b = O(i.B);
            if (signed)
                _a.Cdq(size);
            else
                _a.Zero(Reg.RDX);
            if (b.Kind == Kind.Reg)
            {
                if (signed)
                    _a.Idiv(size, (Reg)b.Reg);
                else
                    _a.Div(size, (Reg)b.Reg);
            }
            else if (signed)
            {
                _a.Idiv(size, b.Addr);
            }
            else
            {
                _a.Div(size, b.Addr);
            }
            Out(id, high ? Reg.RDX : Reg.RAX);
        }

        private void Wide(int id, bool signed, bool high)
        {
            ref Ins i = ref _f.Ins[id];
            int size = S(i.Ty);
            To(Reg.RAX, i.A);
            Opnd b = O(i.B);
            if (b.Kind == Kind.Reg)
            {
                if (signed)
                    _a.ImulWide(size, (Reg)b.Reg);
                else
                    _a.Mul(size, (Reg)b.Reg);
            }
            else if (signed)
            {
                _a.ImulWide(size, b.Addr);
            }
            else
            {
                _a.Mul(size, b.Addr);
            }
            if (i.Op == Op.MulOvfU)
                _a.Jcc(Cc.O, Throw(CorInfoHelpFunc.CORINFO_HELP_OVERFLOW));
            Out(id, high ? Reg.RDX : Reg.RAX);
        }

        private void Out(int id, Reg from)
        {
            int to = DstLoc(id);
            if (to != RegAlloc.None)
                MoveLoc(to, (int)from, _f.Ins[id].Ty);
        }

        private Label Throw(CorInfoHelpFunc helper)
        {
            foreach ((int fn, int t, CorInfoHelpFunc h, Label at) in _throws)
            {
                if (fn == _block.Funclet && t == _block.Try && h == helper)
                    return at;
            }
            Label label = _a.NewLabel();
            _throws.Add((_block.Funclet, _block.Try, helper, label));
            return label;
        }

        // ---------- Дробные ----------

        private void FloatOp(int id, SseOp single, SseOp wide, bool commutes)
        {
            ref Ins i = ref _f.Ins[id];
            SseOp op = i.Ty == Ty.F32 ? single : i.Ty == Ty.F64 ? wide : throw new NotSupportedYet("вектор в " + i.Op);
            Xmm d = DX(id);
            Opnd a = O(i.A), b = O(i.B);
            bool same = a.Kind == Kind.Reg && a.Reg - 16 == (int)d;
            if (!same && commutes && (b.Kind == Kind.Reg && (b.Reg - 16 == (int)d || a.Kind == Kind.Mem)))
                (a, b) = (b, a);
            if (a.Kind == Kind.Reg)
                MoveLoc(16 + (int)d, a.Reg, i.Ty);
            else
                LoadX(d, a.Addr, i.Ty);
            if (b.Kind == Kind.Reg)
                _a.Vec(op, 16, d, d, (Xmm)(b.Reg - 16));
            else
                _a.Vec(op, 16, d, d, b.Addr);
        }

        private void SignMask(int id, bool abs)
        {
            ref Ins i = ref _f.Ins[id];
            Span<byte> mask = stackalloc byte[16];
            mask.Fill(abs ? (byte)0xFF : (byte)0);
            for (int at = S(i.Ty) - 1; at < 16; at += S(i.Ty))
                mask[at] = abs ? (byte)0x7F : (byte)0x80;
            Xmm d = DX(id);
            ToX(d, i.A);
            _a.Vec(abs ? SseOp.Andps : SseOp.Xorps, 16, d, d, Data(mask));
        }

        // Инструкции вида d = op(x), меняющие только младшую часть: старая старшая часть не должна тянуть зависимость.
        private void FloatUnary(int id, SseOp op, int imm = -1)
        {
            ref Ins i = ref _f.Ins[id];
            Xmm d = DX(id);
            Opnd a = O(i.A);
            if (!(a.Kind == Kind.Reg && a.Reg - 16 == (int)d))
                _a.Vec(SseOp.Xorps, 16, d, d, d);
            if (a.Kind == Kind.Reg)
            {
                if (imm < 0)
                    _a.Vec(op, 16, d, d, (Xmm)(a.Reg - 16));
                else
                    _a.Vec(op, 16, d, d, (Xmm)(a.Reg - 16), imm);
            }
            else if (imm < 0)
            {
                _a.Vec(op, 16, d, d, a.Addr);
            }
            else
            {
                _a.Vec(op, 16, d, d, a.Addr, imm);
            }
        }

        private void IntToFloat(int id)
        {
            ref Ins i = ref _f.Ins[id];
            bool single = i.Ty == Ty.F32;
            SseOp narrow = single ? SseOp.Cvtsi2ss32 : SseOp.Cvtsi2sd32, wide = single ? SseOp.Cvtsi2ss64 : SseOp.Cvtsi2sd64;
            Xmm d = DX(id);
            switch (i.Op)
            {
                case Op.I2F: case Op.L2F:
                {
                    SseOp op = i.Op == Op.I2F ? narrow : wide;
                    _a.Vec(SseOp.Xorps, 16, d, d, d);
                    Opnd a = O(i.A);
                    if (a.Kind == Kind.Reg)
                        _a.Vec(op, 16, d, d, (Reg)a.Reg);
                    else
                        _a.Vec(op, 16, d, d, a.Addr);
                    return;
                }
                case Op.U2F:
                {
                    Reg a = R(i.A);
                    _a.Mov(4, Scratch, a);
                    _a.Vec(SseOp.Xorps, 16, d, d, d);
                    _a.Vec(wide, 16, d, d, Scratch);
                    return;
                }
                default:
                {
                    Reg a = R(i.A);
                    if (a != Scratch)
                        _a.Mov(8, Scratch, a);
                    _a.Vec(SseOp.Xorps, 16, d, d, d);
                    Label big = _a.NewLabel(), sticky = _a.NewLabel(), done = _a.NewLabel();
                    _a.Test(8, Scratch, Scratch);
                    _a.Jcc(Cc.S, big);
                    _a.Vec(wide, 16, d, d, Scratch);
                    _a.Jmp(done);
                    // Старший бит занят: половина с сохранённым младшим битом округляется так же, потом удваивается.
                    _a.Bind(big);
                    _a.Shift(ShiftOp.Shr, 8, Scratch, 1);
                    _a.Jcc(Cc.AE, sticky);
                    _a.Alu(AluOp.Or, 8, Scratch, 1);
                    _a.Bind(sticky);
                    _a.Vec(wide, 16, d, d, Scratch);
                    _a.Vec(single ? SseOp.Addss : SseOp.Addsd, 16, d, d, d);
                    _a.Bind(done);
                    return;
                }
            }
        }

        // NaN даёт 0, выход за границы — ближайшую границу.
        private void FloatToInt(int id)
        {
            ref Ins i = ref _f.Ins[id];
            var from = (Ty)i.Sub;
            bool single = from == Ty.F32;
            SseOp narrow = single ? SseOp.Cvttss2si32 : SseOp.Cvttsd2si32, wide = single ? SseOp.Cvttss2si64 : SseOp.Cvttsd2si64, test = single ? SseOp.Ucomiss : SseOp.Ucomisd;
            Reg d = D(id);
            Xmm x = X(i.A);
            Label done = _a.NewLabel(), zero = _a.NewLabel();
            Addr nought = single ? Data(new byte[4]) : Data(new byte[8]);
            switch (i.Op)
            {
                case Op.F2I: case Op.F2L:
                {
                    int size = i.Op == Op.F2I ? 4 : 8;
                    _a.Vec(size == 4 ? narrow : wide, 16, d, x);
                    // Единственный ответ, у которого вычитание единицы переполняется, — он же признак ошибки.
                    _a.Cmp(size, d, 1);
                    _a.Jcc(Cc.NO, done);
                    _a.Vec(test, 16, x, nought);
                    _a.Jcc(Cc.P, zero);
                    _a.Jcc(Cc.BE, done);
                    _a.MovImm(d, size == 4 ? int.MaxValue : long.MaxValue);
                    _a.Jmp(done);
                    _a.Bind(zero);
                    _a.Zero(d);
                    break;
                }
                case Op.F2UI:
                    _a.Vec(wide, 16, d, x);
                    _a.Mov(8, Scratch, d);
                    _a.Shift(ShiftOp.Shr, 8, Scratch, 32);
                    _a.Jcc(Cc.E, done);
                    _a.Zero(d);
                    _a.Vec(test, 16, x, nought);
                    _a.Jcc(Cc.BE, done);
                    _a.MovImm(d, uint.MaxValue);
                    break;
                default:
                    _a.Vec(wide, 16, d, x);
                    _a.Test(8, d, d);
                    _a.Jcc(Cc.NS, done);
                    _a.Zero(d);
                    _a.Vec(test, 16, x, nought);
                    _a.Jcc(Cc.BE, done);
                    if (x != ScratchX)
                        _a.Vec(SseOp.Movaps, 16, ScratchX, x);
                    if (single)
                        _a.Vec(SseOp.Subss, 16, ScratchX, ScratchX, Data(BitConverter.GetBytes(9223372036854775808f)));
                    else
                        _a.Vec(SseOp.Subsd, 16, ScratchX, ScratchX, Data(BitConverter.GetBytes(9223372036854775808.0)));
                    _a.Vec(wide, 16, d, ScratchX);
                    _a.Test(8, d, d);
                    Label max = _a.NewLabel();
                    _a.Jcc(Cc.S, max);
                    _a.Bit(BitOp.Btc, 8, d, 63);
                    _a.Jmp(done);
                    _a.Bind(max);
                    _a.MovImm(d, -1);
                    break;
            }
            _a.Bind(done);
        }

        private void Bits(int id)
        {
            ref Ins i = ref _f.Ins[id];
            ref Ins a = ref _f.Ins[i.A];
            if (a.Has(InsFlags.Folded) && a.Op is Op.Const or Op.ConstF && a.Has(InsFlags.Folded))
            {
                _a.MovImm(Scratch, a.Ty is Ty.I32 or Ty.F32 ? (uint)a.Imm : a.Imm);
                MoveLoc(DstLoc(id), (int)Scratch, i.Ty);
                return;
            }
            int from = Loc(i.A), to = DstLoc(id);
            if (from >= 32 || to >= 32 || from < 16 == to < 16)
                MoveLoc(to, from, from >= 32 ? i.Ty : a.Ty);
            else
                MoveLoc(to, from, a.Ty.Size() < i.Ty.Size() ? a.Ty : i.Ty);
        }

        // ---------- Сравнения ----------

        private static Cc Code(Cond c) => c switch
        {
            Cond.Eq or Cond.FEqU or Cond.FEq => Cc.E, Cond.Ne or Cond.FNeO or Cond.FNe => Cc.NE, Cond.Lt => Cc.L, Cond.Le => Cc.LE, Cond.Gt => Cc.G, Cond.Ge => Cc.GE,
            Cond.LtU or Cond.FLtU => Cc.B, Cond.LeU or Cond.FLeU => Cc.BE, Cond.GtU or Cond.FGt => Cc.A, Cond.GeU or Cond.FGe => Cc.AE,
            _ => throw new InvalidOperationException("условие " + c),
        };

        /// <summary>Выставляет флаги. FEq и FNe требуют ещё и проверки чётности.</summary>
        private Cond Flags(int id)
        {
            ref Ins i = ref _f.Ins[id];
            if (i.Op != Op.Cmp || !i.Has(InsFlags.Folded))
            {
                Opnd v = O(id);
                if (v.Kind == Kind.Reg)
                    _a.Test(S(i.Ty), (Reg)v.Reg, (Reg)v.Reg);
                else
                    _a.Alu(AluOp.Cmp, S(i.Ty), v.Addr, 0);
                return Cond.Ne;
            }
            Compare(i);
            return i.Cond;
        }

        private void Compare(in Ins i)
        {
            ref Ins left = ref _f.Ins[i.A];
            if (i.Cond.IsFloatCond())
            {
                Xmm x = X(i.A);
                Opnd y = O(i.B);
                SseOp op = left.Ty == Ty.F32 ? SseOp.Ucomiss : SseOp.Ucomisd;
                if (y.Kind == Kind.Reg)
                    _a.Vec(op, 16, x, (Xmm)(y.Reg - 16));
                else
                    _a.Vec(op, 16, x, y.Addr);
                return;
            }
            if (left.Op == Op.And && left.Has(InsFlags.Folded))
            {
                Opnd x = O(left.A), y = O(left.B);
                int size = S(left.Ty);
                if (x.Kind == Kind.Imm || (x.Kind == Kind.Reg && y.Kind == Kind.Mem))
                    (x, y) = (y, x);
                if (y.Kind == Kind.Imm)
                {
                    if (x.Kind == Kind.Reg)
                        _a.Test(size, (Reg)x.Reg, y.Imm);
                    else
                        _a.Test(size, x.Addr, y.Imm);
                }
                else if (x.Kind == Kind.Reg)
                {
                    _a.Test(size, (Reg)x.Reg, (Reg)y.Reg);
                }
                else if (y.Kind == Kind.Reg)
                {
                    _a.Test(size, x.Addr, (Reg)y.Reg);
                }
                else
                {
                    throw new InvalidOperationException("два операнда в памяти");
                }
                return;
            }
            if (i.Cond is Cond.Eq or Cond.Ne && _flagsAt == _a.Position && _flagsSize == S(left.Ty) && _f.Ins[i.B] is { Op: Op.Const, Imm: 0 } && O(i.A) is { Kind: Kind.Reg } same && (Reg)same.Reg == _flagsReg)
                return;
            Pair(i.A, i.B, S(left.Ty));
        }

        private void Pair(int left, int right, int size)
        {
            Opnd a = O(left), b = O(right);
            if (a.Kind == Kind.Mem)
            {
                if (a.Size < size)
                    size = a.Size;
                if (b.Kind == Kind.Imm)
                    _a.Alu(AluOp.Cmp, size, a.Addr, b.Imm);
                else if (b.Kind == Kind.Reg)
                    _a.Alu(AluOp.Cmp, size, a.Addr, (Reg)b.Reg);
                else
                    throw new InvalidOperationException("два операнда в памяти");
                return;
            }
            if (a.Kind == Kind.Imm)
                throw new InvalidOperationException("константа слева");
            if (b.Kind == Kind.Imm && b.Imm == 0)
                _a.Test(size, (Reg)a.Reg, (Reg)a.Reg);
            else
                AluTo(AluOp.Cmp, size, (Reg)a.Reg, b);
        }

        private void SetCond(int id)
        {
            ref Ins i = ref _f.Ins[id];
            Reg d = D(id);
            Compare(i);
            if (i.Cond is Cond.FEq or Cond.FNe)
            {
                bool eq = i.Cond == Cond.FEq;
                _a.Setcc(eq ? Cc.NP : Cc.P, Scratch);
                _a.Setcc(eq ? Cc.E : Cc.NE, d);
                _a.Alu(eq ? AluOp.And : AluOp.Or, 1, d, Scratch);
            }
            else
            {
                _a.Setcc(Code(i.Cond), d);
            }
            _a.Movzx(1, d, d);
        }

        private void Branch(int id)
        {
            ref Ins i = ref _f.Ins[id];
            Cond c = Flags(i.A);
            Block yes = Target(_block.Succ[0]), no = Target(_block.Succ[1]);
            if (yes == no)
            {
                Jump(no);
                return;
            }
            if (c is Cond.FEq or Cond.FNe)
            {
                _a.Jcc(Cc.P, _blocks[(c == Cond.FEq ? no : yes).Id]);
                if (Next(yes))
                {
                    _a.Jcc(c == Cond.FEq ? Cc.NE : Cc.E, _blocks[no.Id]);
                    Jump(yes);
                    return;
                }
                _a.Jcc(Code(c), _blocks[yes.Id]);
                Jump(no);
                return;
            }
            if (Next(yes))
            {
                _a.Jcc(Code(c) ^ (Cc)1, _blocks[no.Id]);
                Jump(yes);
                return;
            }
            _a.Jcc(Code(c), _blocks[yes.Id]);
            Jump(no);
        }

        private void Select(int id)
        {
            ref Ins i = ref _f.Ins[id];
            Cond c = Flags(i.A);
            bool parity = c is Cond.FEq or Cond.FNe;
            if (i.Ty.IsXmm())
            {
                // Перехода внутри инструкции не избежать: cmov для xmm нет.
                Xmm x = DX(id);
                Label done = _a.NewLabel(), take = _a.NewLabel();
                ToX(x, i.C);
                if (parity)
                    _a.Jcc(Cc.P, c == Cond.FEq ? done : take);
                _a.Jcc(Code(c) ^ (Cc)1, done);
                _a.Bind(take);
                ToX(x, i.B);
                _a.Bind(done);
                return;
            }
            Reg d = D(id);
            int size = S(i.Ty);
            if (parity)
            {
                bool eq = c == Cond.FEq;
                int first = eq ? i.C : i.B, second = eq ? i.B : i.C;
                To(Scratch, first);
                To(d, second);
                _a.Cmov(Cc.NE, size, d, Scratch);
                _a.Cmov(Cc.P, size, d, Scratch);
                return;
            }
            To(d, i.C);
            Opnd b = O(i.B);
            if (b.Kind == Kind.Reg)
                _a.Cmov(Code(c), size, d, (Reg)b.Reg);
            else
                _a.Cmov(Code(c), size, d, b.Addr);
        }

        private void Bounds(int id)
        {
            ref Ins i = ref _f.Ins[id];
            ref Ins a = ref _f.Ins[i.A];
            Label fail = Throw(CorInfoHelpFunc.CORINFO_HELP_RNGCHKFAIL);
            if (a.Has(InsFlags.Folded) && Lowering.IsLeaf(a.Op))
            {
                int size = S(_f.Ins[i.B].Ty);
                Opnd length = O(i.B);
                if (length.Kind == Kind.Reg)
                    _a.Cmp(size, (Reg)length.Reg, (int)a.Imm);
                else
                    _a.Alu(AluOp.Cmp, size, length.Addr, (int)a.Imm);
                _a.Jcc(Cc.BE, fail);
                return;
            }
            Opnd limit = O(i.B);
            Opnd at = O(i.A);
            int width = S(a.Ty);
            if (at.Kind == Kind.Reg)
                AluTo(AluOp.Cmp, width, (Reg)at.Reg, limit);
            else if (limit.Kind == Kind.Imm)
                _a.Alu(AluOp.Cmp, width, at.Addr, limit.Imm);
            else
                _a.Alu(AluOp.Cmp, width, at.Addr, (Reg)limit.Reg);
            _a.Jcc(Cc.AE, fail);
        }

        // ---------- Память ----------

        private void Store(int id)
        {
            ref Ins i = ref _f.Ins[id];
            ref Ins c = ref _f.Ins[i.C];
            Addr at = At(i);
            int size = i.Mem.Size();
            if (c.Has(InsFlags.Folded) && !Lowering.IsLeaf(c.Op))
            {
                AluOp op = c.Op switch { Op.Add => AluOp.Add, Op.Sub => AluOp.Sub, Op.And => AluOp.And, Op.Or => AluOp.Or, _ => AluOp.Xor };
                Opnd b = O(c.B);
                if (b.Kind == Kind.Imm)
                    _a.Alu(op, size, at, b.Imm);
                else
                    _a.Alu(op, size, at, (Reg)b.Reg);
                return;
            }
            if (c.Has(InsFlags.Folded))
            {
                _a.Mov(size, at, (int)c.Imm);
                return;
            }
            int from = Loc(i.C);
            if (from < 16)
                _a.Mov(size, at, (Reg)from);
            else if (i.Has(InsFlags.Aligned))
                _a.Vec(SseOp.MovapsMr, 16, (Xmm)(from - 16), at);
            else
                StoreX(at, (Xmm)(from - 16), i.Mem.ToTy());
        }

        private void StoreRef(int id)
        {
            ref Ins i = ref _f.Ins[id];
            Addr at = At(i);
            if (i.Has(InsFlags.Stack))
            {
                _a.Mov(8, at, R(i.C));
                return;
            }
            bool clash = Uses(at, Reg.RSI);
            int value = _f.Ins[i.C].Has(InsFlags.Folded) ? RegAlloc.None : Loc(i.C);
            if (!clash)
            {
                To(Reg.RSI, i.C);
                AddressTo(Reg.RDI, at);
            }
            else if (value != (int)Reg.RDI)
            {
                AddressTo(Reg.RDI, at);
                To(Reg.RSI, i.C);
            }
            else
            {
                AddressTo(Scratch, at);
                To(Reg.RSI, i.C);
                _a.Mov(8, Reg.RDI, Scratch);
            }
            _a.Call(_ee.DHelper(i.Has(InsFlags.CheckedBarrier) ? CorInfoHelpFunc.CORINFO_HELP_CHECKED_ASSIGN_REF : CorInfoHelpFunc.CORINFO_HELP_ASSIGN_REF));
        }

        private void AddressTo(Reg d, in Addr at)
        {
            if (at.HasBase && !at.HasIndex && at.Disp == 0)
            {
                if (at.Base != d)
                    _a.Mov(8, d, at.Base);
                return;
            }
            _a.Lea(8, d, at);
        }

        private static bool Barriers(Func f, in Ins i) =>
            !i.Has(InsFlags.Stack) && f.Ins[i.A].Op != Op.LclAddr && i.Sym is TypeInfo { HasGc: true };

        public static uint CopyClobbers(Func f, in Ins i)
        {
            const uint rcx = 2, rsi = 64, rdi = 128, r10 = 1u << 10;
            if (Barriers(f, i))
                return i.Imm > BulkBarrier ? RegAlloc.CallerGpr | RegAlloc.AllXmm : rdi | rsi | r10;
            return i.Imm > InlineCopy ? rdi | rsi | rcx : 0;
        }

        private void CopyBlock(int id)
        {
            ref Ins i = ref _f.Ins[id];
            int size = checked((int)i.Imm);
            if (size == 0)
                return;
            Addr to = AtA(i.A), from = AtA(i.B);
            var type = i.Sym as TypeInfo;
            bool gc = type != null && type.HasGc;
            if (Barriers(_f, i))
            {
                if (size > BulkBarrier)
                {
                    // Регистры операндов по условию не из тех, что портит вызов.
                    AddressTo(Reg.RDI, to);
                    AddressTo(Reg.RSI, from);
                    // Исключение внутри самого помощника среда за NullReferenceException не примет.
                    if (_f.Ins[i.B].Op != Op.LclAddr)
                        _a.Alu(AluOp.Cmp, 1, new Addr(Reg.RSI, 0), Reg.RAX);
                    if (_f.Ins[i.A].Op != Op.LclAddr)
                        _a.Alu(AluOp.Cmp, 1, new Addr(Reg.RDI, 0), Reg.RAX);
                    _a.MovImm(Reg.RDX, size);
                    _a.Call(_ee.DHelper(CorInfoHelpFunc.CORINFO_HELP_BULK_WRITEBARRIER));
                    Returned(id, false, 0);
                    return;
                }
                for (int at = 0; at < size; at += 8)
                {
                    if (Array.IndexOf(type.GcRefs, at) >= 0)
                    {
                        AddressTo(Reg.RDI, to.Offset(at));
                        _a.Mov(8, Reg.RSI, from.Offset(at));
                        _a.Call(_ee.DHelper(CorInfoHelpFunc.CORINFO_HELP_CHECKED_ASSIGN_REF));
                        continue;
                    }
                    Piecewise(to, from, at, Math.Min(8, size - at));
                }
                return;
            }
            if (size > InlineCopy)
            {
                AddressTo(Reg.RDI, to);
                AddressTo(Reg.RSI, from);
                _a.MovImm(Reg.RCX, size >> 3);
                _a.RepMovs(8);
                Piecewise(new Addr(Reg.RDI, 0), new Addr(Reg.RSI, 0), 0, size & 7);
                return;
            }
            // Ссылки нельзя рвать: только целыми словами.
            if (gc)
            {
                for (int at = 0; at < size; at += 8)
                    Piecewise(to, from, at, Math.Min(8, size - at));
                return;
            }
            int done = 0;
            for (; done + 16 <= size; done += 16)
            {
                _a.Vec(SseOp.Movups, 16, ScratchX, from.Offset(done));
                _a.Vec(SseOp.MovupsMr, 16, ScratchX, to.Offset(done));
            }
            for (; done + 8 <= size; done += 8)
                Piecewise(to, from, done, 8);
            Piecewise(to, from, done, size - done);
        }

        // Остаток короче слова: частями по 4, 2, 1.
        private void Piecewise(in Addr to, in Addr from, int at, int size)
        {
            foreach (int n in (ReadOnlySpan<int>)[8, 4, 2, 1])
            {
                if ((size & n) == 0)
                    continue;
                if (n >= 4)
                    _a.Mov(n, Scratch, from.Offset(at));
                else
                    _a.Movzx(n, Scratch, from.Offset(at));
                _a.Mov(n, to.Offset(at), Scratch);
                at += n;
            }
        }

        private void ZeroAt(in Addr to, int size)
        {
            int at = 0;
            for (; at + 16 <= size; at += 16)
                _a.Vec(SseOp.MovupsMr, 16, ScratchX, to.Offset(at));
            foreach (int n in (ReadOnlySpan<int>)[8, 4, 2, 1])
            {
                if ((size - at & n) == 0)
                    continue;
                _a.Mov(n, to.Offset(at), 0);
                at += n;
            }
        }

        private void ZeroBlock(int id)
        {
            ref Ins i = ref _f.Ins[id];
            int size = checked((int)i.Imm);
            Addr to = AtA(i.A);
            if (size <= InlineZero)
            {
                if (size >= 16)
                    _a.Vec(SseOp.Xorps, 16, ScratchX, ScratchX, ScratchX);
                ZeroAt(to, size);
                return;
            }
            AddressTo(Reg.RDI, to);
            _a.MovImm(Reg.RCX, size >> 3);
            _a.Zero(Reg.RAX);
            _a.RepStos(8);
            ZeroAt(new Addr(Reg.RDI, 0), size & 7);
        }

        private void LocAlloc(int id)
        {
            ref Ins i = ref _f.Ins[id];
            To(Reg.RCX, i.A);
            Reg d = D(id);
            Label done = _a.NewLabel(), probe = _a.NewLabel(), last = _a.NewLabel(), fits = _a.NewLabel();
            _a.Zero(d);
            _a.Test(8, Reg.RCX, Reg.RCX);
            _a.Jcc(Cc.E, done);
            _a.Alu(AluOp.Add, 8, Reg.RCX, 15);
            _a.Alu(AluOp.And, 8, Reg.RCX, -16);
            _a.Mov(8, Reg.RAX, Reg.RSP);
            _a.Alu(AluOp.Sub, 8, Reg.RAX, Reg.RCX);
            _a.Jcc(Cc.AE, fits);
            _a.Zero(Reg.RAX);
            _a.Bind(fits);
            // Каждая страница по пути вниз должна быть тронута по порядку.
            _a.Bind(probe);
            _a.Lea(8, Scratch, new Addr(Reg.RSP, -0x1000));
            _a.Alu(AluOp.Cmp, 8, Scratch, Reg.RAX);
            _a.Jcc(Cc.B, last);
            _a.Mov(8, Reg.RSP, Scratch);
            _a.Test(4, new Addr(Reg.RSP, 0), Reg.RAX);
            _a.Jmp(probe);
            _a.Bind(last);
            _a.Mov(8, Reg.RSP, Reg.RAX);
            _a.Test(4, new Addr(Reg.RSP, 0), Reg.RAX);
            if (i.Sub != 0)
            {
                _a.Lea(8, Reg.RDI, new Addr(Reg.RSP, _outgoing));
                _a.Shift(ShiftOp.Shr, 8, Reg.RCX, 3);
                _a.Zero(Reg.RAX);
                _a.RepStos(8);
            }
            _a.Lea(8, d, new Addr(Reg.RSP, _outgoing));
            _a.Bind(done);
        }

        // ---------- Вызовы ----------

        /// <summary>Отмечает адрес возврата только что выпущенного вызова.</summary>
        private void Returned(int id, bool noGc, byte result)
        {
            ref Mark m = ref _marks[_ra.Index[id]];
            m.Call = true;
            m.NoSafePoint = noGc;
            m.Result = result;
            m.R = _a.Mark();
            _lastReturn = _a.Position;
        }

        private void Call(int id)
        {
            ref Ins i = ref _f.Ins[id];
            var call = (CallInfo)i.Sym;
            // Сначала аргументы в стеке: они читают регистры, которые займут остальные.
            for (int k = 0; k < call.ArgCount; k++)
            {
                ref CallArg arg = ref call.Args[k];
                if (arg.Place is ArgPlace.Stack or ArgPlace.StackCopy)
                    StackArg(arg);
            }
            _pending.Clear();
            for (int k = 0; k < call.ArgCount; k++)
            {
                ref CallArg arg = ref call.Args[k];
                if (arg.Place == ArgPlace.Gpr)
                    Pend(arg.Val, Abi.Gpr[arg.Loc]);
                else if (arg.Place == ArgPlace.Xmm)
                    Pend(arg.Val, 16 + arg.Loc);
            }
            bool leafCell = call.CellVal != 0 && _f.Ins[call.CellVal].Has(InsFlags.Folded);
            if (call.CellVal != 0 && !leafCell)
                Pend(call.CellVal, (int)Reg.R10);
            if (call.TargetVal != 0)
                Pend(call.TargetVal, (int)Reg.RAX);
            Shuffle();
            // Перед прыжком готовые аргументы переезжают на место наших: из них уже всё прочитано.
            for (int at = 0; call.Jump && at < call.StackSize; at += 8)
            {
                _a.Mov(8, Scratch, new Addr(Reg.RSP, at));
                _a.Mov(8, new Addr(Reg.RBP, 16 + at), Scratch);
            }
            if (leafCell)
                LeafTo((int)Reg.R11, call.CellVal);
            else if (call.CellVal != 0)
                _a.Mov(8, Reg.R11, Reg.R10);
            if (call.Jump)
            {
                Epilog(false, ret: false);
                switch (call.Kind)
                {
                    case CallKind.Direct: _a.TailJmp(call.Target); break;
                    case CallKind.Indirect: _a.TailJmp(Reg.RAX); break;
                    default: _a.TailJmp(new Addr(Reg.RAX, call.TargetDisp)); break;
                }
                return;
            }
            switch (call.Kind)
            {
                case CallKind.Direct: _a.Call(call.Target); break;
                case CallKind.Indirect: _a.Call(Reg.RAX); break;
                case CallKind.IndirectMem: _a.Call(new Addr(Reg.RAX, call.TargetDisp)); break;
                default: throw new NotSupportedYet("хвостовой вызов");
            }
            int high = 0, cont = 0;
            if (call.RetHi != Ty.Void || call.Async)
            {
                for (int at = i.Next; at != 0; at = _f.Ins[at].Next)
                {
                    if (_f.Ins[at].Op != Op.RetHi || _f.Ins[at].A != id)
                        continue;
                    if (_f.Ins[at].Imm != 0)
                        cont = at;
                    else
                        high = at;
                }
            }
            int lowTo = i.Ty == Ty.Void || call.NoReturn ? RegAlloc.None : DstLoc(id), highTo = high == 0 ? RegAlloc.None : _ra.At(high, _pos + 2), contTo = cont == 0 ? RegAlloc.None : _ra.At(cont, _pos + 2);
            byte result = 0;
            if (lowTo != RegAlloc.None && i.Ty.IsGc())
                result |= i.Ty == Ty.Ref ? (byte)1 : (byte)2;
            if (highTo != RegAlloc.None && call.RetHi.IsGc())
                result |= (byte)((call.RetHi == Ty.Ref ? 1 : 2) << (HighReg(call) == (int)Reg.RAX ? 0 : 2));
            if (contTo != RegAlloc.None)
                result |= 16;
            Returned(id, call.NoGc, result);
            if (call.AsyncState != 0)
                (_resume[call.AsyncState - 1], _resumed[call.AsyncState - 1]) = (_marks[_ra.Index[id]].R, true);
            if (call.NoReturn)
            {
                _a.Int3();
                return;
            }
            _pending.Clear();
            if (lowTo != RegAlloc.None)
                _pending.Add(new Move { From = i.Ty.IsXmm() ? 16 : (int)Reg.RAX, To = lowTo, Ty = i.Ty });
            if (highTo != RegAlloc.None)
                _pending.Add(new Move { From = HighReg(call), To = highTo, Ty = call.RetHi });
            if (contTo != RegAlloc.None)
                _pending.Add(new Move { From = (int)Reg.RCX, To = contTo, Ty = Ty.Ref });
            Shuffle();
        }

        private void StackArg(in CallArg arg)
        {
            var to = new Addr(Reg.RSP, arg.Loc);
            if (arg.Place == ArgPlace.StackCopy)
            {
                Addr from = AtA(arg.Val);
                int at = 0;
                if (arg.Type == null || !arg.Type.HasGc)
                {
                    for (; at + 16 <= arg.Size; at += 16)
                    {
                        _a.Vec(SseOp.Movups, 16, ScratchX, from.Offset(at));
                        _a.Vec(SseOp.MovupsMr, 16, ScratchX, to.Offset(at));
                    }
                }
                for (; at + 8 <= arg.Size; at += 8)
                    Piecewise(to, from, at, 8);
                Piecewise(to, from, at, arg.Size - at);
                return;
            }
            ref Ins v = ref _f.Ins[arg.Val];
            // Короткое поле структуры занимает ровно свои байты: рядом лежат соседи.
            int size = arg.Mem == Mem.None ? v.Ty.Size() : arg.Mem.Size();
            if (v.Has(InsFlags.Folded) && Lowering.IsImm(v))
            {
                _a.Mov(size == 4 && arg.Mem == Mem.None ? 8 : size, to, (int)v.Imm);
                return;
            }
            if (v.Ty.IsXmm())
                StoreX(to, X(arg.Val), v.Ty);
            else
                _a.Mov(size, to, R(arg.Val));
        }

        // ---------- Одна инструкция ----------

        private void Emit(int id)
        {
            ref Ins i = ref _f.Ins[id];
            switch (i.Op)
            {
                case Op.Nop: case Op.Phi: case Op.Param: case Op.CatchArg: case Op.Undef: case Op.RetHi:
                    return;
                case Op.KeepAlive:
                    // Сразу за вызовом: ссылка нужна сборщику по адресу возврата, а без единого байта кода участок, где она жива, кончился бы на нём.
                    if (_full && _lastReturn == _a.Position)
                        _a.Nop();
                    return;
                case Op.Const: case Op.ConstF: case Op.ConstV: case Op.SymAddr: case Op.LclAddr:
                    LeafTo(DstLoc(id), id);
                    return;
                case Op.TlsAddr:
                    _a.TlsGetAddr(i.Sym, _ee.DFactory.ExternFunctionSymbol(new Internal.Text.Utf8String("__tls_get_addr"u8)));
                    Out(id, Reg.RAX);
                    return;
                case Op.Load: LoadTo(DstLoc(id), i); return;
                case Op.Store: Store(id); return;
                case Op.StoreRef: StoreRef(id); return;
                case Op.CopyBlk: CopyBlock(id); return;
                case Op.ZeroBlk: ZeroBlock(id); return;
                case Op.Lea: _a.Lea(S(i.Ty), D(id), At(i)); return;
                case Op.Add: Add(id); return;
                case Op.Sub: Alu(AluOp.Sub, id); return;
                case Op.And: Alu(AluOp.And, id); return;
                case Op.Or: Alu(AluOp.Or, id); return;
                case Op.Xor: Alu(AluOp.Xor, id); return;
                case Op.Mul: Mul(id); return;
                case Op.AddOvf: Alu(AluOp.Add, id); Overflow(Cc.O); return;
                case Op.SubOvf: Alu(AluOp.Sub, id); Overflow(Cc.O); return;
                case Op.AddOvfU: Alu(AluOp.Add, id); Overflow(Cc.B); return;
                case Op.SubOvfU: Alu(AluOp.Sub, id); Overflow(Cc.B); return;
                case Op.MulOvf: Mul(id); Overflow(Cc.O); return;
                case Op.MulOvfU: Wide(id, false, false); return;
                case Op.MulHi: Wide(id, true, true); return;
                case Op.MulHiU: Wide(id, false, true); return;
                case Op.Div: Divide(id, true, false); return;
                case Op.DivU: Divide(id, false, false); return;
                case Op.Rem: Divide(id, true, true); return;
                case Op.RemU: Divide(id, false, true); return;
                case Op.Shl: Shift(ShiftOp.Shl, id); return;
                case Op.Shr: Shift(ShiftOp.Shr, id); return;
                case Op.Sar: Shift(ShiftOp.Sar, id); return;
                case Op.Rol: Shift(ShiftOp.Rol, id); return;
                case Op.Ror: Shift(ShiftOp.Ror, id); return;
                case Op.Neg: { Reg d = D(id); To(d, i.A); _a.Neg(S(i.Ty), d); return; }
                case Op.Not: { Reg d = D(id); To(d, i.A); _a.Not(S(i.Ty), d); return; }
                case Op.Bswap: { Reg d = D(id); To(d, i.A); _a.Bswap(S(i.Ty), d); return; }
                case Op.Bswap16: { Reg d = D(id); To(d, i.A); _a.Shift(ShiftOp.Rol, 2, d, 8); return; }
                case Op.Popcnt:
                {
                    Opnd a = O(i.A);
                    int size = S(_f.Ins[i.A].Ty);
                    if (a.Kind == Kind.Reg)
                        _a.Popcnt(size, D(id), (Reg)a.Reg);
                    else
                        _a.Popcnt(size, D(id), a.Addr);
                    return;
                }
                case Op.Bsf: _a.Bsf(S(_f.Ins[i.A].Ty), D(id), R(i.A)); return;
                case Op.Bsr: _a.Bsr(S(_f.Ins[i.A].Ty), D(id), R(i.A)); return;
                case Op.Lzcnt: case Op.Tzcnt:
                {
                    // Для нуля bsf и bsr оставляют приёмник как был, ответ подставляет cmov.
                    int size = S(_f.Ins[i.A].Ty), bits = size * 8;
                    Reg a = R(i.A), d = D(id);
                    if (i.Op == Op.Tzcnt)
                        _a.Bsf(size, d, a);
                    else
                        _a.Bsr(size, d, a);
                    _a.MovImm(Scratch, i.Op == Op.Tzcnt ? bits : 2 * bits - 1);
                    _a.Cmov(Cc.E, 4, d, Scratch);
                    if (i.Op == Op.Lzcnt)
                        _a.Alu(AluOp.Xor, 4, d, bits - 1);
                    return;
                }
                case Op.FAdd: FloatOp(id, SseOp.Addss, SseOp.Addsd, true); return;
                case Op.FMul: FloatOp(id, SseOp.Mulss, SseOp.Mulsd, true); return;
                case Op.FSub: FloatOp(id, SseOp.Subss, SseOp.Subsd, false); return;
                case Op.FDiv: FloatOp(id, SseOp.Divss, SseOp.Divsd, false); return;
                case Op.FNeg: SignMask(id, false); return;
                case Op.FAbs: SignMask(id, true); return;
                case Op.FSqrt: FloatUnary(id, i.Ty == Ty.F32 ? SseOp.Sqrtss : SseOp.Sqrtsd); return;
                case Op.FRound: FloatUnary(id, i.Ty == Ty.F32 ? SseOp.Roundss : SseOp.Roundsd, i.Sub); return;
                case Op.F2F: FloatUnary(id, i.Ty == Ty.F32 ? SseOp.Cvtsd2ss : SseOp.Cvtss2sd); return;
                case Op.Cmp: SetCond(id); return;
                case Op.Select: Select(id); return;
                case Op.Sext8: Extend(id, 1, true); return;
                case Op.Sext16: Extend(id, 2, true); return;
                case Op.Sext32: Extend(id, 4, true); return;
                case Op.Zext8: Extend(id, 1, false); return;
                case Op.Zext16: Extend(id, 2, false); return;
                case Op.Zext32: Extend(id, 4, false); return;
                case Op.Trunc:
                {
                    int from = _f.Ins[i.A].Has(InsFlags.Folded) ? (int)R(i.A) : Loc(i.A);
                    MoveLoc(DstLoc(id), from, Ty.I32);
                    return;
                }
                case Op.Mov:
                    if (_f.Ins[i.A].Has(InsFlags.Folded))
                    {
                        LeafTo(DstLoc(id), i.A);
                        return;
                    }
                    if (_f.Ins[i.A].Ty.IsXmm() != i.Ty.IsXmm() || S(_f.Ins[i.A].Ty) != S(i.Ty) && !i.Ty.IsVector())
                        throw new InvalidOperationException($"копирование {_f.Ins[i.A].Ty} в {i.Ty}");
                    MoveLoc(DstLoc(id), Loc(i.A), i.Ty);
                    return;
                case Op.Bits: Bits(id); return;
                case Op.I2F: case Op.L2F: case Op.U2F: case Op.UL2F: IntToFloat(id); return;
                case Op.F2I: case Op.F2L: case Op.F2UI: case Op.F2UL: FloatToInt(id); return;
                case Op.NullCheck: _a.Alu(AluOp.Cmp, 1, AtA(i.A, (int)i.Imm), Reg.RAX); return;
                case Op.BoundsCheck: Bounds(id); return;
                case Op.CheckOvf:
                {
                    Cond c = Flags(i.A);
                    Label fail = Throw(CorInfoHelpFunc.CORINFO_HELP_OVERFLOW);
                    if (c == Cond.FNe)
                        _a.Jcc(Cc.P, fail);
                    else if (c == Cond.FEq)
                        throw new NotSupportedYet("проверка дробного равенства");
                    _a.Jcc(Code(c), fail);
                    return;
                }
                case Op.Call: Call(id); return;
                case Op.Xchg: case Op.Xadd:
                {
                    Reg d = D(id);
                    To(d, i.B);
                    Addr at = AtA(i.A, (int)i.Imm);
                    if (i.Op == Op.Xchg)
                    {
                        _a.Xchg(i.Mem.Size(), at, d);
                    }
                    else
                    {
                        _a.Lock();
                        _a.Xadd(i.Mem.Size(), at, d);
                    }
                    return;
                }
                case Op.CmpXchg:
                    To(Reg.RAX, i.C);
                    _a.Lock();
                    _a.Cmpxchg(i.Mem.Size(), AtA(i.A, (int)i.Imm), InReg(i.B));
                    Out(id, Reg.RAX);
                    return;
                case Op.Fence:
                    if (i.Sub == 0)
                    {
                        _a.Lock();
                        _a.Alu(AluOp.Or, 4, new Addr(Reg.RSP, 0), 0);
                    }
                    return;
                case Op.Pause: _a.Pause(); return;
                case Op.Hw: HwOp(id); return;
                case Op.LocAlloc: LocAlloc(id); return;
                case Op.GcPoll:
                    _a.Call(_ee.DHelper(CorInfoHelpFunc.CORINFO_HELP_POLL_GC));
                    Returned(id, false, 0);
                    return;
                case Op.Jump: Jump(Target(_block.Succ[0])); return;
                case Op.Br: Branch(id); return;
                case Op.Switch: Switch(id); return;
                case Op.Ret:
                    _pending.Clear();
                    if (i.A != 0)
                        Pend(i.A, _f.Ins[i.A].Ty.IsXmm() ? 16 : (int)Reg.RAX);
                    if (i.B != 0)
                        Pend(i.B, HighReg(_f));
                    if (i.C != 0)
                        Pend(i.C, (int)Reg.RCX);
                    Shuffle();
                    if (_f.Async && i.C == 0)
                        _a.Zero(Reg.RCX);
                    Epilog(false);
                    _falls = false;
                    return;
                case Op.EndFinally:
                    Epilog(true);
                    _falls = false;
                    return;
                case Op.EndFilter:
                    To(Reg.RAX, i.A);
                    Epilog(true);
                    _falls = false;
                    return;
                case Op.CatchRet:
                    _a.Lea(8, Reg.RAX, Addr.Rip(_blocks[Target(_block.Succ[0]).Id], 0));
                    Epilog(true);
                    _falls = false;
                    return;
                case Op.Unreachable:
                    // После прыжка и после вызова без возврата остановка уже есть или не нужна.
                    if (i.Prev == 0 || _f.Ins[i.Prev] is not { Op: Op.Call, Sym: CallInfo { Jump: true } or CallInfo { NoReturn: true } })
                        _a.Int3();
                    _falls = false;
                    return;
                default:
                    throw new NotSupportedYet("выпуск " + i.Op);
            }
        }

        private void Overflow(Cc cc) => _a.Jcc(cc, Throw(CorInfoHelpFunc.CORINFO_HELP_OVERFLOW));

        private void Extend(int id, int from, bool signed)
        {
            ref Ins i = ref _f.Ins[id];
            Reg d = D(id);
            Opnd a = O(i.A);
            if (from == 4 && !signed)
            {
                if (a.Kind == Kind.Reg)
                    _a.Mov(4, d, (Reg)a.Reg);
                else
                    _a.Mov(4, d, a.Addr);
                return;
            }
            if (signed)
            {
                if (a.Kind == Kind.Reg)
                    _a.Movsx(from, S(i.Ty), d, (Reg)a.Reg);
                else
                    _a.Movsx(from, S(i.Ty), d, a.Addr);
            }
            else if (a.Kind == Kind.Reg)
            {
                _a.Movzx(from, d, (Reg)a.Reg);
            }
            else
            {
                _a.Movzx(from, d, a.Addr);
            }
        }

        // Таблица хранит смещения от начала метода; номер уже расширен до 64 бит.
        private void Switch(int id)
        {
            ref Ins i = ref _f.Ins[id];
            int count = _block.Succ.Length - 1;
            Reg index = InReg(i.A);
            _a.Cmp(8, index, count);
            _a.Jcc(Cc.AE, _blocks[Target(_block.Succ[count]).Id]);
            _dataNode ??= _ee.DReadOnlyNode();
            int at = Reserve(count * 4, 4);
            var targets = new Label[count];
            for (int k = 0; k < count; k++)
                targets[k] = _blocks[Target(_block.Succ[k]).Id];
            _tables.Add((at, targets));
            _a.Lea(8, Scratch, Addr.Rip(_dataNode, at));
            _a.Mov(4, Reg.RAX, new Addr(Scratch, index, 4, 0));
            _a.Lea(8, Scratch, Addr.Rip(_start, 0));
            _a.Alu(AluOp.Add, 8, Reg.RAX, Scratch);
            _a.Jmp(Reg.RAX);
            _falls = false;
        }
    }
}
