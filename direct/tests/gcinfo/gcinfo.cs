#!/usr/bin/env dotnet
// Проверка записи GC info.
//   dotnet run --file direct/tests/gcinfo/gcinfo.cs                    случайные методы: записали, прочли, сверили
//   dotnet run --file direct/tests/gcinfo/gcinfo.cs -- <файлы>         и записи RyuJIT из готовых файлов NativeAOT:
//                                                                      прочли, записали заново, сверили байты и смысл
//   dotnet run --file direct/tests/gcinfo/gcinfo.cs -- speed <файл>    скорость на методах этого файла
#:property AllowUnsafeBlocks=true
#:property LangVersion=preview
#:property PublishAot=false
#:property Nullable=disable
#:property NoWarn=CS0649
#:include ../../compiler/Jit/Asm/Operands.cs
#:include ../../compiler/Jit/Gc/GcInfoEncoder.cs
#:include ../../compiler/Jit/Gc/GcInfoDecoder.cs
#:include ../lib/ManagedImage.cs

using System.Diagnostics;

using Sfah.Direct;
using Sfah.Direct.Tests;

if (args.Length == 2 && args[0] == "speed")
    return Speed(args[1]);

int bad = Synthetic();
foreach (string path in args)
    bad += Real(path);
Console.WriteLine(bad == 0 ? "gcinfo: всё сходится" : $"gcinfo: расхождений {bad}");
return bad == 0 ? 0 : 1;

static int Real(string path)
{
    var image = new ManagedImage(path);
    var encoder = new GcInfoEncoder();
    int methods = 0, same = 0, bad = 0, sites = 0, ranged = 0, manyRanges = 0, manyChunks = 0;
    int indirect = 0, runs = 0, swapped = 0, context = 0, reverse = 0, leaf = 0, cookies = 0, pinned = 0, untracked = 0;
    long theirs = 0, ours = 0;
    foreach (Body body in image.Bodies)
    {
        if (body.GcInfo == 0)
            continue;
        methods++;
        string problem = null;
        GcInfoFacts facts = null;
        try
        {
            var blob = image.At(body.GcInfo, 1 << 20);
            facts = GcInfoDecoder.Decode(blob);
            foreach (var (offset, _) in facts.SafePoints)
            {
                // Перед точкой возврата обязан стоять call: E8 rel32 или FF /2
                var code = image.At(body.Start + (ulong)offset - 7, 7);
                bool call = code[2] == 0xE8;
                for (int i = 0; i < 6 && !call; i++)
                    call = code[i] == 0xFF && (code[i + 1] >> 3 & 7) == 2;
                if (!call)
                    problem ??= $"перед точкой {offset:x} нет call";
            }
            sites += facts.SafePoints.Count;

            string before = facts.ToString();
            var again = facts.Encode(encoder);
            theirs += facts.Size;
            ours += again.Length;
            string after = GcInfoDecoder.Decode(again).ToString();
            if (before != after)
                problem ??= $"смысл другой:\n{before}---\n{after}";
            // Хвост из нулей, который чтению не нужен, в Size не входит, поэтому сверяем по нашей длине
            if (again.Length >= facts.Size && blob.StartsWith(again))
                same++;
            else if (!facts.Indirect)
                problem ??= $"байты другие, хотя ссылок на множества нет:\n{Convert.ToHexString(blob[..facts.Size])}\n{Convert.ToHexString(again)}\n{before}";
        }
        catch (Exception e)
        {
            problem = e.ToString();
        }
        if (problem != null)
        {
            if (++bad <= 5)
                Console.WriteLine($"{body.Start:x}: {problem}");
            continue;
        }
        if (facts.Ranges.Count > 0) ranged++;
        if (facts.Ranges.Count > 1) manyRanges++;
        if (facts.Ranges.Sum(r => r.Length) > 64) manyChunks++;
        if (facts.Indirect) indirect++;
        if (facts.Runs) runs++;
        if (facts.SwappedRuns) swapped++;
        if (facts.ContextKind != 0) context++;
        if (facts.ReversePInvokeSlot != GcInfoEncoder.NoSlot) reverse++;
        if (facts.GsCookieSlot != GcInfoEncoder.NoSlot) cookies++;
        if (facts.ReportOnlyLeaf) leaf++;
        if (facts.Slots.Any(s => (s.Flags & GcSlotFlags.Pinned) != 0)) pinned++;
        if (facts.Slots.Any(s => (s.Flags & GcSlotFlags.Untracked) != 0)) untracked++;
    }
    Console.WriteLine($"{Path.GetFileName(path)}: методов {methods}, байты те же у {same}, расхождений {bad}; байтов у RyuJIT {theirs}, у нас {ours}");
    Console.WriteLine($"  точек вызова {sites}; с участками {ranged}, из них участков больше одного {manyRanges}, длиннее 64 байтов {manyChunks}");
    Console.WriteLine($"  ссылки на множества {indirect}, серии {runs}, обратные серии {swapped}, контекст {context}, обратный P/Invoke {reverse}, "
        + $"cookie {cookies}, только верхний кадр {leaf}, закреплённые {pinned}, без слежения {untracked}");
    return bad;
}

