#!/usr/bin/env dotnet
// Проверка сведений для сборщика мусора по записям SFAH_DIRECT_TRACE, без кода генератора.
// В каждой точке, где поток может остановить сборка, она считается случившейся: ссылка, место которой не названо сборщику, с этого
// момента указывает на старое место объекта. Прочитать такую ссылку или назвать её сборщику позже — ошибка. Так находится то,
// на чём программа падает раз в тысячу запусков.
//   dotnet run --file direct/tests/trace/gc.cs -- check <папка записей>
//   dotnet run --file direct/tests/trace/gc.cs -- planted <папка записей>    убрать у сборщика по одной нужной ссылке: проверка должна это заметить
#:property LangVersion=preview
#:include ../../lib/Direct.cs

using System.Collections.Concurrent;
using System.Text.Json;

return Host.Script(() =>
{
    if (args is not [("check" or "planted") and var what, var folder])
        throw new Refusal("нужно: check <папка> или planted <папка>");
    string[] files = Directory.Exists(folder) ? [.. Directory.GetFiles(folder, "*.json").Order(StringComparer.Ordinal)] : [];
    if (files.Length == 0)
        throw new Refusal($"в {folder} нет записей");
    var wrong = new ConcurrentBag<string>();
    var doubts = new ConcurrentBag<string>();
    long points = 0, planted = 0, noticed = 0;
    Parallel.ForEach(files, file =>
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(file));
        var method = new GcMethod(document.RootElement);
        method.Run(null);
        Interlocked.Add(ref points, method.Points);
        foreach (string error in method.Errors.Distinct())
            wrong.Add($"{Path.GetFileName(file)}: {error}");
        foreach (string doubt in method.Doubts.Distinct())
            doubts.Add($"{Path.GetFileName(file)}: {doubt}");
        if (what == "planted" && method.Errors.Count == 0 && method.Needed is { } needed)
        {
            Interlocked.Increment(ref planted);
            var spoiled = new GcMethod(document.RootElement);
            spoiled.Run(needed);
            if (spoiled.Errors.Count > 0)
                Interlocked.Increment(ref noticed);
        }
    });
    Console.WriteLine($"проверено методов {files.Length}, точек остановки {points}; ошибок {wrong.Count}, сомнений {doubts.Count}{(what == "planted" ? $"; испорчено {planted}, замечено {noticed}" : "")}");
    foreach (var kind in wrong.GroupBy(line => new System.Text.RegularExpressions.Regex("[0-9]+").Replace(line[(line.IndexOf(": ", StringComparison.Ordinal) + 2)..], "N")).OrderByDescending(g => g.Count()).Take(20))
        Console.WriteLine($"  {kind.Count(),6} в {kind.Select(line => line.Split(": ")[0]).Distinct().Count()} методах: {kind.Key}, например {kind.Min(StringComparer.Ordinal)}");
    foreach (string line in wrong.Order(StringComparer.Ordinal).Take(20))
        Console.WriteLine("  " + line);
    foreach (string line in doubts.Order(StringComparer.Ordinal).Take(20))
        Console.WriteLine("  сомнение: " + line);
    if (!wrong.IsEmpty || planted != noticed)
        throw new Refusal("сведения для сборщика мусора не сходятся с кодом");
});

/// <summary>Один метод: что лежит в каждом месте перед каждой машинной инструкцией и видел ли это сборщик.</summary>
internal sealed class GcMethod
{
    // Derived: целое, вычисленное из ссылки. Сборщику его не назвать, поэтому пережить сборку оно не должно.
    // Free: ссылка, сделанная из целого (стек, закреплённая память), её можно и назвать, и пропустить.
    private enum Kind { None, Ref, ByRef, Derived, Free }

    // At, Loc: последняя точка, в которой ссылку видел сборщик, а у пропущенной — точка, где её не назвали, и её место там.
    private readonly record struct Held(int Value, bool Stale, int At = 0, int Loc = 0, bool Unpinned = false);
    private readonly record struct Move(int From, int Leaf, int To);
    private readonly record struct Machine(int At, int Size, string From, Move? Step);

