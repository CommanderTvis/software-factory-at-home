// Векторные инструкции в промежуточном представлении: одна операция Op.Hw, всё о ней упаковано в Imm.
using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Sfah.Direct
{
    /// <summary>Как инструкция берёт операнды. Лежит в Ins.Sub.</summary>
    internal enum HwForm : byte
    {
        /// <summary>d = a op b, с константой или без. Без AVX приёмник совпадает с a.</summary>
        Binary,
        /// <summary>d = op a.</summary>
        Unary,
        /// <summary>d = a, сдвинутый на константу.</summary>
        ShiftImm,
        /// <summary>Целый регистр из вектора: pmovmskb, movd, pextrq.</summary>
        ToGpr,
        /// <summary>Вектор из целого регистра: movd, movq.</summary>
        FromGpr,
        /// <summary>d = a с частью из целого регистра b: pinsrd, cvtsi2ss.</summary>
        Insert,
        /// <summary>Признак из флагов: ptest и setcc.</summary>
        Test,
        /// <summary>Тот же регистр xmm, прочитанный как значение другого вида.</summary>
        Cast,
        /// <summary>d = crc32(a, b).</summary>
        Crc32,
        /// <summary>pdep и pext над целыми.</summary>
        Bmi,
        /// <summary>Деление двойного слова b:a на c. Падает, если частное не помещается.</summary>
        Divide,
    }

    internal static class Hw
    {
        public const long HasImm = 1L << 40, Commutes = 1L << 41;

        public static long Pack(SseOp op, int imm = -1, bool commutes = false, int extra = 0) =>
            (uint)op | (imm >= 0 ? (long)(imm & 255) << 32 | HasImm : 0) | (commutes ? Commutes : 0) | (long)extra << 48;

        public static SseOp Op(in Ins i) => (SseOp)(uint)i.Imm;
        public static int Imm(in Ins i) => (i.Imm & HasImm) != 0 ? (int)(i.Imm >> 32) & 255 : -1;
        public static int Extra(in Ins i) => (int)(i.Imm >> 48) & 255;
        public static HwForm Form(in Ins i) => (HwForm)i.Sub;

        /// <summary>Второй операнд не должен делить регистр с результатом: результат сначала получает первый.</summary>
        public static bool LateRight(in Ins i) => (i.Imm & Commutes) == 0 && Form(i) is HwForm.Binary or HwForm.Insert or HwForm.Crc32;
    }

    /// <summary>Содержимое векторной константы. Одинаковые — один объект, поэтому сравниваются ссылкой. Ноль — null.</summary>
    internal sealed class VecConst
    {
        public readonly ulong Low, High;
        private static readonly ConcurrentDictionary<(ulong, ulong), VecConst> s_all = new();

        private VecConst(ulong low, ulong high) => (Low, High) = (low, high);

        public static VecConst Of(ulong low, ulong high) => (low | high) == 0 ? null : s_all.GetOrAdd((low, high), k => new VecConst(k.Item1, k.Item2));

        public static VecConst Of(ReadOnlySpan<byte> bytes) => Of(MemoryMarshal.Read<ulong>(bytes), MemoryMarshal.Read<ulong>(bytes[8..]));

        public void CopyTo(Span<byte> to)
        {
            MemoryMarshal.Write(to, Low);
            MemoryMarshal.Write(to[8..], High);
        }

        public bool AllOnes => Low == ulong.MaxValue && High == ulong.MaxValue;
    }
}
