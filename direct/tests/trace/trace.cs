#!/usr/bin/env dotnet
// Проверка записей SFAH_DIRECT_TRACE: по одному файлу, без кода генератора, проигрывает распределение регистров и смотрит,
// лежит ли каждое значение там, откуда его прочтут. Формат описан в direct/README.md.
//   dotnet run --file direct/tests/trace/trace.cs -- run <имя.ilc.rsp>     собрать программу дважды, сравнить записи, проверить, испортить
//   dotnet run --file direct/tests/trace/trace.cs -- check <папка>         только проверить
//   dotnet run --file direct/tests/trace/trace.cs -- same <папка> <папка>  сравнить побайтно
//   dotnet run --file direct/tests/trace/trace.cs -- planted <папка>       проверить, сверить ключи с README и испортить по одной перестановке в каждой записи: проверка должна это заметить
// По всем программам это же делает mise run direct:trace.
// Файл .ilc.rsp оставляет стандартная публикация в obj/Release/net11.0/linux-x64/native. Прямой компилятор собирается раньше: mise run direct:build -- dev.
#:property LangVersion=preview
#:include ../../lib/Direct.cs
#:include Format.cs

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

return Host.Script(() =>
{
    switch (args)
    {
        case ["run", var response]:
            Traces.Run(Path.GetFullPath(response));
            break;
        case ["check", var folder]:
            Traces.Check(folder);
            break;
        case ["same", var first, var second]:
            Traces.Same(first, second);
            break;
        case ["planted", var folder]:
            Traces.Check(folder);
            Traces.Planted(folder);
            break;
        default:
            throw new Refusal("нужно: run <файл.ilc.rsp>, check <папка>, same <папка> <папка> или planted <папка>");
    }
});

internal static class Traces
{
    private static string[] Files(string folder)
    {
        string[] files = Directory.Exists(folder) ? [.. Directory.GetFiles(folder, "*.json").Order(StringComparer.Ordinal)] : [];
        return files.Length > 0 ? files : throw new Refusal($"в {folder} нет записей");
    }

    public static void Run(string response)
    {
        string name = Path.GetFileName(response).Split('.')[0], root = Host.At($"artifacts/direct/trace/{name}");
        // Пути в файле — от папки проекта: <проект>/obj/Release/net11.0/linux-x64/native.
        string project = Path.GetFullPath("../../../../..", Path.GetDirectoryName(response)!);
        Host.Delete(root);
        Directory.CreateDirectory(root);
        foreach (string turn in (string[])["first", "second"])
        {
            string mine = Path.Combine(root, turn + ".rsp"), log = Path.Combine(root, turn + ".log");
            File.WriteAllLines(mine, File.ReadLines(response).Select(line => line.StartsWith("-o:", StringComparison.Ordinal) ? "-o:" + Path.Combine(root, turn + ".o") : line));
            var clock = Stopwatch.StartNew();
            Host.Run("dotnet", [Path.Combine(Direct.Dev, "ilc.dll"), "@" + mine], [("SFAH_DIRECT_JIT", "1"), ("SFAH_DIRECT_LOG", log), ("SFAH_DIRECT_TRACE", Path.Combine(root, turn))], project);
            string[] states = [.. File.ReadLines(log).Select(line => line.Split('\t')[1])];
            Console.WriteLine($"{turn}: {clock.Elapsed.TotalSeconds:0.0} с, собрано {states.Count(state => state == "ours")}, отказов {states.Count(state => state == "fallback")}, записей {Files(Path.Combine(root, turn)).Length}");
        }
        Same(Path.Combine(root, "first"), Path.Combine(root, "second"));
        Check(Path.Combine(root, "first"));
        Planted(Path.Combine(root, "first"));
    }

