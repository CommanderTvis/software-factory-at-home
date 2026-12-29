// Проверяет готовую программу для macOS по объектным файлам, из которых она собрана. Написано отдельно от драйвера и ничего из него не берёт,
// кроме списка «имя — адрес» (ILC_OBJECTS_MAP): иначе одна и та же ошибка была бы по обе стороны сравнения. Подключается через #:include.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

internal static class Image
{
    internal sealed record Section(string Segment, string Name, ulong Address, ulong Size, uint Offset, int Relocations, int RelocationCount, uint Flags)
    {
        public bool Has(ulong address) => address >= Address && address < Address + Size;
        public bool Zero => (Flags & 0xff) is 1 or 12 or 0x12;
    }

    /// <summary>Вместо имени хранится его хеш: имён миллионы, и строками они заняли бы гигабайты.</summary>
    internal readonly record struct Symbol(Mach File, int NameAt, ulong Key, byte Type, byte Section, ushort Description, ulong Value)
    {
        public string Name => Encoding.UTF8.GetString(File.NameAt(NameAt));
        public bool Defined => (Type & 0xe) == 0xe;
        public bool Absolute => (Type & 0xe) == 2;
        public bool External => (Type & 1) != 0;
    }

    internal readonly record struct Relocation(int Address, int Symbol, int Length, bool External, int Type);

    // FNV-1a, 64 бита: для пары миллионов имён совпадение хешей не вероятнее одного на миллион, и тогда проверка скажет о разных адресах.
    private static ulong Key(ReadOnlySpan<byte> name)
    {
        var hash = 0xcbf29ce484222325;
        foreach (var letter in name)
            hash = (hash ^ letter) * 0x100000001b3;
        return hash;
    }

    private static ulong Key(string name) => Key(Encoding.UTF8.GetBytes(name));

    /// <summary>Файл Mach-O: и программа, и объектный.</summary>
    internal sealed class Mach
    {
        public readonly byte[] Bytes;
        public readonly List<Section> Sections = [];
        public readonly List<(string Name, ulong Address, ulong Size, ulong Offset, ulong File)> Segments = [];
        public readonly Dictionary<uint, int> Commands = [];
        public readonly Symbol[] Symbols = [];

        public Mach(string path, bool symbols)
        {
            Bytes = File.ReadAllBytes(path);
            if (U32(0) != 0xfeedfacf)
                throw new Refusal($"{path}: не Mach-O");
            var place = 32;
            for (var left = U32(16); left > 0; left--, place += (int)U32(place + 4))
            {
                Commands.TryAdd(U32(place), place);
                if (U32(place) != 0x19)
                    continue;
                Segments.Add((Text(place + 8), U64(place + 24), U64(place + 32), U64(place + 40), U64(place + 48)));
                for (var i = 0; i < U32(place + 64); i++)
                {
                    var s = place + 72 + i * 80;
                    Sections.Add(new Section(Text(s + 16), Text(s), U64(s + 32), U64(s + 40), U32(s + 48), (int)U32(s + 56), (int)U32(s + 60), U32(s + 64)));
                }
            }
            if (symbols)
                Symbols = ReadSymbols();
        }

        public Symbol[] ReadSymbols()
        {
            var table = Commands[2];
            var result = new Symbol[U32(table + 12)];
            for (var i = 0; i < result.Length; i++)
            {
                int s = (int)U32(table + 8) + i * 16, name = (int)(U32(table + 16) + U32(s));
                result[i] = new Symbol(this, name, Key(NameAt(name)), Bytes[s + 4], Bytes[s + 5], U16(s + 6), U64(s + 8));
            }
            return result;
        }

        public ReadOnlySpan<byte> NameAt(int at) => Bytes.AsSpan(at)[..Bytes.AsSpan(at).IndexOf((byte)0)];

