using System;
using System.Collections.Generic;
using System.Linq;

namespace ILCompiler.DirectLink
{
    /// <summary>Секция собственной части в готовой программе.</summary>
    internal sealed class OutSection
    {
        public string Name;
        public uint Type;
        public ulong Flags;
        public ulong Address, Size, Alignment = 1;
        public readonly List<InSection> Inputs = new();
        public int Index;
    }

    /// <summary>
    /// Полная статическая компоновка собственной части: выбор файлов из архивов, COMDAT, отбрасывание недостижимых секций, размещение, релокации, таблицы для ld.so.
    /// Результат зависит только от входных файлов и имён, которых ждёт управляемая часть.
    /// </summary>
    internal sealed partial class NativeLinker
    {
        private const string Interpreter = "/lib64/ld-linux-x86-64.so.2";
        internal const ulong Page = 4096;

        private readonly Dictionary<string, Symbol> _symbols = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (ArchiveFile Archive, int Member, SharedLibrary Library, SharedSymbol Symbol)> _lazy = new(StringComparer.Ordinal);
        private readonly List<ObjectFile> _files = new();
        private readonly List<SharedLibrary> _libraries = new();
        private readonly HashSet<string> _groups = new(StringComparer.Ordinal);
        private readonly Queue<(ArchiveFile Archive, int Member)> _load = new();
        private readonly List<string> _errors = new();
        private readonly LinkArguments _arguments;
        private readonly string[] _wanted, _exports;
        private readonly int _managedTlsSize, _managedTlsAlignment;

        // Код, который обычно дают crt1.o, crtbegin.o и libc_nonshared.a.
        private InSection _startup, _handle;
        private const int StartupSize = 64, AtExitOffset = 48;
        private static readonly byte[] s_startup =
        [
            0x31, 0xed,                               // xor ebp, ebp
            0x49, 0x89, 0xd1,                         // mov r9, rdx
            0x5e,                                     // pop rsi
            0x48, 0x89, 0xe2,                         // mov rdx, rsp
            0x48, 0x83, 0xe4, 0xf0,                   // and rsp, -16
            0x50, 0x54,                               // push rax; push rsp
            0x45, 0x31, 0xc0,                         // xor r8d, r8d
            0x31, 0xc9,                               // xor ecx, ecx
            0x48, 0x8d, 0x3d, 0, 0, 0, 0,             // lea rdi, [rip + main]
            0xe8, 0, 0, 0, 0,                         // call __libc_start_main
            0xf4,                                     // hlt
        ];
        private const int StartupMain = 23, StartupLibc = 28;
        private static readonly byte[] s_atExit =
        [
            0x48, 0x8d, 0x15, 0, 0, 0, 0,             // lea rdx, [rip + __dso_handle]
            0x31, 0xf6,                               // xor esi, esi
            0xe9, 0, 0, 0, 0,                         // jmp __cxa_atexit
        ];

        private NativeLinker(LinkArguments arguments, string[] wanted, string[] exports, int managedTlsSize, int managedTlsAlignment)
        {
            _arguments = arguments;
            _wanted = wanted;
            _exports = exports;
            _managedTlsSize = managedTlsSize;
            _managedTlsAlignment = Math.Max(1, managedTlsAlignment);
        }

        /// <param name="wanted">Имена, на которые ссылается управляемая часть.</param>
        /// <param name="managed">Имена, которые она определяет.</param>
        /// <param name="exports">Имена, видимые снаружи программы.</param>
        public static NativeImage Link(LinkArguments arguments, string[] wanted, string[] managed, string[] exports, int managedTlsSize, int managedTlsAlignment)
        {
            var linker = new NativeLinker(arguments, wanted, exports, managedTlsSize, managedTlsAlignment);
            linker.Resolve(managed);
            linker.Collect();
            linker.Scan();
            linker.ThrowErrors();
            NativeImage image = linker.Layout();
            linker.ThrowErrors();
            return image;
        }

        private void Error(string text)
        {
            if (_errors.Count < 20 && !_errors.Contains(text))
                _errors.Add(text);
        }

        private void ThrowErrors()
        {
            if (_errors.Count > 0)
                throw new LinkRefusal(string.Join("\n", _errors));
        }

        private Symbol Lookup(string name)
        {
            if (!_symbols.TryGetValue(name, out Symbol symbol))
                _symbols.Add(name, symbol = new Symbol { Name = name });
            return symbol;
        }

