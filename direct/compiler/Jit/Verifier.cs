// Проверка распределения регистров: проигрывает перестановки и инструкции и смотрит, то ли значение лежит там, откуда его прочтут.
using System;
using System.Collections.Generic;

namespace Sfah.Direct
{
    internal sealed class Verifier(Func f, Flow flow, RegAlloc ra)
    {
        private readonly Func _f = f;
        private readonly Flow _flow = flow;
        private readonly RegAlloc _ra = ra;

        /// <summary>Каждый операнд определён выше по дереву доминаторов.</summary>
        public static void Ssa(Func f, Flow flow, string after)
        {
            var at = new Dictionary<int, int>();
            int n = 0;
            foreach (Block b in flow.Live)
            {
                for (int id = b.First; id != 0; id = f.Ins[id].Next)
                {
                    at[id] = n++;
                    if (f.Ins[id].Block != b.Id)
                        throw new InvalidOperationException($"{after}: #{id} не знает своего блока");
                }
            }
            foreach (Block b in flow.Live)
            {
                for (int id = b.First; id != 0; id = f.Ins[id].Next)
                {
                    ref Ins i = ref f.Ins[id];
                    if (i.Op == Op.Phi)
                    {
                        Span<int> args = f.Phi(id);
                        if (args.Length != b.Preds.Count)
                            throw new InvalidOperationException($"{after}: у Phi #{id} не столько входов");
                        for (int k = 0; k < args.Length; k++)
                        {
                            if (!at.ContainsKey(args[k]) || !flow.Dominates(f.Blocks[f.Ins[args[k]].Block], f.Blocks[b.Preds[k]]))
                                throw new InvalidOperationException($"{after}: Phi #{id} читает #{args[k]} {f.Ins[args[k]].Op}");
                        }
                        continue;
                    }
                    for (int k = 0; k < Operands.Count(i); k++)
                    {
                        int v = Operands.At(ref i, k);
                        if (v == 0)
                            continue;
                        ref Ins d = ref f.Ins[v];
                        if (!at.TryGetValue(v, out int place) || (d.Block == b.Id ? place >= at[id] : !flow.Dominates(f.Blocks[d.Block], b)))
                            throw new InvalidOperationException($"{after}: {i.Op} #{id} читает #{v} {d.Op} {d.Ty} a#{d.A} b#{d.B} {d.Imm}");
                    }
                }
            }
        }

        public void Run()
        {
            // Содержимое мест на входе в блок: пересечение по всем предшественникам, пока не сойдётся.
            var entry = new Dictionary<int, int>[_f.Blocks.Count];
            var work = new Queue<Block>();
            var queued = new HashSet<int>();
            foreach (Block b in _ra.Order)
            {
                if (!Flow.IsRoot(b))
                    continue;
                entry[b.Id] = [];
                work.Enqueue(b);
                queued.Add(b.Id);
            }
            while (work.TryDequeue(out Block b))
            {
                queued.Remove(b.Id);
                var state = new Dictionary<int, int>(entry[b.Id]);
                Walk(b, state, false);
                if (!_flow.Normal(b))
                    continue;
                foreach (int s in b.Succ)
                {
                    Block to = _f.Blocks[s];
                    var next = new Dictionary<int, int>(state);
                    if (b.Succ.Length > 1)
                        Apply(next, _ra.Start[to.Order]);
                    if (entry[s] == null)
                    {
                        entry[s] = next;
                    }
                    else
                    {
                        int before = entry[s].Count;
                        foreach ((int loc, int value) in new List<KeyValuePair<int, int>>(entry[s]))
                        {
                            if (!next.TryGetValue(loc, out int other) || other != value)
                                entry[s].Remove(loc);
                        }
                        if (entry[s].Count == before)
                            continue;
                    }
                    if (queued.Add(s))
                        work.Enqueue(to);
                }
            }
            foreach (Block b in _ra.Order)
            {
                if (entry[b.Id] != null)
                    Walk(b, new Dictionary<int, int>(entry[b.Id]), true);
            }
        }

        private readonly List<Move> _pending = [];
        private readonly List<Step> _steps = [];

        // Те же шаги в том же порядке, что и в коде, вместе с запасными регистрами: пересылка обязана сохранить значение и целиком.
        private void Apply(Dictionary<int, int> state, int at)
        {
            if (at == 0)
                return;
            _pending.Clear();
            for (; at != 0; at = _ra.Moves[at].Next)
                _pending.Add(_ra.Moves[at]);
            Shuffler.Order(_pending, _steps);
            foreach (Step step in _steps)
            {
                Move m = step.Move;
                int value = m.Leaf != 0 ? m.Leaf : state.GetValueOrDefault(m.From);
                if (step.Through >= 0)
                    state.Remove(step.Through);
                if (value != 0 && _f.Ins[value].Ty.Size() > m.Ty.Size())
                    value = 0;
                if (value == 0)
                    state.Remove(m.To);
                else
                    state[m.To] = value;
            }
            state.Remove(Shuffler.Scratch);
            state.Remove(Shuffler.ScratchX);
        }