    private sealed class Ins
    {
        public int Id, Def = -1, High, Ret = -1, RetHi = -1, Var = -1;
        public string Op = "", Ty = "";
        public bool Folded, NoGc, Jump, Cont;
        public List<int> Operands = [];
        public List<(int Value, int Loc)> Uses = [];
        public int[] Kill = [];
        public List<Machine> Code = [];
        public List<Move> Start = [];
    }

    private sealed class Block
    {
        public int Id;
        public bool Root;
        public int[] Succ = [];
        public List<Ins> Ins = [];
    }

    private readonly Dictionary<int, Block> _blocks = [];
    private readonly Dictionary<int, Ins> _ins = [];
    private readonly Dictionary<int, Kind> _kinds = [];
    private readonly byte[] _bytes;

    // Точка остановки: номер места у сборщика -> внутренняя ли ссылка.
    private readonly SortedDictionary<int, Dictionary<int, bool>> _points = [];
    private readonly HashSet<int> _calls = [];

    public readonly List<string> Errors = [], Doubts = [];
    public int Points => _points.Count;

    /// <summary>Место и точка, без которых проверка обязана найти ошибку.</summary>
    public (int At, int Loc)? Needed;

    private static int Int(JsonElement e, string name, int missing) => e.TryGetProperty(name, out JsonElement v) ? v.GetInt32() : missing;
    private static int[] Ints(JsonElement e, string name) => e.TryGetProperty(name, out JsonElement v) ? [.. v.EnumerateArray().Select(x => x.GetInt32())] : [];
    private static bool Has(JsonElement e, string name) => e.TryGetProperty(name, out _);