static int Synthetic()
{
    var random = new Random(20261228);
    var encoder = new GcInfoEncoder();
    int bad = 0, indirect = 0, swapped = 0, ranged = 0;
    const int Count = 60000;
    for (int n = 0; n < Count; n++)
    {
        var f = new GcInfoFacts { CodeLength = 2 + (int)Math.Pow(2, random.NextDouble() * (n % 100 == 0 ? 20 : 12)) };
        if (random.Next(2) == 0)
            f.FrameRegister = random.Next(4) == 0 ? random.Next(16) : 5;
        if (random.Next(8) == 0)
        {
            f.ContextKind = (GcContextKind)random.Next(1, 4);
            f.ContextSlot = 8 * random.Next(-1000, 1000);
            f.PrologEnd = random.Next(1, f.CodeLength);
        }
        if (random.Next(8) == 0)
        {
            f.GsCookieSlot = 8 * random.Next(-100000, 10);
            f.PrologEnd = random.Next(1, f.CodeLength);
            f.EpilogStart = random.Next(f.PrologEnd, f.CodeLength + 1);
        }
        if (random.Next(8) == 0)
            f.ReversePInvokeSlot = 8 * random.Next(-40, 40);
        f.ReportOnlyLeaf = random.Next(4) == 0;

        // Места: без повторов, вразброс
        int wanted = random.Next(10) switch { 0 => 0, 1 => random.Next(300), 2 => random.Next(64, 130), _ => random.Next(12) };
        var tracked = new List<GcInfoFacts.Slot>();
        var free = new List<GcInfoFacts.Slot>();
        var seen = new HashSet<(int, GcStackBase, int, GcSlotFlags)>();
        for (int i = 0; i < wanted; i++)
        {
            var slot = new GcInfoFacts.Slot { Register = -1, Flags = random.Next(3) == 0 ? (GcSlotFlags)random.Next(4) : 0 };
            if (random.Next(4) == 0)
            {
                slot.Register = random.Next(16);
                if (slot.Register == 4)
                    continue;
            }
            else
            {
                slot.Base = (GcStackBase)random.Next(f.FrameRegister < 0 ? 2 : 3);
                slot.Offset = 8 * random.Next(-200, 200) * (random.Next(50) == 0 ? 10000 : 1);
                if (random.Next(5) == 0)
                    slot.Flags |= GcSlotFlags.Untracked;
            }
            if (seen.Add((slot.Register, slot.Base, slot.Offset, slot.Flags)))
                ((slot.Flags & GcSlotFlags.Untracked) != 0 ? free : tracked).Add(slot);
        }
        f.Slots.AddRange(tracked);
        f.Slots.AddRange(free);
        f.TrackedSlots = tracked.Count;

        int mode = random.Next(3);
        if (mode == 0)
        {
            var sets = new List<int[]>();
            int offset = 0;
            while ((offset += random.Next(1, 40)) < f.CodeLength && f.SafePoints.Count < 3000)
            {
                if (sets.Count == 0 || random.Next(3) == 0)
                {
                    double density = random.NextDouble();
                    var set = new List<int>();
                    bool live = random.NextDouble() < density;
                    for (int i = 0; i < tracked.Count; i++)
                    {
                        // Сериями: так же расположены места в настоящих методах
                        if (random.Next(n % 2 == 0 ? 2 : 30) == 0)
                            live = random.NextDouble() < density;
                        if (live)
                            set.Add(i);
                    }
                    sets.Add(set.ToArray());
                }
                f.SafePoints.Add((offset, sets[random.Next(Math.Max(0, sets.Count - 6), sets.Count)]));
            }
        }
        else if (mode == 1)
        {
            ranged++;
            int at = random.Next(20);
            while (at < f.CodeLength && f.Ranges.Count < 20)
            {
                int length = random.Next(1, 1 + Math.Min(f.CodeLength - at, random.Next(5) == 0 ? 100000 : 200));
                f.Ranges.Add((at, length));
                at += length + random.Next(1, 100);
            }
            if (f.Ranges.Count == 0)
                f.Ranges.Add((0, f.CodeLength));
            if (tracked.Count > 0)
            {
                int changes = random.Next(4) == 0 ? 0 : random.Next(200);
                for (int i = 0; i < changes; i++)
                    f.Changes.Add((random.Next(f.CodeLength), random.Next(tracked.Count), random.Next(2) == 0));
            }
        }
        bool slim = f.FrameRegister is -1 or 5 && f.ContextKind == 0 && f.GsCookieSlot == GcInfoEncoder.NoSlot
            && f.ReversePInvokeSlot == GcInfoEncoder.NoSlot && !f.ReportOnlyLeaf && f.Ranges.Count == 0;
        if (!slim)
            f.OutgoingArea = 8 * random.Next(100);

        GcInfoFacts got;
        string problem = null;
        try
        {
            var blob = f.Encode(encoder);
            // Мусор после записи не должен ничего менять, а прочитанный размер — совпасть с записанным
            var padded = new byte[blob.Length + 16];
            padded.AsSpan().Fill(0xFF);
            blob.CopyTo(padded);
            got = GcInfoDecoder.Decode(padded);
            if (got.Size > blob.Length)
                problem = $"прочитано {got.Size} байтов из {blob.Length}";
            if (Normal(f) != Normal(got))
                problem = $"смысл другой:\n{Normal(f)}---\n{Normal(got)}";
            indirect += got.Indirect ? 1 : 0;
            swapped += got.SwappedRuns ? 1 : 0;
        }
        catch (Exception e)
        {
            problem = e.ToString();
        }
        if (problem != null && ++bad <= 3)
            Console.WriteLine($"случай {n}: {problem}");
    }
    Console.WriteLine($"случайных методов {Count}: с участками {ranged}, со ссылками на множества {indirect}, с обратными сериями {swapped}");
    return bad;
}