    public static void Same(string first, string second)
    {
        string[] a = Files(first), b = Files(second);
        if (!a.Select(Path.GetFileName).SequenceEqual(b.Select(Path.GetFileName)))
            throw new Refusal($"разный набор файлов: {a.Length} и {b.Length}");
        long bytes = 0;
        var different = new ConcurrentBag<string>();
        Parallel.For(0, a.Length, k =>
        {
            byte[] one = File.ReadAllBytes(a[k]);
            Interlocked.Add(ref bytes, one.Length);
            if (!one.AsSpan().SequenceEqual(File.ReadAllBytes(b[k])))
                different.Add(Path.GetFileName(a[k]));
        });
        Console.WriteLine($"сравнено {a.Length} файлов, {bytes / 1e6:0.0} МБ, разных {different.Count}");
        if (!different.IsEmpty)
            throw new Refusal("разные записи: " + string.Join(", ", different.Order(StringComparer.Ordinal).Take(10)));
    }

    public static void Check(string folder)
    {
        string[] files = Files(folder);
        long uses = 0, moves = 0, instructions = 0, points = 0;
        var bad = new ConcurrentBag<string>();
        var keys = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        Parallel.ForEach(files, () => new HashSet<string>(StringComparer.Ordinal), (file, _, found) =>
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(file));
                TraceFormat.Walk(document.RootElement, "", found);
                var method = new Method(document.RootElement);
                method.Replay();
                method.Code(document.RootElement);
                Interlocked.Add(ref uses, method.UseCount);
                Interlocked.Add(ref moves, method.MoveCount);
                Interlocked.Add(ref instructions, method.CodeCount);
                Interlocked.Add(ref points, method.PointCount);
            }
            catch (Exception error) when (error is Wrong or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException or JsonException)
            {
                bad.Add($"{Path.GetFileName(file)}: {error.Message}");
            }
            return found;
        }, found =>
        {
            foreach (string key in found)
                keys.TryAdd(key, 0);
        });
        Console.WriteLine($"проверено методов {files.Length}: чтений {uses}, перестановок {moves}, машинных инструкций {instructions}, точек безопасности {points}; с ошибкой {bad.Count}");
        foreach (string line in bad.Order(StringComparer.Ordinal).Take(20))
            Console.WriteLine("  " + line);
        string[] undescribed = [.. TraceFormat.Wrong([.. keys.Keys])];
        foreach (string line in undescribed)
            Console.WriteLine("  " + line);
        foreach (string key in keys.Keys.Order(StringComparer.Ordinal))
            Console.WriteLine("ключ " + key);
        if (!bad.IsEmpty)
            throw new Refusal("распределение не сходится");
        if (undescribed.Length > 0)
            throw new Refusal("записи расходятся с описанием формата в direct/README.md");
    }

    /// <summary>В копии каждой записи одна перестановка читает не то место. Файлы папки не меняются, первая испорченная копия остаётся рядом.</summary>
    public static void Planted(string folder)
    {
        string[] files = Files(folder);
        int planted = 0, noticed = 0, idle = 0;
        var missed = new ConcurrentBag<string>();
        var examples = new ConcurrentBag<(string File, string Text, string Error)>();
        Parallel.ForEach(files, file =>
        {
            byte[] bytes = File.ReadAllBytes(file);
            JsonNode root = JsonNode.Parse(bytes)!;
            Method good;
            using (var document = JsonDocument.Parse(bytes))
                good = new Method(document.RootElement);
            JsonNode? move = null;
            foreach (JsonNode? group in root["allocation"]!["moves"]!.AsArray())
            {
                string when = group!["when"]!.GetValue<string>();
                int at = group![when == "start" ? "block" : "ins"]!.GetValue<int>();
                foreach (JsonNode? m in group["list"]!.AsArray())
                {
                    if (move != null || m!["from"] == null)
                        continue;
                    if (good.Read(when, at, m["to"]!.GetValue<int>()))
                        move = m;
                    // Перестановка, результат которой не читает никто: лишняя, но безвредная.
                    else
                        Interlocked.Increment(ref idle);
                }
            }
            if (move == null)
                return;
            // Место, которого в методе нет: в нём не может случайно лежать то же значение.
            move["from"] = 32 + root["allocation"]!["slots"]!.AsArray().Count;
            Interlocked.Increment(ref planted);
            string text = root.ToJsonString();
            try
            {
                using var document = JsonDocument.Parse(text);
                new Method(document.RootElement).Replay();
                missed.Add(Path.GetFileName(file) + " " + move.ToJsonString());
            }
            catch (Wrong error)
            {
                Interlocked.Increment(ref noticed);
                if (examples.Count < 100)
                    examples.Add((Path.GetFileName(file), text, error.Message));
            }
        });
        Console.WriteLine($"испорчено {planted} записей, замечено {noticed}; пропущено перестановок, которые никто не читает, {idle}");
        foreach (string line in missed.Order(StringComparer.Ordinal).Take(20))
            Console.WriteLine("  не замечено: " + line);
        if (planted == 0 || noticed != planted)
            throw new Refusal("испорченная перестановка не замечена");
        (string name, string body, string message) = examples.OrderBy(e => e.File, StringComparer.Ordinal).First();
        string copy = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(folder))!, "planted");
        Host.Delete(copy);
        Directory.CreateDirectory(copy);
        File.WriteAllText(Path.Combine(copy, name), body);
        Console.WriteLine($"например {Path.Combine(copy, name)}: {message}");
    }
}

