using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sfah.Direct
{
    /// <summary>
    /// Кодировщик x64. Один экземпляр на поток, Reset перед каждым методом; буферы переиспользуются.
    ///
    /// Переходы вперёд сначала пишутся длинными, Finish укорачивает их и сдвигает код. Поэтому любое
    /// смещение, нужное после Finish (точки вызовов для GC, границы try, пролог), берётся меткой:
    /// Position верна только до первого перехода вперёд или до Finish. Смещение метки: OffsetOf(label).
    ///
    /// Размер операнда size в байтах: 1, 2, 4, 8.
    /// </summary>
    internal sealed partial class Assembler
    {
        // Код операции: младший байт, 8-9 карта (0: один байт, 1: 0F, 2: 0F38, 3: 0F3A), 12-13 обязательный префикс как поле pp
        private const int M0F = 1 << 8, M38 = 2 << 8, M3A = 3 << 8;
        private const int P66 = 1 << 12, PF3 = 2 << 12, PF2 = 3 << 12;

        private const int MaxInstruction = 32;

        private byte[] _buf = new byte[4096];
        private int _pos;

        private int[] _labels = new int[256];       // смещение или -1
        private int _labelCount;

        private struct Fragment
        {
            public int Pos;         // начало инструкции в исходном коде
            public int Label;       // -1: выравнивание
            public int Shift;       // на сколько байтов сдвинут код после фрагмента
            public byte Size;       // исходная длина
            public byte NewSize;
            public byte Cc;         // условие, 16: jmp, 32 + log2: выравнивание
        }

        private struct Fixup { public int Pos; public int Label; public int Addend; public byte Tail; }

        private Fragment[] _frags = new Fragment[64];
        private int _fragCount;
        private bool _relax;        // есть длинные переходы вперёд или выравнивание

        private Fixup[] _fixups = new Fixup[32];
        private int _fixupCount;

        private Reloc[] _relocs = new Reloc[64];
        private int _relocCount;
        private bool _finished;

        /// <summary>Есть AVX: инструкции, у которых есть форма VEX, выдаются в ней.</summary>
        public bool UseVex;
        /// <summary>Сколько инструкций и приставок выпущено.</summary>
        public int Emitted { get; private set; }

        public int Position => _pos;
        public ReadOnlySpan<byte> Code => _buf.AsSpan(0, _pos);
        public ReadOnlySpan<Reloc> Relocs => _relocs.AsSpan(0, _relocCount);

        public void Reset()
        {
            Array.Clear(_relocs, 0, _relocCount);
            _pos = _labelCount = _fragCount = _fixupCount = _relocCount = 0;
            _relax = _finished = false;
        }

        // ---------------------------------------------------------------- метки

        public Label NewLabel()
        {
            if (_labelCount == _labels.Length)
                Array.Resize(ref _labels, _labelCount * 2);
            _labels[_labelCount] = -1;
            return new Label(_labelCount++);
        }

        public void Bind(Label label)
        {
            if (_labels[label.Id] >= 0)
                throw new InvalidOperationException("Метка поставлена дважды");
            _labels[label.Id] = _pos;
        }

        /// <summary>Новая метка в текущем месте.</summary>
        public Label Mark()
        {
            Label l = NewLabel();
            _labels[l.Id] = _pos;
            return l;
        }

        public bool IsBound(Label label) => _labels[label.Id] >= 0;

        /// <summary>Окончательное смещение, после Finish.</summary>
        public int OffsetOf(Label label)
        {
            if (!_finished)
                throw new InvalidOperationException("Смещения известны только после Finish");
            int p = _labels[label.Id];
            return p >= 0 ? p : throw new InvalidOperationException("Метка не поставлена");
        }

        public void Jmp(Label target) => Branch(target, 16);
        public void Jcc(Cc cc, Label target) => Branch(target, (byte)cc);

        private void Branch(Label target, byte cc)
        {
            Need();
            int start = _pos;
            int to = _labels[target.Id];
            // Назад расстояние может только уменьшиться
            bool isShort = to >= 0 && to - (start + 2) >= sbyte.MinValue;
            if (isShort)
            {
                B(cc == 16 ? 0xEB : 0x70 | cc); B(0);
            }
            else
            {
                if (cc == 16)
                    B(0xE9);
                else { B(0x0F); B(0x80 | cc); }
                D(0);
                _relax |= to < 0;
            }
            AddFragment(start, target.Id, cc);
        }

        private void AddFragment(int start, int label, byte cc)
        {
            if (_fragCount == _frags.Length)
                Array.Resize(ref _frags, _fragCount * 2);
            ref Fragment f = ref _frags[_fragCount++];
            f.Pos = start; f.Label = label; f.Cc = cc;
            f.Size = f.NewSize = (byte)(_pos - start);
            f.Shift = 0;
        }

        /// <summary>Выравнивание по 16 или 32 байтам от начала метода; длина уточняется в Finish.</summary>
        public void Align(int alignment)
        {
            if (alignment > 32 || !BitOperations.IsPow2(alignment))
                throw new ArgumentOutOfRangeException(nameof(alignment));
            Need(); Need();
            int start = _pos;
            Nop(alignment - 1);
            AddFragment(start, -1, (byte)(32 + BitOperations.Log2((uint)alignment)));
            _relax = true;
        }

        /// <summary>Укорачивает переходы, расставляет расстояния. После него код и смещения окончательные.</summary>
        public void Finish()
        {
            if (_finished)
                throw new InvalidOperationException("Finish вызван дважды");
            if (_relax)
                Relax();
            _finished = true;

            byte[] buf = _buf;
            int shift = 0;
            for (int i = 0; i < _fragCount; i++)
            {
                ref Fragment f = ref _frags[i];
                int start = f.Pos - shift;
                shift = f.Shift;
                if (f.Label < 0)
                    continue;
                int end = start + f.NewSize;
                int rel = Target(f.Label) - end;
                if (f.NewSize == 2)
                    buf[end - 1] = (byte)checked((sbyte)rel);
                else
                    Unsafe.WriteUnaligned(ref buf[end - 4], rel);
            }
            for (int i = 0; i < _fixupCount; i++)
            {
                ref Fixup f = ref _fixups[i];
                Unsafe.WriteUnaligned(ref buf[f.Pos], Target(f.Label) + f.Addend - (f.Pos + 4 + f.Tail));
            }
        }

        private int Target(int label)
        {
            int p = _labels[label];
            return p >= 0 ? p : throw new InvalidOperationException($"Переход на непоставленную метку {label}");
        }

        /// <summary>Сдвиг кода, лежащего в исходном смещении pos: сумма сокращений фрагментов до него.</summary>
        private int ShiftAt(int pos)
        {
            int lo = 0, hi = _fragCount;            // первый фрагмент, который заканчивается после pos
            Fragment[] frags = _frags;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (frags[mid].Pos + frags[mid].Size <= pos)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo == 0 ? 0 : frags[lo - 1].Shift;
        }

        private void Relax()
        {
            // Выравнивание считается полным, пока решаются переходы: так короткий переход останется коротким.
            Fragment[] frags = _frags;
            int count = _fragCount;
            bool changed;
            do
            {
                changed = false;
                int shift = 0;
                for (int i = 0; i < count; i++)
                {
                    ref Fragment f = ref frags[i];
                    if (f.Label >= 0 && f.NewSize != 2)
                    {
                        int to = Target(f.Label);
                        int rel = to - ShiftAt(to) - (f.Pos - shift + 2);
                        // Метка впереди сдвинется вместе с самим переходом
                        if (to > f.Pos)
                            rel -= f.Size - 2;
                        if (rel >= sbyte.MinValue && rel <= sbyte.MaxValue)
                        {
                            f.NewSize = 2;
                            changed = true;
                        }
                    }
                    shift += f.Size - f.NewSize;
                    f.Shift = shift;
                }
            } while (changed);

            byte[] buf = _buf;
            int read = 0, write = 0;
            for (int i = 0; i < count; i++)
            {
                ref Fragment f = ref frags[i];
                int len = f.Pos - read;
                if (read != write)
                    Buffer.BlockCopy(buf, read, buf, write, len);
                write += len;
                read = f.Pos + f.Size;
                if (f.Label < 0)
                {
                    int a = 1 << (f.Cc - 32);
                    f.NewSize = (byte)(-write & (a - 1));
                    WriteNops(buf.AsSpan(write, f.NewSize));
                }
                else if (f.NewSize == f.Size)
                {
                    if (read - f.Size != write)
                        Buffer.BlockCopy(buf, f.Pos, buf, write, f.Size);
                }
                else
                {
                    buf[write] = (byte)(f.Cc == 16 ? 0xEB : 0x70 | f.Cc);
                }
                write += f.NewSize;
                f.Shift = read - write;
            }
            if (read != write)
                Buffer.BlockCopy(buf, read, buf, write, _pos - read);

            for (int i = 0; i < _labelCount; i++)
            {
                if (_labels[i] >= 0)
                    _labels[i] -= ShiftAt(_labels[i]);
            }

            // Ссылки идут по возрастанию смещений
            int frag = 0, delta = 0;
            for (int i = 0; i < _fixupCount; i++)
            {
                ref int p = ref _fixups[i].Pos;
                while (frag < count && frags[frag].Pos < p)
                    delta = frags[frag++].Shift;
                p -= delta;
            }
            frag = delta = 0;
            for (int i = 0; i < _relocCount; i++)
            {
                ref int p = ref _relocs[i].Offset;
                while (frag < count && frags[frag].Pos < p)
                    delta = frags[frag++].Shift;
                p -= delta;
            }
            _pos = write + (_pos - read);
        }

        // ---------------------------------------------------------------- байты

        [MethodImpl(MethodImplOptions.AggressiveInlining)]

        private void Need()
        {
            Emitted++;
            if (_pos > _limit)
                NeedSlow();
        }

        // Последнее место, где длинная инструкция ещё помещается. При записи начал предел отрицательный, и сюда идёт каждая.
        private int _limit = 4096 - MaxInstruction;
        private List<int> _starts;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void NeedSlow()
        {
            _starts?.Add(_pos);
            if (_buf.Length - _pos < MaxInstruction)
                Grow();
        }

        private void Grow()
        {
            Array.Resize(ref _buf, _buf.Length * 2);
            _limit = _starts != null ? -1 : _buf.Length - MaxInstruction;
        }

        /// <summary>Начала инструкций до Finish; null — не записывать. Ставится до первой инструкции метода.</summary>
        public List<int> Starts
        {
            get => _starts;
            set
            {
                _starts = value;
                _limit = value != null ? -1 : _buf.Length - MaxInstruction;
            }
        }

        /// <summary>Окончательное место того, что до Finish лежало в pos.</summary>
        public int Final(int pos) => pos - ShiftAt(pos);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void B(int b) => Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_buf), _pos++) = (byte)b;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void W(int v)
        {
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_buf), _pos), (short)v);
            _pos += 2;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void D(int v)
        {
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_buf), _pos), v);
            _pos += 4;
        }

        private void Q(long v)
        {
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_buf), _pos), v);
            _pos += 8;
        }

        /// <summary>Байты как есть.</summary>
        public void Raw(ReadOnlySpan<byte> bytes)
        {
            while (_buf.Length - _pos < bytes.Length + MaxInstruction)
                Grow();
            bytes.CopyTo(_buf.AsSpan(_pos));
            _pos += bytes.Length;
        }

        private void AddReloc(int offset, RelocKind kind, object target)
        {
            if (_relocCount == _relocs.Length)
                Array.Resize(ref _relocs, _relocCount * 2);
            ref Reloc r = ref _relocs[_relocCount++];
            r.Offset = offset; r.Kind = kind; r.Target = target;
        }

        private void AddFixup(int label, int addend, int tail)
        {
            if (_fixupCount == _fixups.Length)
                Array.Resize(ref _fixups, _fixupCount * 2);
            ref Fixup f = ref _fixups[_fixupCount++];
            f.Pos = _pos; f.Label = label; f.Addend = addend; f.Tail = (byte)tail;
        }

        // ---------------------------------------------------------------- общая форма инструкции

        /// <summary>Префиксы, REX и код операции. byteReg: регистр 4-7 в роли байтового, ему нужен REX.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Prefix(int op, int size, int rex, bool forceRex)
        {
            if (size == 2)
                B(0x66);
            if (op >= 1 << 12)
                B((int)(0xF2F36600u >> ((op >> 12) * 8)));
            if (size == 8)
                rex |= 8;
            if (rex != 0 || forceRex)
                B(0x40 | rex);
            int map = (op >> 8) & 3;
            if (map != 0)
            {
                B(0x0F);
                if (map == 2)
                    B(0x38);
                else if (map == 3)
                    B(0x3A);
            }
            B(op);
        }

        /// <summary>byteRegs: бит 0 — reg байтовый, бит 1 — rm байтовый.</summary>
        private void Rr(int op, int size, int reg, int rm, int byteRegs = 0)
        {
            Need();
            bool force = byteRegs != 0 && ((byteRegs & 1) != 0 && reg is >= 4 and < 8 || (byteRegs & 2) != 0 && rm is >= 4 and < 8);
            Prefix(op, size, (reg >> 3) << 2 | rm >> 3, force);
            B(0xC0 | (reg & 7) << 3 | rm & 7);
        }

        /// <summary>tail: сколько байтов инструкции идёт после адреса, нужно для [rip + ...].</summary>
        private void Rm(int op, int size, int reg, in Addr a, bool byteReg = false, int tail = 0)
        {
            Need();
            Segment(a);
            Prefix(op, size, (reg >> 3) << 2 | RexOf(a), byteReg && reg is >= 4 and < 8);
            ModRm(reg, a, tail, 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Segment(in Addr a)
        {
            if ((a.Flags & (Addr.FFs | Addr.FGs)) != 0)
                B((a.Flags & Addr.FFs) != 0 ? 0x64 : 0x65);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int RexOf(in Addr a) =>
            (a.Index != 255 ? (a.Index >> 3 & 1) << 1 : 0) | (a.Base != Reg.None ? (int)a.Base >> 3 : 0);

        /// <summary>dispScale: масштаб disp8 в EVEX, иначе 1.</summary>
        private void ModRm(int reg, in Addr a, int tail, int dispScale)
        {
            reg = (reg & 7) << 3;
            int disp = a.Disp;
            if (a.Base == Reg.None)
            {
                if (a.IsRip)
                {
                    B(reg | 5);
                    if (a.Symbol != null)
                    {
                        AddReloc(_pos, RelocKind.Rel32, a.Symbol);
                        D(disp - tail);
                    }
                    else
                    {
                        AddFixup(a.LabelPlusOne - 1, disp, tail);
                        D(0);
                    }
                    return;
                }
                // Без базы: SIB с базой 101 и mod 00, всегда disp32
                B(reg | 4);
                B(a.ScaleLog << 6 | (a.Index != 255 ? a.Index & 7 : 4) << 3 | 5);
                D(disp);
                return;
            }

            int b = (int)a.Base & 7;
            int mod;
            if (disp == 0 && b != 5)
                mod = 0;
            else if (dispScale == 1 ? disp == (sbyte)disp : (disp & (dispScale - 1)) == 0 && disp / dispScale == (sbyte)(disp / dispScale))
                mod = 0x40;
            else
                mod = 0x80;

            if (a.Index != 255)
            {
                B(mod | reg | 4);
                B(a.ScaleLog << 6 | (a.Index & 7) << 3 | b);
            }
            else if (b == 4)
            {
                B(mod | reg | 4);
                B(0x24);
            }
            else
            {
                B(mod | reg | b);
            }
            if (mod == 0x40)
                B(disp / dispScale);
            else if (mod == 0x80)
                D(disp);
        }

        private static int WBit(int size) => size > 1 ? 1 : 0;

        // ---------------------------------------------------------------- пересылки

        public void Mov(int size, Reg dst, Reg src)
        {
            // Байт и слово копируются целым регистром: быстрее и без зависимости от старого значения
            Rr(0x8B, size == 8 ? 8 : 4, (int)dst, (int)src);
        }

        /// <summary>Чтение 4 или 8 байт; короткие читаются через Movzx и Movsx.</summary>
        public void Mov(int size, Reg dst, in Addr src)
        {
            if (size < 4)
                throw new ArgumentOutOfRangeException(nameof(size));
            Rm(0x8B, size, (int)dst, src);
        }

        public void Mov(int size, in Addr dst, Reg src) => Rm(0x88 | WBit(size), size, (int)src, dst, size == 1);

        /// <summary>Запись константы; для 8 байт она расширяется знаком из 32 бит.</summary>
        public void Mov(int size, in Addr dst, int imm)
        {
            Rm(0xC6 | WBit(size), size, 0, dst, false, Math.Min(size, 4));
            Imm(size, imm);
        }

        private void Imm(int size, int imm)
        {
            if (size == 1) B(imm);
            else if (size == 2) W(imm);
            else D(imm);
        }

        /// <summary>Константа самой короткой инструкцией, флаги не меняются.</summary>
        public void MovImm(Reg dst, long value)
        {
            Need();
            int r = (int)dst;
            if (value == (long)(uint)value)
            {
                if (r >= 8) B(0x41);
                B(0xB8 | r & 7);
                D((int)value);
            }
            else if (value == (int)value)
            {
                Rr(0xC7, 8, 0, r);
                D((int)value);
            }
            else
            {
                B(0x48 | r >> 3);
                B(0xB8 | r & 7);
                Q(value);
            }
        }

        /// <summary>Абсолютный адрес символа.</summary>
        public void MovAbs(Reg dst, object symbol, long addend = 0)
        {
            Need();
            B(0x48 | (int)dst >> 3);
            B(0xB8 | (int)dst & 7);
            AddReloc(_pos, RelocKind.Dir64, symbol);
            Q(addend);
        }

        /// <summary>xor r,r: меняет флаги.</summary>
        public void Zero(Reg dst) => Rr(0x33, 4, (int)dst, (int)dst);

        /// <summary>Расширение нулями из 1 или 2 байт до 64 бит.</summary>
        public void Movzx(int srcSize, Reg dst, Reg src) =>
            Rr(M0F | (srcSize == 1 ? 0xB6 : srcSize == 2 ? 0xB7 : throw new ArgumentOutOfRangeException(nameof(srcSize))), 4, (int)dst, (int)src, srcSize == 1 ? 2 : 0);

        public void Movzx(int srcSize, Reg dst, in Addr src) =>
            Rm(M0F | (srcSize == 1 ? 0xB6 : srcSize == 2 ? 0xB7 : throw new ArgumentOutOfRangeException(nameof(srcSize))), 4, (int)dst, src);

        /// <summary>Расширение знаком из 1, 2 или 4 байт до dstSize (4 или 8).</summary>
        public void Movsx(int srcSize, int dstSize, Reg dst, Reg src) =>
            Rr(SignExtendOp(srcSize), dstSize, (int)dst, (int)src, srcSize == 1 ? 2 : 0);

        public void Movsx(int srcSize, int dstSize, Reg dst, in Addr src) => Rm(SignExtendOp(srcSize), dstSize, (int)dst, src);

        private static int SignExtendOp(int srcSize) => srcSize switch
        {
            1 => M0F | 0xBE, 2 => M0F | 0xBF, 4 => 0x63, _ => throw new ArgumentOutOfRangeException(nameof(srcSize))
        };

        public void Lea(int size, Reg dst, in Addr src) => Rm(0x8D, size, (int)dst, src);

        public void Xchg(int size, Reg a, Reg b) => Rr(0x86 | WBit(size), size, (int)a, (int)b, size == 1 ? 3 : 0);
        /// <summary>С памятью атомарна и без lock.</summary>
        public void Xchg(int size, in Addr mem, Reg reg) => Rm(0x86 | WBit(size), size, (int)reg, mem, size == 1);

        // ---------------------------------------------------------------- арифметика

        public void Alu(AluOp op, int size, Reg dst, Reg src) =>
            Rr((int)op << 3 | 2 | WBit(size), size, (int)dst, (int)src, size == 1 ? 3 : 0);

        public void Alu(AluOp op, int size, Reg dst, in Addr src) =>
            Rm((int)op << 3 | 2 | WBit(size), size, (int)dst, src, size == 1);

        public void Alu(AluOp op, int size, in Addr dst, Reg src) =>
            Rm((int)op << 3 | WBit(size), size, (int)src, dst, size == 1);

        public void Alu(AluOp op, int size, Reg dst, int imm)
        {
            if (size == 1)
            {
                if (dst == Reg.RAX) { Need(); B((int)op << 3 | 4); }
                else Rr(0x80, 1, (int)op, (int)dst, 2);
                B(imm);
            }
            else if (imm == (sbyte)imm)
            {
                Rr(0x83, size, (int)op, (int)dst);
                B(imm);
            }
            else if (dst == Reg.RAX)
            {
                Need();
                Prefix((int)op << 3 | 5, size, 0, false);
                Imm(size, imm);
            }
            else
            {
                Rr(0x81, size, (int)op, (int)dst);
                Imm(size, imm);
            }
        }

        public void Alu(AluOp op, int size, in Addr dst, int imm)
        {
            bool small = size == 1 || imm == (sbyte)imm;
            Rm(size == 1 ? 0x80 : small ? 0x83 : 0x81, size, (int)op, dst, false, small ? 1 : Math.Min(size, 4));
            Imm(small ? 1 : size, imm);
        }

        public void Cmp(int size, Reg a, Reg b) => Alu(AluOp.Cmp, size, a, b);
        public void Cmp(int size, Reg a, int imm) => Alu(AluOp.Cmp, size, a, imm);

        public void Test(int size, Reg a, Reg b) => Rr(0x84 | WBit(size), size, (int)b, (int)a, size == 1 ? 3 : 0);
        public void Test(int size, in Addr a, Reg b) => Rm(0x84 | WBit(size), size, (int)b, a, size == 1);

        public void Test(int size, Reg a, int imm)
        {
            if (a == Reg.RAX)
            {
                Need();
                Prefix(0xA8 | WBit(size), size, 0, false);
            }
            else
            {
                Rr(0xF6 | WBit(size), size, 0, (int)a, size == 1 ? 2 : 0);
            }
            Imm(size, imm);
        }

        public void Test(int size, in Addr a, int imm)
        {
            Rm(0xF6 | WBit(size), size, 0, a, false, Math.Min(size, 4));
            Imm(size, imm);
        }

        public void Inc(int size, Reg r) => Rr(0xFE | WBit(size), size, 0, (int)r, size == 1 ? 2 : 0);
        public void Inc(int size, in Addr a) => Rm(0xFE | WBit(size), size, 0, a);
        public void Dec(int size, Reg r) => Rr(0xFE | WBit(size), size, 1, (int)r, size == 1 ? 2 : 0);
        public void Dec(int size, in Addr a) => Rm(0xFE | WBit(size), size, 1, a);

        private void Group3(int ext, int size, Reg r) => Rr(0xF6 | WBit(size), size, ext, (int)r, size == 1 ? 2 : 0);
        private void Group3(int ext, int size, in Addr a) => Rm(0xF6 | WBit(size), size, ext, a);

        public void Not(int size, Reg r) => Group3(2, size, r);
        public void Not(int size, in Addr a) => Group3(2, size, a);
        public void Neg(int size, Reg r) => Group3(3, size, r);
        public void Neg(int size, in Addr a) => Group3(3, size, a);
        /// <summary>rdx:rax = rax * операнд, без знака.</summary>
        public void Mul(int size, Reg r) => Group3(4, size, r);
        public void Mul(int size, in Addr a) => Group3(4, size, a);
        /// <summary>rdx:rax = rax * операнд, со знаком.</summary>
        public void ImulWide(int size, Reg r) => Group3(5, size, r);
        public void ImulWide(int size, in Addr a) => Group3(5, size, a);
        public void Div(int size, Reg r) => Group3(6, size, r);
        public void Div(int size, in Addr a) => Group3(6, size, a);
        public void Idiv(int size, Reg r) => Group3(7, size, r);
        public void Idiv(int size, in Addr a) => Group3(7, size, a);

        public void Imul(int size, Reg dst, Reg src) => Rr(M0F | 0xAF, size, (int)dst, (int)src);
        public void Imul(int size, Reg dst, in Addr src) => Rm(M0F | 0xAF, size, (int)dst, src);

        public void Imul(int size, Reg dst, Reg src, int imm)
        {
            bool small = imm == (sbyte)imm;
            Rr(small ? 0x6B : 0x69, size, (int)dst, (int)src);
            Imm(small ? 1 : size, imm);
        }

        public void Imul(int size, Reg dst, in Addr src, int imm)
        {
            bool small = imm == (sbyte)imm;
            Rm(small ? 0x6B : 0x69, size, (int)dst, src, false, small ? 1 : Math.Min(size, 4));
            Imm(small ? 1 : size, imm);
        }

        /// <summary>Знак eax в edx (4) или rax в rdx (8).</summary>
        public void Cdq(int size) { Need(); if (size == 8) B(0x48); B(0x99); }
        /// <summary>Знак ax в eax (4) или eax в rax (8).</summary>
        public void Cwde(int size) { Need(); if (size == 8) B(0x48); B(0x98); }

        // ---------------------------------------------------------------- сдвиги

        /// <summary>Сдвиг на cl.</summary>
        public void Shift(ShiftOp op, int size, Reg r) => Rr(0xD2 | WBit(size), size, (int)op, (int)r, size == 1 ? 2 : 0);
        public void Shift(ShiftOp op, int size, in Addr a) => Rm(0xD2 | WBit(size), size, (int)op, a);

        public void Shift(ShiftOp op, int size, Reg r, int count)
        {
            Rr((count == 1 ? 0xD0 : 0xC0) | WBit(size), size, (int)op, (int)r, size == 1 ? 2 : 0);
            if (count != 1)
                B(count);
        }

        public void Shift(ShiftOp op, int size, in Addr a, int count)
        {
            Rm((count == 1 ? 0xD0 : 0xC0) | WBit(size), size, (int)op, a, false, count == 1 ? 0 : 1);
            if (count != 1)
                B(count);
        }

        public void Shld(int size, Reg dst, Reg src, int count) { Rr(M0F | 0xA4, size, (int)src, (int)dst); B(count); }
        public void Shrd(int size, Reg dst, Reg src, int count) { Rr(M0F | 0xAC, size, (int)src, (int)dst); B(count); }
        /// <summary>На cl.</summary>
        public void Shld(int size, Reg dst, Reg src) => Rr(M0F | 0xA5, size, (int)src, (int)dst);
        public void Shrd(int size, Reg dst, Reg src) => Rr(M0F | 0xAD, size, (int)src, (int)dst);

        // ---------------------------------------------------------------- флаги, выбор, биты

        /// <summary>Пишет один байт; остальные биты регистра не меняются.</summary>
        public void Setcc(Cc cc, Reg dst) => Rr(M0F | 0x90 | (int)cc, 4, 0, (int)dst, 2);
        public void Setcc(Cc cc, in Addr dst) => Rm(M0F | 0x90 | (int)cc, 4, 0, dst);
        public void Cmov(Cc cc, int size, Reg dst, Reg src) => Rr(M0F | 0x40 | (int)cc, size, (int)dst, (int)src);
        public void Cmov(Cc cc, int size, Reg dst, in Addr src) => Rm(M0F | 0x40 | (int)cc, size, (int)dst, src);

        public void Bit(BitOp op, int size, Reg value, Reg bit) => Rr(M0F | 0x83 | (int)op << 3, size, (int)bit, (int)value);
        public void Bit(BitOp op, int size, Reg value, int bit) { Rr(M0F | 0xBA, size, (int)op, (int)value); B(bit); }
        /// <summary>С константой: номер бита берётся по модулю размера. Формы с регистром нет: она читает память за операндом.</summary>
        public void Bit(BitOp op, int size, in Addr value, int bit) { Rm(M0F | 0xBA, size, (int)op, value, false, 1); B(bit); }

        public void Bsf(int size, Reg dst, Reg src) => Rr(M0F | 0xBC, size, (int)dst, (int)src);
        public void Bsf(int size, Reg dst, in Addr src) => Rm(M0F | 0xBC, size, (int)dst, src);
        public void Bsr(int size, Reg dst, Reg src) => Rr(M0F | 0xBD, size, (int)dst, (int)src);
        public void Bsr(int size, Reg dst, in Addr src) => Rm(M0F | 0xBD, size, (int)dst, src);
        public void Popcnt(int size, Reg dst, Reg src) => Rr(PF3 | M0F | 0xB8, size, (int)dst, (int)src);
        public void Popcnt(int size, Reg dst, in Addr src) => Rm(PF3 | M0F | 0xB8, size, (int)dst, src);
        public void Tzcnt(int size, Reg dst, Reg src) => Rr(PF3 | M0F | 0xBC, size, (int)dst, (int)src);
        public void Tzcnt(int size, Reg dst, in Addr src) => Rm(PF3 | M0F | 0xBC, size, (int)dst, src);
        public void Lzcnt(int size, Reg dst, Reg src) => Rr(PF3 | M0F | 0xBD, size, (int)dst, (int)src);
        public void Lzcnt(int size, Reg dst, in Addr src) => Rm(PF3 | M0F | 0xBD, size, (int)dst, src);

        public void Bswap(int size, Reg r)
        {
            if (size < 4)
                throw new ArgumentOutOfRangeException(nameof(size));
            Need();
            Prefix(M0F | 0xC8 | (int)r & 7, size, (int)r >> 3, false);
        }

        public void Movbe(int size, Reg dst, in Addr src) => Rm(M38 | 0xF0, size, (int)dst, src);
        public void Movbe(int size, in Addr dst, Reg src) => Rm(M38 | 0xF1, size, (int)src, dst);

        /// <summary>srcSize 1, 2, 4 или 8; сумма в 32 битах dst.</summary>
        public void Crc32(int srcSize, Reg dst, Reg src) =>
            Rr(PF2 | M38 | 0xF0 | WBit(srcSize), srcSize, (int)dst, (int)src, srcSize == 1 ? 2 : 0);
        public void Crc32(int srcSize, Reg dst, in Addr src) => Rm(PF2 | M38 | 0xF0 | WBit(srcSize), srcSize, (int)dst, src);

        public void Adcx(int size, Reg dst, Reg src) => Rr(P66 | M38 | 0xF6, size, (int)dst, (int)src);
        public void Adcx(int size, Reg dst, in Addr src) => Rm(P66 | M38 | 0xF6, size, (int)dst, src);
        public void Adox(int size, Reg dst, Reg src) => Rr(PF3 | M38 | 0xF6, size, (int)dst, (int)src);
        public void Adox(int size, Reg dst, in Addr src) => Rm(PF3 | M38 | 0xF6, size, (int)dst, src);

        // ---------------------------------------------------------------- атомарные и порядок памяти

        /// <summary>Префикс к следующей инструкции.</summary>
        public void Lock() { Need(); B(0xF0); }
        public void Xadd(int size, in Addr mem, Reg reg) => Rm(M0F | 0xC0 | WBit(size), size, (int)reg, mem, size == 1);
        public void Cmpxchg(int size, in Addr mem, Reg reg) => Rm(M0F | 0xB0 | WBit(size), size, (int)reg, mem, size == 1);
        /// <summary>size 8: cmpxchg8b, 16: cmpxchg16b.</summary>
        public void CmpxchgPair(int size, in Addr mem) => Rm(M0F | 0xC7, size == 16 ? 8 : 4, 1, mem);

        public void Mfence() { Need(); B(0x0F); B(0xAE); B(0xF0); }
        public void Lfence() { Need(); B(0x0F); B(0xAE); B(0xE8); }
        public void Sfence() { Need(); B(0x0F); B(0xAE); B(0xF8); }
        public void Pause() { Need(); B(0xF3); B(0x90); }
        public void Serialize() { Need(); B(0x0F); B(0x01); B(0xE8); }

        /// <summary>hint: 0 nta, 1 t0, 2 t1, 3 t2.</summary>
        public void Prefetch(int hint, in Addr a) => Rm(M0F | 0x18, 4, hint, a);
        public void Movnti(int size, in Addr dst, Reg src) => Rm(M0F | 0xC3, size, (int)src, dst);

        // ---------------------------------------------------------------- строки

        /// <summary>rep movsb/w/d/q: rdi приёмник, rsi источник, rcx счётчик.</summary>
        public void RepMovs(int size) => RepString(0xA4, size);
        /// <summary>rep stos: rdi приёмник, rax значение, rcx счётчик.</summary>
        public void RepStos(int size) => RepString(0xAA, size);
        public void Movs(int size) { Need(); Prefix(0xA4 | WBit(size), size, 0, false); }
        public void Stos(int size) { Need(); Prefix(0xAA | WBit(size), size, 0, false); }

        private void RepString(int op, int size)
        {
            Need();
            B(0xF3);
            Prefix(op | WBit(size), size, 0, false);
        }

        // ---------------------------------------------------------------- управление

        public void Push(Reg r) { Need(); if ((int)r >= 8) B(0x41); B(0x50 | (int)r & 7); }
        public void Push(int imm) { Need(); bool s = imm == (sbyte)imm; B(s ? 0x6A : 0x68); Imm(s ? 1 : 4, imm); }
        public void Push(in Addr a) => Rm(0xFF, 4, 6, a);
        public void Pop(Reg r) { Need(); if ((int)r >= 8) B(0x41); B(0x58 | (int)r & 7); }
        public void Ret() { Need(); B(0xC3); }

        /// <summary>call symbol. Адрес возврата сразу после инструкции.</summary>
        public void Call(object symbol)
        {
            Need();
            B(0xE8);
            AddReloc(_pos, RelocKind.Rel32, symbol);
            D(0);
        }

        /// <summary>Вызов фанклета внутри метода.</summary>
        public void Call(Label label)
        {
            Need();
            B(0xE8);
            AddFixup(label.Id, 0, 0);
            D(0);
        }

        public void Call(Reg target) => Rr(0xFF, 4, 2, (int)target);
        public void Call(in Addr target) => Rm(0xFF, 4, 2, target);

        /// <summary>
        /// Косвенный переход внутри метода (switch). REX.W нет намеренно: по нему раскрутка стека
        /// отличает хвостовой вызов в эпилоге.
        /// </summary>
        public void Jmp(Reg target) => Rr(0xFF, 4, 4, (int)target);

        /// <summary>Хвостовой вызов: jmp symbol.</summary>
        public void TailJmp(object symbol)
        {
            Need();
            B(0xE9);
            AddReloc(_pos, RelocKind.Rel32, symbol);
            D(0);
        }

        /// <summary>Хвостовой вызов по регистру, с REX.W.</summary>
        public void TailJmp(Reg target) => Rr(0xFF, 8, 4, (int)target);

        /// <summary>Хвостовой вызов через память, с REX.W.</summary>
        public void TailJmp(in Addr target) => Rm(0xFF, 8, 4, target);

        public void Int3() { Need(); B(0xCC); }
        public void Ud2() { Need(); B(0x0F); B(0x0B); }

        /// <summary>Пустые инструкции общей длиной count, каждая не длиннее 9 байт.</summary>
        public void Nop(int count = 1)
        {
            while (_buf.Length - _pos < count + MaxInstruction)
                Grow();
            _starts?.Add(_pos);
            WriteNops(_buf.AsSpan(_pos, count));
            _pos += count;
        }

        private static ReadOnlySpan<byte> NopBytes =>
        [
            0x90,
            0x66, 0x90,
            0x0F, 0x1F, 0x00,
            0x0F, 0x1F, 0x40, 0x00,
            0x0F, 0x1F, 0x44, 0x00, 0x00,
            0x66, 0x0F, 0x1F, 0x44, 0x00, 0x00,
            0x0F, 0x1F, 0x80, 0x00, 0x00, 0x00, 0x00,
            0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x66, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00,
        ];

        private static void WriteNops(Span<byte> span)
        {
            while (!span.IsEmpty)
            {
                int n = Math.Min(span.Length, 9);
                NopBytes.Slice(n * (n - 1) / 2, n).CopyTo(span);
                span = span[n..];
            }
        }

        /// <summary>
        /// Адрес переменной потока, общая динамическая модель: результат в rax, портит всё, что портит вызов.
        /// Байты заданы ABI: компоновщик узнаёт последовательность целиком. Точкой безопасности вызов не считается.
        /// </summary>
        public void TlsGetAddr(object variable, object tlsGetAddr)
        {
            Need();
            B(0x66); B(0x48); B(0x8D); B(0x3D);
            AddReloc(_pos, RelocKind.TlsGd, variable);
            D(-4); // поправку этого вида ILC сам не вносит: bfd её не смотрит, а lld прибавляет
            _starts?.Add(_pos);
            B(0x66); B(0x66); B(0x48); B(0xE8);
            AddReloc(_pos, RelocKind.Rel32, tlsGetAddr);
            D(0);
        }

        /// <summary>mov dst, [rip + variable@gottpoff]: смещение переменной от fs:0.</summary>
        public void MovGotTpOff(Reg dst, object variable)
        {
            Need();
            B(0x48 | ((int)dst >> 3) << 2); B(0x8B); B(((int)dst & 7) << 3 | 5);
            AddReloc(_pos, RelocKind.GotTpOff, variable);
            D(0);
        }
    }
}
