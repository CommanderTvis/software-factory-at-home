using System;
using System.Collections.Generic;
using System.Linq;

namespace ILCompiler.DirectLink
{
    internal sealed partial class NativeLinker
    {
        /// <summary>Запись .eh_frame: описание размотки одной функции (FDE) или общая часть (CIE).</summary>
        private sealed class EhRecord
        {
            public InSection Section;
            public int Offset, Size;
            public EhRecord Cie;
            public int FirstRelocation, RelocationCount;
            public InSection Function;
            public ulong FunctionOffset;
            public byte PointerEncoding = 0x1b;
            public int OutOffset = -1;
        }

        private readonly Dictionary<InSection, List<EhRecord>> _unwind = new();
        private readonly List<EhRecord> _fdes = new();
        private readonly Queue<InSection> _mark = new();
        private readonly HashSet<string> _boundNames = new(StringComparer.Ordinal);
        private Dictionary<string, List<InSection>> _namedSections;
        private readonly List<OutSection> _out = new();
        private readonly Dictionary<string, OutSection> _outByName = new(StringComparer.Ordinal);

        /// <summary>Секции, достижимые от корней, и их распределение по секциям программы.</summary>
        private void Collect()
        {
            _namedSections = _files.SelectMany(file => file.Sections).Where(section => section is { Allocated: true, Discarded: false } && Elf.IsCName(section.Name))
                .GroupBy(section => section.Name).ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
            foreach (ObjectFile file in _files)
                foreach (InSection section in file.Sections)
                    if (section is { Name: ".eh_frame", Discarded: false, Size: > 0 })
                        ReadUnwind(section);

            Mark(_startup);
            Mark(_handle);
            foreach (string name in _wanted.Concat(_arguments.Undefined).Concat(_exports).Append("main").Append("__libc_start_main").Append("__cxa_atexit"))
                if (_symbols.TryGetValue(name, out Symbol symbol))
                    Mark(symbol);
            foreach (ObjectFile file in _files)
                foreach (InSection section in file.Sections)
                    if (section is { Allocated: true, Discarded: false } && (section.Type is Elf.SHT_INIT_ARRAY or Elf.SHT_FINI_ARRAY or Elf.SHT_PREINIT_ARRAY || (section.Flags & Elf.SHF_GNU_RETAIN) != 0))
                        Mark(section);

            while (_mark.TryDequeue(out InSection section))
            {
                MarkRelocations(section, 0, section.RelaCount);
                if (!_unwind.TryGetValue(section, out List<EhRecord> records))
                    continue;
                foreach (EhRecord record in records)
                {
                    MarkRelocations(record.Section, record.FirstRelocation, record.RelocationCount);
                    MarkRelocations(record.Section, record.Cie.FirstRelocation, record.Cie.RelocationCount);
                }
            }

            foreach (ObjectFile file in _files)
                foreach (InSection section in file.Sections)
                    if (section is { Live: true } && section.Name != ".eh_frame")
                        Place(section);
            foreach (Symbol symbol in _symbols.Values)
                if (symbol.State == SymbolState.Defined && symbol.Section is { Live: true, Out: null } reserved && reserved.File == _files[0])
                    Place(reserved);
            foreach (OutSection output in _out)
            {
                if (output.Name is ".init_array" or ".fini_array" or ".preinit_array")
                {
                    List<InSection> ordered = output.Inputs.OrderBy(Priority).ToList();
                    output.Inputs.Clear();
                    output.Inputs.AddRange(ordered);
                }
            }

            static int Priority(InSection section) => int.TryParse(section.Name.AsSpan(section.Name.LastIndexOf('.') + 1), out int priority) ? priority : 65536;
        }

        private void Place(InSection section)
        {
            section.Out = Output(section);
            section.Out.Inputs.Add(section);
            section.Out.Alignment = Math.Max(section.Out.Alignment, section.Alignment);
        }