// Вид, не зависящий от порядка мест: что живо в каждой точке, а для участков — на каждом отрезке между изменениями
static string Normal(GcInfoFacts f)
{
    var text = new System.Text.StringBuilder();
    text.Append($"{f.CodeLength} {f.FrameRegister} {f.OutgoingArea} {f.ContextKind} {f.ContextSlot} {f.ReversePInvokeSlot} {f.GsCookieSlot} {f.ReportOnlyLeaf}");
    if (f.ContextKind != 0 || f.GsCookieSlot != GcInfoEncoder.NoSlot) text.Append($" prolog {f.PrologEnd}");
    if (f.GsCookieSlot != GcInfoEncoder.NoSlot) text.Append($" epilog {f.EpilogStart}");
    text.Append("\n~ ").AppendJoin(' ', f.Slots.Skip(f.TrackedSlots).Select(s => s.ToString()).Order(StringComparer.Ordinal)).Append('\n');
    foreach (var (offset, live) in f.SafePoints)
        text.Append($"{offset:x}: ").AppendJoin(' ', live.Select(s => f.Slots[s].ToString()).Order(StringComparer.Ordinal)).Append('\n');

    var state = new SortedSet<string>(StringComparer.Ordinal);
    var changes = f.Changes.Select((c, i) => (c.Offset, c.Slot, c.Live, Order: i)).OrderBy(c => c.Offset).ThenBy(c => c.Order).ToList();
    int next = 0;
    foreach (var (start, length) in f.Ranges)
    {
        text.Append($"{start:x}+{length:x}\n");
        void Apply(int until)
        {
            for (; next < changes.Count && changes[next].Offset <= until; next++)
            {
                if (changes[next].Live)
                    state.Add(f.Slots[changes[next].Slot].ToString());
                else
                    state.Remove(f.Slots[changes[next].Slot].ToString());
            }
        }
        string last = null;
        for (int at = start; at < start + length;)
        {
            Apply(at);
            string now = string.Join(' ', state);
            if (now != last)
                text.Append($"  {at:x}: {now}\n");
            last = now;
            at = next < changes.Count ? changes[next].Offset : start + length;
        }
    }
    return text.ToString();
}