    public GcMethod(JsonElement root)
    {
        JsonElement stages = root.GetProperty("stages"), last = stages[stages.GetArrayLength() - 1];
        if (last.TryGetProperty("same", out JsonElement same))
            last = stages.EnumerateArray().First(stage => stage.GetProperty("name").GetString() == same.GetString());
        foreach (JsonElement b in last.GetProperty("ir").GetProperty("blocks").EnumerateArray())
        {
            var block = new Block { Id = Int(b, "id", -1), Succ = Ints(b, "succ"), Root = Has(b, "entry") || Has(b, "reloads") || Int(b, "id", -1) == 0 };
            _blocks.Add(block.Id, block);
            foreach (JsonElement i in b.GetProperty("ins").EnumerateArray())
            {
                var ins = new Ins { Id = Int(i, "id", 0), Op = i.GetProperty("op").GetString()!, Ty = i.TryGetProperty("ty", out JsonElement ty) ? ty.GetString()! : "" };
                ins.Var = Int(i, "var", -1);
                ins.Folded = i.TryGetProperty("flags", out JsonElement flags) && flags.EnumerateArray().Any(f => f.GetString() == "Folded");
                foreach (string name in (string[])["a", "b", "c"])
                {
                    if (i.TryGetProperty(name, out JsonElement value))
                        ins.Operands.Add(value.GetInt32());
                }
                if (ins.Op == "RetHi")
                    (ins.High, ins.Cont) = (ins.Operands[0], Int(i, "imm", 0) == 1);
                if (i.TryGetProperty("phi", out JsonElement phi))
                    ins.Operands.AddRange(phi.EnumerateArray().Select(pair => pair[1].GetInt32()));
                if (i.TryGetProperty("call", out JsonElement call))
                    (ins.NoGc, ins.Jump, ins.Ret, ins.RetHi) = (Has(call, "noGc"), Has(call, "jump"), Int(call, "ret", -1), Int(call, "retHi", -1));
                _ins.Add(ins.Id, ins);
                block.Ins.Add(ins);
            }
        }
        JsonElement allocation = root.GetProperty("allocation");
        foreach (JsonElement a in allocation.GetProperty("ins").EnumerateArray())
        {
            Ins i = _ins[Int(a, "id", 0)];
            i.Def = Int(a, "def", -1);
            i.Kill = Ints(a, "kill");
            if (a.TryGetProperty("uses", out JsonElement uses))
                i.Uses = [.. uses.EnumerateArray().Select(u => (Int(u, "value", 0), Int(u, "loc", -1)))];
        }
        // Пришедшее в метод пролог сразу разносит по местам: в записи кода это не привязано к инструкции.
        foreach (JsonElement group in allocation.GetProperty("moves").EnumerateArray().Where(g => g.GetProperty("when").GetString() == "after"))
        {
            if (_ins[Int(group, "ins", 0)] is { Op: "Param" or "CatchArg" } arrived)
                arrived.Start.AddRange(group.GetProperty("list").EnumerateArray().Select(m => new Move(Int(m, "from", -1), Int(m, "leaf", 0), Int(m, "to", -1))));
        }
        JsonElement code = root.GetProperty("code");
        _bytes = Convert.FromHexString(code.GetProperty("bytes").GetString()!);
        foreach (JsonElement m in code.GetProperty("ins").EnumerateArray())
        {
            int at = Int(m, "at", 0), size = Int(m, "size", 0);
            Move? step = m.TryGetProperty("step", out JsonElement s) ? new Move(Int(s, "from", -1), Int(s, "leaf", 0), Int(s, "to", -1)) : null;
            if (m.TryGetProperty("ir", out JsonElement ir))
                _ins[ir.GetInt32()].Code.Add(new Machine(at, size, m.GetProperty("from").GetString()!, step));
        }
        ReadPoints(root);
        // Вид значения. Phi и арифметика наследуют происхождение, поэтому до неподвижной точки.
        foreach (Ins i in _ins.Values)
            _kinds[i.Id] = i.Ty switch { "Ref" => Kind.Ref, "ByRef" => i.Op == "Mov" && _ins[i.Operands[0]].Ty == "I64" || i.Op == "LocAlloc" ? Kind.Free : Kind.ByRef, _ => Kind.None };
        // Целое, которое станет ссылкой без единой инструкции: обе лежат в одном месте.
        foreach (Ins i in _ins.Values.Where(i => i.Op == "Mov" && _kinds[i.Id] is not Kind.None && _kinds[i.Operands[0]] == Kind.None).ToArray())
            _kinds[i.Operands[0]] = Kind.Free;
        // Разность двух адресов — расстояние, а не адрес: сборка его не портит. Арифметика над указателями не из кучи — тоже не из кучи.
        // То и другое меняет происхождение зависимых значений, поэтому выводится заново, пока не перестанет меняться.
        var distances = new HashSet<int>();
        Ins[] derived = [.. _ins.Values.Where(i => _kinds[i.Id] == Kind.None && i.Ty == "I64" && i.Op is ("Add" or "Sub" or "Mov" or "Lea" or "Phi" or "Select" or "Bits"))];
        bool Address(int o) => o != 0 && _ins[o].Op is not ("SymAddr" or "LclAddr") && _kinds[o] is not (Kind.None or Kind.Free);
        for (int found = -1; found != distances.Count + _kinds.Values.Count(k => k == Kind.Free);)
        {
            found = distances.Count + _kinds.Values.Count(k => k == Kind.Free);
            foreach (Ins i in derived)
                _kinds[i.Id] = Kind.None;
            for (bool more = true; more;)
            {
                more = false;
                foreach (Ins i in derived)
                {
                    if (_kinds[i.Id] == Kind.None && !distances.Contains(i.Id) && i.Operands.Any(Address))
                    {
                        _kinds[i.Id] = Kind.Derived;
                        more = true;
                    }
                }
            }
            distances.UnionWith(derived.Where(i => i.Op == "Sub" && i.Operands.Count == 2 && i.Operands.All(Address)).Select(i => i.Id));
            Outside();
        }
    }

