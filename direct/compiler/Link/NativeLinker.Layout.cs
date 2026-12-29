using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace ILCompiler.DirectLink
{
    internal sealed partial class NativeLinker
    {
        private sealed class DynamicName
        {
            public string Name;
            public Symbol Symbol;
            public SharedSymbol Shared;
            public SharedLibrary Library;
            public bool Defined;
            public uint Hash;
            public int NameOffset;
        }

        private readonly List<SectionInfo> _sections = new();
        private readonly Dictionary<string, uint> _sectionIndex = new(StringComparer.Ordinal);

        private uint Section(string name, uint type, ulong flags, ulong address, ulong size, ulong alignment, ulong entry = 0, uint link = 0, uint info = 0)
        {
            uint index = (uint)_sections.Count + 1;
            _sections.Add(new SectionInfo(name, type, flags, address, address, size, link, info, Math.Max(1, alignment), entry));
            _sectionIndex.TryAdd(name, index);
            return index;
        }

        private static uint GnuHash(string name)
        {
            uint hash = 5381;
            foreach (char c in name)
                hash = hash * 33 + (byte)c;
            return hash;
        }

        private NativeImage Layout()
        {
            // Копии данных из библиотек: все имена одного адреса в библиотеке должны указывать на одну копию.
            var names = new List<DynamicName>();
            var defined = new HashSet<string>(StringComparer.Ordinal);
            var copyRelocations = new List<(DynamicName Name, InSection Place)>();
            foreach (Symbol symbol in _copies)
            {
                if (symbol.Section != null)
                    continue;
                ulong alignment = Math.Clamp(symbol.Shared.Value & (~symbol.Shared.Value + 1), 1, Math.Max(16, symbol.Shared.SectionAlignment));
                InSection place = Reserve(symbol.Size, alignment);
                Place(place);
                DynamicName first = null;
                foreach (SharedSymbol alias in symbol.Library.Symbols.Values.Where(other => other.Value == symbol.Shared.Value && other.Section == symbol.Shared.Section && !IsFunction(other.Type)))
                {
                    Symbol entry = Lookup(alias.Name);
                    if (entry.State is not (SymbolState.Shared or SymbolState.Undefined))
                        continue;
                    if (entry.State == SymbolState.Undefined)
                        Import(entry, symbol.Library, alias);
                    entry.Section = place;
                    entry.Value = 0;
                    var name = new DynamicName { Name = alias.Name, Symbol = entry, Shared = alias, Library = symbol.Library, Defined = true };
                    names.Add(name);
                    defined.Add(alias.Name);
                    if (alias == symbol.Shared)
                        first = name;
                }
                copyRelocations.Add((first, place));
            }

            foreach (string export in _exports.Concat(_arguments.Exported).Distinct())
            {
                if (_symbols.TryGetValue(export, out Symbol symbol) && symbol.State is SymbolState.Defined or SymbolState.Managed or SymbolState.Absolute && defined.Add(export))
                {
                    if (symbol.State == SymbolState.Managed || symbol.State == SymbolState.Absolute || symbol.Section.Live)
                        names.Add(new DynamicName { Name = export, Symbol = symbol, Defined = true });
                }
            }

            // Импорт: всё, на что есть ячейка GOT, переходник или прямая динамическая релокация.
            var imported = new List<DynamicName>();
            void AddImport(Symbol symbol)
            {
                if (symbol.State != SymbolState.Shared || symbol.Section != null || symbol.Dynamic >= 0)
                    return;
                symbol.Dynamic = 0;
                imported.Add(new DynamicName { Name = symbol.Name, Symbol = symbol, Shared = symbol.Shared, Library = symbol.Library });
            }
            foreach (GotKey key in _got)
                if (key.Symbol != null)
                    AddImport(key.Symbol);
            foreach (string name in _wanted)
                AddImport(Lookup(name));
            foreach (OutSection output in _out)
            {
                foreach (InSection section in output.Inputs)
                {
                    foreach (ref readonly ElfRela relocation in section.Relocations)
                        if (relocation.Type == Elf.R_64 && Resolve(section.File, relocation.Symbol).Symbol is { State: SymbolState.Shared } symbol)
                            AddImport(symbol);
                }
            }

            uint buckets = (uint)Math.Max(1, names.Count / 2);
            foreach (DynamicName name in names)
                name.Hash = GnuHash(name.Name);
            names.Sort((x, y) => (x.Hash % buckets, x.Name.Length, x.Name).CompareTo((y.Hash % buckets, y.Name.Length, y.Name)));
            imported.AddRange(names);
            int firstDefined = imported.Count - names.Count + 1;
            var strings = new StringTable();
            for (int i = 0; i < imported.Count; i++)
            {
                imported[i].NameOffset = strings.Add(imported[i].Name);
                imported[i].Symbol.Dynamic = i + 1;
                if (imported[i].Library != null)
                    imported[i].Library.Used = true;
            }

            List<SharedLibrary> needed = _libraries.Where(library => library.Used || !library.AsNeeded).DistinctBy(library => library.Name).ToList();
            var versionIndex = new Dictionary<(string, string), int>();
            var versionBytes = new List<byte>();
            int versionLibraries = 0;
            void Bytes(params ReadOnlySpan<uint> values)
            {
                foreach (uint value in values)
                    versionBytes.AddRange(BitConverter.GetBytes(value));
            }
            foreach (SharedLibrary library in needed)
                strings.Add(library.Name);
            List<IGrouping<string, string>> versions = imported.Where(name => name.Library != null && name.Shared.Version != null)
                .Select(name => (name.Library.Name, name.Shared.Version)).Distinct().OrderBy(pair => needed.FindIndex(library => library.Name == pair.Name)).GroupBy(pair => pair.Name, pair => pair.Version).ToList();
            foreach (IGrouping<string, string> group in versions)
            {
                versionLibraries++;
                Bytes(1u | (uint)group.Count() << 16, (uint)strings.Add(group.Key), 16, versionLibraries == versions.Count ? 0 : 16 + 16 * (uint)group.Count());
                int left = group.Count();
                foreach (string version in group)
                {
                    int index = versionIndex.Count + 2;
                    versionIndex.Add((group.Key, version), index);
                    uint hash = 0;
                    foreach (char c in version)
                    {
                        hash = (hash << 4) + c;
                        uint high = hash & 0xf0000000;
                        hash = (hash ^ high >> 24) & ~high;
                    }
                    Bytes(hash, (uint)index << 16, (uint)strings.Add(version), --left == 0 ? 0 : 16u);
                }
            }
            string runPath = _arguments.RunPath.Count == 0 ? null : string.Join(':', _arguments.RunPath);
            if (runPath != null)
                strings.Add(runPath);

            // Сегмент только для чтения начинается с заголовков.
            var image = new NativeImage { StackSize = _arguments.StackSize };
            ulong position = 64 + NativeImage.ProgramHeaders * 56;
            ulong Take(ulong size, ulong alignment)
            {
                ulong address = Elf.Align(position, alignment);
                position = address + size;
                return address;
            }

            image.InterpSize = (ulong)Interpreter.Length + 1;
            image.InterpAddress = Take(image.InterpSize, 1);
            Section(".interp", Elf.SHT_PROGBITS, Elf.SHF_ALLOC, image.InterpAddress, image.InterpSize, 1);
            image.NoteSize = 36;
            image.NoteAddress = Take(image.NoteSize, 4);
            image.BuildId = image.NoteAddress + 16;
            Section(".note.gnu.build-id", Elf.SHT_NOTE, Elf.SHF_ALLOC, image.NoteAddress, image.NoteSize, 4);
            uint dynsym = (uint)_sections.Count + 2;
            ulong hashSize = 16 + 8 + buckets * 4 + (ulong)names.Count * 4;
            ulong hashAddress = Take(hashSize, 8);
            Section(".gnu.hash", Elf.SHT_GNU_HASH, Elf.SHF_ALLOC, hashAddress, hashSize, 8, link: dynsym);
            ulong symbolsSize = (ulong)(imported.Count + 1) * 24;
            ulong symbolsAddress = Take(symbolsSize, 8);
            Section(".dynsym", Elf.SHT_DYNSYM, Elf.SHF_ALLOC, symbolsAddress, symbolsSize, 8, 24, dynsym + 1, 1);
            ulong stringsAddress = Take((ulong)strings.Length, 1);
            Section(".dynstr", Elf.SHT_STRTAB, Elf.SHF_ALLOC, stringsAddress, (ulong)strings.Length, 1);
            ulong versymSize = (ulong)(imported.Count + 1) * 2;
            ulong versymAddress = Take(versymSize, 2);
            Section(".gnu.version", Elf.SHT_GNU_VERSYM, Elf.SHF_ALLOC, versymAddress, versymSize, 2, 2, dynsym);
            ulong verneedAddress = Take((ulong)versionBytes.Count, 8);
            if (versionLibraries > 0)
                Section(".gnu.version_r", Elf.SHT_GNU_VERNEED, Elf.SHF_ALLOC, verneedAddress, (ulong)versionBytes.Count, 8, 0, dynsym + 1, (uint)versionLibraries);

            void Put(OutSection output, ulong before = 0)
            {
                output.Address = Take(0, Math.Max(output.Alignment, 1));
                position += before;
                foreach (InSection input in output.Inputs)
                    input.Address = Take(input.Size, input.Alignment);
                output.Size = position - output.Address;
                output.Index = (int)Section(output.Name, output.Type, output.Flags, output.Address, output.Size, output.Alignment, output.Type is Elf.SHT_INIT_ARRAY or Elf.SHT_FINI_ARRAY ? 8u : 0);
            }

            bool Is(OutSection output, ulong flags) => output.Flags == (Elf.SHF_ALLOC | flags);
            OutSection Named(string name) => _outByName.GetValueOrDefault(name);
            void PutNamed(string name)
            {
                if (Named(name) is { } output)
                    Put(output);
            }

            PutNamed(".rodata");
            PutNamed(".gcc_except_table");
            foreach (OutSection output in _out.Where(output => Is(output, 0) && Elf.IsCName(output.Name)))
                Put(output);
            ulong headEnd = position;

            position = image.TextAddress = Elf.Align(position, Page);
            _pltAddress = Take((ulong)_plt.Count * 8, 16);
            Section(".plt", Elf.SHT_PROGBITS, Elf.SHF_ALLOC | Elf.SHF_EXECINSTR, _pltAddress, (ulong)_plt.Count * 8, 16, 8);
            PutNamed(".text");
            foreach (OutSection output in _out.Where(output => Is(output, Elf.SHF_EXECINSTR) && Elf.IsCName(output.Name)))
                Put(output);
            ulong textEnd = position;

            position = image.DataAddress = Elf.Align(position, Page);
            // Поточные данные: сначала управляемые, их размер известен заранее.
            OutSection tdata = Named(".tdata"), tbss = Named(".tbss");
            if (_managedTlsSize > 0 && tdata == null)
                tdata = Output(".tdata", Elf.SHT_PROGBITS, Elf.SHF_ALLOC | Elf.SHF_WRITE | Elf.SHF_TLS);
            ulong tlsAlignment = Math.Max((ulong)_managedTlsAlignment, Math.Max(tdata?.Alignment ?? 1, tbss?.Alignment ?? 1));
            if (tdata != null)
                tdata.Alignment = tlsAlignment;
            _tlsAddress = image.ManagedTlsAddress = Take(0, tlsAlignment);
            if (tdata != null)
                Put(tdata, (ulong)_managedTlsSize);
            ulong tdataEnd = position;
            if (tbss != null)
                Put(tbss);
            ulong tlsEnd = position;
            position = tdataEnd;
            _tlsSpan = Elf.Align(tlsEnd - _tlsAddress, tlsAlignment);
            if (tlsEnd > _tlsAddress)
                (image.TlsAddress, image.TlsFileSize, image.TlsMemorySize, image.TlsAlignment) = (_tlsAddress, tdataEnd - _tlsAddress, tlsEnd - _tlsAddress, tlsAlignment);

            PutNamed(".preinit_array");
            PutNamed(".init_array");
            PutNamed(".fini_array");
            PutNamed(".data.rel.ro");

            var dynamic = new List<(long Tag, ulong Value)>();
            foreach (SharedLibrary library in needed)
                dynamic.Add((Elf.DT_NEEDED, (ulong)strings.Add(library.Name)));
            if (runPath != null)
                dynamic.Add((Elf.DT_RUNPATH, (ulong)strings.Add(runPath)));
            void Array(string name, long address, long size)
            {
                if (Named(name) is { Size: > 0 } output)
                {
                    dynamic.Add((address, output.Address));
                    dynamic.Add((size, output.Size));
                }
            }
            Array(".preinit_array", Elf.DT_PREINIT_ARRAY, Elf.DT_PREINIT_ARRAYSZ);
            Array(".init_array", Elf.DT_INIT_ARRAY, Elf.DT_INIT_ARRAYSZ);
            Array(".fini_array", Elf.DT_FINI_ARRAY, Elf.DT_FINI_ARRAYSZ);
            dynamic.Add((Elf.DT_GNU_HASH, hashAddress));
            dynamic.Add((Elf.DT_STRTAB, stringsAddress));
            dynamic.Add((Elf.DT_SYMTAB, symbolsAddress));
            dynamic.Add((Elf.DT_STRSZ, (ulong)strings.Length));
            dynamic.Add((Elf.DT_SYMENT, 24));
            dynamic.Add((Elf.DT_DEBUG, 0));
            int late = dynamic.Count;
            dynamic.Add((Elf.DT_RELA, 0));
            dynamic.Add((Elf.DT_RELASZ, 0));
            dynamic.Add((Elf.DT_RELACOUNT, 0));
            dynamic.Add((Elf.DT_RELAENT, 24));
            dynamic.Add((Elf.DT_FLAGS, Elf.DF_BIND_NOW));
            dynamic.Add((Elf.DT_FLAGS_1, Elf.DF_1_NOW | Elf.DF_1_PIE));
            if (versionLibraries > 0)
            {
                dynamic.Add((Elf.DT_VERNEED, verneedAddress));
                dynamic.Add((Elf.DT_VERNEEDNUM, (ulong)versionLibraries));
            }
            dynamic.Add((Elf.DT_VERSYM, versymAddress));
            dynamic.Add((Elf.DT_NULL, 0));
            image.DynamicSize = (ulong)dynamic.Count * 16;
            image.DynamicAddress = _dynamicAddress = Take(image.DynamicSize, 8);
            Section(".dynamic", Elf.SHT_DYNAMIC, Elf.SHF_ALLOC | Elf.SHF_WRITE, image.DynamicAddress, image.DynamicSize, 8, 16, dynsym + 1);
            image.DynamicRela = image.DynamicAddress + (ulong)late * 16 + 8;
            image.DynamicRelaSize = image.DynamicRela + 16;
            image.DynamicRelaCount = image.DynamicRela + 32;
            _gotAddress = Take((ulong)_got.Count * 8, 8);
            Section(".got", Elf.SHT_PROGBITS, Elf.SHF_ALLOC | Elf.SHF_WRITE, _gotAddress, (ulong)_got.Count * 8, 8, 8);
            position = image.RelroEnd = Elf.Align(position, Page);

            PutNamed(".data");
            foreach (OutSection output in _out.Where(output => Is(output, Elf.SHF_WRITE) && Elf.IsCName(output.Name)))
                Put(output);
            ulong dataEnd = position;
            PutNamed(".bss");
            image.End = position;

            foreach (Symbol symbol in _symbols.Values)
                if (symbol.State == SymbolState.Shared && symbol.Section != null)
                    symbol.CopyAddress = symbol.Section.Address;

            image.Head = new byte[headEnd];
            image.Text = new byte[textEnd - image.TextAddress];
            image.Data = new byte[dataEnd - image.DataAddress];
            image.Text.AsSpan().Fill(0xcc);

            Span<byte> At(ulong address) => address >= image.DataAddress ? image.Data.AsSpan((int)(address - image.DataAddress))
                : address >= image.TextAddress ? image.Text.AsSpan((int)(address - image.TextAddress)) : image.Head.AsSpan((int)address);
            static void Write<T>(Span<byte> destination, T value) where T : unmanaged => MemoryMarshal.Write(destination, value);

            foreach (OutSection output in _out)
            {
                if (output.Type == Elf.SHT_NOBITS)
                    continue;
                foreach (InSection input in output.Inputs)
                {
                    if (input.Uninitialized)
                        continue;
                    Span<byte> place = At(input.Address).Slice(0, (int)input.Size);
                    input.Bytes.CopyTo(place);
                    Relocate(input, place);
                }
            }

            Startup(image, At(_startup.Address));
            for (int i = 0; i < _got.Count; i++)
            {
                GotKey key = _got[i];
                ulong cell = GotCell(i);
                var target = new Target(key.Section, key.Value, key.Symbol, 0, 0);
                if (key.Kind == GotKind.Plt)
                    _dynamicRelocations.Add(new ElfRela { Offset = cell, Info = (ulong)key.Symbol.Dynamic << 32 | Elf.R_JUMP_SLOT });
                else if (key.Kind == GotKind.Address && key.Symbol is { State: SymbolState.Shared, CopyAddress: 0 })
                    _dynamicRelocations.Add(new ElfRela { Offset = cell, Info = (ulong)key.Symbol.Dynamic << 32 | Elf.R_GLOB_DAT });
                else if (key.Symbol?.State == SymbolState.Managed)
                    _patches.Add(new ManagedPatch(cell, PatchName(key.Symbol.Name), PatchKind.Absolute64, 0));
                else if (key.Symbol is { State: SymbolState.Undefined } && !IsKnown(key.Symbol))
                    continue;
                else if (TryAddress(target, 0, out ulong address))
                {
                    if (key.Kind == GotKind.ThreadOffset)
                        Write(At(cell), ThreadOffset(address));
                    else if (key.Symbol is { State: SymbolState.Absolute })
                        Write(At(cell), address);
                    else
                        _relative.Add(new ElfRela { Offset = cell, Info = Elf.R_RELATIVE, Addend = (long)address });
                }
            }
            for (int i = 0; i < _plt.Count; i++)
            {
                ulong stub = PltStub(_plt[i]);
                Span<byte> code = At(stub);
                code[0] = 0xff; // jmp [rip + ячейка]
                code[1] = 0x25;
                Write(code.Slice(2), (int)(GotCell(Got(new Target(null, 0, _plt[i], 0, 0), GotKind.Plt)) - (stub + 6)));
                code[6] = 0x66;
                code[7] = 0x90;
            }
            foreach ((DynamicName name, InSection place) in copyRelocations)
                _dynamicRelocations.Add(new ElfRela { Offset = place.Address, Info = (ulong)name.Symbol.Dynamic << 32 | Elf.R_COPY });

            // Таблицы для ld.so.
            Encoding.ASCII.GetBytes(Interpreter, At(image.InterpAddress));
            Write(At(image.NoteAddress), 4);
            Write(At(image.NoteAddress + 4), 20);
            Write(At(image.NoteAddress + 8), 3);
            "GNU\0"u8.CopyTo(At(image.NoteAddress + 12));
            strings.CopyTo(At(stringsAddress));
            CollectionsMarshal.AsSpan(versionBytes).CopyTo(At(verneedAddress));
            for (int i = 0; i < imported.Count; i++)
            {
                DynamicName name = imported[i];
                ulong entry = symbolsAddress + (ulong)(i + 1) * 24;
                var symbol = new ElfSymbol { Name = (uint)name.NameOffset, Info = (byte)(Elf.STB_GLOBAL << 4 | name.Symbol.Type & 15) };
                if (!name.Defined)
                {
                    symbol.Info = (byte)(Elf.STB_GLOBAL << 4 | (name.Shared.Type == Elf.STT_GNU_IFUNC ? Elf.STT_FUNC : name.Shared.Type));
                    // Адрес функции, взятый прямо в коде, это адрес переходника: библиотеки должны видеть тот же.
                    symbol.Value = name.Symbol.Canonical ? PltStub(name.Symbol) : 0;
                }
                else if (name.Symbol.State == SymbolState.Managed)
                {
                    _patches.Add(new ManagedPatch(entry, PatchName(name.Name), PatchKind.SymbolValue, 0));
                }
                else
                {
                    symbol.Value = name.Symbol.State == SymbolState.Shared ? name.Symbol.CopyAddress : name.Symbol.State == SymbolState.Absolute ? name.Symbol.Value : name.Symbol.Section.Address + name.Symbol.Value;
                    symbol.Size = name.Shared?.Size ?? name.Symbol.Size;
                    symbol.Section = name.Symbol.State == SymbolState.Absolute ? Elf.SHN_ABS : (ushort)name.Symbol.Section.Out.Index;
                    symbol.Info = (byte)(Elf.STB_GLOBAL << 4 | (name.Shared?.Type ?? name.Symbol.Type));
                }
                Write(At(entry), symbol);
                Write(At(versymAddress + (ulong)(i + 1) * 2), (ushort)(name.Shared?.Version is { } version ? versionIndex[(name.Library.Name, version)] : 1));
            }
            WriteHash(At(hashAddress), names, buckets, firstDefined);
            for (int i = 0; i < dynamic.Count; i++)
            {
                Write(At(image.DynamicAddress + (ulong)i * 16), dynamic[i].Tag);
                Write(At(image.DynamicAddress + (ulong)i * 16 + 8), dynamic[i].Value);
            }

            BuildUnwind(image);
            image.Entry = _startup.Address;
            image.BssAlignment = Named(".bss")?.Alignment ?? 1;
            _relative.Sort((x, y) => x.Offset.CompareTo(y.Offset));
            image.Relative = _relative.ToArray();
            image.Dynamic = _dynamicRelocations.ToArray();
            image.Patches = _patches.ToArray();
            image.Names = _patchNames.ToArray();
            image.NameUsers = _patchUsers.ToArray();
            image.Sections = _sections.ToArray();
            image.Needed = needed.Select(library => library.Name).ToArray();
            image.Wanted = _wanted.Concat(["_start"]).Distinct().ToDictionary(name => name, Describe, StringComparer.Ordinal);
            image.Symbols = CollectSymbols();
            return image;
        }

        private static void WriteHash(Span<byte> table, List<DynamicName> names, uint buckets, int firstDefined)
        {
            const int Shift = 6;
            Span<uint> words = MemoryMarshal.Cast<byte, uint>(table.Slice(0, 24 + (int)buckets * 4 + names.Count * 4));
            words[0] = buckets;
            words[1] = (uint)firstDefined;
            words[2] = 1;
            words[3] = Shift;
            ulong bloom = 0;
            for (int i = 0; i < names.Count; i++)
            {
                uint hash = names[i].Hash;
                bloom |= 1ul << (int)(hash % 64) | 1ul << (int)((hash >> Shift) % 64);
                uint bucket = hash % buckets;
                if (words[6 + (int)bucket] == 0)
                    words[6 + (int)bucket] = (uint)(firstDefined + i);
                bool last = i + 1 == names.Count || names[i + 1].Hash % buckets != bucket;
                words[6 + (int)buckets + i] = hash & ~1u | (last ? 1u : 0);
            }
            words[4] = (uint)bloom;
            words[5] = (uint)(bloom >> 32);
        }

        private void Startup(NativeImage image, Span<byte> code)
        {
            s_startup.CopyTo(code);
            var main = new Target(Lookup("main").State == SymbolState.Defined ? Lookup("main").Section : null, Lookup("main").Value, Lookup("main"), 0, 0);
            Relative(_startup, code.Slice(StartupMain), main, _startup.Address + StartupMain, -4);
            Relative(_startup, code.Slice(StartupLibc), new Target(null, 0, Lookup("__libc_start_main"), 0, 0), _startup.Address + StartupLibc, -4);
            if (_symbols.TryGetValue("atexit", out Symbol atExit) && atExit.Section == _startup)
            {
                s_atExit.CopyTo(code.Slice(AtExitOffset));
                Symbol handle = Lookup("__dso_handle");
                Relative(_startup, code.Slice(AtExitOffset + 3), new Target(handle.Section, handle.Value, handle, 0, 0), _startup.Address + AtExitOffset + 3, -4);
                Relative(_startup, code.Slice(AtExitOffset + 10), new Target(null, 0, Lookup("__cxa_atexit"), 0, 0), _startup.Address + AtExitOffset + 10, -4);
            }
        }

        private NativeSymbol Describe(string name)
        {
            Symbol symbol = Lookup(name);
            switch (symbol.State)
            {
                case SymbolState.Managed:
                    return new NativeSymbol(NativeSymbolKind.Managed, 0, 0);
                case SymbolState.Absolute:
                    return new NativeSymbol(NativeSymbolKind.Absolute, symbol.Value, 0);
                case SymbolState.Shared:
                    return symbol.CopyAddress != 0 ? new NativeSymbol(NativeSymbolKind.ImportedData, symbol.CopyAddress, 0) : new NativeSymbol(NativeSymbolKind.ImportedFunction, PltStub(symbol), symbol.Dynamic);
                case SymbolState.Defined:
                    if (symbol.Type == Elf.STT_GNU_IFUNC)
                        Error($"функция {name} с выбором при запуске (IFUNC) не поддержана");
                    return symbol.Type == Elf.STT_TLS ? new NativeSymbol(NativeSymbolKind.Tls, ThreadOffset(symbol.Section.Address + symbol.Value), 0)
                        : new NativeSymbol(NativeSymbolKind.Local, symbol.Section.Address + symbol.Value, 0);
                default:
                    if (Bound(name) != null && IsKnown(symbol) || IsSpecial(name))
                    {
                        TryAddress(new Target(null, 0, symbol, 0, 0), 0, out ulong address);
                        return new NativeSymbol(NativeSymbolKind.Local, address, 0);
                    }
                    return new NativeSymbol(NativeSymbolKind.Missing, 0, 0);
            }
        }

        /// <summary>Записи размотки только живых функций, одинаковые CIE слиты.</summary>
        private void BuildUnwind(NativeImage image)
        {
            var bytes = new List<byte>();
            var pointers = new List<(int, ulong)>();
            var table = new List<(ulong, int)>();
            var cies = new Dictionary<string, int>(StringComparer.Ordinal);

            int Append(EhRecord record)
            {
                int start = bytes.Count;
                bytes.AddRange(record.Section.Bytes.Slice(record.Offset, record.Size));
                while (bytes.Count % 4 != 0)
                    throw new LinkRefusal($"{record.Section}: запись размотки не выровнена");
                return start;
            }

            void Pointers(EhRecord record, int start, StringBuilder key)
            {
                foreach (ref readonly ElfRela relocation in record.Section.Relocations.Slice(record.FirstRelocation, record.RelocationCount))
                {
                    if (relocation.Type == Elf.R_NONE)
                        continue;
                    Target target = Resolve(record.Section.File, relocation.Symbol);
                    if (relocation.Type is not (Elf.R_PC32 or Elf.R_PLT32) || !TryAddress(target, 0, out ulong address))
                    {
                        Error($"{record.Section}: релокация {relocation.Type} в таблице размотки не поддержана");
                        continue;
                    }
                    int offset = (int)relocation.Offset - record.Offset;
                    address += (ulong)relocation.Addend;
                    if (key != null)
                        key.Append('|').Append(offset).Append(':').Append(address);
                    else
                        pointers.Add((start + offset, address));
                }
            }

            foreach (EhRecord record in _fdes)
            {
                if (!record.Function.Live)
                    continue;
                EhRecord cie = record.Cie;
                if (cie.PointerEncoding != 0x1b)
                {
                    Error($"{record.Section}: кодировка адресов {cie.PointerEncoding:x} в таблице размотки не поддержана; пересоберите с -fPIC");
                    return;
                }
                if (cie.OutOffset < 0)
                {
                    var key = new StringBuilder(Encoding.Latin1.GetString(cie.Section.Bytes.Slice(cie.Offset, cie.Size)));
                    Pointers(cie, 0, key);
                    string text = key.ToString();
                    if (!cies.TryGetValue(text, out cie.OutOffset))
                    {
                        cie.OutOffset = Append(cie);
                        cies.Add(text, cie.OutOffset);
                        Pointers(cie, cie.OutOffset, null);
                    }
                }
                int start = Append(record);
                BinaryPrimitives.WriteInt32LittleEndian(CollectionsMarshal.AsSpan(bytes).Slice(start + 4), start + 4 - cie.OutOffset);
                ulong function = record.Function.Address + record.FunctionOffset;
                pointers.Add((start + 8, function));
                table.Add((function, start));
                Pointers(record, start, null);
            }
            while (bytes.Count % 8 != 0)
            {
                // Хвост до выравнивания относится к последней записи.
                if (table.Count == 0)
                    break;
                int last = table[^1].Item2;
                bytes.AddRange(new byte[4]);
                BinaryPrimitives.WriteInt32LittleEndian(CollectionsMarshal.AsSpan(bytes).Slice(last), BinaryPrimitives.ReadInt32LittleEndian(CollectionsMarshal.AsSpan(bytes).Slice(last)) + 4);
            }
            table.Sort((x, y) => x.Item1.CompareTo(y.Item1));
            image.EhFrame = bytes.ToArray();
            image.EhPointers = pointers.ToArray();
            image.EhTable = table.ToArray();
        }

        private SymbolInfo[] CollectSymbols()
        {
            var symbols = new List<SymbolInfo>();
            void Add(string name, byte type, InSection section, ulong value, ulong size)
            {
                if (section is { Live: true, Out: not null } && type is Elf.STT_FUNC or Elf.STT_OBJECT or Elf.STT_NOTYPE or Elf.STT_TLS && name.Length > 0 && !name.StartsWith(".L", StringComparison.Ordinal))
                    symbols.Add(new SymbolInfo(name, type, type == Elf.STT_TLS ? section.Address + value - _tlsAddress : section.Address + value, size, section.Out.Index));
            }
            foreach (ObjectFile file in _files)
            {
                for (int i = 1; i < file.FirstGlobal; i++)
                {
                    ElfSymbol raw = file.RawSymbol(i);
                    if (raw.Section is not (Elf.SHN_UNDEF or Elf.SHN_ABS) && raw.Type is Elf.STT_FUNC or Elf.STT_OBJECT)
                        Add(file.SymbolName(raw), raw.Type, file.Sections[file.SectionIndex(i, raw)], raw.Value, raw.Size);
                }
            }
            foreach (Symbol symbol in _symbols.Values)
                if (symbol.State == SymbolState.Defined)
                    Add(symbol.Name, symbol.Type, symbol.Section, symbol.Value, symbol.Size);
            return symbols.ToArray();
        }

        /// <summary>Таблица строк без повторов.</summary>
        private sealed class StringTable
        {
            private readonly List<byte> _bytes = [0];
            private readonly Dictionary<string, int> _offsets = new(StringComparer.Ordinal) { [""] = 0 };

            public int Length => _bytes.Count;

            public int Add(string text)
            {
                if (_offsets.TryGetValue(text, out int offset))
                    return offset;
                offset = _bytes.Count;
                _offsets.Add(text, offset);
                _bytes.AddRange(Encoding.UTF8.GetBytes(text));
                _bytes.Add(0);
                return offset;
            }

            public void CopyTo(Span<byte> destination) => CollectionsMarshal.AsSpan(_bytes).CopyTo(destination);
        }
    }
}