internal sealed class Wrong(string message) : Exception(message);

/// <summary>Один метод из записи. Всё берётся из файла, кода генератора здесь нет.</summary>
internal sealed class Method
{
    private const int FirstSlot = 32;

    private readonly record struct Use(int Value, int Loc, bool Reg, bool Late);
    private readonly record struct Move(int Source, bool Leaf, int To);

    private sealed class Ins
    {
        public int Id, Def = -1;
        public string Op = "";
        public bool Folded;
        public int High; // RetHi: чей это результат
        public (int Pred, int Value)[] Phi = [];
        public List<int> Operands = [];
        public List<Use> Uses = [];
        public List<int> Kill = [];
        public List<Move> Before = [], Edge = [], After = [];
    }

    private sealed class Block
    {
        public int Id;
        public bool Root;
        public int[] Preds = [], Succ = [];
        public List<Ins> Ins = [];
        public List<Move> Start = [];
        /// <summary>Значения не переходят из catch в продолжение: туда управление передаёт среда.</summary>
        public bool Normal => Ins.Count == 0 || Ins[^1].Op != "CatchRet";
    }

    private readonly Dictionary<int, Block> _blocks = [];
    private readonly Dictionary<int, Ins> _ins = [];
    private readonly List<Block> _order = [];

    public int UseCount, MoveCount, CodeCount, PointCount;

