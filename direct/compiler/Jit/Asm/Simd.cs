using System;
using System.Runtime.CompilerServices;

namespace Sfah.Direct
{
    internal sealed partial class Assembler
    {
        // Все векторные инструкции идут через Vec: reg, vvvv и rm это номера регистров любого вида (Xmm, KReg, Reg).
        // vl: 16, 32 или 64; для скалярных 16. imm < 0: константы нет.
        //
        // Кодировка: EVEX, если нужны регистры 16-31, 512 бит, маска или размножение либо другой у инструкции нет;
        // иначе VEX при UseVex; иначе обычная SSE. В SSE первый источник обязан совпадать с приёмником.

        private const int NoReg = -1;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Bad(SseOp op, string why) => throw new NotSupportedException($"{op}: {why}");

        private static bool Has(SseOp op, SseOp flag) => (op & flag) != 0;

        private int Encoding(SseOp op, int vl, int high, EvexOpt opt)
        {
            bool evex = vl == 64 || high >= 16 || opt.Bits != 0;
            if (!evex)
            {
                if (UseVex && Has(op, SseOp.Vex))
                    return 1;
                if (Has(op, SseOp.Leg))
                    return vl == 16 ? 0 : throw new NotSupportedException($"{op}: 256 бит без AVX");
                if (Has(op, SseOp.Vex))
                    return 1;       // BMI и маски: от AVX не зависят
            }
            if (!Has(op, SseOp.Evex))
                Bad(op, "нет формы EVEX для таких операндов");
            return 2;
        }

        private static void Check(SseOp op, int vvvv, int imm)
        {
            if (Has(op, SseOp.Ib) != imm >= 0)
                Bad(op, imm >= 0 ? "лишняя константа" : "нужна константа");
            if (Has(op, SseOp.Nds | SseOp.Ext0) != vvvv >= 0)
                Bad(op, vvvv >= 0 ? "лишний операнд" : "нужен ещё операнд");
        }

        public void Vec(SseOp op, int vl, int reg, int vvvv, int rm, int imm = -1, EvexOpt opt = default)
        {
            Need();
            Check(op, vvvv, imm);
            if (op is SseOp.Movss or SseOp.MovssMr or SseOp.Movsd or SseOp.MovsdMr or SseOp.Vmovsh or SseOp.VmovshMr
                or SseOp.Movlps or SseOp.MovlpsMr or SseOp.Movhps or SseOp.MovhpsMr or SseOp.Movlpd or SseOp.MovlpdMr or SseOp.Movhpd or SseOp.MovhpdMr)
                Bad(op, "только с памятью: между регистрами Movaps, Merge, Movlhps, Movhlps");
            int pp = (int)op >> 8 & 3, map = (int)op >> 10 & 7;
            switch (Encoding(op, vl, Math.Max(reg, Math.Max(vvvv, rm)), opt))
            {
                case 0:
                    Legacy(op, ref reg, vvvv, rm);
                    if (pp != 0)
                        B(pp == 1 ? 0x66 : pp == 2 ? 0xF3 : 0xF2);
                    LegacyOp(op, map, (reg >> 3) << 2 | rm >> 3);
                    break;
                case 1:
                    VexPrefix(op, vl, map, pp, reg, vvvv, (rm >> 3) & 1);
                    break;
                default:
                    if ((opt.Bits & 16) != 0)
                        Bad(op, "размножение бывает только из памяти");
                    EvexPrefix(op, vl, map, pp, reg, vvvv, (rm >> 3 & 1) | (rm >> 4 & 1) << 1, vvvv >= 0 ? vvvv >> 4 & 1 : 0, opt);
                    break;
            }
            if (Has(op, SseOp.Ext0))
                reg = (int)op >> 26 & 7;
            B(0xC0 | (reg & 7) << 3 | rm & 7);
            if (imm >= 0)
                B(imm);
        }