        public ushort U16(long at) => BinaryPrimitives.ReadUInt16LittleEndian(Bytes.AsSpan((int)at));
        public uint U32(long at) => BinaryPrimitives.ReadUInt32LittleEndian(Bytes.AsSpan((int)at));
        public ulong U64(long at) => BinaryPrimitives.ReadUInt64LittleEndian(Bytes.AsSpan((int)at));
        public uint Big(long at) => BinaryPrimitives.ReadUInt32BigEndian(Bytes.AsSpan((int)at));
        private string Text(int at) => Encoding.ASCII.GetString(Bytes, at, 16).TrimEnd('\0');
        public Section Find(string segment, string name) => Sections.FirstOrDefault(s => s.Segment == segment && s.Name == name) ?? throw new Refusal($"нет секции {segment},{name}");

        public long At(ulong address)
        {
            foreach (var (_, start, size, offset, file) in Segments)
                if (address >= start && address < start + size)
                    return address - start < file ? (long)(offset + address - start) : -1;
            throw new Refusal($"адрес {address:x} вне программы");
        }

        public IEnumerable<Relocation> Relocations(Section section)
        {
            for (var i = 0; i < section.RelocationCount; i++)
            {
                uint address = U32(section.Relocations + i * 8), info = U32(section.Relocations + i * 8 + 4);
                yield return new Relocation((int)address, (int)(info & 0xffffff), 1 << (int)(info >> 25 & 3), (info >> 27 & 1) != 0, (int)(info >> 28));
            }
        }
    }

