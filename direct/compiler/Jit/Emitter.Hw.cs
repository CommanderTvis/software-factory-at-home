// Выпуск векторных инструкций.
using System;

namespace Sfah.Direct
{
    internal sealed partial class Emitter
    {
        private Addr VecData(in Ins i)
        {
            Span<byte> bytes = stackalloc byte[16];
            ((VecConst)i.Sym)?.CopyTo(bytes);
            return Data(bytes);
        }

        private void VecConstTo(Xmm to, in Ins i)
        {
            if (i.Ty != Ty.V128)
                throw new NotSupportedYet("константа вектора " + i.Ty);
            if (i.Sym == null)
                _a.Vec(SseOp.Xorps, 16, to, to, to);
            else if (((VecConst)i.Sym).AllOnes)
                _a.Vec(SseOp.Pcmpeqd, 16, to, to, to);
            else
                _a.Vec(SseOp.Movaps, 16, to, VecData(i));
        }

        // Постоянный вектор читается прямо из данных: они выровнены. Место в кадре не выровнено, его читает movups.
        private bool InData(int id) => _f.Ins[id].Op == Op.ConstV && _f.Ins[id].Has(InsFlags.Folded) && _f.Ins[id].Sym != null;

        private void HwOp(int id)
        {
            ref Ins i = ref _f.Ins[id];
            SseOp op = Hw.Op(i);
            int imm = Hw.Imm(i);
            switch (Hw.Form(i))
            {
                case HwForm.Binary:
                {
                    Xmm d = DX(id);
                    int a = i.A, b = i.B;
                    if ((i.Imm & Hw.Commutes) != 0 && !_f.Ins[b].Has(InsFlags.Folded) && Loc(b) == 16 + (int)d)
                        (a, b) = (b, a);
                    if (InData(b))
                    {
                        ToX(d, a);
                        _a.Vec(op, 16, (int)d, (int)d, VecData(_f.Ins[b]), imm);
                        return;
                    }
                    Xmm y = X(b);
                    if (y == d && a != b)
                        throw new InvalidOperationException("результат затирает правый вектор");
                    ToX(d, a);
                    _a.Vec(op, 16, (int)d, (int)d, (int)y, imm);
                    return;
                }
                case HwForm.Unary:
                {
                    Xmm d = DX(id);
                    // У cvtss2sd, sqrtss и insertps старшая часть берётся из приёмника: старое содержимое не должно в неё попасть.
                    bool nds = (op & SseOp.Nds) != 0;
                    if (InData(i.A) && !nds)
                    {
                        _a.Vec(op, 16, (int)d, -1, VecData(_f.Ins[i.A]), imm);
                        return;
                    }
                    Xmm x = X(i.A);
                    _a.Vec(op, 16, (int)d, nds ? (int)d : -1, (int)x, imm);
                    return;
                }
                case HwForm.ShiftImm:
                {
                    Xmm d = DX(id);
                    ToX(d, i.A);
                    _a.VecShift(op, 16, d, d, imm);
                    return;
                }
                case HwForm.ToGpr:
                {
                    Xmm x = X(i.A);
                    // У pextr и movd приёмник стоит в поле rm.
                    if (op is SseOp.Pextrb or SseOp.Pextrw or SseOp.Pextrd or SseOp.Pextrq or SseOp.Movd32Mr or SseOp.Movd64Mr)
                        _a.Vec(op, 16, (int)x, -1, (int)D(id), imm);
                    else
                        _a.Vec(op, 16, D(id), x);
                    return;
                }
                case HwForm.FromGpr:
                    _a.Vec(op, 16, (int)DX(id), -1, (int)R(i.A));
                    return;
                case HwForm.Insert:
                {
                    Xmm d = DX(id);
                    ToX(d, i.A);
                    _a.Vec(op, 16, (int)d, (int)d, (int)R(i.B), imm);
                    return;
                }
                case HwForm.Test:
                {
                    Xmm x = X(i.A);
                    if (InData(i.B))
                        _a.Vec(op, 16, x, VecData(_f.Ins[i.B]));
                    else if (i.A == i.B)
                        _a.Vec(op, 16, x, x);
                    else
                        // Запасной xmm один: второй операнд из кадра придётся читать другим путём.
                        _a.Vec(op, 16, x, x == ScratchX ? Direct(i.B) : X(i.B));
                    Reg d = D(id);
                    _a.Setcc((Cc)Hw.Extra(i), d);
                    _a.Movzx(1, d, d);
                    return;
                }
                case HwForm.Cast:
                    ToX(DX(id), i.A);
                    return;
                case HwForm.Crc32:
                {
                    Reg d = D(id), y = R(i.B);
                    To(d, i.A);
                    _a.Crc32(Hw.Extra(i), d, y);
                    return;
                }
                case HwForm.Bmi:
                {
                    Reg y = R(i.B);
                    _a.Bmi(op, S(i.Ty), D(id), InReg(i.A), y);
                    return;
                }
                case HwForm.Divide:
                {
                    To(Reg.RAX, i.A);
                    To(Reg.RDX, i.B);
                    Reg by = R(i.C);
                    if (Hw.Extra(i) != 0)
                        _a.Div(S(i.Ty), by);
                    else
                        _a.Idiv(S(i.Ty), by);
                    Out(id, Reg.RAX);
                    return;
                }
                default:
                    throw new InvalidOperationException("вид векторной инструкции " + Hw.Form(i));
            }
        }

        private Xmm Direct(int id)
        {
            int loc = _f.Ins[id].Has(InsFlags.Folded) ? RegAlloc.None : Loc(id);
            return loc is >= 16 and < 32 ? (Xmm)(loc - 16) : throw new NotSupportedYet("оба операнда ptest вне регистров");
        }
    }
}
