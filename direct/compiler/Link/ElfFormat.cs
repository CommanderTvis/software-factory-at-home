using System;
using System.Runtime.InteropServices;

namespace ILCompiler.DirectLink
{
    /// <summary>Структуры и числа формата ELF64 (little-endian, x86-64), только нужные компоновщику.</summary>
    internal static class Elf
    {
        public const ushort ET_REL = 1, ET_DYN = 3, EM_X86_64 = 62;

        public const uint SHT_NULL = 0, SHT_PROGBITS = 1, SHT_SYMTAB = 2, SHT_STRTAB = 3, SHT_RELA = 4, SHT_DYNAMIC = 6, SHT_NOTE = 7, SHT_NOBITS = 8, SHT_REL = 9,
            SHT_DYNSYM = 11, SHT_INIT_ARRAY = 14, SHT_FINI_ARRAY = 15, SHT_PREINIT_ARRAY = 16, SHT_GROUP = 17, SHT_SYMTAB_SHNDX = 18,
            SHT_GNU_HASH = 0x6ffffff6, SHT_GNU_VERDEF = 0x6ffffffd, SHT_GNU_VERNEED = 0x6ffffffe, SHT_GNU_VERSYM = 0x6fffffff, SHT_X86_64_UNWIND = 0x70000001,
            SHT_CREL = 0x40000014, SHT_LLVM_ADDRSIG = 0x6fff4c03;

        public const ulong SHF_WRITE = 1, SHF_ALLOC = 2, SHF_EXECINSTR = 4, SHF_MERGE = 0x10, SHF_STRINGS = 0x20, SHF_INFO_LINK = 0x40, SHF_LINK_ORDER = 0x80,
            SHF_GROUP = 0x200, SHF_TLS = 0x400, SHF_COMPRESSED = 0x800, SHF_GNU_RETAIN = 0x200000, SHF_EXCLUDE = 0x80000000;

        public const ushort SHN_UNDEF = 0, SHN_LORESERVE = 0xff00, SHN_ABS = 0xfff1, SHN_COMMON = 0xfff2, SHN_XINDEX = 0xffff;

        public const byte STB_LOCAL = 0, STB_GLOBAL = 1, STB_WEAK = 2, STB_GNU_UNIQUE = 10;
        public const byte STT_NOTYPE = 0, STT_OBJECT = 1, STT_FUNC = 2, STT_SECTION = 3, STT_FILE = 4, STT_COMMON = 5, STT_TLS = 6, STT_GNU_IFUNC = 10;

        public const uint PT_LOAD = 1, PT_DYNAMIC = 2, PT_INTERP = 3, PT_NOTE = 4, PT_PHDR = 6, PT_TLS = 7,
            PT_GNU_EH_FRAME = 0x6474e550, PT_GNU_STACK = 0x6474e551, PT_GNU_RELRO = 0x6474e552;
        public const uint PF_X = 1, PF_W = 2, PF_R = 4;

        public const long DT_NULL = 0, DT_NEEDED = 1, DT_STRTAB = 5, DT_SYMTAB = 6, DT_RELA = 7, DT_RELASZ = 8, DT_RELAENT = 9, DT_STRSZ = 10, DT_SYMENT = 11, DT_SONAME = 14,
            DT_DEBUG = 21, DT_INIT_ARRAY = 25, DT_FINI_ARRAY = 26, DT_INIT_ARRAYSZ = 27, DT_FINI_ARRAYSZ = 28, DT_RUNPATH = 29, DT_FLAGS = 30, DT_PREINIT_ARRAY = 32, DT_PREINIT_ARRAYSZ = 33,
            DT_GNU_HASH = 0x6ffffef5, DT_VERSYM = 0x6ffffff0, DT_RELACOUNT = 0x6ffffff9, DT_FLAGS_1 = 0x6ffffffb, DT_VERNEED = 0x6ffffffe, DT_VERNEEDNUM = 0x6fffffff;
        public const ulong DF_BIND_NOW = 8, DF_1_NOW = 1, DF_1_PIE = 0x08000000;

        public const uint R_NONE = 0, R_64 = 1, R_PC32 = 2, R_PLT32 = 4, R_COPY = 5, R_GLOB_DAT = 6, R_JUMP_SLOT = 7, R_RELATIVE = 8, R_GOTPCREL = 9, R_32 = 10, R_32S = 11,
            R_DTPOFF64 = 17, R_TLSGD = 19, R_TLSLD = 20, R_DTPOFF32 = 21, R_GOTTPOFF = 22, R_TPOFF32 = 23, R_PC64 = 24, R_SIZE32 = 32, R_SIZE64 = 33,
            R_GOTPC32_TLSDESC = 34, R_TLSDESC_CALL = 35, R_GOTPCRELX = 41, R_REX_GOTPCRELX = 42;

        public static T Read<T>(ReadOnlySpan<byte> data, long offset) where T : unmanaged
        {
            if (offset < 0 || offset + Marshal.SizeOf<T>() > data.Length)
                throw new LinkRefusal("повреждённый файл ELF: данные за концом файла");
            return MemoryMarshal.Read<T>(data.Slice((int)offset));
        }

        public static ulong Align(ulong value, ulong alignment) => alignment <= 1 ? value : (value + alignment - 1) & ~(alignment - 1);
        public static int Align(int value, int alignment) => (value + alignment - 1) & ~(alignment - 1);

        /// <summary>Имя секции, для которой компоновщик создаёт __start_ и __stop_.</summary>
        public static bool IsCName(string name)
        {
            if (name.Length == 0 || char.IsAsciiDigit(name[0]))
                return false;
            foreach (char c in name)
                if (!char.IsAsciiLetterOrDigit(c) && c != '_')
                    return false;
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct ElfHeader
    {
        public ulong Ident0, Ident1;
        public ushort Type, Machine;
        public uint Version;
        public ulong Entry, ProgramHeaders, SectionHeaders;
        public uint Flags;
        public ushort HeaderSize, ProgramHeaderSize, ProgramHeaderCount, SectionHeaderSize, SectionHeaderCount, NamesIndex;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct ElfSection
    {
        public uint Name, Type;
        public ulong Flags, Address, Offset, Size;
        public uint Link, Info;
        public ulong Alignment, EntrySize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct ElfSegment
    {
        public uint Type, Flags;
        public ulong Offset, Address, PhysicalAddress, FileSize, MemorySize, Alignment;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct ElfSymbol
    {
        public uint Name;
        public byte Info, Other;
        public ushort Section;
        public ulong Value, Size;

        public readonly byte Type => (byte)(Info & 15);
        public readonly byte Binding => (byte)(Info >> 4);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct ElfRela
    {
        public ulong Offset, Info;
        public long Addend;

        public readonly uint Type => (uint)Info;
        public readonly int Symbol => (int)(Info >> 32);
    }
}