    /// <summary>Что не так, не больше первых десяти на вид ошибки, и сколько чего сверено.</summary>
    public static (List<string> Wrong, string Summary) Check(string program, string script, string map)
    {
        var image = new Mach(program, symbols: false);
        var wrong = new List<string>();
        var kinds = new Dictionary<string, int>();
        void Say(string kind, string what)
        {
            lock (kinds)
            {
                kinds[kind] = kinds.GetValueOrDefault(kind) + 1;
                if (kinds[kind] <= 10)
                    wrong.Add($"{kind}: {what}");
            }
        }

        var pages = Signature(image, Say);
        var pointers = Chains(image, Say);
        var unwind = new Unwind(image, Say);

        // Объектные файлы в том порядке, в каком их брал драйвер: сначала пакеты, потом свой код. Из одинаковых частей в программе лежит первая.
        List<string> own = [], frozen = [];
        var layer = false;
        foreach (var line in File.ReadLines(script))
        {
            layer |= line.StartsWith("/* layer", StringComparison.Ordinal);
            if (line.StartsWith('"'))
                (layer ? frozen : own).Add(line.Trim('"'));
        }
        var addresses = new Dictionary<ulong, ulong>();
        foreach (var line in File.ReadLines(map))
        {
            var space = line.IndexOf(' ');
            ulong key = Key(line[(space + 1)..]), address = Convert.ToUInt64(line[..space], 16);
            if (!addresses.TryAdd(key, address) && addresses[key] != address)
                Say("two addresses", line[(space + 1)..]);
        }
        var native = image.ReadSymbols().Where(symbol => symbol.Defined).GroupBy(symbol => symbol.Key).ToDictionary(group => group.Key, group => group.First().Value);
        var imports = Imports(image);
        // Номера метаданных — символы-числа: их даёт один файл, а нужны они другим.
        var numbers = new System.Collections.Concurrent.ConcurrentDictionary<ulong, ulong>();
        Parallel.ForEach(frozen.Concat(own), new ParallelOptions { MaxDegreeOfParallelism = 4 }, path =>
        {
            foreach (var symbol in new Mach(path, symbols: true).Symbols.Where(symbol => symbol.Absolute))
                if (numbers.GetOrAdd(symbol.Key, symbol.Value) != symbol.Value)
                    Say("two numbers", symbol.Name);
        });
        var written = new System.Collections.Concurrent.ConcurrentDictionary<ulong, bool>();
        var seen = new HashSet<ulong>();
        long relocations = 0, methods = 0, content = 0;
        foreach (var path in frozen.Concat(own))
        {
            var unit = new Mach(path, symbols: true);
            var symbols = unit.Symbols;
            // Части: начало, конец и настоящее место. Часть, которую дал более ранний файл, пропускается.
            var parts = new List<(ulong Start, ulong End, long Shift)>[unit.Sections.Count];
            for (var k = 0; k < parts.Length; k++)
            {
                var section = unit.Sections[k];
                parts[k] = [];
                if (section.Segment is "__DWARF" or "__LD" || section.Name == "__eh_frame" || section.Size == 0)
                    continue;
                var starts = symbols.Where(symbol => symbol.Defined && symbol.Section == k + 1 && symbol.External && (symbol.Description & 0x200) == 0).OrderBy(symbol => symbol.Value).ToArray();
                for (var i = 0; i < starts.Length; i++)
                {
                    if ((starts[i].Description & 0x80) != 0 && !seen.Add(starts[i].Key))
                        continue;
                    if (!addresses.TryGetValue(starts[i].Key, out var address))
                        Say("no address", starts[i].Name);
                    else
                        parts[k].Add((starts[i].Value, i + 1 < starts.Length ? starts[i + 1].Value : section.Address + section.Size, (long)(address - starts[i].Value)));
                }
            }
            (ulong Start, ulong End, long Shift)? Part(int section, ulong address)
            {
                int low = 0, high = parts[section].Count - 1;
                while (low <= high)
                {
                    var middle = (low + high) / 2;
                    if (parts[section][middle].Start <= address)
                        low = middle + 1;
                    else
                        high = middle - 1;
                }
                return high >= 0 && address < parts[section][high].End ? parts[section][high] : null;
            }

            Parallel.For(0, parts.Length, k =>
            {
                var section = unit.Sections[k];
                if (parts[k].Count == 0 || section.Zero)
                    return;
                long addend = 0, checkedHere = 0;
                var minus = -1;
                // Байты, которые компоновщик меняет, сравниваются по смыслу, остальные должны совпасть.
                var changed = new System.Collections.BitArray(checked((int)section.Size));
                foreach (var relocation in unit.Relocations(section))
                {
                    if (relocation.Type == 10)
                    {
                        addend = relocation.Symbol << 8 >> 8;
                        continue;
                    }
                    if (relocation.Type == 1)
                    {
                        minus = relocation.Symbol;
                        continue;
                    }
                    var place = section.Address + (ulong)relocation.Address;
                    if (Part(k, place) is { } part)
                    {
                        checkedHere++;
                        for (var i = 0; i < relocation.Length; i++)
                            changed[relocation.Address + i] = true;
                        var here = place + (ulong)part.Shift;
                        var bytes = image.At(here);
                        var source = section.Offset + relocation.Address;
                        var symbol = symbols[relocation.Symbol];
                        ulong? to = symbol.Absolute ? symbol.Value : numbers.TryGetValue(symbol.Key, out var fixedNumber) ? fixedNumber : addresses.TryGetValue(symbol.Key, out var a) ? a : Range(image, symbol.Name) ?? (native.TryGetValue(symbol.Key, out var n) ? n : null);
                        bool good;
                        switch (relocation.Type)
                        {
                            case 0 when minus >= 0:
                                var from = addresses.TryGetValue(symbols[minus].Key, out var f) ? f : Part(symbols[minus].Section - 1, symbols[minus].Value) is { } other ? symbols[minus].Value + (ulong)other.Shift : 0;
                                good = to != null && (int)image.U32(bytes) == (long)(to.Value - from) + (int)unit.U32(source);
                                break;
                            case 0 when relocation.Length == 4:
                                good = to != null && image.U32(bytes) == (long)to.Value + (int)unit.U32(source);
                                break;
                            case 0:
                                written[here] = true;
                                good = to != null ? pointers.TryGetValue(here, out var target) && target == to.Value + unit.U64(source) : pointers.TryGetValue(here, out var import) && imports.TryGetValue(symbol.Name, out var number) && import == number;
                                break;
                            case 2:
                                var instruction = image.U32(bytes);
                                var jump = here + (ulong)((long)((int)(instruction << 6) >> 6) * 4);
                                // Переход может идти через заглушку: сразу на функцию или через adrp, add, br.
                                if (to != null && jump != to.Value + (ulong)addend)
                                    unwind.ExpectNobody(jump);
                                good = (instruction & 0x7c000000) == 0x14000000 && (to == null ? Stub(image, jump, imports, symbol.Name, pointers) : jump == to.Value + (ulong)addend || Follow(image, jump) == to.Value + (ulong)addend);
                                break;
                            case 3:
                                var adrp = image.U32(bytes);
                                var page = (here & ~0xfffUL) + (ulong)((long)(int)((adrp >> 5 & 0x7ffff) << 2 | adrp >> 29 & 3) << 43 >> 31);
                                good = (adrp & 0x9f000000) == 0x90000000 && to != null && page == (to.Value + (ulong)addend & ~0xfffUL);
                                break;
                            case 4:
                                var low = image.U32(bytes);
                                // Смещение в загрузках и записях считается в размерах того, что читают.
                                var scale = (low & 0x3b000000) == 0x39000000 ? (int)(low >> 30) + ((low & 0x04800000) == 0x04800000 ? 4 : 0) : 0;
                                good = to != null && (low >> 10 & 0xfff) << scale == (to.Value + (ulong)addend & 0xfff);
                                break;
                            default:
                                good = false;
                                break;
                        }
                        if (!good)
                            Say("relocation", $"type {relocation.Type} at {here:x} to {symbol.Name}, {Path.GetFileName(path)}");
                    }
                    addend = 0;
                    minus = -1;
                }
                foreach (var part in parts[k])
                {
                    for (var address = part.Start; address < part.End; address++)
                    {
                        if (unit.Bytes[section.Offset + (long)(address - section.Address)] == image.Bytes[image.At(part.Start + (ulong)part.Shift) + (long)(address - part.Start)] || changed[(int)(address - section.Address)])
                            continue;
                        Say("content", $"{address + (ulong)part.Shift:x}, {Path.GetFileName(path)}");
                        break;
                    }
                }
                Interlocked.Add(ref relocations, checkedHere);
                Interlocked.Add(ref content, parts[k].Count);
            });

            if (unit.Sections.FindIndex(section => section.Name == "__compact_unwind") is >= 0 and var table)
            {
                var section = unit.Sections[table];
                var code = unit.Sections.FindIndex(s => s.Name == "__managedcode");
                for (var i = section.Offset; i < section.Offset + section.Size; i += 32)
                {
                    var function = unit.U64(i);
                    var home = unit.Sections.FindIndex(s => s.Has(function) && s.Segment != "__LD");
                    if (Part(home, function) is not { } part)
                        continue;
                    methods++;
                    var lsda = unit.U64(i + 24);
                    ulong? expected = lsda == 0 ? null : Part(unit.Sections.FindIndex(s => s.Has(lsda) && s.Segment != "__LD"), lsda) is { } data ? lsda + (ulong)data.Shift : 0;
                    unwind.Expect(function + (ulong)part.Shift, unit.U32(i + 8), unit.U32(i + 12), expected);
                }
            }
        }
        // Указатели на наших местах бывают только из объектных файлов. Ещё один — у массива, который закрывает место готовых объектов.
        var ours = image.Sections.Where(section => section.Name is "__ilc_data" or "__frozenobj" or "__modules").ToArray();
        var extra = pointers.Where(pointer => ours.Any(section => section.Has(pointer.Key)) && !written.ContainsKey(pointer.Key)).ToArray();
        if (extra.Length != 1 || extra[0].Value != addresses.GetValueOrDefault(Key("__ZTV14__Array<UInt8>")))
            Say("extra pointer", string.Join(' ', extra.Take(5).Select(pointer => $"{pointer.Key:x}")) + $", всего {extra.Length}");
        return (wrong, $"{pages} pages, {pointers.Count} pointers, {content} parts, {relocations} relocations, {methods} methods");
    }