        private void Walk(Block b, Dictionary<int, int> state, bool check)
        {
            if (b.Preds.Count > 0 && !Flow.IsRoot(b))
            {
                // Phi, чей аргумент уже лежал на месте, перестановки не имеет: проверяется при слиянии по имени места.
                for (int id = b.First; id != 0 && _f.Ins[id].Op == Op.Phi; id = _f.Ins[id].Next)
                {
                    int loc = _ra.Of[id] == 0 ? RegAlloc.None : _ra.At(id, b.From);
                    if (loc != RegAlloc.None)
                        state[loc] = id;
                }
            }
            // Аргументы появляются все сразу, до первой инструкции.
            for (int id = b.First; id != 0; id = _f.Ins[id].Next)
            {
                if (_f.Ins[id].Op is Op.Param or Op.CatchArg && _ra.Of[id] != 0)
                    state[_ra.At(id, b.From)] = id;
            }
            Span<(int, byte)> buffer = new (int, byte)[64];
            for (int id = b.First; id != 0; id = _f.Ins[id].Next)
            {
                ref Ins i = ref _f.Ins[id];
                int index = _ra.Index[id], pos = index * 4;
                Apply(state, _ra.Before[index]);
                if (i.Op != Op.Phi && !i.Has(InsFlags.Folded))
                {
                    int cap = UseList.Capacity(i);
                    var list = new UseList(_f, cap <= 64 ? buffer : new (int, byte)[cap]);
                    list.Collect(id);
                    foreach ((int v, byte rule) in list.Items)
                    {
                        int loc = _ra.At(v, pos);
                        if (check && (!state.TryGetValue(loc, out int held) || held != v))
                            throw new InvalidOperationException($"проверка: {i.Op} #{id} ждёт #{v} в {loc}, там #{state.GetValueOrDefault(loc)}");
                        if (check && (rule & UseList.Reg) != 0 && loc >= RegAlloc.FirstSlot)
                            throw new InvalidOperationException($"проверка: {i.Op} #{id} ждёт #{v} в регистре");
                    }
                    uint mask = _ra.Clobbers(ref i);
                    int into = i.Ty != Ty.Void && _ra.Of[id] != 0 ? _ra.At(id, pos + 2) : -1;
                    foreach ((int v, byte rule) in list.Items)
                    {
                        int loc = _ra.At(v, pos);
                        if (check && (rule & UseList.Late) != 0 && loc < 32 && ((mask >> loc & 1) != 0 || loc == into))
                            throw new InvalidOperationException($"проверка: {i.Op} #{id} портит #{v} до чтения");
                    }
                    for (int r = 0; r < 32; r++)
                    {
                        if ((mask >> r & 1) != 0)
                            state.Remove(r);
                    }
                    if (i.Ty != Ty.Void && _ra.Of[id] != 0 && i.Op is not (Op.RetHi or Op.Param or Op.CatchArg))
                        state[_ra.At(id, pos + 2)] = id;
                    if (i.Op == Op.Call)
                    {
                        for (int at = i.Next; at != 0; at = _f.Ins[at].Next)
                        {
                            if (_f.Ins[at].Op == Op.RetHi && _f.Ins[at].A == id && _ra.Of[at] != 0)
                                state[_ra.At(at, pos + 2)] = at;
                        }
                    }
                }
                Apply(state, _ra.After[index]);
                if (_ra.Edge[index] != 0)
                    Apply(state, _ra.Edge[index]);
            }
            if (!check || !_flow.Normal(b))
                return;
            foreach (int s in b.Succ)
            {
                Block to = _f.Blocks[s];
                for (int id = to.First; id != 0 && _f.Ins[id].Op == Op.Phi; id = _f.Ins[id].Next)
                {
                    int arg = _f.Phi(id)[to.Preds.IndexOf(b.Id)];
                    if (_ra.Of[id] == 0)
                        continue;
                    var after = state;
                    if (b.Succ.Length > 1)
                    {
                        after = new Dictionary<int, int>(state);
                        Apply(after, _ra.Start[to.Order]);
                    }
                    int loc = _ra.At(id, to.From);
                    Ty have = _f.Ins[arg].Ty, need = _f.Ins[id].Ty;
                    if (have.Size() != need.Size() || have.IsXmm() != need.IsXmm())
                        throw new InvalidOperationException($"проверка: Phi #{id} {need} получает #{arg} {have}");
                    if (!after.TryGetValue(loc, out int held) || held != arg)
                        throw new InvalidOperationException($"проверка: Phi #{id} ждёт #{arg} в {loc}, там #{after.GetValueOrDefault(loc)}");
                }
            }
        }
    }
}
