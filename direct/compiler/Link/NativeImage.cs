using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ILCompiler.DirectLink
{
    internal enum NativeSymbolKind : byte
    {
        /// <summary>Нигде не найден. Ошибка, только если на него есть настоящая ссылка.</summary>
        Missing,
        Local,
        /// <summary>Функция из динамической библиотеки: Address указывает на переходник PLT.</summary>
        ImportedFunction,
        /// <summary>Данные из динамической библиотеки, скопированные к нам.</summary>
        ImportedData,
        /// <summary>Поточная переменная: Address это смещение от fs.</summary>
        Tls,
        Absolute,
        /// <summary>Сам определён управляемой частью.</summary>
        Managed,
    }

    internal readonly record struct NativeSymbol(NativeSymbolKind Kind, ulong Address, int Dynamic);

    internal enum PatchKind : byte { Absolute64, Relative32, Relative64, Tls32, SymbolValue }

    /// <summary>Место в собственной части, куда надо вписать адрес управляемого символа.</summary>
    internal readonly record struct ManagedPatch(ulong Place, int Name, PatchKind Kind, long Addend);

    internal readonly record struct SectionInfo(string Name, uint Type, ulong Flags, ulong Address, ulong Offset, ulong Size, uint Link, uint Info, ulong Alignment, ulong EntrySize);

    internal readonly record struct SymbolInfo(string Name, byte Type, ulong Address, ulong Size, int Section);

    /// <summary>
    /// Собственная часть программы: среда NativeAOT, её библиотеки и таблицы динамической компоновки, уже размещённые по окончательным адресам.
    /// Управляемая часть ложится после неё, поэтому образ не зависит от правок кода C# и переживает их в кеше и в памяти.
    /// </summary>
    internal sealed class NativeImage
    {
        public const int ProgramHeaders = 16;
        private const uint Magic = 0x314b4c44;
        internal const uint FormatVersion = 8;

        /// <summary>Три сегмента: только чтение (с адреса 0), код, данные. Смещение в файле равно адресу.</summary>
        public byte[] Head, Text, Data;
        public ulong TextAddress, DataAddress;
        /// <summary>Конец сегмента данных вместе с .bss.</summary>
        public ulong End;
        public ulong RelroEnd;
        public ulong Entry;
        public ulong BssAlignment;

        public ulong InterpAddress, InterpSize, NoteAddress, NoteSize;
        /// <summary>Адрес 20 байтов build-id.</summary>
        public ulong BuildId;
        public ulong DynamicAddress, DynamicSize;
        /// <summary>Адреса значений трёх записей .dynamic, известных только в конце.</summary>
        public ulong DynamicRela, DynamicRelaSize, DynamicRelaCount;

        public ulong TlsAddress, TlsFileSize, TlsMemorySize, TlsAlignment;
        /// <summary>Место .tdata управляемой части внутри сегмента данных.</summary>
        public ulong ManagedTlsAddress;
        public ulong StackSize;

        /// <summary>.eh_frame собственных функций; лежит рядом с управляемой, поэтому его ссылки на код дописываются в конце.</summary>
        public byte[] EhFrame;
        public (int Offset, ulong Target)[] EhPointers;
        public (ulong Start, int Offset)[] EhTable;

        /// <summary>Готовые записи .rela.dyn: сначала RELATIVE.</summary>
        public ElfRela[] Relative, Dynamic;
        public string[] Names;
        /// <summary>Файл, который первым сослался на имя: нужен сообщению об отказе.</summary>
        public string[] NameUsers;
        public ManagedPatch[] Patches;
        public Dictionary<string, NativeSymbol> Wanted;
        public SectionInfo[] Sections;
        public SymbolInfo[] Symbols;
        public string[] Needed;

        public byte[] Serialize()
        {
            var stream = new MemoryStream(Head.Length + Text.Length + Data.Length + EhFrame.Length + (1 << 20));
            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            writer.Write(Magic);
            writer.Write(FormatVersion);
            foreach (ulong value in new[] { TextAddress, DataAddress, End, RelroEnd, Entry, BssAlignment, InterpAddress, InterpSize, NoteAddress, NoteSize, BuildId, DynamicAddress, DynamicSize,
                DynamicRela, DynamicRelaSize, DynamicRelaCount, TlsAddress, TlsFileSize, TlsMemorySize, TlsAlignment, ManagedTlsAddress, StackSize })
                writer.Write(value);
            Block<byte>(writer, Head);
            Block<byte>(writer, Text);
            Block<byte>(writer, Data);
            Block<byte>(writer, EhFrame);
            Block<(int, ulong)>(writer, EhPointers);
            Block<(ulong, int)>(writer, EhTable);
            Block<ElfRela>(writer, Relative);
            Block<ElfRela>(writer, Dynamic);
            Block<ManagedPatch>(writer, Patches);
            Strings(writer, Names);
            Strings(writer, NameUsers);
            Strings(writer, Needed);
            writer.Write(Wanted.Count);
            foreach ((string name, NativeSymbol symbol) in Wanted)
            {
                writer.Write(name);
                writer.Write((byte)symbol.Kind);
                writer.Write(symbol.Address);
                writer.Write(symbol.Dynamic);
            }
            writer.Write(Sections.Length);
            foreach (SectionInfo section in Sections)
            {
                writer.Write(section.Name);
                foreach (ulong value in new[] { section.Type, section.Flags, section.Address, section.Offset, section.Size, section.Link, section.Info, section.Alignment, section.EntrySize })
                    writer.Write(value);
            }
            writer.Write(Symbols.Length);
            foreach (SymbolInfo symbol in Symbols)
            {
                writer.Write(symbol.Name);
                writer.Write(symbol.Type);
                writer.Write(symbol.Address);
                writer.Write(symbol.Size);
                writer.Write(symbol.Section);
            }
            writer.Flush();

            var hash = FastHash.Create();
            hash.Add(stream.GetBuffer().AsSpan(0, (int)stream.Length));
            Span<byte> check = stackalloc byte[16];
            hash.Write(check);
            stream.Write(check);
            return stream.ToArray();
        }

        /// <summary>Образ из кеша, или null, если файл чужой, старый или повреждён.</summary>
        public static NativeImage Deserialize(byte[] data)
        {
            if (data.Length < 32 || MemoryMarshal.Read<uint>(data) != Magic || MemoryMarshal.Read<uint>(data.AsSpan(4)) != FormatVersion)
                return null;
            var hash = FastHash.Create();
            hash.Add(data.AsSpan(0, data.Length - 16));
            Span<byte> check = stackalloc byte[16];
            hash.Write(check);
            if (!check.SequenceEqual(data.AsSpan(data.Length - 16)))
                return null;

            using var reader = new BinaryReader(new MemoryStream(data, 8, data.Length - 24), Encoding.UTF8);
            ulong Number() => reader.ReadUInt64();
            var image = new NativeImage
            {
                TextAddress = Number(), DataAddress = Number(), End = Number(), RelroEnd = Number(), Entry = Number(), BssAlignment = Number(), InterpAddress = Number(), InterpSize = Number(),
                NoteAddress = Number(), NoteSize = Number(), BuildId = Number(), DynamicAddress = Number(), DynamicSize = Number(), DynamicRela = Number(), DynamicRelaSize = Number(),
                DynamicRelaCount = Number(), TlsAddress = Number(), TlsFileSize = Number(), TlsMemorySize = Number(), TlsAlignment = Number(), ManagedTlsAddress = Number(), StackSize = Number(),
                Head = Block<byte>(reader), Text = Block<byte>(reader), Data = Block<byte>(reader), EhFrame = Block<byte>(reader), EhPointers = Block<(int, ulong)>(reader),
                EhTable = Block<(ulong, int)>(reader), Relative = Block<ElfRela>(reader), Dynamic = Block<ElfRela>(reader), Patches = Block<ManagedPatch>(reader),
                Names = Strings(reader), NameUsers = Strings(reader), Needed = Strings(reader),
            };
            int count = reader.ReadInt32();
            image.Wanted = new Dictionary<string, NativeSymbol>(count, StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
                image.Wanted.Add(reader.ReadString(), new NativeSymbol((NativeSymbolKind)reader.ReadByte(), reader.ReadUInt64(), reader.ReadInt32()));
            image.Sections = new SectionInfo[reader.ReadInt32()];
            for (int i = 0; i < image.Sections.Length; i++)
                image.Sections[i] = new SectionInfo(reader.ReadString(), (uint)Number(), Number(), Number(), Number(), Number(), (uint)Number(), (uint)Number(), Number(), Number());
            image.Symbols = new SymbolInfo[reader.ReadInt32()];
            for (int i = 0; i < image.Symbols.Length; i++)
                image.Symbols[i] = new SymbolInfo(reader.ReadString(), reader.ReadByte(), reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadInt32());
            return image;
        }

        private static void Block<T>(BinaryWriter writer, T[] items) where T : unmanaged
        {
            writer.Write(items.Length);
            writer.Write(MemoryMarshal.AsBytes(items.AsSpan()));
        }

        private static T[] Block<T>(BinaryReader reader) where T : unmanaged
        {
            var items = new T[reader.ReadInt32()];
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(items.AsSpan()));
            return items;
        }

        private static void Strings(BinaryWriter writer, string[] items)
        {
            writer.Write(items.Length);
            foreach (string item in items)
                writer.Write(item);
        }

        private static string[] Strings(BinaryReader reader)
        {
            var items = new string[reader.ReadInt32()];
            for (int i = 0; i < items.Length; i++)
                items[i] = reader.ReadString();
            return items;
        }
    }
}