    private static ulong? Range(Mach image, string name)
    {
        if (!name.StartsWith("section$", StringComparison.Ordinal))
            return null;
        var words = name.Split('$');
        var section = image.Find(words[2], words[3]);
        return section.Address + (words[1] == "end" ? section.Size : 0);
    }

    // Место команды в файле. Переход мимо кода — ошибка, которую и ищут, а не повод остановиться.
    private static long Code(Mach image, ulong address) => image.Segments.Any(s => s.Name == "__TEXT" && address >= s.Address && address + 8 <= s.Address + s.File) ? image.At(address) : -1;

    // Куда ведёт заглушка из трёх команд или из одного перехода.
    private static ulong Follow(Mach image, ulong stub)
    {
        var at = Code(image, stub);
        if (at < 0)
            return 0;
        uint first = image.U32(at), second = image.U32(at + 4);
        if ((first & 0xfc000000) == 0x14000000)
            return stub + (ulong)((long)((int)(first << 6) >> 6) * 4);
        if ((first & 0x9f000000) != 0x90000000)
            return 0;
        return (stub & ~0xfffUL) + (ulong)((long)(int)((first >> 5 & 0x7ffff) << 2 | first >> 29 & 3) << 43 >> 31) + (second >> 10 & 0xfff);
    }