    public Method(JsonElement root)
    {
        if (root.GetProperty("format").GetInt32() != 1)
            throw new Wrong("другая версия формата");
        JsonElement stages = root.GetProperty("stages"), last = stages[stages.GetArrayLength() - 1];
        if (last.GetProperty("name").GetString() != "lowering")
            throw new Wrong("последний шаг не lowering");
        if (last.TryGetProperty("same", out JsonElement same))
            last = stages.EnumerateArray().First(stage => stage.GetProperty("name").GetString() == same.GetString());
        foreach (JsonElement b in last.GetProperty("ir").GetProperty("blocks").EnumerateArray())
        {
            var block = new Block { Id = Int(b, "id"), Preds = Ints(b, "preds"), Succ = Ints(b, "succ"), Root = b.TryGetProperty("entry", out _) || b.TryGetProperty("reloads", out _) };
            block.Root |= block.Id == 0;
            _blocks.Add(block.Id, block);
            foreach (JsonElement i in b.GetProperty("ins").EnumerateArray())
                Read(block, i);
        }
        JsonElement allocation = root.GetProperty("allocation");
        foreach (JsonElement b in allocation.GetProperty("blocks").EnumerateArray())
            _order.Add(_blocks[Int(b, "id")]);
        if (_order.Count != _blocks.Count || _order.Distinct().Count() != _order.Count)
            throw new Wrong("порядок блоков не полон");
        var placed = new HashSet<int>();
        int expected = -1;
        foreach (JsonElement a in allocation.GetProperty("ins").EnumerateArray())
        {
            Ins i = _ins[Int(a, "id")];
            int pos = Int(a, "pos");
            if (!placed.Add(i.Id) || pos <= expected)
                throw new Wrong($"#{i.Id} стоит не по порядку");
            expected = pos;
            if (a.TryGetProperty("uses", out JsonElement uses))
            {
                foreach (JsonElement u in uses.EnumerateArray())
                    i.Uses.Add(new Use(Int(u, "value"), Int(u, "loc"), u.TryGetProperty("reg", out _), u.TryGetProperty("late", out _)));
            }
            i.Kill.AddRange(Ints(a, "kill"));
            i.Def = Int(a, "def", -1);
            // Параметр номер k должен сказать, откуда он приходит.
            if (i.Op is "Param" && i.Def >= 0 && !a.TryGetProperty("abi", out _))
                throw new Wrong($"у параметра #{i.Id} нет места по соглашению");
        }
        if (placed.Count != _ins.Count)
            throw new Wrong("в распределении не все инструкции");
        foreach (JsonElement group in allocation.GetProperty("moves").EnumerateArray())
        {
            var list = new List<Move>();
            foreach (JsonElement m in group.GetProperty("list").EnumerateArray())
            {
                bool leaf = m.TryGetProperty("leaf", out JsonElement source);
                list.Add(new Move(leaf ? source.GetInt32() : Int(m, "from"), leaf, Int(m, "to")));
            }
            MoveCount += list.Count;
            // Переход, оба выхода которого ведут в один блок, записывает его перестановки дважды.
            list = [.. list.Distinct()];
            if (list.Select(m => m.To).Distinct().Count() != list.Count)
                throw new Wrong("две перестановки сразу пишут в одно место");
            string when = group.GetProperty("when").GetString()!;
            if (when == "start")
                _blocks[Int(group, "block")].Start = list;
            else if (when == "before")
                _ins[Int(group, "ins")].Before = list;
            else if (when == "edge")
                _ins[Int(group, "ins")].Edge = list;
            else if (when == "after")
                _ins[Int(group, "ins")].After = list;
            else
                throw new Wrong("неизвестный вид перестановки " + when);
        }
    }

    private void Read(Block block, JsonElement i)
    {
        var ins = new Ins { Id = Int(i, "id"), Op = i.GetProperty("op").GetString()! };
        if (i.TryGetProperty("flags", out JsonElement flags))
            ins.Folded = flags.EnumerateArray().Any(flag => flag.GetString() == "Folded");
        foreach (string name in (string[])["a", "b", "c"])
        {
            if (i.TryGetProperty(name, out JsonElement value))
                ins.Operands.Add(value.GetInt32());
        }
        if (ins.Op == "RetHi")
        {
            // Её результат кладёт сам вызов, она ничего не читает.
            ins.High = ins.Operands[0];
            ins.Operands.Clear();
        }
        if (i.TryGetProperty("phi", out JsonElement phi))
            ins.Phi = [.. phi.EnumerateArray().Select(pair => (pair[0].GetInt32(), pair[1].GetInt32()))];
        if (i.TryGetProperty("call", out JsonElement call))
        {
            ins.Operands.AddRange(new[] { Int(call, "cell", 0), Int(call, "target", 0) }.Where(value => value != 0));
            ins.Operands.AddRange(call.GetProperty("args").EnumerateArray().Select(arg => Int(arg, "value")));
        }
        _ins.Add(ins.Id, ins);
        block.Ins.Add(ins);
    }

    private static int Int(JsonElement e, string name) => e.GetProperty(name).GetInt32();
    private static int Int(JsonElement e, string name, int missing) => e.TryGetProperty(name, out JsonElement value) ? value.GetInt32() : missing;
    private static int[] Ints(JsonElement e, string name) => e.TryGetProperty(name, out JsonElement value) ? [.. value.EnumerateArray().Select(v => v.GetInt32())] : [];

