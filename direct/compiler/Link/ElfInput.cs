using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ILCompiler.DirectLink
{
    /// <summary>Секция входного объектного файла.</summary>
    internal sealed class InSection
    {
        public ObjectFile File;
        public string Name;
        public uint Type;
        public ulong Flags;
        public int Offset;
        public ulong Size;
        public ulong Alignment;
        public int RelaOffset, RelaCount;
        /// <summary>Достижима от корней: остальные в программу не попадают.</summary>
        public bool Live;
        /// <summary>Повтор группы COMDAT, которую дал другой файл.</summary>
        public bool Discarded;
        public OutSection Out;
        public ulong Address;

        public bool Allocated => (Flags & Elf.SHF_ALLOC) != 0;
        public bool Uninitialized => Type == Elf.SHT_NOBITS;
        public ReadOnlySpan<byte> Bytes => File.Data.Span.Slice(Offset, (int)Size);
        public ReadOnlySpan<ElfRela> Relocations => RelaCount == 0 ? default : MemoryMarshal.Cast<byte, ElfRela>(File.Data.Span.Slice(RelaOffset, RelaCount * 24));

        public override string ToString() => $"{File.Name}({Name})";
    }

    /// <summary>Глобальный символ компоновки: одно имя, одно определение.</summary>
    internal sealed class Symbol
    {
        public string Name;
        public SymbolState State;
        /// <summary>На неопределённый символ есть хотя бы одна обязательная ссылка.</summary>
        public bool Required;
        public bool Weak;
        public byte Type;
        public InSection Section;
        public ulong Value, Size;
        public SharedLibrary Library;
        public SharedSymbol Shared;
        public ObjectFile FirstReference;

        public int Got = -1, Plt = -1, Dynamic = -1;
        /// <summary>Место в .bss для COPY-релокации данных из библиотеки; 0, если её нет.</summary>
        public ulong CopyAddress;
        public bool NeedsCopy, Canonical;
    }

    internal enum SymbolState
    {
        Undefined,
        Defined,
        Absolute,
        Common,
        /// <summary>Даёт динамическая библиотека.</summary>
        Shared,
        /// <summary>Даёт управляемая часть: адрес станет известен в конце.</summary>
        Managed,
        Start,
        Stop,
    }

    /// <summary>Разобранный объектный файл, отдельный или из архива.</summary>
    internal sealed class ObjectFile
    {
        public string Name;
        public ReadOnlyMemory<byte> Data;
        public InSection[] Sections;
        public int FirstGlobal;
        public Symbol[] Globals;
        private int _symbolsOffset, _symbolCount, _stringsOffset, _stringsSize, _extendedOffset = -1;
        public readonly List<(string Signature, int[] Members)> Groups = new();

        public int SymbolCount => _symbolCount;

        public ElfSymbol RawSymbol(int index) => MemoryMarshal.Read<ElfSymbol>(Data.Span.Slice(_symbolsOffset + index * 24));

        public string SymbolName(in ElfSymbol symbol) => ReadString(Data.Span, _stringsOffset + (int)symbol.Name, _stringsOffset + _stringsSize);

        public int SectionIndex(int symbolIndex, in ElfSymbol symbol) =>
            symbol.Section == Elf.SHN_XINDEX && _extendedOffset >= 0 ? MemoryMarshal.Read<int>(Data.Span.Slice(_extendedOffset + symbolIndex * 4)) : symbol.Section;

        public static ObjectFile Parse(string name, ReadOnlyMemory<byte> memory)
        {
            ReadOnlySpan<byte> data = memory.Span;
            if (data.Length >= 4 && (MemoryMarshal.Read<uint>(data) is 0xdec04342 or 0x0b17c0de))
                throw new LinkRefusal($"{name}: это биткод LLVM (LTO), а не машинный код; соберите библиотеку без -flto");
            ElfHeader header = Elf.Read<ElfHeader>(data, 0);
            if ((uint)header.Ident0 != 0x464c457f)
                throw new LinkRefusal($"{name}: не объектный файл ELF");
            if ((byte)(header.Ident0 >> 32) != 2 || header.Machine != Elf.EM_X86_64)
                throw new LinkRefusal($"{name}: объектный файл не для x86-64");
            if (header.Type != Elf.ET_REL)
                throw new LinkRefusal($"{name}: ожидался перемещаемый объектный файл, тип {header.Type}");

            var file = new ObjectFile { Name = name, Data = memory };
            ElfSection first = Elf.Read<ElfSection>(data, (long)header.SectionHeaders);
            int count = header.SectionHeaderCount == 0 ? (int)first.Size : header.SectionHeaderCount;
            int namesIndex = header.NamesIndex == Elf.SHN_XINDEX ? (int)first.Link : header.NamesIndex;
            var headers = new ElfSection[count];
            for (int i = 0; i < count; i++)
                headers[i] = Elf.Read<ElfSection>(data, (long)header.SectionHeaders + i * 64L);
            ElfSection names = headers[namesIndex];

            file.Sections = new InSection[count];
            int symbolTable = -1;
            for (int i = 1; i < count; i++)
            {
                ref ElfSection section = ref headers[i];
                if (section.Type != Elf.SHT_NOBITS && section.Offset + section.Size > (ulong)data.Length)
                    throw new LinkRefusal($"{name}: повреждённая таблица секций");
                file.Sections[i] = new InSection
                {
                    File = file, Name = ReadString(data, (int)(names.Offset + section.Name), (int)(names.Offset + names.Size)), Type = section.Type, Flags = section.Flags,
                    Offset = (int)section.Offset, Size = section.Size, Alignment = Math.Max(1, section.Alignment),
                };
                if (section.Type == Elf.SHT_SYMTAB)
                    symbolTable = i;
                else if (section.Type == Elf.SHT_SYMTAB_SHNDX)
                    file._extendedOffset = (int)section.Offset;
            }

            for (int i = 1; i < count; i++)
            {
                ref ElfSection section = ref headers[i];
                if (section.Type == Elf.SHT_RELA)
                {
                    InSection target = file.Sections[section.Info];
                    if (target.RelaCount != 0)
                        throw new LinkRefusal($"{target}: две таблицы релокаций");
                    target.RelaOffset = (int)section.Offset;
                    target.RelaCount = (int)(section.Size / 24);
                }
                else if (section.Type is Elf.SHT_REL or Elf.SHT_CREL && file.Sections[section.Info].Allocated)
                {
                    throw new LinkRefusal($"{file.Sections[section.Info]}: формат релокаций {section.Type:x} не поддержан");
                }
            }

            if (symbolTable < 0)
            {
                file.Globals = Array.Empty<Symbol>();
                return file;
            }

            ref ElfSection symbols = ref headers[symbolTable];
            file._symbolsOffset = (int)symbols.Offset;
            file._symbolCount = (int)(symbols.Size / 24);
            file.FirstGlobal = (int)symbols.Info;
            file._stringsOffset = (int)headers[symbols.Link].Offset;
            file._stringsSize = (int)headers[symbols.Link].Size;
            file.Globals = new Symbol[file._symbolCount - file.FirstGlobal];

            for (int i = 1; i < count; i++)
            {
                ref ElfSection section = ref headers[i];
                if (section.Type != Elf.SHT_GROUP)
                    continue;
                ReadOnlySpan<int> words = MemoryMarshal.Cast<byte, int>(data.Slice((int)section.Offset, (int)section.Size));
                if ((words[0] & 1) == 0)
                    continue; // не COMDAT, просто группа
                ElfSymbol signature = file.RawSymbol((int)section.Info);
                string signatureName = signature.Type == Elf.STT_SECTION ? file.Sections[file.SectionIndex((int)section.Info, signature)].Name : file.SymbolName(signature);
                file.Groups.Add((signatureName, words.Slice(1).ToArray()));
            }

            return file;
        }

        public static string ReadString(ReadOnlySpan<byte> data, int start, int end)
        {
            if (start < 0 || start > end || end > data.Length)
                throw new LinkRefusal("повреждённый файл ELF: имя за концом таблицы строк");
            ReadOnlySpan<byte> rest = data.Slice(start, end - start);
            int length = rest.IndexOf((byte)0);
            return Encoding.Latin1.GetString(length < 0 ? rest : rest.Slice(0, length));
        }
    }

    /// <summary>Статическая библиотека. Файлы внутри разбираются, только когда нужен их символ.</summary>
    internal sealed class ArchiveFile
    {
        public string Name;
        public ReadOnlyMemory<byte> Data;
        /// <summary>Имя символа и смещение файла, который его определяет.</summary>
        public readonly List<(string Symbol, int Member)> Index = new();
        private int _longNames = -1, _longNamesSize;
        private readonly HashSet<int> _loaded = new();

        public static bool IsArchive(ReadOnlySpan<byte> data) => data.StartsWith("!<arch>\n"u8);

        public static ArchiveFile Parse(string name, ReadOnlyMemory<byte> memory)
        {
            var archive = new ArchiveFile { Name = name, Data = memory };
            ReadOnlySpan<byte> data = memory.Span;
            bool indexed = false;
            int position = 8;
            while (position + 60 <= data.Length)
            {
                (string member, int start, int size) = archive.Header(position);
                if (member is "/" or "/SYM64/")
                {
                    ReadIndex(archive, data.Slice(start, size), member.Length == 1 ? 4 : 8);
                    indexed = true;
                }
                else if (member == "//")
                {
                    archive._longNames = start;
                    archive._longNamesSize = size;
                }
                else
                {
                    break;
                }
                position = start + size + (size & 1);
            }

            if (!indexed && position + 60 <= data.Length)
                throw new LinkRefusal($"{name}: в архиве нет таблицы символов; пересоздайте его командой ar rcs");
            return archive;
        }

        private static void ReadIndex(ArchiveFile archive, ReadOnlySpan<byte> index, int width)
        {
            long Number(ReadOnlySpan<byte> bytes)
            {
                long value = 0;
                for (int i = 0; i < width; i++)
                    value = value << 8 | bytes[i];
                return value;
            }

            int count = (int)Number(index);
            int strings = width * (count + 1);
            for (int i = 0; i < count; i++)
            {
                int member = (int)Number(index.Slice(width * (i + 1)));
                int length = index.Slice(strings).IndexOf((byte)0);
                archive.Index.Add((Encoding.Latin1.GetString(index.Slice(strings, length)), member));
                strings += length + 1;
            }
        }

        private (string Name, int Start, int Size) Header(int position)
        {
            ReadOnlySpan<byte> header = Data.Span.Slice(position, 60);
            string name = Encoding.Latin1.GetString(header.Slice(0, 16)).TrimEnd();
            int size = int.Parse(Encoding.Latin1.GetString(header.Slice(48, 10)).Trim());
            if (name.Length > 1 && name[0] == '/' && char.IsAsciiDigit(name[1]) && _longNames >= 0)
            {
                ReadOnlySpan<byte> names = Data.Span.Slice(_longNames, _longNamesSize).Slice(int.Parse(name.AsSpan(1)));
                name = Encoding.Latin1.GetString(names.Slice(0, names.IndexOf((byte)'\n'))).TrimEnd('/');
            }
            else if (name.Length > 1 && name[^1] == '/' && name is not ("//" or "/SYM64/"))
            {
                name = name[..^1];
            }
            return (name, position + 60, size);
        }

        /// <summary>Файл архива, или null, если он уже взят.</summary>
        public ObjectFile Load(int member)
        {
            if (!_loaded.Add(member))
                return null;
            (string name, int start, int size) = Header(member);
            return ObjectFile.Parse($"{Path.GetFileName(Name)}({name})", Data.Slice(start, size));
        }

        /// <summary>Все файлы архива по порядку: для --whole-archive.</summary>
        public IEnumerable<int> Members()
        {
            int position = 8;
            while (position + 60 <= Data.Length)
            {
                (string name, int start, int size) = Header(position);
                if (name is not ("/" or "//" or "/SYM64/"))
                    yield return position;
                position = start + size + (size & 1);
            }
        }
    }

    internal sealed class SharedSymbol
    {
        public string Name, Version;
        public byte Type, Binding;
        public ulong Value, Size;
        public int Section;
        public ulong SectionAlignment;
    }

    /// <summary>Динамическая библиотека: из неё нужны только имена, их версии и вид.</summary>
    internal sealed class SharedLibrary
    {
        public string Name;
        public bool AsNeeded, Used;
        public readonly Dictionary<string, SharedSymbol> Symbols = new(StringComparer.Ordinal);

        public static bool IsShared(ReadOnlySpan<byte> data) => data.Length > 18 && data.StartsWith("\x7f"u8) && data[1] == 'E' && MemoryMarshal.Read<ushort>(data.Slice(16)) == Elf.ET_DYN;

        public static SharedLibrary Parse(string path, ReadOnlySpan<byte> data)
        {
            ElfHeader header = Elf.Read<ElfHeader>(data, 0);
            if (header.Machine != Elf.EM_X86_64)
                throw new LinkRefusal($"{path}: библиотека не для x86-64");
            var library = new SharedLibrary { Name = Path.GetFileName(path) };
            var sections = new ElfSection[header.SectionHeaderCount];
            int dynamic = -1, symbols = -1, versions = -1, definitions = -1;
            for (int i = 0; i < sections.Length; i++)
            {
                sections[i] = Elf.Read<ElfSection>(data, (long)header.SectionHeaders + i * 64L);
                switch (sections[i].Type)
                {
                    case Elf.SHT_DYNAMIC: dynamic = i; break;
                    case Elf.SHT_DYNSYM: symbols = i; break;
                    case Elf.SHT_GNU_VERSYM: versions = i; break;
                    case Elf.SHT_GNU_VERDEF: definitions = i; break;
                }
            }
            if (dynamic < 0 || symbols < 0)
                throw new LinkRefusal($"{path}: в библиотеке нет таблиц динамической компоновки");

            for (int i = 0; i < (int)(sections[dynamic].Size / 16); i++)
            {
                if (Elf.Read<long>(data, (long)sections[dynamic].Offset + i * 16) == Elf.DT_SONAME)
                    {
                    ElfSection strings = sections[sections[dynamic].Link];
                    library.Name = ObjectFile.ReadString(data, (int)(strings.Offset + Elf.Read<ulong>(data, (long)sections[dynamic].Offset + i * 16 + 8)), (int)(strings.Offset + strings.Size));
                }
            }

            var versionNames = new Dictionary<int, string>();
            if (definitions >= 0)
            {
                ElfSection table = sections[definitions];
                int strings = (int)sections[table.Link].Offset, stringsEnd = strings + (int)sections[table.Link].Size;
                int position = (int)table.Offset;
                while (true)
                {
                    ushort flags = Elf.Read<ushort>(data, position + 2), index = Elf.Read<ushort>(data, position + 4);
                    int auxiliary = Elf.Read<int>(data, position + 12), next = Elf.Read<int>(data, position + 16);
                    if ((flags & 1) == 0)
                        versionNames[index] = ObjectFile.ReadString(data, strings + Elf.Read<int>(data, position + auxiliary), stringsEnd);
                    if (next == 0)
                        break;
                    position += next;
                }
            }

            ElfSection symbolTable = sections[symbols];
            int names = (int)sections[symbolTable.Link].Offset, namesEnd = names + (int)sections[symbolTable.Link].Size;
            int count = (int)(symbolTable.Size / 24);
            for (int i = 1; i < count; i++)
            {
                ElfSymbol symbol = Elf.Read<ElfSymbol>(data, (long)symbolTable.Offset + i * 24);
                if (symbol.Section == Elf.SHN_UNDEF || symbol.Binding == Elf.STB_LOCAL)
                    continue;
                int version = versions < 0 ? 1 : Elf.Read<ushort>(data, (long)sections[versions].Offset + i * 2);
                if ((version & 0x8000) != 0 || version == 0)
                    continue; // старая версия: новые программы с ней не компонуются
                string name = ObjectFile.ReadString(data, names + (int)symbol.Name, namesEnd);
                if (symbol.Section == Elf.SHN_ABS && versionNames.ContainsValue(name))
                    continue; // имя самой версии
                library.Symbols[name] = new SharedSymbol
                {
                    Name = name, Version = versionNames.GetValueOrDefault(version), Type = symbol.Type, Binding = symbol.Binding, Value = symbol.Value, Size = symbol.Size, Section = symbol.Section,
                    SectionAlignment = symbol.Section < sections.Length ? sections[symbol.Section].Alignment : 1,
                };
            }
            return library;
        }
    }
}