    // Функция другой библиотеки: переход, потом заглушка компоновщика adrp, ldr, br через таблицу адресов.
    private static bool Stub(Mach image, ulong address, Dictionary<string, ulong> imports, string name, Dictionary<ulong, ulong> pointers)
    {
        for (var hop = 0; hop < 3; hop++)
        {
            var at = Code(image, address);
            if (at < 0)
                return false;
            uint first = image.U32(at), second = image.U32(at + 4);
            if ((first & 0x9f000000) == 0x90000000 && (second & 0xffc00000) == 0xf9400000)
            {
                var slot = (address & ~0xfffUL) + (ulong)((long)(int)((first >> 5 & 0x7ffff) << 2 | first >> 29 & 3) << 43 >> 31) + (second >> 10 & 0xfff) * 8;
                return pointers.TryGetValue(slot, out var value) && imports.TryGetValue(name, out var number) && value == number;
            }
            address = Follow(image, address);
        }
        return false;
    }

    /// <summary>Хеш каждой страницы в подписи должен совпасть с содержимым: ядро убивает программу на первой же странице, где это не так.</summary>
    private static int Signature(Mach image, Action<string, string> say)
    {
        var command = image.Commands[0x1d];
        int start = (int)image.U32(command + 8), size = (int)image.U32(command + 12);
        if (start + size != image.Bytes.Length || start % 16 != 0 || image.Big(start) != 0xfade0cc0)
            say("signature", "место подписи");
        var directory = -1;
        for (var i = 0; i < image.Big(start + 8); i++)
            if (image.Big(start + 12 + i * 8) == 0)
                directory = start + (int)image.Big(start + 16 + i * 8);
        if (directory < 0 || image.Big(directory) != 0xfade0c02)
        {
            say("signature", "нет описания кода");
            return 0;
        }
        int hashes = directory + (int)image.Big(directory + 16), count = (int)image.Big(directory + 28), limit = (int)image.Big(directory + 32), page = 1 << image.Bytes[directory + 39];
        if (limit != start || count != (limit + page - 1) / page || (image.Big(directory + 12) & 2) == 0 || image.Bytes[directory + 36] != 32 || image.Bytes[directory + 37] != 2)
            say("signature", "описание кода");
        Parallel.For(0, count, i =>
        {
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(image.Bytes.AsSpan(i * page, Math.Min(page, limit - i * page)), hash);
            if (!hash.SequenceEqual(image.Bytes.AsSpan(hashes + i * 32, 32)))
                say("page hash", $"страница {i}");
        });
        return count;
    }