    // Внутренняя ссылка, все основания которой не из кучи: кадр, данные программы, null или указатель, сделанный из целого.
    // Наибольшая неподвижная точка: указатель, шагающий по циклу, ссылается сам на себя.
    private void Outside()
    {
        var candidates = _ins.Values.Where(i => _kinds[i.Id] == Kind.ByRef && i.Op is ("Add" or "Sub" or "Mov" or "Lea" or "Phi" or "Select")).Select(i => i.Id).ToHashSet();
        bool Harmless(int o) => o == 0 || _ins[o].Op is "Const" or "SymAddr" or "LclAddr" || _kinds[o] == Kind.Free || candidates.Contains(o) || _kinds[o] == Kind.None;
        for (int before = -1; before != candidates.Count;)
        {
            before = candidates.Count;
            candidates.RemoveWhere(id => !_ins[id].Operands.All(Harmless));
        }
        foreach (int id in candidates)
        {
            if (_ins[id].Operands.Any(o => o != 0 && _ins[o].Ty is "Ref" or "ByRef" or "I64" && (_kinds[o] == Kind.Free || _ins[o].Op is "LclAddr" or "SymAddr" || candidates.Contains(o))))
                _kinds[id] = Kind.Free;
        }
    }

    // ---------- Закреплённое (fixed) ----------

    // Содержимое закреплённой переменной кадра хранится в состоянии под номером Pin - её номер.
    private const int Pin = -1000;
    private readonly HashSet<int> _pinned = [];
    private readonly Dictionary<int, HashSet<int>> _origins = [];

    /// <summary>Ссылки, от которых посчитано значение: через сложения, приведения и Phi, но не через память.</summary>
    private HashSet<int> Origins(int value)
    {
        if (_origins.TryGetValue(value, out HashSet<int>? known))
            return known;
        var found = _origins[value] = [];
        var work = new Stack<int>([value]);
        var seen = new HashSet<int>();
        while (work.TryPop(out int id))
        {
            if (id <= 0 || !seen.Add(id))
                continue;
            if (_ins[id].Ty is "Ref" or "ByRef" && _ins[id].Op is not ("Const" or "SymAddr" or "LclAddr"))
                found.Add(id);
            if (_ins[id].Op is "Add" or "Sub" or "Mov" or "Lea" or "Phi" or "Select")
                foreach (int operand in _ins[id].Operands)
                    work.Push(operand);
        }
        return found;
    }

    private bool PinStore(Ins i, out int var)
    {
        var = i.Op == "Store" && i.Operands.Count > 0 && _ins[i.Operands[0]] is { Op: "LclAddr" } address ? address.Var : -1;
        return var >= 0 && _pinned.Contains(var);
    }

    // Слияние закреплённой переменной: на одном пути в ней null, на другом объект. Если на пути с null нет чисел из адреса этого объекта,
    // защищать там нечего, и после слияния объект считается закреплённым. Иначе ответ неизвестен.
    private Held? Unguarded(Held left, Dictionary<int, Held> leftState, Held right, Dictionary<int, Held> rightState)
    {
        bool Null(Held held) => held.Value > 0 && _ins[held.Value].Op == "Const";
        (Held real, Dictionary<int, Held> other) = Null(left) ? (right, leftState) : (left, rightState);
        if (Null(left) == Null(right) || real.Value <= 0)
            return null;
        HashSet<int> origins = Origins(real.Value);
        bool exposed = other.Any(e => e.Key > Pin && e.Value.Value > 0 && _kinds[e.Value.Value] == Kind.Derived && Origins(e.Value.Value).Overlaps(origins));
        return exposed ? null : real;
    }

    private enum Pinning { Never, Now, Elsewhere }