        private void Mark(Symbol symbol)
        {
            if (symbol.State == SymbolState.Defined)
            {
                Mark(symbol.Section);
            }
            else if (symbol.State == SymbolState.Undefined && Bound(symbol.Name) is { } bound && _boundNames.Add(bound) && _namedSections.TryGetValue(bound, out List<InSection> sections))
            {
                foreach (InSection section in sections)
                    Mark(section);
            }
        }

        private static string Bound(string name) =>
            name.StartsWith("__start_", StringComparison.Ordinal) ? name["__start_".Length..] : name.StartsWith("__stop_", StringComparison.Ordinal) ? name["__stop_".Length..] : null;

        private void Mark(InSection section)
        {
            if (section.Live || section.Discarded || !section.Allocated)
                return;
            if (section.Type == Elf.SHT_NOTE)
                return;
            if (section.Type is not (Elf.SHT_PROGBITS or Elf.SHT_NOBITS or Elf.SHT_INIT_ARRAY or Elf.SHT_FINI_ARRAY or Elf.SHT_PREINIT_ARRAY or Elf.SHT_X86_64_UNWIND))
                Error($"{section}: неизвестный тип секции {section.Type:x}");
            section.Live = true;
            _mark.Enqueue(section);
        }

        private void MarkRelocations(InSection section, int first, int count)
        {
            foreach (ref readonly ElfRela relocation in section.Relocations.Slice(first, count))
            {
                if (relocation.Type == Elf.R_NONE)
                    continue;
                Target target = Resolve(section.File, relocation.Symbol);
                if (target.Section != null)
                    Mark(target.Section);
                else if (target.Symbol != null)
                    Mark(target.Symbol);
            }
        }

        private void ReadUnwind(InSection section)
        {
            ReadOnlySpan<byte> data = section.Bytes;
            ReadOnlySpan<ElfRela> relocations = section.Relocations;
            for (int i = 1; i < relocations.Length; i++)
                if (relocations[i].Offset < relocations[i - 1].Offset)
                    throw new LinkRefusal($"{section}: релокации не по порядку");
            var cies = new Dictionary<int, EhRecord>();
            int next = 0, position = 0;
            while (position + 4 <= data.Length)
            {
                uint length = Elf.Read<uint>(data, position);
                if (length == 0)
                {
                    position += 4;
                    continue;
                }
                if (length == 0xffffffff || position + 4 + (long)length > data.Length)
                    throw new LinkRefusal($"{section}: повреждённая запись размотки");
                var record = new EhRecord { Section = section, Offset = position, Size = (int)length + 4, FirstRelocation = next };
                while (next < relocations.Length && relocations[next].Offset < (ulong)(position + record.Size))
                    next++;
                record.RelocationCount = next - record.FirstRelocation;
                int id = Elf.Read<int>(data, position + 4);
                if (id == 0)
                {
                    ReadCie(record, data.Slice(position, record.Size));
                    cies.Add(position, record);
                }
                else
                {
                    if (!cies.TryGetValue(position + 4 - id, out record.Cie))
                        throw new LinkRefusal($"{section}: FDE без CIE");
                    if (record.RelocationCount > 0 && relocations[record.FirstRelocation].Offset == (ulong)position + 8)
                    {
                        ElfRela start = relocations[record.FirstRelocation];
                        Target target = Resolve(section.File, start.Symbol);
                        record.Function = target.Section;
                        record.FunctionOffset = target.Value + (ulong)start.Addend;
                        // Сама ссылка на функцию её не удерживает.
                        record.FirstRelocation++;
                        record.RelocationCount--;
                    }
                    if (record.Function is { Discarded: false } function)
                    {
                        if (!_unwind.TryGetValue(function, out List<EhRecord> records))
                            _unwind.Add(function, records = new List<EhRecord>());
                        records.Add(record);
                        _fdes.Add(record);
                    }
                }
                position += record.Size;
            }
        }