        private void Resolve(string[] managed)
        {
            foreach (string name in managed)
                Lookup(name).State = SymbolState.Managed;

            var synthetic = new ObjectFile { Name = "<запуск программы>", Data = new byte[StartupSize + 8], Globals = Array.Empty<Symbol>() };
            _startup = new InSection { File = synthetic, Name = ".text", Type = Elf.SHT_PROGBITS, Flags = Elf.SHF_ALLOC | Elf.SHF_EXECINSTR, Size = StartupSize, Alignment = 16 };
            _handle = new InSection { File = synthetic, Name = ".data.rel.ro", Type = Elf.SHT_PROGBITS, Flags = Elf.SHF_ALLOC | Elf.SHF_WRITE, Offset = StartupSize, Size = 8, Alignment = 8 };
            synthetic.Sections = [null, _startup, _handle];
            _files.Add(synthetic);
            Define(Lookup("_start"), _startup, 0, 48, Elf.STT_FUNC);

            foreach (string name in _wanted)
                Reference(Lookup(name), weak: false, null);
            foreach (string name in _arguments.Undefined)
                Reference(Lookup(name), weak: false, null);
            Reference(Lookup("main"), weak: false, synthetic);
            Reference(Lookup("__libc_start_main"), weak: false, synthetic);

            foreach (LinkInput input in _arguments.Inputs)
            {
                switch (input.Kind)
                {
                    case InputKind.Object:
                        AddObject(ObjectFile.Parse(input.Path, input.Data));
                        break;
                    case InputKind.Archive:
                        ArchiveFile archive = ArchiveFile.Parse(input.Path, input.Data);
                        if (input.Whole)
                        {
                            foreach (int member in archive.Members())
                                _load.Enqueue((archive, member));
                        }
                        foreach ((string name, int member) in archive.Index)
                        {
                            if (_lazy.TryAdd(name, (archive, member, null, null)) && _symbols.TryGetValue(name, out Symbol symbol) && symbol.State == SymbolState.Undefined && symbol.Required)
                                _load.Enqueue((archive, member));
                        }
                        break;
                    case InputKind.Shared:
                        SharedLibrary library = SharedLibrary.Parse(input.Path, input.Data.Span);
                        library.AsNeeded = input.AsNeeded;
                        _libraries.Add(library);
                        foreach (SharedSymbol shared in library.Symbols.Values)
                        {
                            if (_lazy.TryAdd(shared.Name, (null, 0, library, shared)) && _symbols.TryGetValue(shared.Name, out Symbol symbol) && symbol.State == SymbolState.Undefined)
                                Import(symbol, library, shared);
                        }
                        break;
                }
                Drain();
            }

            // __dso_handle и atexit обычно приходят из файлов компилятора и libc_nonshared.a.
            if (_symbols.TryGetValue("atexit", out Symbol atExit) && atExit.State == SymbolState.Undefined && atExit.Required)
            {
                Define(atExit, _startup, AtExitOffset, (ulong)s_atExit.Length, Elf.STT_FUNC);
                Reference(Lookup("__cxa_atexit"), weak: false, synthetic);
                Drain();
            }
            Symbol handle = Lookup("__dso_handle");
            if (handle.State == SymbolState.Undefined)
                Define(handle, _handle, 0, 8, Elf.STT_OBJECT);

            Symbol start = Lookup("__libc_start_main");
            if (start.State == SymbolState.Shared && start.Shared.Version is { } version && version != "GLIBC_2.34" && !IsNewer(version))
                Error($"нужна glibc 2.34 или новее, в этой системе __libc_start_main версии {version}");

            // Общие символы C без значения получают место в .bss.
            foreach (Symbol symbol in _symbols.Values)
            {
                if (symbol.State == SymbolState.Common)
                    Define(symbol, Reserve(symbol.Size, symbol.Value), 0, symbol.Size, Elf.STT_OBJECT);
            }

            void Drain()
            {
                while (_load.TryDequeue(out (ArchiveFile Archive, int Member) next))
                    if (next.Archive.Load(next.Member) is { } file)
                        AddObject(file);
            }
        }

        /// <summary>Место в .bss, которого нет ни в одном входном файле.</summary>
        private InSection Reserve(ulong size, ulong alignment) =>
            new() { File = _files[0], Name = ".bss", Type = Elf.SHT_NOBITS, Flags = Elf.SHF_ALLOC | Elf.SHF_WRITE, Size = size, Alignment = Math.Max(1, alignment) };

        private static bool IsNewer(string version) => version.StartsWith("GLIBC_", StringComparison.Ordinal) && Version.TryParse(version.AsSpan(6), out Version number) && number >= new Version(2, 34);

        private static void Define(Symbol symbol, InSection section, ulong value, ulong size, byte type)
        {
            symbol.State = section == null ? SymbolState.Absolute : SymbolState.Defined;
            symbol.Section = section;
            symbol.Value = value;
            symbol.Size = size;
            symbol.Type = type;
        }

        private static void Import(Symbol symbol, SharedLibrary library, SharedSymbol shared)
        {
            symbol.State = SymbolState.Shared;
            symbol.Library = library;
            symbol.Shared = shared;
            symbol.Type = shared.Type;
            symbol.Size = shared.Size;
        }