    // Never — метод этот объект не закрепляет; Now — закреплён здесь; Elsewhere — метод закрепляет его, но не сейчас: число из его адреса сборку не переживёт.
    private Pinning Pinned(int value, Dictionary<int, Held> state)
    {
        HashSet<int> origins = Origins(value);
        if (!_ins.Values.Any(i => PinStore(i, out _) && Origins(i.Operands[^1]).Overlaps(origins)))
            return Pinning.Never;
        bool unknown = false;
        foreach (int var in _pinned)
        {
            // Нет записи — на каком-то пути сюда (из обработчика) что в переменной, неизвестно.
            if (!state.TryGetValue(Pin - var, out Held pin))
            {
                unknown = true;
                continue;
            }
            if (pin.Value > 0 && Origins(pin.Value).Overlaps(origins))
                return Pinning.Now;
            unknown |= pin.Value < 0;
        }
        // Разные пути оставили в переменной разное: спорить не о чем, но и доказанным закрепление не считается.
        return unknown ? Pinning.Never : Pinning.Elsewhere;
    }

    // Копия ссылки бит в бит: назвать её сборщику — то же, что назвать саму ссылку.
    private bool Copy(int value) => _ins[value] is { Op: "Mov" } mov && (_ins[mov.Operands[0]].Ty is "Ref" or "ByRef" || _kinds[mov.Operands[0]] == Kind.Derived && Copy(mov.Operands[0]));

    private void ReadPoints(JsonElement root)
    {
        JsonElement gc = root.GetProperty("gc");
        var offsets = new Dictionary<int, int>();
        foreach (JsonElement s in root.GetProperty("allocation").GetProperty("slots").EnumerateArray())
            offsets[Int(s, "offset", 0)] = Int(s, "loc", -1);
        var slots = new List<(int Loc, bool Interior)>();
        foreach (JsonElement s in gc.GetProperty("slots").EnumerateArray())
        {
            // Постоянно называемые места — переменные кадра, их распределитель не занимает.
            int loc = Has(s, "untracked") ? -1 : s.TryGetProperty("reg", out JsonElement reg) ? reg.GetInt32() : offsets.GetValueOrDefault(Int(s, "offset", 0), -2);
            if (loc == -2)
                Errors.Add($"место {Int(s, "offset", 0)} не принадлежит распределителю");
            slots.Add((loc, Has(s, "interior")));
        }
        var pinned = gc.GetProperty("slots").EnumerateArray().Where(s => Has(s, "pinned") && Has(s, "offset")).Select(s => Int(s, "offset", 0)).ToHashSet();
        foreach (JsonElement v in root.GetProperty("frame").GetProperty("vars").EnumerateArray().Where(v => pinned.Contains(Int(v, "offset", 0))))
            _pinned.Add(Int(v, "id", -1));
        foreach (JsonElement p in gc.GetProperty("safePoints").EnumerateArray())
            _points[Int(p, "at", 0)] = Set(Ints(p, "live"));
        _partial = gc.GetProperty("ranges").GetArrayLength() == 0;
        // Участки: останавливать можно перед любой машинной инструкцией внутри.
        var changes = gc.GetProperty("changes").EnumerateArray().Select((c, k) => (At: Int(c, "at", 0), Slot: Int(c, "slot", 0), Live: Has(c, "live") && c.GetProperty("live").GetBoolean(), Order: k)).OrderBy(c => c.At).ThenBy(c => c.Order).ToArray();
        int[] starts = [.. root.GetProperty("code").GetProperty("ins").EnumerateArray().Select(m => Int(m, "at", 0))];
        foreach (JsonElement r in gc.GetProperty("ranges").EnumerateArray())
        {
            int from = Int(r, "from", 0), to = Int(r, "to", 0);
            foreach (int at in starts.Where(s => s >= from && s < to))
                _points[at] = [];
        }
        if (changes.Length > 0)
        {
            var live = new HashSet<int>();
            int next = 0;
            foreach (int at in _points.Keys.ToArray())
            {
                for (; next < changes.Length && changes[next].At <= at; next++)
                {
                    if (changes[next].Live)
                        live.Add(changes[next].Slot);
                    else
                        live.Remove(changes[next].Slot);
                }
                _points[at] = Set(live);
            }
        }
        Dictionary<int, bool> Set(IEnumerable<int> live)
        {
            var set = new Dictionary<int, bool>();
            foreach (int slot in live)
            {
                if (slots[slot].Loc >= 0 && !set.TryAdd(slots[slot].Loc, slots[slot].Interior))
                    Errors.Add($"место {slots[slot].Loc} названо дважды сразу");
            }
            return set;
        }
    }