        private static void ReadCie(EhRecord record, ReadOnlySpan<byte> data)
        {
            int position = 9;
            string augmentation = ObjectFile.ReadString(data, position, data.Length);
            position += augmentation.Length + 1;
            static void Skip(ReadOnlySpan<byte> data, ref int position)
            {
                while ((data[position++] & 0x80) != 0)
                    ;
            }
            Skip(data, ref position);
            Skip(data, ref position);
            Skip(data, ref position);
            if (augmentation.Length == 0)
            {
                record.PointerEncoding = 0;
                return;
            }
            if (augmentation[0] != 'z')
                throw new LinkRefusal($"{record.Section}: неизвестный вид размотки '{augmentation}'");
            Skip(data, ref position);
            foreach (char c in augmentation.AsSpan(1))
            {
                switch (c)
                {
                    case 'L':
                        position++;
                        break;
                    case 'P':
                        byte encoding = data[position++];
                        position += (encoding & 7) switch { 0 => 8, 2 => 2, 3 => 4, 4 => 8, _ => throw new LinkRefusal($"{record.Section}: неизвестная кодировка {encoding:x}") };
                        break;
                    case 'R':
                        record.PointerEncoding = data[position++];
                        break;
                    case 'S' or 'B':
                        break;
                    default:
                        throw new LinkRefusal($"{record.Section}: неизвестный вид размотки '{augmentation}'");
                }
            }
        }

        private OutSection Output(InSection section)
        {
            string name = section.Name;
            ulong flags = section.Flags & (Elf.SHF_ALLOC | Elf.SHF_WRITE | Elf.SHF_EXECINSTR | Elf.SHF_TLS);
            uint type = Elf.SHT_PROGBITS;
            if ((flags & Elf.SHF_TLS) != 0)
                (name, type) = section.Uninitialized ? (".tbss", Elf.SHT_NOBITS) : (".tdata", Elf.SHT_PROGBITS);
            else if (section.Type is Elf.SHT_INIT_ARRAY || name.StartsWith(".init_array", StringComparison.Ordinal))
                (name, type) = (".init_array", Elf.SHT_INIT_ARRAY);
            else if (section.Type is Elf.SHT_FINI_ARRAY || name.StartsWith(".fini_array", StringComparison.Ordinal))
                (name, type) = (".fini_array", Elf.SHT_FINI_ARRAY);
            else if (section.Type is Elf.SHT_PREINIT_ARRAY)
                (name, type) = (".preinit_array", Elf.SHT_PREINIT_ARRAY);
            else if (Elf.IsCName(name))
                type = section.Uninitialized ? Elf.SHT_NOBITS : Elf.SHT_PROGBITS;
            else if ((flags & Elf.SHF_EXECINSTR) != 0)
                (name, flags) = (flags & Elf.SHF_WRITE) == 0 ? (".text", flags) : throw new LinkRefusal($"{section}: секция и исполняемая, и изменяемая");
            else if ((flags & Elf.SHF_WRITE) == 0)
                name = section.Name.StartsWith(".gcc_except_table", StringComparison.Ordinal) ? ".gcc_except_table" : ".rodata";
            else if (section.Uninitialized)
                (name, type) = (".bss", Elf.SHT_NOBITS);
            else
                name = section.Name.StartsWith(".data.rel.ro", StringComparison.Ordinal) ? ".data.rel.ro" : ".data";
            return Output(name, type, flags);
        }

        private OutSection Output(string name, uint type, ulong flags)
        {
            if (_outByName.TryGetValue(name, out OutSection output))
            {
                if (output.Flags != flags)
                    throw new LinkRefusal($"секции {name} из разных файлов с разными правами");
                if (output.Type == Elf.SHT_NOBITS && type != Elf.SHT_NOBITS)
                    output.Type = type;
                return output;
            }
            output = new OutSection { Name = name, Type = type, Flags = flags };
            _outByName.Add(name, output);
            _out.Add(output);
            return output;
        }
    }
}
