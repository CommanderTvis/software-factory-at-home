using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace ILCompiler.DirectLink
{
    /// <summary>Секция управляемой части в готовой программе.</summary>
    internal sealed class ProgramSection
    {
        public string Name;
        public uint Type = Elf.SHT_PROGBITS;
        public ulong Flags = Elf.SHF_ALLOC;
        public ulong Address, FileOffset, Size, Alignment = 1, EntrySize;
        public int Index;
        /// <summary>Куски содержимого: каждый пишет отдельный поток.</summary>
        public readonly List<SectionChunk> Chunks = new();
    }

    internal delegate void ChunkRenderer(Span<byte> destination, ulong address);

    internal readonly record struct SectionChunk(ulong Offset, int Length, ChunkRenderer Render);

    /// <summary>То, что управляемая часть даёт программе. null вместо неё допустим: тогда всё пришло из объектных файлов.</summary>
    internal interface IManagedPart
    {
        /// <summary>Секции по порядку адресов: код, неизменяемые данные, изменяемые данные. TLS среди них нет.</summary>
        IReadOnlyList<ProgramSection> Sections { get; }
        int RelativeCount { get; }
        /// <summary>Записи .eh_frame управляемых методов; смещения от начала управляемой части секции.</summary>
        int UnwindSize { get; }
        int UnwindCount { get; }
        void RenderUnwind(Span<byte> destination, ulong address, Span<(ulong Start, ulong Record)> table);
        /// <summary>Вызывается, когда адреса секций назначены.</summary>
        void Placed();
        bool TryResolve(string name, out ulong address, out ulong size, out ProgramSection section);
        void RenderThreadData(Span<byte> destination);
        /// <summary>Релокации, накопленные при записи кусков.</summary>
        void CopyRelocations(Span<ElfRela> relative);
        IEnumerable<SymbolInfo> Symbols();
    }

    /// <summary>Пишет готовую программу: собственный образ, затем управляемая часть. Куски заполняются и уходят в файл на всех ядрах.</summary>
    internal static class ProgramWriter
    {
        public static void Write(string path, NativeImage native, IManagedPart managed, int parallelism, bool symbols, LinkTimer timer)
        {
            IReadOnlyList<ProgramSection> sections = managed?.Sections ?? Array.Empty<ProgramSection>();
            var code = sections.Where(section => (section.Flags & Elf.SHF_EXECINSTR) != 0).ToList();
            var constants = sections.Where(section => (section.Flags & (Elf.SHF_EXECINSTR | Elf.SHF_WRITE)) == 0).ToList();
            var data = sections.Where(section => (section.Flags & Elf.SHF_WRITE) != 0 && section.Type != Elf.SHT_NOBITS).ToList();
            data.AddRange(sections.Where(section => section.Type == Elf.SHT_NOBITS));

            int nativeUnwind = Elf.Align(native.EhFrame.Length, 8);
            var unwind = new ProgramSection { Name = ".eh_frame", Alignment = 8, Size = (ulong)(nativeUnwind + (managed?.UnwindSize ?? 0) + 4) };
            int unwindCount = native.EhTable.Length + (managed?.UnwindCount ?? 0);
            var unwindIndex = new ProgramSection { Name = ".eh_frame_hdr", Alignment = 4, Size = 12 + (ulong)unwindCount * 8 };
            int absolutePatches = native.Patches.Count(patch => patch.Kind == PatchKind.Absolute64);
            int relativeCount = native.Relative.Length + absolutePatches + (managed?.RelativeCount ?? 0);
            int relocationCount = relativeCount + native.Dynamic.Length;
            var relocations = new ProgramSection { Name = ".rela.dyn", Type = Elf.SHT_RELA, Alignment = 8, EntrySize = 24, Size = (ulong)relocationCount * 24 };
            constants.AddRange([unwind, unwindIndex, relocations]);

            // Файл: сегменты собственной части по своим адресам, дальше управляемые; .bss места в файле не занимает.
            ulong address = Elf.Align(native.End, NativeLinker.Page), offset = Elf.Align(native.DataAddress + (ulong)native.Data.Length, NativeLinker.Page);
            var segments = new List<ElfSegment>();
            void Load(uint flags, ulong start, ulong file, ulong fileSize, ulong memorySize)
            {
                if (memorySize > 0)
                    segments.Add(new ElfSegment { Type = Elf.PT_LOAD, Flags = flags, Offset = file, Address = start, PhysicalAddress = start, FileSize = fileSize, MemorySize = memorySize, Alignment = NativeLinker.Page });
            }
            Load(Elf.PF_R, 0, 0, (ulong)native.Head.Length, (ulong)native.Head.Length);
            Load(Elf.PF_R | Elf.PF_X, native.TextAddress, native.TextAddress, (ulong)native.Text.Length, (ulong)native.Text.Length);
            Load(Elf.PF_R | Elf.PF_W, native.DataAddress, native.DataAddress, (ulong)native.Data.Length, native.End - native.DataAddress);
            int index = native.Sections.Length + 1;
            var placed = new List<ProgramSection>();
            foreach ((List<ProgramSection> group, uint flags) in new[] { (code, Elf.PF_R | Elf.PF_X), (constants, Elf.PF_R), (data, Elf.PF_R | Elf.PF_W) })
            {
                if (group.Count == 0)
                    continue;
                address = Elf.Align(address, NativeLinker.Page);
                offset = Elf.Align(offset, NativeLinker.Page);
                ulong start = address, file = offset, fileEnd = address;
                foreach (ProgramSection section in group)
                {
                    if (section.Alignment > NativeLinker.Page)
                        throw new LinkRefusal($"секция {section.Name} требует выравнивания {section.Alignment}");
                    address = Elf.Align(address, section.Alignment);
                    section.Address = address;
                    section.FileOffset = file + (address - start);
                    section.Index = index++;
                    address += section.Size;
                    if (section.Type != Elf.SHT_NOBITS)
                        fileEnd = address;
                    else
                        section.FileOffset = file + (fileEnd - start);
                    placed.Add(section);
                }
                Load(flags, start, file, fileEnd - start, address - start);
                offset = file + (fileEnd - start);
            }
            if (address > int.MaxValue)
                throw new LinkRefusal("программа больше двух гигабайт");
            managed?.Placed();
            timer.Mark("адреса");

            byte[] nativeData = (byte[])native.Data.Clone(), nativeText = native.Text, head = (byte[])native.Head.Clone();
            bool textChanged = false;
            Span<byte> At(ulong place)
            {
                if (place >= native.DataAddress)
                    return nativeData.AsSpan((int)(place - native.DataAddress));
                if (place < native.TextAddress)
                    return head.AsSpan((int)place);
                if (!textChanged)
                {
                    textChanged = true;
                    nativeText = (byte[])native.Text.Clone();
                }
                return nativeText.AsSpan((int)(place - native.TextAddress));
            }

            var table = new ElfRela[relocationCount];
            native.Relative.CopyTo(table, 0);
            int position = native.Relative.Length;
            foreach (ManagedPatch patch in native.Patches)
            {
                if (managed == null || !managed.TryResolve(native.Names[patch.Name], out ulong target, out ulong size, out ProgramSection section))
                    throw new LinkRefusal($"не определён символ {native.Names[patch.Name]}, нужный файлу {native.NameUsers[patch.Name]}");
                Span<byte> place = At(patch.Place);
                long value = (long)target + patch.Addend;
                switch (patch.Kind)
                {
                    case PatchKind.Absolute64:
                        BinaryPrimitives.WriteInt64LittleEndian(place, value);
                        table[position++] = new ElfRela { Offset = patch.Place, Info = Elf.R_RELATIVE, Addend = value };
                        break;
                    case PatchKind.Relative32:
                        BinaryPrimitives.WriteInt32LittleEndian(place, checked((int)(value - (long)patch.Place)));
                        break;
                    case PatchKind.Relative64:
                        BinaryPrimitives.WriteInt64LittleEndian(place, value - (long)patch.Place);
                        break;
                    case PatchKind.Tls32:
                        throw new LinkRefusal($"собственный код обращается к поточной переменной {native.Names[patch.Name]} управляемого кода");
                    case PatchKind.SymbolValue:
                        MemoryMarshal.Write(place, new ElfSymbol
                        {
                            Name = MemoryMarshal.Read<uint>(place), Info = (byte)(Elf.STB_GLOBAL << 4 | ((section.Flags & Elf.SHF_EXECINSTR) != 0 ? Elf.STT_FUNC : Elf.STT_OBJECT)),
                            Section = (ushort)section.Index, Value = target, Size = size,
                        });
                        break;
                }
            }
            managed?.RenderThreadData(At(native.ManagedTlsAddress));
            BinaryPrimitives.WriteUInt64LittleEndian(At(native.DynamicRela), relocations.Address);
            BinaryPrimitives.WriteUInt64LittleEndian(At(native.DynamicRelaSize), relocations.Size);
            BinaryPrimitives.WriteUInt64LittleEndian(At(native.DynamicRelaCount), (ulong)relativeCount);

            // Таблицы размотки: общий индекс по адресам, собственные функции раньше управляемых.
            var unwindBytes = new byte[unwind.Size];
            var unwindTable = new (ulong Start, ulong Record)[unwindCount];
            var unwindIndexBytes = new byte[unwindIndex.Size];
            native.EhFrame.CopyTo(unwindBytes, 0);
            foreach ((int place, ulong target) in native.EhPointers)
                BinaryPrimitives.WriteInt32LittleEndian(unwindBytes.AsSpan(place), checked((int)((long)target - (long)(unwind.Address + (ulong)place))));
            for (int i = 0; i < native.EhTable.Length; i++)
                unwindTable[i] = (native.EhTable[i].Start, unwind.Address + (ulong)native.EhTable[i].Offset);
            if (nativeUnwind != native.EhFrame.Length)
                throw new LinkRefusal("собственная таблица размотки не выровнена");

            var chunks = new List<(ProgramSection Section, SectionChunk Chunk)>();
            foreach (ProgramSection section in placed)
                foreach (SectionChunk chunk in section.Chunks)
                    chunks.Add((section, chunk));
            chunks.Sort((x, y) => y.Chunk.Length.CompareTo(x.Chunk.Length));

            string directory = Path.GetDirectoryName(Path.GetFullPath(path));
            Directory.CreateDirectory(directory);
            File.Delete(path);
            const UnixFileMode Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            using var stream = new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, BufferSize = 0, UnixCreateMode = Mode });
            SafeFileHandle output = stream.SafeFileHandle;
            var hashes = new FastHash[chunks.Count + 1];
            int next = -2;
            timer.Mark("подготовка записи");

            void Worker()
            {
                byte[] buffer = null;
                while (true)
                {
                    int current = Interlocked.Increment(ref next);
                    if (current >= chunks.Count)
                        break;
                    if (current == -1)
                    {
                        managed?.RenderUnwind(unwindBytes.AsSpan(nativeUnwind), unwind.Address + (ulong)nativeUnwind, unwindTable.AsSpan(native.EhTable.Length));
                        WriteIndex(unwindIndexBytes, unwindIndex.Address, unwind.Address, unwindTable);
                        RandomAccess.Write(output, unwindBytes, (long)unwind.FileOffset);
                        RandomAccess.Write(output, unwindIndexBytes, (long)unwindIndex.FileOffset);
                        continue;
                    }
                    (ProgramSection section, SectionChunk chunk) = chunks[current];
                    if (buffer == null || buffer.Length < chunk.Length)
                        buffer = GC.AllocateUninitializedArray<byte>(Math.Max(chunk.Length, 1 << 20));
                    Span<byte> bytes = buffer.AsSpan(0, chunk.Length);
                    bytes.Fill((section.Flags & Elf.SHF_EXECINSTR) != 0 ? (byte)0x90 : (byte)0);
                    chunk.Render(bytes, section.Address + chunk.Offset);
                    hashes[current] = FastHash.Create();
                    hashes[current].Add(section.Address + chunk.Offset);
                    hashes[current].Add(bytes);
                    RandomAccess.Write(output, bytes, (long)(section.FileOffset + chunk.Offset));
                }
            }
            RunWorkers(parallelism, Worker);
            timer.Mark("запись секций");

            managed?.CopyRelocations(table.AsSpan(position, managed.RelativeCount));
            native.Dynamic.CopyTo(table, relativeCount);
            RandomAccess.Write(output, MemoryMarshal.AsBytes(table.AsSpan()), (long)relocations.FileOffset);
            RandomAccess.Write(output, nativeText, (long)native.TextAddress);
            RandomAccess.Write(output, nativeData, (long)native.DataAddress);

            // Секции без адреса: имена для perf и gdb по желанию.
            var headers = new List<ElfSection> { default };
            var names = new List<byte> { 0 };
            uint Name(string name)
            {
                uint at = (uint)names.Count;
                names.AddRange(Encoding.ASCII.GetBytes(name));
                names.Add(0);
                return at;
            }
            foreach (SectionInfo section in native.Sections)
                headers.Add(new ElfSection { Name = Name(section.Name), Type = section.Type, Flags = section.Flags, Address = section.Address, Offset = section.Offset, Size = section.Size, Link = section.Link,
                    Info = section.Info, Alignment = section.Alignment, EntrySize = section.EntrySize });
            uint dynsym = (uint)Array.FindIndex(native.Sections, section => section.Name == ".dynsym") + 1;
            foreach (ProgramSection section in placed)
                headers.Add(new ElfSection { Name = Name(section.Name), Type = section.Type, Flags = section.Flags, Address = section.Address, Offset = section.FileOffset, Size = section.Size, Alignment = section.Alignment,
                    EntrySize = section.EntrySize, Link = section.Type == Elf.SHT_RELA ? dynsym : 0 });
            offset = Elf.Align(offset, 8);
            if (symbols)
                offset = WriteSymbols(output, offset, native, managed, headers, Name);
            uint nameOffset = Name(".shstrtab");
            headers.Add(new ElfSection { Name = nameOffset, Type = Elf.SHT_STRTAB, Offset = offset, Size = (ulong)names.Count, Alignment = 1 });
            RandomAccess.Write(output, CollectionsMarshal.AsSpan(names), (long)offset);
            offset = Elf.Align(offset + (ulong)names.Count, 8);
            RandomAccess.Write(output, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(headers)), (long)offset);

            Segments(native, segments, unwindIndex);
            MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(segments)).CopyTo(head.AsSpan(64));
            MemoryMarshal.Write(head, new ElfHeader
            {
                Ident0 = 0x00010102464c457f, Type = Elf.ET_DYN, Machine = Elf.EM_X86_64, Version = 1, Entry = native.Entry, ProgramHeaders = 64, SectionHeaders = offset, HeaderSize = 64,
                ProgramHeaderSize = 56, ProgramHeaderCount = (ushort)segments.Count, SectionHeaderSize = 64, SectionHeaderCount = (ushort)headers.Count, NamesIndex = (ushort)(headers.Count - 1),
            });
            var hash = FastHash.Create();
            foreach (FastHash part in hashes)
                hash.Add(part);
            hash.Add(head);
            hash.Add(nativeText);
            hash.Add(nativeData);
            hash.Add(unwindBytes);
            Span<byte> id = head.AsSpan((int)native.BuildId, 20);
            hash.Write(id);
            hash.Add(1);
            Span<byte> more = stackalloc byte[16];
            hash.Write(more);
            more.Slice(0, 4).CopyTo(id.Slice(16));
            RandomAccess.Write(output, head, 0);
            timer.Mark("заголовки");
        }

        internal static void RunWorkers(int parallelism, Action worker)
        {
            if (parallelism <= 1)
            {
                worker();
                return;
            }
            var workers = new Task[parallelism - 1];
            for (int i = 0; i < workers.Length; i++)
                workers[i] = Task.Run(worker);
            Exception failure = null;
            try
            {
                worker();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            try
            {
                Task.WaitAll(workers);
            }
            catch (AggregateException exception)
            {
                failure ??= exception.InnerExceptions[0];
            }
            if (failure != null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }

        private static void WriteIndex(Span<byte> bytes, ulong address, ulong unwind, (ulong Start, ulong Record)[] table)
        {
            bytes[0] = 1;
            bytes[1] = 0x1b; // pcrel sdata4
            bytes[2] = 0x03; // udata4
            bytes[3] = 0x3b; // datarel sdata4
            BinaryPrimitives.WriteInt32LittleEndian(bytes.Slice(4), (int)((long)unwind - (long)(address + 4)));
            BinaryPrimitives.WriteInt32LittleEndian(bytes.Slice(8), table.Length);
            for (int i = 1; i < table.Length; i++)
            {
                if (table[i].Start < table[i - 1].Start)
                {
                    Array.Sort(table, (x, y) => x.Start.CompareTo(y.Start));
                    break;
                }
            }
            Span<int> entries = MemoryMarshal.Cast<byte, int>(bytes.Slice(12));
            for (int i = 0; i < table.Length; i++)
            {
                entries[i * 2] = (int)((long)table[i].Start - (long)address);
                entries[i * 2 + 1] = (int)((long)table[i].Record - (long)address);
            }
        }

        private static void Segments(NativeImage native, List<ElfSegment> segments, ProgramSection unwindIndex)
        {
            static ElfSegment Segment(uint type, uint flags, ulong address, ulong offset, ulong fileSize, ulong memorySize, ulong alignment) =>
                new() { Type = type, Flags = flags, Address = address, PhysicalAddress = address, Offset = offset, FileSize = fileSize, MemorySize = memorySize, Alignment = alignment };

            // PT_PHDR и PT_INTERP обязаны идти раньше PT_LOAD.
            int extra = 7 + (native.TlsMemorySize > 0 ? 1 : 0);
            ulong size = (ulong)(segments.Count + extra) * 56;
            if (segments.Count + extra > NativeImage.ProgramHeaders)
                throw new LinkRefusal("не хватило места для заголовков сегментов");
            segments.Insert(0, Segment(Elf.PT_PHDR, Elf.PF_R, 64, 64, size, size, 8));
            segments.Insert(1, Segment(Elf.PT_INTERP, Elf.PF_R, native.InterpAddress, native.InterpAddress, native.InterpSize, native.InterpSize, 1));
            segments.Add(Segment(Elf.PT_DYNAMIC, Elf.PF_R | Elf.PF_W, native.DynamicAddress, native.DynamicAddress, native.DynamicSize, native.DynamicSize, 8));
            segments.Add(Segment(Elf.PT_NOTE, Elf.PF_R, native.NoteAddress, native.NoteAddress, native.NoteSize, native.NoteSize, 4));
            if (native.TlsMemorySize > 0)
                segments.Add(Segment(Elf.PT_TLS, Elf.PF_R, native.TlsAddress, native.TlsAddress, native.TlsFileSize, native.TlsMemorySize, native.TlsAlignment));
            segments.Add(Segment(Elf.PT_GNU_EH_FRAME, Elf.PF_R, unwindIndex.Address, unwindIndex.FileOffset, unwindIndex.Size, unwindIndex.Size, 4));
            segments.Add(Segment(Elf.PT_GNU_STACK, Elf.PF_R | Elf.PF_W, 0, 0, 0, native.StackSize, 16));
            segments.Add(Segment(Elf.PT_GNU_RELRO, Elf.PF_R, native.DataAddress, native.DataAddress, Math.Min(native.RelroEnd - native.DataAddress, (ulong)native.Data.Length), native.RelroEnd - native.DataAddress, 1));
        }

        private static ulong WriteSymbols(SafeFileHandle output, ulong offset, NativeImage native, IManagedPart managed, List<ElfSection> headers, Func<string, uint> name)
        {
            var table = new List<ElfSymbol> { default };
            var strings = new MemoryStream();
            strings.WriteByte(0);
            foreach (SymbolInfo symbol in native.Symbols.Concat(managed?.Symbols() ?? []))
            {
                table.Add(new ElfSymbol { Name = (uint)strings.Length, Info = symbol.Type, Section = (ushort)symbol.Section, Value = symbol.Address, Size = symbol.Size });
                strings.Write(Encoding.UTF8.GetBytes(symbol.Name));
                strings.WriteByte(0);
            }
            ulong size = (ulong)table.Count * 24;
            headers.Add(new ElfSection { Name = name(".symtab"), Type = Elf.SHT_SYMTAB, Offset = offset, Size = size, Link = (uint)headers.Count + 1, Info = (uint)table.Count, Alignment = 8, EntrySize = 24 }); // все имена локальные
            headers.Add(new ElfSection { Name = name(".strtab"), Type = Elf.SHT_STRTAB, Offset = offset + size, Size = (ulong)strings.Length, Alignment = 1 });
            RandomAccess.Write(output, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(table)), (long)offset);
            RandomAccess.Write(output, strings.GetBuffer().AsSpan(0, (int)strings.Length), (long)(offset + size));
            return Elf.Align(offset + size + (ulong)strings.Length, 8);
        }
    }

    /// <summary>Время этапов: печатается при SFAH_DIRECT_TIMES.</summary>
    internal sealed class LinkTimer
    {
        private readonly System.Diagnostics.Stopwatch _watch = System.Diagnostics.Stopwatch.StartNew();
        private readonly List<(string Name, double Milliseconds)> _marks = new();
        private double _last;

        public void Mark(string name)
        {
            double now = _watch.Elapsed.TotalMilliseconds;
            _marks.Add((name, now - _last));
            _last = now;
        }

        public double Total => _watch.Elapsed.TotalMilliseconds;

        public override string ToString() => string.Join(", ", _marks.Select(mark => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{mark.Name} {mark.Milliseconds:0.0}")))
            + string.Create(System.Globalization.CultureInfo.InvariantCulture, $", всего {_watch.Elapsed.TotalMilliseconds:0.0} мс");
    }
}