    private bool IsCall(Machine m)
    {
        int at = m.At;
        if (_bytes[at] is >= 0x40 and <= 0x4f)
            at++;
        return _bytes[at] == 0xE8 || _bytes[at] == 0xFF && (_bytes[at + 1] >> 3 & 7) == 2;
    }

    // ---------- Проигрывание ----------

    private (int At, int Loc)? _hide;
    private HashSet<int> _seen = [];

    public void Run((int At, int Loc)? hide)
    {
        _hide = hide;
        var entry = new Dictionary<int, Dictionary<int, Held>>();
        var work = new Queue<Block>();
        foreach (Block b in _blocks.Values.Where(b => b.Root))
        {
            entry[b.Id] = [];
            work.Enqueue(b);
        }
        while (work.TryDequeue(out Block? b))
        {
            var state = new Dictionary<int, Held>(entry[b.Id]);
            Walk(b, state, false);
            if (b.Ins.Count > 0 && b.Ins[^1].Op == "CatchRet")
                continue;
            foreach (int s in b.Succ)
            {
                if (!entry.TryGetValue(s, out Dictionary<int, Held>? known))
                {
                    entry[s] = new(state);
                    work.Enqueue(_blocks[s]);
                    continue;
                }
                bool changed = false;
                foreach ((int loc, Held held) in known.ToArray())
                {
                    if (loc <= Pin && state.TryGetValue(loc, out Held pin) && pin.Value != held.Value && Unguarded(held, known, pin, state) is { } kept)
                    {
                        if (kept != held)
                        {
                            known[loc] = kept;
                            changed = true;
                        }
                    }
                    else if (!state.TryGetValue(loc, out Held other) || other.Value != held.Value)
                    {
                        // Место Phi перезапишет сам вход в блок, но устарел ли его аргумент, забывать нельзя.
                        bool stale = held.Stale || other.Stale;
                        Held merged = new(-1, stale);
                        if (held != merged)
                        {
                            known[loc] = merged;
                            changed = true;
                        }
                    }
                    else if (other.Stale && !held.Stale)
                    {
                        known[loc] = other;
                        changed = true;
                    }
                }
                if (changed)
                    work.Enqueue(_blocks[s]);
            }
        }
        foreach (Block b in _blocks.Values)
        {
            if (entry.TryGetValue(b.Id, out Dictionary<int, Held>? state))
                Walk(b, new(state), true);
        }
        if (hide == null)
        {
            foreach (int at in _points.Keys.Where(at => !_seen.Contains(at)).Take(1))
            {
                // Точки в прологе, эпилоге и у бросающих вызовов конца метода не привязаны к значениям.
                if (_points[at].Count > 0)
                    Errors.Add($"точка {at} называет места, но не у границы инструкции");
            }
        }
    }