    private static Dictionary<string, ulong> Imports(Mach image)
    {
        var start = image.U32(image.Commands[0x80000034] + 8);
        uint table = start + image.U32(start + 8), names = start + image.U32(start + 12), count = image.U32(start + 16);
        var result = new Dictionary<string, ulong>();
        for (uint i = 0; i < count; i++)
        {
            long name = names + (image.U32(table + i * 4) >> 9), end = name;
            while (image.Bytes[end] != 0)
                end++;
            result.TryAdd(Encoding.UTF8.GetString(image.Bytes, (int)name, (int)(end - name)), 1UL << 63 | i);
        }
        return result;
    }

    /// <summary>Проходит цепочки указателей, как dyld. Адрес места — адрес цели или номер внешнего имени со старшим битом.</summary>
    private static Dictionary<ulong, ulong> Chains(Mach image, Action<string, string> say)
    {
        var start = image.U32(image.Commands[0x80000034] + 8);
        long images = start + image.U32(start + 4);
        var found = new Dictionary<ulong, ulong>();
        ulong low = image.Segments.First(s => s.File > 0).Address, high = image.Segments.Max(s => s.Address + s.Size);
        for (var i = 0; i < image.U32(images); i++)
        {
            var offset = image.U32(images + 4 + i * 4);
            if (offset == 0)
                continue;
            var segment = images + offset;
            int page = image.U16(segment + 4), format = image.U16(segment + 6);
            for (var k = 0; k < image.U16(segment + 20); k++)
            {
                var first = image.U16(segment + 22 + k * 2);
                if (first == 0xffff)
                    continue;
                for (var place = image.Segments[i].Address + (ulong)k * (ulong)page + first; ;)
                {
                    var value = image.U64(image.At(place));
                    var target = value >> 63 != 0 ? 1UL << 63 | value & 0xffffff : (value & 0xfffffffff) + (format == 6 ? low : 0);
                    if (value >> 63 == 0 && (target < low || target >= high))
                        say("pointer", $"{place:x} ведёт в {target:x}");
                    if (!found.TryAdd(place, target))
                        say("pointer", $"{place:x} в двух цепочках");
                    var next = value >> 51 & 0xfff;
                    if (next == 0)
                        break;
                    place += next * 4;
                    if ((place - image.Segments[i].Address) / (ulong)page != (ulong)k)
                        say("pointer", $"цепочка вышла за страницу {k}");
                }
            }
        }
        // Готовый адрес вне цепочек dyld не сдвинет. Пара единиц похожа на адрес заголовка программы, поэтому он не в счёт. Наши места сверяются по объектным файлам.
        foreach (var section in image.Sections.Where(s => s.Segment.StartsWith("__DATA", StringComparison.Ordinal) && !s.Zero && s.Name is not ("__ilc_data" or "__frozenobj")))
        {
            for (var address = section.Address + 7 & ~7UL; address + 8 <= section.Address + section.Size; address += 8)
            {
                var value = image.U64(image.At(address)) & ~(0xfffUL << 51);
                if (value >= low + 0x4000 && value < high && !found.ContainsKey(address))
                    say("missed pointer", $"{address:x} в {section.Name}");
            }
        }
        return found;
    }

    /// <summary>Ищет описание кадра, как libunwind: указатель, страница, список данных исключений, а для DWARF — запись __eh_frame.</summary>
    private sealed class Unwind
    {
        private readonly Mach _image;
        private readonly Action<string, string> _say;
        private readonly long _start;
        private readonly uint[] _index;
        private readonly Section _frames;