        private void Reference(Symbol symbol, bool weak, ObjectFile from)
        {
            symbol.FirstReference ??= from;
            bool first = !weak && !symbol.Required;
            symbol.Required |= !weak;
            if (symbol.State != SymbolState.Undefined || !_lazy.TryGetValue(symbol.Name, out var provider))
                return;
            if (provider.Library != null)
                Import(symbol, provider.Library, provider.Symbol);
            else if (first)
                _load.Enqueue((provider.Archive, provider.Member));
        }

        private void AddObject(ObjectFile file)
        {
            _files.Add(file);
            foreach ((string signature, int[] members) in file.Groups)
            {
                if (_groups.Add(signature))
                    continue;
                foreach (int member in members)
                    file.Sections[member].Discarded = true;
            }

            foreach (InSection section in file.Sections)
            {
                if (section == null)
                    continue;
                if (section.Name == ".note.GNU-stack" && (section.Flags & Elf.SHF_EXECINSTR) != 0)
                    throw new LinkRefusal($"{file.Name}: требует исполняемый стек");
                if (section.Name is ".ctors" or ".dtors" or ".init" or ".fini" && section.Size > 0 || section.Name.StartsWith(".ctors.", StringComparison.Ordinal))
                    throw new LinkRefusal($"{section}: секции старого запуска не поддержаны");
            }

            for (int i = file.FirstGlobal; i < file.SymbolCount; i++)
            {
                ElfSymbol raw = file.RawSymbol(i);
                string name = file.SymbolName(raw);
                Symbol symbol = Lookup(name);
                file.Globals[i - file.FirstGlobal] = symbol;
                bool weak = raw.Binding == Elf.STB_WEAK;
                int index = file.SectionIndex(i, raw);

                if (raw.Section == Elf.SHN_UNDEF)
                {
                    Reference(symbol, weak, file);
                    continue;
                }
                if (raw.Section == Elf.SHN_COMMON)
                {
                    if (name is "__gnu_lto_slim" or "__gnu_lto_v1")
                        throw new LinkRefusal($"{file.Name}: содержит только промежуточный код GCC (LTO); соберите библиотеку без -flto");
                    if (symbol.State is SymbolState.Undefined or SymbolState.Shared)
                    {
                        symbol.State = SymbolState.Common;
                        symbol.Size = raw.Size;
                        symbol.Value = raw.Value;
                        symbol.Type = Elf.STT_OBJECT;
                    }
                    else if (symbol.State == SymbolState.Common)
                    {
                        symbol.Size = Math.Max(symbol.Size, raw.Size);
                        symbol.Value = Math.Max(symbol.Value, raw.Value);
                    }
                    continue;
                }

                InSection section = raw.Section == Elf.SHN_ABS ? null : file.Sections[index];
                if (section is { Discarded: true })
                {
                    Reference(symbol, weak: true, file);
                    continue;
                }

                switch (symbol.State)
                {
                    case SymbolState.Managed:
                        if (!weak)
                            Error($"символ {name} определён и в управляемом коде, и в {file.Name}");
                        continue;
                    case SymbolState.Defined or SymbolState.Absolute:
                        if (!weak && !symbol.Weak)
                            Error($"символ {name} определён дважды: в {symbol.Section?.File.Name ?? "константе"} и в {file.Name}");
                        if (weak || !symbol.Weak)
                            continue;
                        break;
                    case SymbolState.Common when weak:
                        continue;
                }
                Define(symbol, section, raw.Value, raw.Size, raw.Type);
                symbol.Weak = weak;
            }
        }

        /// <summary>Куда указывает символ релокации.</summary>
        private readonly struct Target
        {
            public readonly InSection Section;
            public readonly ulong Value;
            public readonly Symbol Symbol;
            public readonly byte Type;
            public readonly ulong Size;

            public Target(InSection section, ulong value, Symbol symbol, byte type, ulong size)
            {
                Section = section;
                Value = value;
                Symbol = symbol;
                Type = type;
                Size = size;
            }
        }

        private static Target Resolve(ObjectFile file, int index)
        {
            if (index == 0)
                return new Target(null, 0, null, 0, 0);
            if (index >= file.FirstGlobal)
            {
                Symbol symbol = file.Globals[index - file.FirstGlobal];
                return new Target(symbol.State == SymbolState.Defined ? symbol.Section : null, symbol.Value, symbol, symbol.Type, symbol.Size);
            }
            ElfSymbol raw = file.RawSymbol(index);
            InSection section = raw.Section is Elf.SHN_UNDEF or Elf.SHN_ABS ? null : file.Sections[file.SectionIndex(index, raw)];
            return new Target(section, raw.Value, null, raw.Type, raw.Size);
        }
    }
}