    private void Walk(Block b, Dictionary<int, Held> state, bool check)
    {
        foreach (Ins i in b.Ins)
        {
            // Аргументы Phi уже лежат на его месте: с ними приходит и то, устарели ли они.
            if (i.Op is "Phi" && i.Def >= 0)
                state[i.Def] = new(i.Id, state.GetValueOrDefault(i.Def).Stale);
            else if (i.Op is "Param" or "CatchArg" && i.Def >= 0)
                state[i.Def] = new(i.Id, false);
        }
        foreach (Move move in b.Ins.SelectMany(i => i.Start))
            Step(move, state);
        for (int k = 0; k < b.Ins.Count; k++)
        {
            Ins i = b.Ins[k];
            int at = 0;
            // Перестановки до инструкции.
            for (; at < i.Code.Count && i.Code[at].From is "start" or "before" or "edge"; at++)
            {
                Point(i.Code[at].At, state, check);
                Step(i.Code[at].Step, state);
                if (at + 1 == i.Code.Count)
                    break;
            }
            if (i.Op is "Phi" or "Param" or "CatchArg" or "RetHi")
                continue;
            if (check && i.Jump && _pinned.Count > 0)
                Errors.Add($"Call #{i.Id}: прыжок убирает кадр вместе с закреплёнными переменными");
            while (at < i.Code.Count && i.Code[at].From is "start" or "before" or "edge")
                at++;
            bool first = true, called = false;
            // Точка перед первой инструкцией — раньше чтений: сборка здесь портит то, что она сейчас прочтёт.
            if (at < i.Code.Count && i.Code[at].From != "after")
                Point(i.Code[at].At, state, check);
            foreach ((int value, int loc) in check ? i.Uses : [])
            {
                if (_hide == null && Needed == null && state.TryGetValue(loc, out Held read) && read.At > 0 && _kinds[value] is (Kind.Ref or Kind.ByRef))
                    Needed = (read.At, read.Loc);
                if (state.TryGetValue(loc, out Held held) && held.Stale)
                    (_kinds[value] is Kind.Ref or Kind.ByRef || held.Unpinned ? Errors : Doubts).Add($"{i.Op} #{i.Id} читает из {loc} значение #{value} ({_ins[value].Op}), пропущенное сборкой мусора у {held.At} в {held.Loc}");
            }
            for (; at < i.Code.Count && i.Code[at].From is not "after"; at++)
            {
                Machine m = i.Code[at];
                if (called)
                    Point(m.At, state, check, returned: true);
                else if (!first && check && _points.ContainsKey(m.At) && _points[m.At].Count > 0)
                    Errors.Add($"{i.Op} #{i.Id}: остановка возможна посреди инструкции, у {m.At}");
                first = false;
                if (called)
                    Step(m.Step, state);
                called = false;
                // Барьеры записи — не точки остановки: в их адрес возврата может начинаться участок следующей инструкции. Массовый барьер — точка, он портит rax.
                bool barrier = i.Op == "StoreRef" || i.Op == "CopyBlk" && !i.Kill.Contains(0);
                if (IsCall(m) && (i.Op == "Call" || !barrier && _points.ContainsKey(m.At + m.Size)) && !After(i, at))
                {
                    foreach (int register in i.Kill)
                        state.Remove(register);
                    if (i.Ret >= 0)
                        state[i.Ret] = new(i.Id, false);
                    foreach ((Ins part, int from) in Parts(b, k))
                        state[from] = new(part.Id, false);
                    called = true;
                    int back = m.At + m.Size;
                    if (check && i.Op == "Call" && !i.NoGc && !i.Jump && !_points.ContainsKey(back) && back < _bytes.Length)
                        Errors.Add($"Call #{i.Id}: возврат к {back} не точка остановки");
                    // Возврат может прийтись на следующую инструкцию: её точка — это и есть он.
                    if (at + 1 >= i.Code.Count || i.Code[at + 1].From == "after")
                        Point(back, state, check, returned: true);
                }
            }
            Finish(b, k, state);
            if (PinStore(i, out int var))
                state[Pin - var] = new(i.Operands[^1], false);
            for (; at < i.Code.Count; at++)
            {
                Point(i.Code[at].At, state, check);
                Step(i.Code[at].Step, state);
            }
        }
    }

    // Последний вызов внутри инструкции и есть она сама: до него могут стоять вызовы помощников.
    private bool After(Ins i, int at) => i.Code.Skip(at + 1).TakeWhile(m => m.From != "after").Any(IsCall);

    private void Finish(Block b, int k, Dictionary<int, Held> state)
    {
        Ins i = b.Ins[k];
        bool stale = i.Op == "Call" && i.Ret >= 0 && state.TryGetValue(i.Ret, out Held r) && r.Value == i.Id && r.Stale;
        (Ins Part, bool Stale)[] parts = [.. Parts(b, k).Select(p => (p.Part, state.TryGetValue(p.From, out Held h) && h.Value == p.Part.Id && h.Stale))];
        foreach (int register in i.Kill)
            state.Remove(register);
        if (i.Def >= 0)
            state[i.Def] = new(i.Id, stale);
        foreach ((Ins part, bool old) in parts)
        {
            if (part.Def >= 0)
                state[part.Def] = new(part.Id, old);
        }
    }