        public void Vec(SseOp op, int vl, int reg, int vvvv, in Addr m, int imm = -1, EvexOpt opt = default)
        {
            Need();
            Check(op, vvvv, imm);
            if (op is SseOp.Movhlps or SseOp.Movlhps)
                Bad(op, "только между регистрами: с памятью Movlps и Movhps");
            Segment(m);
            int pp = (int)op >> 8 & 3, map = (int)op >> 10 & 7;
            int high = Math.Max(reg, vvvv);
            if (m.IsVector)
                high = Math.Max(high, m.Index);
            int scale = 1;
            switch (Encoding(op, vl, high, opt))
            {
                case 0:
                    Legacy(op, ref reg, vvvv, NoReg);
                    if (pp != 0)
                        B(pp == 1 ? 0x66 : pp == 2 ? 0xF3 : 0xF2);
                    LegacyOp(op, map, (reg >> 3) << 2 | RexOf(m));
                    break;
                case 1:
                    VexPrefix(op, vl, map, pp, reg, vvvv, RexOf(m));
                    break;
                default:
                    if ((opt.Bits & 32) != 0)
                        Bad(op, "округление бывает только у регистров");
                    scale = DispScale(op, vl, (opt.Bits & 16) != 0);
                    int v2 = vvvv >= 0 ? vvvv >> 4 & 1 : m.IsVector ? m.Index >> 4 & 1 : 0;
                    EvexPrefix(op, vl, map, pp, reg, vvvv, RexOf(m), v2, opt);
                    break;
            }
            if (Has(op, SseOp.Ext0))
                reg = (int)op >> 26 & 7;
            ModRm(reg, m, imm >= 0 ? 1 : 0, scale);
            if (imm >= 0)
                B(imm);
        }

        private static void Legacy(SseOp op, ref int reg, int vvvv, int rm)
        {
            if (vvvv < 0)
                return;
            if (Has(op, SseOp.Ext0))
            {
                if (vvvv != rm)
                    Bad(op, "в SSE приёмник сдвига совпадает с источником");
                reg = 0;
            }
            else if (vvvv != reg)
                Bad(op, "в SSE первый источник совпадает с приёмником");
        }

        private void LegacyOp(SseOp op, int map, int rex)
        {
            if (Has(op, SseOp.LW1))
                rex |= 8;
            // pextrb: в reg xmm, в rm обычный регистр; пишется в 32 бита, REX ради sil не нужен
            if (rex != 0)
                B(0x40 | rex);
            B(0x0F);
            if (map == 2) B(0x38);
            else if (map == 3) B(0x3A);
            B((int)op);
        }

        private void VexPrefix(SseOp op, int vl, int map, int pp, int reg, int vvvv, int xb)
        {
            int w = Has(op, SseOp.VW1) ? 0x80 : 0;
            int r = reg >= 0 && !Has(op, SseOp.Ext0) ? reg >> 3 & 1 : 0;
            int tail = (vvvv >= 0 ? ~vvvv & 15 : 15) << 3 | (vl == 32 || Has(op, SseOp.L1) ? 4 : 0) | pp;
            if (xb == 0 && w == 0 && map == 1)
            {
                B(0xC5);
                B((r ^ 1) << 7 | tail);
            }
            else
            {
                B(0xC4);
                B(((r << 2 | xb) ^ 7) << 5 | map);
                B(w | tail);
            }
            B((int)op);
        }

        /// <summary>xb: бит 0 расширяет base или rm, бит 1 индекс или пятый бит rm. v2: пятый бит vvvv или векторного индекса.</summary>
        private void EvexPrefix(SseOp op, int vl, int map, int pp, int reg, int vvvv, int xb, int v2, EvexOpt opt)
        {
            if (Has(op, SseOp.Ext0))
                reg = 0;
            int o = opt.Bits;
            int ll = vl == 64 ? 2 : vl == 32 ? 1 : 0;
            if ((o & 32) != 0)
            {
                if (vl == 32)
                    Bad(op, "округление бывает у 512 бит и у скаляров");
                ll = o >> 6;
            }
            B(0x62);
            B((~reg & 8) << 4 | (xb ^ 3) << 5 | (~reg & 16) | map);
            B((Has(op, SseOp.EW1) ? 0x80 : 0) | (vvvv >= 0 ? ~vvvv & 15 : 15) << 3 | 4 | pp);
            B((o & 8) << 4 | ll << 5 | ((o & 48) != 0 ? 16 : 0) | (v2 ^ 1) << 3 | o & 7);
            B((int)op);
        }

