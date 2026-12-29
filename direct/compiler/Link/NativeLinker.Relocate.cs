using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace ILCompiler.DirectLink
{
    internal sealed partial class NativeLinker
    {
        private enum GotKind : byte { Address, ThreadOffset, Plt }

        private readonly record struct GotKey(InSection Section, ulong Value, Symbol Symbol, GotKind Kind);

        private readonly Dictionary<GotKey, int> _gotIndex = new();
        private readonly List<GotKey> _got = new();
        private readonly List<Symbol> _plt = new();
        private readonly List<Symbol> _copies = new();

        private ulong _pltAddress, _gotAddress, _dynamicAddress, _tlsAddress, _tlsSpan;
        private readonly List<ElfRela> _relative = new(), _dynamicRelocations = new();
        private readonly List<ManagedPatch> _patches = new();
        private readonly List<string> _patchNames = new(), _patchUsers = new();
        private readonly Dictionary<string, int> _patchNameIndex = new(StringComparer.Ordinal);

        private static bool IsSpecial(string name) => name is "_GLOBAL_OFFSET_TABLE_" or "_DYNAMIC" or "__ehdr_start" or "__executable_start";

        private bool IsKnown(Symbol symbol) => IsSpecial(symbol.Name) || Bound(symbol.Name) is { } bound && _outByName.ContainsKey(bound);

        private int Got(in Target target, GotKind kind)
        {
            var key = target.Section != null ? new GotKey(target.Section, target.Value, null, kind) : new GotKey(null, 0, target.Symbol, kind);
            if (!_gotIndex.TryGetValue(key, out int index))
            {
                _gotIndex.Add(key, index = _got.Count);
                _got.Add(key);
            }
            return index;
        }

        private void NeedPlt(Symbol symbol)
        {
            if (symbol.Plt >= 0)
                return;
            symbol.Plt = _plt.Count;
            _plt.Add(symbol);
            Got(new Target(null, 0, symbol, 0, 0), GotKind.Plt);
        }

        private static bool IsFunction(byte type) => type is Elf.STT_FUNC or Elf.STT_GNU_IFUNC or Elf.STT_NOTYPE;

        /// <summary>Обращение через GOT можно заменить прямым: адрес известен при компоновке с точностью до сдвига программы.</summary>
        private static bool Relaxes(uint type, ReadOnlySpan<byte> code, ulong offset, long addend)
        {
            if (type is not (Elf.R_GOTPCRELX or Elf.R_REX_GOTPCRELX) || addend != -4)
                return false;
            byte operation = code[(int)offset - 2], operands = code[(int)offset - 1];
            return operation == 0x8b || type == Elf.R_GOTPCRELX && operation == 0xff && operands is 0x15 or 0x25;
        }

        private static bool IsDirect(in Target target) => target.Section != null || target.Symbol?.State == SymbolState.Managed;

        /// <summary>Какие таблицы нужны релокациям: ячейки GOT, переходники PLT, копии данных.</summary>
        private void Scan()
        {
            foreach (OutSection output in _out)
                foreach (InSection section in output.Inputs)
                    Scan(section, 0, section.RelaCount);
            foreach (EhRecord record in _fdes)
            {
                if (!record.Function.Live)
                    continue;
                Scan(record.Section, record.FirstRelocation, record.RelocationCount);
                Scan(record.Section, record.Cie.FirstRelocation, record.Cie.RelocationCount);
            }

            foreach (string name in _wanted)
            {
                Symbol symbol = Lookup(name);
                if (symbol.State == SymbolState.Shared && IsFunction(symbol.Type))
                    NeedPlt(symbol);
                else if (symbol.State == SymbolState.Shared)
                    NeedCopy(symbol);
            }
            if (Lookup("main").State == SymbolState.Undefined)
                Lookup("main").State = SymbolState.Managed;
            if (Lookup("__libc_start_main").State != SymbolState.Shared)
                Error("не найдена __libc_start_main в динамической libc");
            NeedPlt(Lookup("__libc_start_main"));
            if (_symbols.TryGetValue("__cxa_atexit", out Symbol atExit) && atExit.State == SymbolState.Shared)
                NeedPlt(atExit);
        }

        private void NeedCopy(Symbol symbol)
        {
            if (symbol.NeedsCopy)
                return;
            if (symbol.Type == Elf.STT_TLS)
            {
                Error($"поточная переменная {symbol.Name} из библиотеки {symbol.Library.Name} не поддержана");
                return;
            }
            if (symbol.Size == 0)
                Error($"у данных {symbol.Name} из библиотеки {symbol.Library.Name} нет размера");
            symbol.NeedsCopy = true;
            _copies.Add(symbol);
        }

        private void Scan(InSection section, int first, int count)
        {
            ReadOnlySpan<ElfRela> relocations = section.Relocations;
            ObjectFile file = section.File;
            for (int i = first; i < first + count; i++)
            {
                ref readonly ElfRela relocation = ref relocations[i];
                uint type = relocation.Type;
                if (type == Elf.R_NONE)
                    continue;
                Target target = Resolve(file, relocation.Symbol);
                Symbol symbol = target.Symbol;
                bool nothing = false;
                if (symbol is { State: SymbolState.Undefined } && !IsKnown(symbol))
                {
                    // Настоящую ссылку в никуда обязан закрыть управляемый код; не закроет, будет отказ при записи программы.
                    if (file.RawSymbol(relocation.Symbol).Binding != Elf.STB_WEAK)
                        symbol.State = SymbolState.Managed;
                    else
                        nothing = true;
                }
                bool shared = symbol is { State: SymbolState.Shared };
                if (target.Type == Elf.STT_GNU_IFUNC && !shared)
                    Error($"{section}: функции с выбором при запуске (IFUNC) не поддержаны");
                if (target.Section is { Discarded: true } or { Allocated: false } || target.Section?.Name == ".eh_frame")
                    Error($"{section}: ссылка на отброшенную секцию {target.Section}");

                switch (type)
                {
                    case Elf.R_64:
                        if ((section.Flags & Elf.SHF_WRITE) == 0 && !nothing && symbol?.State != SymbolState.Absolute)
                            Error($"{section}: абсолютный адрес в неизменяемой секции; пересоберите с -fPIC");
                        break;
                    case Elf.R_PC32 or Elf.R_PLT32 or Elf.R_PC64:
                        if (shared && (IsFunction(symbol.Type) || type == Elf.R_PLT32))
                        {
                            NeedPlt(symbol);
                            symbol.Canonical |= type != Elf.R_PLT32;
                        }
                        else if (shared)
                        {
                            NeedCopy(symbol);
                        }
                        break;
                    case Elf.R_GOTPCREL or Elf.R_GOTPCRELX or Elf.R_REX_GOTPCRELX:
                        if (!(IsDirect(target) && Relaxes(type, section.Bytes, relocation.Offset, relocation.Addend)))
                            Got(target, GotKind.Address);
                        break;
                    case Elf.R_TLSGD or Elf.R_TLSLD or Elf.R_GOTPC32_TLSDESC or Elf.R_GOTTPOFF or Elf.R_TPOFF32 or Elf.R_TLSDESC_CALL or Elf.R_DTPOFF32 or Elf.R_DTPOFF64:
                        if (type != Elf.R_TLSLD && symbol?.State != SymbolState.Managed && (target.Section == null || (target.Section.Flags & Elf.SHF_TLS) == 0))
                            Error($"{section}: обращение к поточной переменной {symbol?.Name} не из самой программы не поддержано");
                        if (type == Elf.R_GOTTPOFF && !RelaxesInitialExec(section.Bytes, relocation.Offset))
                            Got(target, GotKind.ThreadOffset);
                        if (type is Elf.R_TLSGD or Elf.R_TLSLD)
                            i++; // вызов __tls_get_addr исчезает вместе с обращением
                        break;
                    case Elf.R_SIZE32 or Elf.R_SIZE64:
                        break;
                    case Elf.R_32 or Elf.R_32S:
                        if (symbol?.State != SymbolState.Absolute && !nothing)
                            Error($"{section}: 32-битный абсолютный адрес; пересоберите с -fPIC");
                        break;
                    default:
                        Error($"{section}: неизвестная релокация {type}");
                        break;
                }
            }
        }

        private static bool RelaxesInitialExec(ReadOnlySpan<byte> code, ulong offset) =>
            offset >= 3 && code[(int)offset - 3] is 0x48 or 0x4c && code[(int)offset - 2] is 0x8b or 0x03;

        private int PatchName(string name)
        {
            if (!_patchNameIndex.TryGetValue(name, out int index))
            {
                _patchNameIndex.Add(name, index = _patchNames.Count);
                _patchNames.Add(name);
                _patchUsers.Add(_symbols.TryGetValue(name, out Symbol symbol) && symbol.FirstReference != null ? symbol.FirstReference.Name : "");
            }
            return index;
        }

        private ulong ThreadOffset(ulong address) => address - _tlsAddress - _tlsSpan;

        private ulong PltStub(Symbol symbol) => _pltAddress + (ulong)symbol.Plt * 8;

        /// <summary>Адрес внутри собственной части. Управляемые символы сюда не попадают.</summary>
        private bool TryAddress(in Target target, ulong place, out ulong address)
        {
            address = 0;
            if (target.Section != null)
            {
                if (target.Section.Out == null)
                    Error($"ссылка на неразмещённую секцию {target.Section}");
                address = target.Section.Address + target.Value;
                return true;
            }
            Symbol symbol = target.Symbol;
            if (symbol == null)
            {
                address = target.Value;
                return true;
            }
            switch (symbol.State)
            {
                case SymbolState.Absolute:
                    address = symbol.Value;
                    return true;
                case SymbolState.Shared when symbol.CopyAddress != 0:
                    address = symbol.CopyAddress;
                    return true;
                case SymbolState.Shared when symbol.Plt >= 0:
                    address = PltStub(symbol);
                    return true;
                case SymbolState.Undefined:
                    if (symbol.Name is "_GLOBAL_OFFSET_TABLE_")
                        address = _gotAddress;
                    else if (symbol.Name is "_DYNAMIC")
                        address = _dynamicAddress;
                    else if (Bound(symbol.Name) is { } bound && _outByName.TryGetValue(bound, out OutSection output))
                        address = symbol.Name.StartsWith("__start_", StringComparison.Ordinal) ? output.Address : output.Address + output.Size;
                    else if (!IsSpecial(symbol.Name))
                        address = place; // слабая ссылка в никуда: вызов не выполняется, адрес берут через GOT
                    return true;
                default:
                    return false;
            }
        }

        private void Relocate(InSection section, Span<byte> code)
        {
            ReadOnlySpan<ElfRela> relocations = section.Relocations;
            ObjectFile file = section.File;
            for (int i = 0; i < relocations.Length; i++)
            {
                ref readonly ElfRela relocation = ref relocations[i];
                uint type = relocation.Type;
                if (type == Elf.R_NONE)
                    continue;
                int offset = (int)relocation.Offset;
                ulong place = section.Address + relocation.Offset;
                long addend = relocation.Addend;
                Target target = Resolve(file, relocation.Symbol);
                Symbol symbol = target.Symbol;
                bool managed = symbol?.State == SymbolState.Managed;
                Span<byte> field = code.Slice(offset);

                switch (type)
                {
                    case Elf.R_64:
                        if (managed)
                            _patches.Add(new ManagedPatch(place, PatchName(symbol.Name), PatchKind.Absolute64, addend));
                        else if (symbol?.State == SymbolState.Shared && symbol.CopyAddress == 0)
                            _dynamicRelocations.Add(new ElfRela { Offset = place, Info = (ulong)symbol.Dynamic << 32 | Elf.R_64, Addend = addend });
                        else if (symbol?.State == SymbolState.Undefined && !IsKnown(symbol))
                            BinaryPrimitives.WriteInt64LittleEndian(field, addend);
                        else if (TryAddress(target, place, out ulong absolute))
                        {
                            BinaryPrimitives.WriteUInt64LittleEndian(field, absolute + (ulong)addend);
                            if (target.Section != null || symbol is { State: not SymbolState.Absolute })
                                _relative.Add(new ElfRela { Offset = place, Info = Elf.R_RELATIVE, Addend = (long)absolute + addend });
                        }
                        break;
                    case Elf.R_PC32 or Elf.R_PLT32:
                        Relative(section, field, target, place, addend);
                        break;
                    case Elf.R_PC64:
                        if (managed)
                            _patches.Add(new ManagedPatch(place, PatchName(symbol.Name), PatchKind.Relative64, addend));
                        else if (TryAddress(target, place, out ulong far))
                            BinaryPrimitives.WriteInt64LittleEndian(field, (long)far + addend - (long)place);
                        break;
                    case Elf.R_GOTPCREL or Elf.R_GOTPCRELX or Elf.R_REX_GOTPCRELX:
                        if (!(IsDirect(target) && Relaxes(type, code, relocation.Offset, addend)))
                        {
                            Write32(section, field, (long)GotCell(Got(target, GotKind.Address)) + addend - (long)place);
                        }
                        else if (code[offset - 2] == 0x8b)
                        {
                            code[offset - 2] = 0x8d; // mov reg, [rip + GOT] -> lea reg, [rip + адрес]
                            Relative(section, field, target, place, addend);
                        }
                        else if (code[offset - 1] == 0x15)
                        {
                            code[offset - 2] = 0x67; // call [rip + GOT] -> addr32 call
                            code[offset - 1] = 0xe8;
                            Relative(section, field, target, place, addend);
                        }
                        else
                        {
                            code[offset - 2] = 0xe9; // jmp [rip + GOT] -> jmp; nop
                            code[offset + 3] = 0x90;
                            Relative(section, code.Slice(offset - 1), target, place - 1, addend);
                        }
                        break;
                    case Elf.R_TLSGD:
                        RelaxGeneralDynamic(section, code, offset);
                        ThreadValue(section, code.Slice(offset + 8), target, place + 8, addend + 4);
                        i++;
                        break;
                    case Elf.R_TLSLD:
                        RelaxLocalDynamic(section, code, offset);
                        i++;
                        break;
                    case Elf.R_GOTPC32_TLSDESC:
                        if (code[offset - 3] != 0x48 || code[offset - 2] != 0x8d || code[offset - 1] != 0x05)
                            Error($"{section}: неизвестная последовательность TLSDESC");
                        code[offset - 2] = 0xc7; // lea rax, [rip + описатель] -> mov rax, смещение
                        code[offset - 1] = 0xc0;
                        ThreadValue(section, field, target, place, addend + 4);
                        break;
                    case Elf.R_TLSDESC_CALL:
                        code[offset] = 0x66; // call [rax] -> nop
                        code[offset + 1] = 0x90;
                        break;
                    case Elf.R_GOTTPOFF:
                        if (!RelaxesInitialExec(code, relocation.Offset))
                        {
                            Write32(section, field, (long)GotCell(Got(target, GotKind.ThreadOffset)) + addend - (long)place);
                            break;
                        }
                        int register = code[offset - 1] >> 3 & 7;
                        bool move = code[offset - 2] == 0x8b;
                        code[offset - 3] = (byte)(code[offset - 3] == 0x4c ? 0x49 : 0x48);
                        code[offset - 2] = (byte)(move ? 0xc7 : 0x81); // mov reg, смещение или add reg, смещение
                        code[offset - 1] = (byte)(0xc0 | register);
                        ThreadValue(section, field, target, place, addend + 4);
                        break;
                    case Elf.R_TPOFF32 or Elf.R_DTPOFF32:
                        // В программе модуль один, поэтому смещение в модуле заменяется смещением от fs.
                        if ((section.Flags & Elf.SHF_EXECINSTR) != 0 || type == Elf.R_TPOFF32)
                            ThreadValue(section, field, target, place, addend);
                        else
                            Error($"{section}: смещение поточной переменной вне кода");
                        break;
                    case Elf.R_DTPOFF64:
                        Error($"{section}: 64-битное смещение поточной переменной не поддержано");
                        break;
                    case Elf.R_SIZE32:
                        Write32(section, field, (long)target.Size + addend);
                        break;
                    case Elf.R_SIZE64:
                        BinaryPrimitives.WriteInt64LittleEndian(field, (long)target.Size + addend);
                        break;
                    case Elf.R_32 or Elf.R_32S:
                        BinaryPrimitives.WriteInt32LittleEndian(field, checked((int)((long)target.Value + addend)));
                        break;
                }
            }
        }

        private ulong GotCell(int index) => _gotAddress + (ulong)index * 8;

        private void Write32(InSection section, Span<byte> field, long value)
        {
            if (value != (int)value)
                Error($"{section}: адрес дальше двух гигабайт");
            BinaryPrimitives.WriteInt32LittleEndian(field, (int)value);
        }

        private void Relative(InSection section, Span<byte> field, in Target target, ulong place, long addend)
        {
            if (target.Symbol?.State == SymbolState.Managed)
                _patches.Add(new ManagedPatch(place, PatchName(target.Symbol.Name), PatchKind.Relative32, addend));
            else if (TryAddress(target, place, out ulong address))
                Write32(section, field, (long)address + addend - (long)place);
        }

        private void ThreadValue(InSection section, Span<byte> field, in Target target, ulong place, long addend)
        {
            if (target.Symbol?.State == SymbolState.Managed)
                _patches.Add(new ManagedPatch(place, PatchName(target.Symbol.Name), PatchKind.Tls32, addend));
            else if (TryAddress(target, place, out ulong address))
                Write32(section, field, (long)ThreadOffset(address) + addend);
        }

        private void RelaxGeneralDynamic(InSection section, Span<byte> code, int offset)
        {
            if (!RelaxGeneralDynamic(code, offset))
                Error($"{section}: неизвестная последовательность обращения к поточной переменной");
        }

        /// <summary>data16 lea rdi, [rip + x]; data16 data16 rex.w call __tls_get_addr -> mov rax, fs:0; lea rax, [rax + смещение].</summary>
        internal static bool RelaxGeneralDynamic(Span<byte> code, int offset)
        {
            ReadOnlySpan<byte> expected = [0x66, 0x48, 0x8d, 0x3d], replacement = [0x64, 0x48, 0x8b, 0x04, 0x25, 0, 0, 0, 0, 0x48, 0x8d, 0x80];
            if (offset < 4 || offset + 12 > code.Length || !code.Slice(offset - 4, 4).SequenceEqual(expected))
                return false;
            ReadOnlySpan<byte> call = code.Slice(offset + 4, 4);
            if (!(call[0] == 0x66 && (call[1] == 0x66 && call[2] == 0x48 && call[3] == 0xe8 || call[1] == 0x48 && call[2] == 0xff && call[3] == 0x15)))
                return false;
            replacement.CopyTo(code.Slice(offset - 4));
            return true;
        }

        private void RelaxLocalDynamic(InSection section, Span<byte> code, int offset)
        {
            // lea rdi, [rip + x]; call __tls_get_addr -> mov rax, fs:0
            ReadOnlySpan<byte> move = [0x66, 0x66, 0x66, 0x66, 0x64, 0x48, 0x8b, 0x04, 0x25, 0, 0, 0, 0];
            if (offset >= 3 && code[offset - 3] == 0x48 && code[offset - 2] == 0x8d && code[offset - 1] == 0x3d)
            {
                if (code[offset + 4] == 0xe8)
                {
                    move.Slice(1).CopyTo(code.Slice(offset - 3));
                    return;
                }
                if (code[offset + 4] == 0xff && code[offset + 5] == 0x15)
                {
                    move.CopyTo(code.Slice(offset - 3));
                    return;
                }
            }
            Error($"{section}: неизвестная последовательность обращения к поточным переменным");
        }
    }
}