    /// <summary>Что инструкция читает на самом деле: свёрнутые операнды заменены их операндами.</summary>
    private void Reads(Ins i, List<int> into)
    {
        foreach (int v in i.Operands)
        {
            if (_ins[v].Folded)
                Reads(_ins[v], into);
            else
                into.Add(v);
        }
    }

    /// <summary>
    /// Читает ли что-нибудь то, что перестановка положила в to: по порядку исполнения, пока место не перезаписано, и дальше по копиям.
    /// Когда не читает никто, испортить её незаметно для программы.
    /// </summary>
    public bool Read(string when, int at, int to)
    {
        Block start = when == "start" ? _blocks[at] : _order.First(b => b.Ins.Contains(_ins[at]));
        int first = when == "start" ? 0 : start.Ins.IndexOf(_ins[at]), phase = when switch { "edge" => 1, "after" => 2, _ => 0 };
        var work = new Queue<(Block Block, int From, int Phase, HashSet<int> Locs)>();
        HashSet<int> mine = [to];
        // Место Phi, Param и CatchArg перезаписывается на входе в блок, после перестановок начала.
        if (when == "start")
            Arrive(start, mine);
        work.Enqueue((start, first, when == "start" ? 0 : phase + 1, mine));
        var seen = new Dictionary<int, HashSet<int>>();
        while (work.TryDequeue(out var item))
        {
            (Block b, int from, int skip, HashSet<int> locs) = item;
            for (int k = from; k < b.Ins.Count && locs.Count > 0; k++, skip = 0)
            {
                Ins i = b.Ins[k];
                if (skip <= 0)
                    Carry(locs, i.Before);
                if (skip <= 1)
                    Carry(locs, i.Edge);
                if (skip <= 2)
                {
                    if (i.Uses.Any(use => locs.Contains(use.Loc)))
                        return true;
                    locs.ExceptWith(i.Kill);
                    if (i.Op is not ("Phi" or "Param" or "CatchArg" or "RetHi"))
                        locs.Remove(i.Def);
                    if (i.Op == "Call")
                        locs.ExceptWith(b.Ins.Skip(k + 1).Where(high => high.High == i.Id).Select(high => high.Def));
                }
                Carry(locs, i.After);
            }
            if (!b.Normal)
                continue;
            foreach (int s in b.Succ)
            {
                Block next = _blocks[s];
                HashSet<int> carried = [.. locs];
                if (b.Succ.Length > 1)
                    Carry(carried, next.Start);
                if (next.Ins.Any(phi => phi.Op == "Phi" && carried.Contains(phi.Def) && phi.Phi.Any(pair => pair.Pred == b.Id)))
                    return true;
                Arrive(next, carried);
                if (!seen.TryGetValue(s, out HashSet<int>? known))
                    seen[s] = known = [];
                int before = known.Count;
                known.UnionWith(carried);
                if (known.Count > before)
                    work.Enqueue((next, 0, 0, [.. known]));
            }
        }
        return false;

        static void Arrive(Block b, HashSet<int> locs) => locs.ExceptWith(b.Ins.Where(i => i.Op is "Phi" or "Param" or "CatchArg").Select(i => i.Def));

        static void Carry(HashSet<int> locs, List<Move> moves)
        {
            int[] copies = [.. moves.Where(m => !m.Leaf && locs.Contains(m.Source)).Select(m => m.To)];
            locs.ExceptWith(moves.Select(m => m.To));
            locs.UnionWith(copies);
        }
    }

    // ---------- Проигрывание ----------