        public Unwind(Mach image, Action<string, string> say)
        {
            (_image, _say, _frames) = (image, say, image.Find("__TEXT", "__eh_frame"));
            _start = image.Find("__TEXT", "__unwind_info").Offset;
            _index = [.. Enumerable.Range(0, (int)image.U32(_start + 24)).Select(i => image.U32(_start + image.U32(_start + 20) + i * 12))];
            for (var i = 1; i < _index.Length; i++)
                if (_index[i] < _index[i - 1])
                    say("unwind", $"указатель не по порядку, строка {i}");
        }

        /// <summary>Строка указателя, начало метода и описание для адреса, или null.</summary>
        private (long Row, uint Start, uint Encoding)? Find(uint target)
        {
            int a = 0, b = _index.Length - 1;
            while (a < b)
            {
                var middle = (a + b + 1) / 2;
                if (_index[middle] <= target)
                    a = middle;
                else
                    b = middle - 1;
            }
            var row = _start + _image.U32(_start + 20) + a * 12;
            var page = _image.U32(row + 4);
            if (page == 0)
                return null;
            if (_image.U32(_start + page) != 2)
                throw new Refusal($"неизвестный вид страницы __unwind_info для {target:x}");
            long entries = _start + page + _image.U16(_start + page + 4);
            (a, b) = (0, _image.U16(_start + page + 6) - 1);
            while (a < b)
            {
                var middle = (a + b + 1) / 2;
                if (_image.U32(entries + middle * 8) <= target)
                    a = middle;
                else
                    b = middle - 1;
            }
            return (row, _image.U32(entries + a * 8), _image.U32(entries + a * 8 + 4));
        }

        /// <summary>Заглушка далёкого перехода лежит между методами и ни одному из них не принадлежит.</summary>
        public void ExpectNobody(ulong address)
        {
            var low = _image.Segments.First(s => s.File > 0).Address;
            if (Find((uint)(address - low)) is var (_, at, found) && found != 0)
                _say("unwind", $"заглушка {address:x} считается частью метода {at + low:x}");
        }

        public void Expect(ulong function, uint length, uint encoding, ulong? lsda)
        {
            var low = _image.Segments.First(s => s.File > 0).Address;
            // Начало, середина и конец метода должны находить одно и то же.
            foreach (var pc in new[] { function, function + (length / 2 & ~3u), function + length - 4 })
            {
                if (Find((uint)(pc - low)) is not var (row, at, found))
                {
                    _say("unwind", $"нет описания для {pc:x}");
                    return;
                }
                var dwarf = (encoding & 0x0f000000) == 0x03000000;
                if (at != (uint)(function - low) || (dwarf ? found & 0xff000000 : found) != (dwarf ? encoding & 0xff000000 : encoding))
                {
                    _say("unwind", $"{pc:x}: {found:x} от {at:x}, а нужно {encoding:x} от {function - low:x}");
                    return;
                }
                if (dwarf)
                {
                    // Адрес метода в записи — расстояние от самого поля, 4 байта.
                    var record = (long)_frames.Offset + (found & 0xffffff);
                    if ((long)(_frames.Address + (found & 0xffffff) + 8) + (int)_image.U32(record + 8) != (long)function)
                        _say("frame", $"{function:x}: запись {found & 0xffffff:x} не о нём");
                    return;
                }
                if ((encoding & 0x40000000) == 0)
                    continue;
                long list = _start + _image.U32(row + 8);
                int a = 0, b = (int)(_image.U32(row + 20) - _image.U32(row + 8)) / 8 - 1;
                while (a < b)
                {
                    var middle = (a + b + 1) / 2;
                    if (_image.U32(list + middle * 8) <= at)
                        a = middle;
                    else
                        b = middle - 1;
                }
                var data = b >= 0 && _image.U32(list + a * 8) == at ? _image.U32(list + a * 8 + 4) : 0;
                if (lsda == null || data + low != lsda)
                {
                    _say("exception data", $"{function:x}: {data + low:x} вместо {lsda:x}");
                    return;
                }
            }
        }
    }
}