        private static int DispScale(SseOp op, int vl, bool broadcast)
        {
            int elem = 1 << ((int)op >> 20 & 3);
            var kind = (SseOp)((uint)op & 0xF0000);
            if (broadcast)
            {
                if (kind is not (SseOp.TtFull or SseOp.TtHalf))
                    Bad(op, "размножение не поддержано инструкцией");
                return elem;
            }
            return kind switch
            {
                SseOp.TtFull or SseOp.TtFullMem => vl,
                SseOp.TtHalf or SseOp.TtHalfMem => vl / 2,
                SseOp.TtQuarterMem => vl / 4,
                SseOp.TtEighthMem => vl / 8,
                SseOp.TtMem128 => 16,
                SseOp.TtDup => vl == 16 ? 8 : vl,
                SseOp.TtT1 => elem,
                SseOp.TtT2 => elem * 2,
                SseOp.TtT4 => elem * 4,
                SseOp.TtT8 => elem * 8,
                _ => throw new NotSupportedException($"{op}: нет формы с памятью"),
            };
        }

        // ---------------------------------------------------------------- удобные формы

        public void Vec(SseOp op, int vl, Xmm dst, Xmm src) => Vec(op, vl, (int)dst, NoReg, (int)src);
        public void Vec(SseOp op, int vl, Xmm dst, Xmm a, Xmm b) => Vec(op, vl, (int)dst, (int)a, (int)b);
        public void Vec(SseOp op, int vl, Xmm dst, Xmm a, Xmm b, int imm) => Vec(op, vl, (int)dst, (int)a, (int)b, imm & 255);
        /// <summary>Чтение; у инструкций Mr это запись регистра reg в память.</summary>
        public void Vec(SseOp op, int vl, Xmm reg, in Addr m) => Vec(op, vl, (int)reg, NoReg, m);
        public void Vec(SseOp op, int vl, Xmm dst, Xmm a, in Addr b) => Vec(op, vl, (int)dst, (int)a, b);
        public void Vec(SseOp op, int vl, Xmm dst, Xmm a, in Addr b, int imm) => Vec(op, vl, (int)dst, (int)a, b, imm & 255);
        /// <summary>Два операнда и константа: pshufd, roundps, vpermq.</summary>
        public void VecImm(SseOp op, int vl, Xmm dst, Xmm src, int imm) => Vec(op, vl, (int)dst, NoReg, (int)src, imm & 255);
        public void VecImm(SseOp op, int vl, Xmm dst, in Addr src, int imm) => Vec(op, vl, (int)dst, NoReg, src, imm & 255);
        /// <summary>Сдвиг на константу: PslldI, Pslldq, Vprold и другие.</summary>
        public void VecShift(SseOp op, int vl, Xmm dst, Xmm src, int count) => Vec(op, vl, 0, (int)dst, (int)src, count & 255);

        public void Movd(int size, Xmm dst, Reg src) => Vec(size == 8 ? SseOp.Movd64 : SseOp.Movd32, 16, (int)dst, NoReg, (int)src);
        public void Movd(int size, Reg dst, Xmm src) => Vec(size == 8 ? SseOp.Movd64Mr : SseOp.Movd32Mr, 16, (int)src, NoReg, (int)dst);
        /// <summary>Инструкция с целым приёмником: cvttsd2si, movmskps, pmovmskb.</summary>
        public void Vec(SseOp op, int vl, Reg dst, Xmm src) => Vec(op, vl, (int)dst, NoReg, (int)src);
        public void Vec(SseOp op, int vl, Reg dst, in Addr src) => Vec(op, vl, (int)dst, NoReg, src);
        /// <summary>cvtsi2sd и родственные; a даёт старшую часть.</summary>
        public void Vec(SseOp op, int vl, Xmm dst, Xmm a, Reg src) => Vec(op, vl, (int)dst, (int)a, (int)src);

