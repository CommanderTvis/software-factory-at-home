// Запись распределения регистров для доказанной проверки. Формат и смысл: verified/regalloc/README.md.
//   SFAH_DIRECT_EXPORT=файл    записать туда каждый собранный метод
//   SFAH_DIRECT_PROVE=1        спросить доказанную проверку о каждом методе; отвергнутый собирает RyuJIT, причина в stderr и в журнале
//   SFAH_DIRECT_PROVE=путь     то же, библиотека по этому пути, а не рядом с компилятором
// Копии — шаги, которые Emitter назвал через IWatcher; операнды — и те, что назвал UseList, и те, что Emitter прочёл на деле.
// Запись доверенная: проверка видит только то, что сюда попало. Перемена MoveLoc и LeafTo должна отразиться в Step.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace Sfah.Direct
{
    internal sealed class Exporter(Func f, Flow flow, string name) : IWatcher
    {
        private static readonly StreamWriter s_file = Environment.GetEnvironmentVariable("SFAH_DIRECT_EXPORT") is { Length: > 0 } path ? new StreamWriter(path) { AutoFlush = true } : null;
        private static readonly Lock s_lock = new();
        private static readonly Prover s_prover = Environment.GetEnvironmentVariable("SFAH_DIRECT_PROVE") is { Length: > 0 } library ? Prover.Load(library) : null;
        public static bool Enabled => s_file != null || s_prover != null;

        // Ключ копий пролога: они идут до метки первого блока.
        private const int Prolog = -1;

        private readonly Dictionary<int, StringBuilder> _copies = [], _after = [];
        private readonly HashSet<(int Index, int Value)> _reads = [];
        private RegAlloc _ra;
        private StringBuilder _to;
        private bool _entry;

        public void Allocation(RegAlloc ra) => _ra = ra;

        public void From(int pos, Origin origin, int ins)
        {
            // Перестановки сразу после аргументов и исключения идут там же, до первой инструкции блока.
            if (_entry && origin == Origin.After)
                return;
            _entry = origin is Origin.Param or Origin.Catch;
            _to = origin switch
            {
                Origin.Param => List(_copies, Prolog),
                Origin.Catch or Origin.Start or Origin.Before or Origin.Edge => List(_copies, _ra.Index[ins]),
                Origin.After => List(_after, _ra.Index[ins]),
                _ => null,
            };
            if (origin == Origin.Catch && _ra.At(ins, _ra.Index[ins] * 4) is var to and not RegAlloc.None and not (int)Reg.RDI)
                Line(Place((int)Reg.RDI), to, 8);
        }

        private static StringBuilder List(Dictionary<int, StringBuilder> map, int index) => map.TryGetValue(index, out StringBuilder list) ? list : map[index] = new StringBuilder();

        public void Read(int pos, int value) => _reads.Add((pos >> 2, value));

        /// <summary>То же, что выпускают MoveLoc и LeafTo. Через запасной регистр — две копии.</summary>
        public void Step(int pos, in Step step)
        {
            Move m = step.Move;
            int size = m.Ty.Size();
            if (m.Leaf != 0)
            {
                ref Ins i = ref f.Ins[m.Leaf];
                bool straight = m.To < 32 || i.Op == Op.Const && Lowering.IsImm(i) || i.Op == Op.ConstF && (i.Ty == Ty.F32 || i.Imm == (int)i.Imm);
                size = i.Ty.Size();
                if (straight)
                    Line("c" + m.Leaf, m.To, size);
                else if (i.Op is Op.ConstF or Op.ConstV)
                    Through("c" + m.Leaf, Shuffler.ScratchX, m.To, size, size);
                else
                    Through("c" + m.Leaf, Shuffler.Scratch, m.To, size, 8);
            }
            else if (m.To >= 32 && m.From >= 32)
            {
                if (step.Through == Shuffler.ScratchX && m.Ty.IsInt())
                    size = 8;
                Through(Place(m.From), step.Through, m.To, size, size);
            }
            else
            {
                Line(Place(m.From), m.To, size);
            }
        }

        private void Through(string from, int spare, int to, int size, int stored)
        {
            Line(from, spare, size);
            Line(Place(spare), to, stored);
        }

        private void Line(string from, int to, int size) => _to?.Append($"c {from} {Place(to)} {size}\n");

        private string Place(int loc) => loc < 0 ? "-" : (loc < 32 ? loc * 64 : 2048 + _ra.SlotWord[loc - RegAlloc.FirstSlot] * 8).ToString();

        private string At(int value, int pos) => $"{value}@{Place(_ra.Of[value] == 0 ? RegAlloc.None : _ra.At(value, pos))}:{f.Ins[value].Ty.Size()}";

        public void Finished(byte[] code, ReadOnlySpan<Reloc> relocs)
        {
            var s = new StringBuilder();
            s.Append($"method {name.Replace('\n', ' ')}\n");
            // Корни: пролог, затем всё, куда управление приходит через среду.
            s.Append("root 0");
            foreach (int id in Of(f.Blocks[0]))
            {
                ref Ins i = ref f.Ins[id];
                if (i.Op == Op.Param)
                    s.Append($" {id}@{Place(i.Imm >= 100 ? 16 + (int)(i.Imm - 100) : (int)Abi.Gpr[i.Imm])}:{i.Ty.Size()}");
            }
            s.Append('\n');
            foreach (Block b in _ra.Order)
            {
                bool returned = Array.Exists(_ra.Order, c => !flow.Normal(c) && Array.IndexOf(c.Succ, b.Id) >= 0);
                if (!b.IsHandlerEntry && !b.ReloadsFrame && !returned)
                    continue;
                s.Append($"root {b.Order + 1}");
                foreach (int id in Of(b))
                {
                    if (f.Ins[id].Op == Op.CatchArg && b.IsHandlerEntry)
                        s.Append($" {id}@{Place((int)Reg.RDI)}:8");
                }
                s.Append('\n');
            }
            s.Append("block\n").Append(_copies.GetValueOrDefault(Prolog)).Append($"i #пролог\nnext {_ra.Order[0].Order + 1}/{_ra.Order[0].Preds.Count}\n");
            foreach (Block b in _ra.Order)
                Write(s, b);
            s.Append("end\n");
            string text = s.ToString();
            if (s_file != null)
            {
                lock (s_lock)
                    s_file.Write(text);
            }
            s_prover?.Check(name, text);
        }

        private IEnumerable<int> Of(Block b)
        {
            for (int id = b.First; id != 0; id = f.Ins[id].Next)
                yield return id;
        }

        private void Write(StringBuilder s, Block b)
        {
            s.Append("block\n");
            foreach (int id in Of(b))
            {
                if (f.Ins[id].Op != Op.Phi)
                    continue;
                s.Append($"phi {id}");
                foreach (int arg in f.Phi(id))
                    s.Append(f.Ins[arg].Has(InsFlags.Folded) ? " c" : " ").Append(arg);
                s.Append('\n');
            }
            foreach (int id in Of(b))
            {
                int index = _ra.Index[id];
                s.Append(_copies.GetValueOrDefault(index));
                Instruction(s, id, index * 4);
                s.Append(_after.GetValueOrDefault(index));
            }
            if (!flow.Normal(b))
                return;
            for (int k = 0; k < b.Succ.Length; k++)
            {
                // Один блок дважды среди преемников — два разных входа Phi.
                Block to = f.Blocks[b.Succ[k]];
                int arg = -1;
                for (int j = 0; j <= k; j++)
                {
                    if (b.Succ[j] == to.Id)
                        arg = to.Preds.IndexOf(b.Id, arg + 1);
                }
                s.Append($"next {to.Order + 1}/{(uint)arg}\n");
            }
        }

        private void Instruction(StringBuilder s, int id, int pos)
        {
            ref Ins i = ref f.Ins[id];
            s.Append('i');
            if (i.Op is Op.Phi or Op.Param or Op.CatchArg or Op.RetHi || i.Has(InsFlags.Folded))
            {
                s.Append($" #{i.Op} {id}\n");
                return;
            }
            var list = new UseList(f, new (int, byte)[UseList.Capacity(i)]);
            list.Collect(id);
            foreach ((int v, byte rule) in list.Items)
            {
                s.Append((rule & UseList.Late) != 0 ? " ~" : " <").Append(At(v, pos));
                _reads.Remove((pos >> 2, v));
            }
            string beyond = "";
            foreach ((int index, int v) in _reads)
            {
                if (index == pos >> 2)
                {
                    s.Append(" <").Append(At(v, pos));
                    beyond = " сверх UseList";
                }
            }
            // Запасные регистры портит любая инструкция, вызов обработчика finally — все.
            uint mask = i.Op == Op.CallFinally ? uint.MaxValue : _ra.Clobbers(ref i) | 1u << Shuffler.Scratch | 1u << Shuffler.ScratchX;
            for (int r = 0; r < 32; r++)
            {
                int from = r;
                while (r < 32 && (mask >> r & 1) != 0)
                    r++;
                if (r > from)
                    s.Append($" !{from * 64}-{r * 64}");
            }
            if (i.Ty != Ty.Void && _ra.Of[id] != 0)
                s.Append(" >").Append(At(id, pos + 2));
            // Вторая половина ответа и продолжение async-вызова.
            if (i.Op == Op.Call && i.Sym is CallInfo call && (call.RetHi != Ty.Void || call.Async))
            {
                for (int at = i.Next; at != 0; at = f.Ins[at].Next)
                {
                    if (f.Ins[at].Op == Op.RetHi && f.Ins[at].A == id)
                        s.Append(" >").Append(At(at, pos + 2));
                }
            }
            s.Append($" #{i.Op} {id}{beyond}\n");
        }
    }
}
