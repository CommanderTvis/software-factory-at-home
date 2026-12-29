// Описание пролога для раскрутки стека: массив CFI_CODE, который ILC берёт в FrameInfo.BlobData
// и переводит в DWARF. Отдельный блок на тело метода и на каждый funclet.

using System;
using System.Buffers.Binary;

namespace Sfah.Direct
{
    /// <summary>
    /// Вызывается сразу после выдачи инструкции пролога. Смещения считаются от начала этого тела
    /// (метода или funclet) до конца инструкции. В прологе нет ветвлений, поэтому разность Position
    /// не меняется от сокращения переходов в Assembler.Finish.
    /// </summary>
    internal sealed class UnwindEncoder
    {
        private const byte AdjustCfaOffset = 0;
        private const byte DefCfaRegister = 1;
        private const byte RelOffset = 2;

        private const int CodeSize = 8;

        // Нумерация DWARF: rax, rdx, rcx, rbx, rsi, rdi, rbp, rsp; дальше по порядку
        private static ReadOnlySpan<byte> DwarfNumbers => [0, 2, 1, 3, 7, 6, 4, 5, 8, 9, 10, 11, 12, 13, 14, 15];

        /// <summary>Номер регистра процессора по номеру DWARF.</summary>
        public static int FromDwarf(int number) => DwarfNumbers.IndexOf((byte)number);

        private byte[] _bytes = new byte[32 * CodeSize];
        private int _length;
        private int _last;
        private bool _frameSet;

        public void Reset()
        {
            _length = 0;
            _last = 0;
            _frameSet = false;
        }

        /// <summary>Регистры, значения которых принадлежат вызывающему; только их место и запоминается.</summary>
        public static bool IsCalleeSaved(Reg reg) => reg is Reg.RBX or Reg.RBP or (>= Reg.R12 and <= Reg.R15);

        /// <summary>push reg; для rax и прочих несохраняемых это только выделение 8 байтов.</summary>
        public void Push(int offset, Reg reg)
        {
            if ((uint)reg > 15 || reg == Reg.RSP)
                throw new ArgumentException("такой регистр в прологе не сохраняют");
            Alloc(offset, 8);
            if (IsCalleeSaved(reg))
                Add(offset, RelOffset, DwarfNumbers[(int)reg], 0);
        }

        /// <summary>sub rsp, size или mov rsp, r11 после проверки стека.</summary>
        public void Alloc(int offset, int size)
        {
            if (size <= 0 || (size & 7) != 0)
                throw new ArgumentException("размер кадра не кратен 8");
            if (_frameSet)
                throw new InvalidOperationException("rsp меняется после перехода на регистр кадра");
            Add(offset, AdjustCfaOffset, -1, size);
        }

        /// <summary>
        /// lea reg, [rsp+fromSp], после которого rsp может меняться (localloc). Если rsp в теле постоянен,
        /// вызывать не нужно: раскрутка идёт от rsp.
        /// </summary>
        public void SetFrame(int offset, Reg reg, int fromSp)
        {
            if (!IsCalleeSaved(reg) || fromSp < 0 || _frameSet)
                throw new ArgumentException("неверный регистр кадра");
            _frameSet = true;
            Add(offset, DefCfaRegister, DwarfNumbers[(int)reg], 0);
            if (fromSp != 0)
                Add(offset, AdjustCfaOffset, -1, -fromSp);
        }

        /// <summary>Действителен до следующего Reset; пустой блок допустим.</summary>
        public ReadOnlySpan<byte> Finish() => _bytes.AsSpan(0, _length);

        private void Add(int offset, byte code, short register, int value)
        {
            // Смещение занимает байт; ILC к тому же не умеет отступать назад
            if (offset <= 0 || offset > 255)
                throw new ArgumentException("пролог длиннее 255 байтов");
            if (offset < _last)
                throw new ArgumentException("инструкции пролога идут не по порядку");
            _last = offset;
            if (_length == _bytes.Length)
                Array.Resize(ref _bytes, _length * 2);
            Span<byte> to = _bytes.AsSpan(_length, CodeSize);
            to[0] = (byte)offset;
            to[1] = code;
            BinaryPrimitives.WriteInt16LittleEndian(to.Slice(2), register);
            BinaryPrimitives.WriteInt32LittleEndian(to.Slice(4), value);
            _length += CodeSize;
        }
    }
}