        /// <summary>Выбор по знаку маски. Без AVX маска обязана лежать в xmm0, а dst совпадать с a.</summary>
        public void Blendv(SseOp op, int vl, Xmm dst, Xmm a, Xmm b, Xmm mask)
        {
            if (UseVex)
                Vec(VexBlendv(op), vl, (int)dst, (int)a, (int)b, (int)mask << 4);
            else
            {
                if (mask != Xmm.X0 || dst != a)
                    Bad(op, "маска только в xmm0, приёмник совпадает с первым источником");
                Vec(op, vl, (int)dst, NoReg, (int)b);
            }
        }

        public void Blendv(SseOp op, int vl, Xmm dst, Xmm a, in Addr b, Xmm mask)
        {
            if (UseVex)
                Vec(VexBlendv(op), vl, (int)dst, (int)a, b, (int)mask << 4);
            else
            {
                if (mask != Xmm.X0 || dst != a)
                    Bad(op, "маска только в xmm0, приёмник совпадает с первым источником");
                Vec(op, vl, (int)dst, NoReg, b);
            }
        }

        private static SseOp VexBlendv(SseOp op) => op switch
        {
            SseOp.Blendvps => SseOp.Vblendvps, SseOp.Blendvpd => SseOp.Vblendvpd, SseOp.Pblendvb => SseOp.Vpblendvb,
            _ => throw new ArgumentOutOfRangeException(nameof(op))
        };

        /// <summary>
        /// BMI: reg, vvvv, rm в порядке полей. andn dst, a, b: (dst, a, b). shlx, bextr, bzhi dst, value, count: (dst, count, value).
        /// blsr dst, src: (dst, None, src). pdep, pext dst, value, mask: (dst, value, mask). mulx hi, lo, b: (hi, lo, b), второй множитель в rdx.
        /// </summary>
        public void Bmi(SseOp op, int size, Reg reg, Reg vvvv, Reg rm)
        {
            Need();
            int v = BmiOperand(ref reg, vvvv, op);
            VexPrefix(size == 8 ? op | SseOp.VW1 : op, 16, (int)op >> 10 & 7, (int)op >> 8 & 3, (int)reg, v, (int)rm >> 3);
            B(0xC0 | ((int)reg & 7) << 3 | (int)rm & 7);
        }

        public void Bmi(SseOp op, int size, Reg reg, Reg vvvv, in Addr m)
        {
            Need();
            Segment(m);
            int v = BmiOperand(ref reg, vvvv, op);
            VexPrefix(size == 8 ? op | SseOp.VW1 : op, 16, (int)op >> 10 & 7, (int)op >> 8 & 3, (int)reg, v, RexOf(m));
            ModRm((int)reg, m, 0, 1);
        }

        private static int BmiOperand(ref Reg reg, Reg vvvv, SseOp op)
        {
            if (!Has(op, SseOp.Ext0))
                return (int)vvvv;
            int v = (int)reg;
            reg = (Reg)((int)op >> 26 & 7);
            return v;
        }

        public void Rorx(int size, Reg dst, Reg src, int count)
        {
            Need();
            VexPrefix(size == 8 ? SseOp.Rorx | SseOp.VW1 : SseOp.Rorx, 16, 3, 3, (int)dst, NoReg, (int)src >> 3);
            B(0xC0 | ((int)dst & 7) << 3 | (int)src & 7);
            B(count);
        }

        public void Rorx(int size, Reg dst, in Addr src, int count)
        {
            Need();
            Segment(src);
            VexPrefix(size == 8 ? SseOp.Rorx | SseOp.VW1 : SseOp.Rorx, 16, 3, 3, (int)dst, NoReg, RexOf(src));
            ModRm((int)dst, src, 1, 1);
            B(count);
        }

        public void Vzeroupper() { Need(); B(0xC5); B(0xF8); B(0x77); }
        /// <summary>Адрес в rdi.</summary>
        public void Maskmovdqu(Xmm value, Xmm mask)
        {
            Need();
            if (UseVex)
                VexPrefix(SseOp.P66 | SseOp.M0F | (SseOp)0xF7, 16, 1, 1, (int)value, NoReg, (int)mask >> 3);
            else
            {
                B(0x66);
                LegacyOp((SseOp)0xF7, 1, ((int)value >> 3) << 2 | (int)mask >> 3);
            }
            B(0xC0 | ((int)value & 7) << 3 | (int)mask & 7);
        }
    }
}