    public void Replay()
    {
        foreach (Block b in _order)
        {
            foreach (Ins i in b.Ins)
            {
                if (i.Folded || i.Op == "Phi")
                    continue;
                var reads = new List<int>();
                Reads(i, reads);
                // Список чтений — множество: одно значение дважды может быть записано один раз.
                if (!reads.ToHashSet().SetEquals(i.Uses.Select(use => use.Value)))
                    throw new Wrong($"{i.Op} #{i.Id} читает {string.Join(' ', reads)}, а записаны чтения {string.Join(' ', i.Uses.Select(use => use.Value))}");
            }
        }
        // Содержимое мест на входе в блок — пересечение по всем предшественникам, пока не сойдётся.
        var entry = new Dictionary<int, Dictionary<int, int>>();
        var work = new Queue<Block>();
        foreach (Block b in _order.Where(b => b.Root))
        {
            entry[b.Id] = [];
            work.Enqueue(b);
        }
        var queued = work.Select(b => b.Id).ToHashSet();
        while (work.TryDequeue(out Block? b))
        {
            queued.Remove(b.Id);
            var state = new Dictionary<int, int>(entry[b.Id]);
            Walk(b, state, false);
            if (!b.Normal)
                continue;
            foreach (int s in b.Succ)
            {
                Dictionary<int, int> next = Into(b, _blocks[s], state);
                if (!entry.TryGetValue(s, out Dictionary<int, int>? known))
                {
                    entry[s] = next;
                }
                else
                {
                    int before = known.Count;
                    foreach ((int loc, int value) in known.ToArray())
                    {
                        if (!next.TryGetValue(loc, out int other) || other != value)
                            known.Remove(loc);
                    }
                    if (known.Count == before)
                        continue;
                }
                if (queued.Add(s))
                    work.Enqueue(_blocks[s]);
            }
        }
        foreach (Block b in _order)
        {
            if (!entry.TryGetValue(b.Id, out Dictionary<int, int>? state))
                throw new Wrong($"в блок {b.Id} никто не приходит");
            Walk(b, state, true);
        }
    }

    // Перестановки начала блока выполняются на каждом ребре, у истока которого несколько выходов.
    private static Dictionary<int, int> Into(Block from, Block to, Dictionary<int, int> state)
    {
        var next = new Dictionary<int, int>(state);
        if (from.Succ.Length > 1)
            Apply(next, to.Start);
        else if (to.Start.Count > 0)
            throw new Wrong($"в блок {to.Id} с перестановками в начале ведёт одиночный переход из {from.Id}");
        return next;
    }

    private static void Apply(Dictionary<int, int> state, List<Move> moves)
    {
        // Все чтения до всех записей. Константа приходит под своим номером.
        var values = moves.ConvertAll(m => m.Leaf ? m.Source : state.GetValueOrDefault(m.Source));
        for (int k = 0; k < moves.Count; k++)
        {
            if (values[k] == 0)
                state.Remove(moves[k].To);
            else
                state[moves[k].To] = values[k];
        }
    }

    private void Walk(Block b, Dictionary<int, int> state, bool check)
    {
        // Phi, Param и CatchArg появляются разом на входе. Верно ли то, что лежит на месте Phi, проверено у предшественника.
        foreach (Ins i in b.Ins)
        {
            if (i.Op is "Phi" or "Param" or "CatchArg" && i.Def >= 0)
                state[i.Def] = i.Id;
        }
        for (int k = 0; k < b.Ins.Count; k++)
        {
            Ins i = b.Ins[k];
            Apply(state, i.Before);
            Apply(state, i.Edge);
            if (check)
                UseCount += i.Uses.Count;
            foreach (Use use in check ? i.Uses : [])
            {
                if (!state.TryGetValue(use.Loc, out int held) || held != use.Value)
                    throw new Wrong($"{i.Op} #{i.Id} ждёт #{use.Value} в {use.Loc}, там #{state.GetValueOrDefault(use.Loc)}");
                if (use.Reg && use.Loc >= FirstSlot)
                    throw new Wrong($"{i.Op} #{i.Id} ждёт #{use.Value} в регистре");
                if (use.Late && (i.Kill.Contains(use.Loc) || use.Loc == i.Def))
                    throw new Wrong($"{i.Op} #{i.Id} портит #{use.Value} до чтения");
            }
            foreach (int register in i.Kill)
                state.Remove(register);
            if (i.Def >= 0 && i.Op is not ("Phi" or "Param" or "CatchArg" or "RetHi"))
                state[i.Def] = i.Id;
            if (i.Op == "Call")
            {
                foreach (Ins high in b.Ins.Skip(k + 1).Where(high => high.High == i.Id && high.Def >= 0))
                    state[high.Def] = high.Id;
            }
            Apply(state, i.After);
        }
        if (!check || !b.Normal)
            return;
        foreach (int s in b.Succ)
        {
            Block to = _blocks[s];
            Dictionary<int, int>? after = null;
            foreach (Ins phi in to.Ins.TakeWhile(i => i.Op == "Phi").Where(i => i.Def >= 0))
            {
                after ??= Into(b, to, state);
                foreach ((_, int value) in phi.Phi.Where(pair => pair.Pred == b.Id))
                {
                    UseCount++;
                    if (after.GetValueOrDefault(phi.Def) != value)
                        throw new Wrong($"Phi #{phi.Id} ждёт #{value} в {phi.Def} из блока {b.Id}, там #{after.GetValueOrDefault(phi.Def)}");
                }
            }
        }
    }