static int Speed(string path)
{
    var image = new ManagedImage(path);
    var all = image.Bodies.Where(b => b.GcInfo != 0).Select(b => GcInfoDecoder.Decode(image.At(b.GcInfo, 1 << 20))).ToList();
    var encoder = new GcInfoEncoder();
    // Множества заранее, чтобы мерить только запись
    var ready = all.Select(f => (Facts: f, Sites: f.SafePoints.Select(s =>
    {
        var set = new ulong[(f.Slots.Count + 63) / 64];
        foreach (int slot in s.Live)
            set[slot / 64] |= 1ul << slot;
        return (s.Offset, set);
    }).ToArray(), Slots: f.Slots.ToArray(), Changes: f.Changes.ToArray(), Ranges: f.Ranges.ToArray())).ToArray();
    for (int round = 0; round < 5; round++)
    {
        long allocated = GC.GetAllocatedBytesForCurrentThread(), bytes = 0;
        var watch = Stopwatch.StartNew();
        foreach (var (f, sites, slots, changes, ranges) in ready)
        {
            encoder.Reset(f.CodeLength);
            encoder.FrameRegister = f.FrameRegister;
            encoder.OutgoingArea = f.OutgoingArea;
            encoder.ContextSlot = f.ContextSlot;
            encoder.ContextKind = f.ContextKind;
            encoder.ReversePInvokeSlot = f.ReversePInvokeSlot;
            encoder.GsCookieSlot = f.GsCookieSlot;
            encoder.PrologEnd = f.PrologEnd;
            encoder.EpilogStart = f.EpilogStart;
            encoder.ReportOnlyLeaf = f.ReportOnlyLeaf;
            foreach (ref readonly var slot in slots.AsSpan())
            {
                if (slot.Register >= 0)
                    encoder.Register((Reg)slot.Register, slot.Flags);
                else
                    encoder.Stack(slot.Base, slot.Offset, slot.Flags);
            }
            foreach (var (offset, live) in sites)
                encoder.SafePoint(offset, live);
            foreach (var (start, length) in ranges)
                encoder.Range(start, length);
            foreach (var (offset, slot, live) in changes)
                encoder.SetLive(offset, slot, live);
            bytes += encoder.Finish().Length;
        }
        double seconds = watch.Elapsed.TotalSeconds;
        Console.WriteLine($"{ready.Length / seconds / 1e6:F2} млн методов/с, {bytes} байтов, выделено {GC.GetAllocatedBytesForCurrentThread() - allocated} байт");
    }
    return 0;
}