    // Продолжение асинхронный метод всегда возвращает в rcx; его называет RetHi с imm 1.
    private const int Rcx = 1;

    // Остальное, что вернул вызов: вторая половина структуры и продолжение асинхронного метода.
    private static IEnumerable<(Ins Part, int From)> Parts(Block b, int k)
    {
        Ins call = b.Ins[k];
        if (call.Op != "Call")
            return [];
        return b.Ins.Skip(k + 1).Where(h => h.High == call.Id).Select(h => (h, h.Cont ? Rcx : call.RetHi)).Where(p => p.Item2 >= 0);
    }

    private static void Step(Move? step, Dictionary<int, Held> state)
    {
        if (step is not { } move)
            return;
        if (move.From < 0)
            state[move.To] = new(move.Leaf, false);
        else if (state.TryGetValue(move.From, out Held held))
            state[move.To] = held;
        else
            state.Remove(move.To);
    }

    // Метод без участков останавливается только в вызове: после возврата то же смещение, граница следующей инструкции, точкой уже не является,
    // хотя инструкции без кода между ними успели занять регистр результата.
    private readonly HashSet<int> _returns = [];
    private bool _partial;

    private void Point(int at, Dictionary<int, Held> state, bool check, bool returned = false)
    {
        if (!_points.TryGetValue(at, out Dictionary<int, bool>? live))
            return;
        if (returned)
            _returns.Add(at);
        else if (_partial && _returns.Contains(at))
            return;
        _seen.Add(at);
        foreach ((int loc, bool interior) in live)
        {
            if (_hide is { } hidden && hidden.At == at && hidden.Loc == loc || !check)
                continue;
            if (!state.TryGetValue(loc, out Held held) || held.Value < 0)
                Errors.Add($"у {at} названо место {loc}, в котором неизвестно что");
            else if (_kinds[held.Value] == Kind.Derived && !interior && !Copy(held.Value))
                Errors.Add($"у {at} место {loc} названо объектом, в нём целое #{held.Value} из ссылки");
            else if (_kinds[held.Value] == Kind.Derived && !Copy(held.Value))
                Doubts.Add($"у {at} названо место {loc}, в нём целое #{held.Value} из ссылки");
            else if (_kinds[held.Value] == Kind.None && !Copy(held.Value))
                Errors.Add($"у {at} названо место {loc}, в нём #{held.Value} ({_ins[held.Value].Op} {_ins[held.Value].Ty}), не ссылка");
            else if (_kinds[held.Value] == Kind.ByRef && !interior)
                Errors.Add($"у {at} место {loc} названо объектом, в нём внутренняя ссылка #{held.Value}");
            else if (held.Stale)
                Errors.Add($"у {at} названо место {loc}, а ссылка в нём #{held.Value} пропущена сборкой у {held.At} в {held.Loc}");
        }
        foreach ((int loc, Held held) in state.ToArray())
        {
            if (loc <= Pin || held.Value <= 0 || held.Stale || _kinds[held.Value] is Kind.None or Kind.Free || _ins[held.Value].Op is "SymAddr" or "LclAddr" or "Const")
                continue;
            bool named = live.ContainsKey(loc) && !(_hide is { } h && h.At == at && h.Loc == loc);
            Pinning pinning = !named && _pinned.Count > 0 && _kinds[held.Value] == Kind.Derived ? Pinned(held.Value, state) : Pinning.Never;
            // Закреплённый объект не двигается: число из его адреса остаётся верным.
            if (pinning == Pinning.Now)
                continue;
            if (!named)
                state[loc] = held with { Stale = true, At = at, Loc = loc, Unpinned = pinning == Pinning.Elsewhere };
            else if (check)
                state[loc] = held with { At = at, Loc = loc };
        }
    }
}