    // ---------- Код ----------

    /// <summary>Только связность: инструкции замощают код, а всё, что ссылается на код, попадает на границы инструкций.</summary>
    public void Code(JsonElement root)
    {
        JsonElement code = root.GetProperty("code");
        int length = code.GetProperty("bytes").GetString()!.Length / 2, at = 0;
        var edges = new HashSet<int>();
        var starts = new List<(int At, int End)>();
        foreach (JsonElement i in code.GetProperty("ins").EnumerateArray())
        {
            if (Int(i, "at") != at || Int(i, "size") is <= 0 or > 15)
                throw new Wrong($"инструкции не замощают код у {at}");
            edges.Add(at);
            starts.Add((at, at + Int(i, "size")));
            at += Int(i, "size");
            if (i.TryGetProperty("ir", out JsonElement ir) && !_ins.ContainsKey(ir.GetInt32()))
                throw new Wrong($"код у {at} из неизвестной инструкции");
            CodeCount++;
        }
        edges.Add(at);
        if (at != length)
            throw new Wrong("инструкции не покрывают код");
        void Edge(int offset, string what)
        {
            if (!edges.Contains(offset))
                throw new Wrong($"{what}: {offset} не на границе инструкции");
        }
        foreach (JsonElement r in code.GetProperty("relocs").EnumerateArray())
        {
            int place = Int(r, "at"), k = starts.BinarySearch((place, int.MaxValue));
            (int from, int end) = starts[(k < 0 ? ~k : k) - 1];
            if (place <= from || place + 4 > end)
                throw new Wrong($"поправка {place} не внутри инструкции");
        }
        JsonElement blocks = code.GetProperty("blocks");
        if (blocks.GetArrayLength() != _order.Count)
            throw new Wrong("места есть не у всех блоков");
        foreach (JsonElement b in blocks.EnumerateArray())
            Edge(Int(b, "at"), "блок");
        if (code.TryGetProperty("data", out JsonElement data))
        {
            foreach (JsonElement table in data.GetProperty("tables").EnumerateArray())
            {
                foreach (int target in Ints(table, "targets"))
                    Edge(target, "таблица переходов");
            }
        }
        foreach (JsonElement point in root.GetProperty("gc").GetProperty("safePoints").EnumerateArray())
        {
            Edge(Int(point, "at"), "точка безопасности");
            PointCount++;
        }
        int covered = 0;
        foreach (JsonElement body in root.GetProperty("unwind").EnumerateArray())
        {
            if (Int(body, "from") != covered)
                throw new Wrong("тела раскрутки не замощают код");
            covered = Int(body, "to");
            foreach (JsonElement op in body.GetProperty("ops").EnumerateArray())
                Edge(Int(body, "from") + Int(op, "after"), "раскрутка");
        }
        if (covered != length)
            throw new Wrong("тела раскрутки не покрывают код");
        foreach (JsonElement clause in root.GetProperty("eh").EnumerateArray())
        {
            foreach (string end in (string[])["tryFrom", "tryTo", "handlerFrom", "handlerTo"])
                Edge(Int(clause, end), "область исключений");
        }
    }
}
