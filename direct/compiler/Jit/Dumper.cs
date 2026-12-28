// Печать промежуточного представления для разработки.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Sfah.Direct
{
    internal static class Dumper
    {
        public static void Print(TextWriter to, Func f, IReadOnlyList<Block> blocks, RegAlloc ra = null)
        {
            var s = new StringBuilder();
            foreach (Block b in blocks)
            {
                s.Append($"B{b.Id}: preds=[{string.Join(' ', b.Preds)}] succ=[{string.Join(' ', b.Succ)}] try={b.Try} fn={b.Funclet} loop={b.LoopDepth}{(b.IsLoopHead ? " head" : "")}{(b.Cold ? " cold" : "")}{(b.IsHandlerEntry ? " handler" : "")}{(b.ReloadsFrame ? " reload" : "")}");
                if (ra != null)
                {
                    s.Append($" pos={b.From}..{b.To}");
                    Moves(s, ra, ra.Start[b.Order], "старт");
                }
                s.AppendLine();
                for (int id = b.First; id != 0; id = f.Ins[id].Next)
                {
                    ref Ins i = ref f.Ins[id];
                    if (ra != null)
                        Moves(s, ra, ra.Before[ra.Index[id]], "до");
                    s.Append(ra == null ? "  " : $"  {ra.Index[id] * 4,5} ").Append($"#{id}");
                    if (ra != null && ra.Of[id] != 0)
                        s.Append('@').Append(Place(ra.At(id, i.Op is Op.Param or Op.CatchArg or Op.Phi ? b.From : ra.Index[id] * 4 + 2)));
                    s.Append($" = {i.Op}.{i.Ty}");
                    if (i.Op == Op.Phi)
                    {
                        foreach (int arg in f.Phi(id))
                            s.Append($" #{arg}");
                    }
                    else
                    {
                        for (int k = 0; k < Operands.Count(i); k++)
                        {
                            int v = Operands.At(ref i, k);
                            if (v == 0)
                                continue;
                            s.Append($" {(char)('a' + k)}#{v}");
                            if (ra != null && ra.Of[v] != 0)
                                s.Append('@').Append(Place(ra.At(v, ra.Index[id] * 4)));
                        }
                    }
                    if (i.Op is Op.LclAddr or Op.LdVar or Op.StVar)
                        s.Append($" v{i.A}");
                    if (i.Op == Op.Cmp)
                        s.Append($" {i.Cond}");
                    else if (i.Sub != 0)
                        s.Append($" sub={(i.Op is Op.Load or Op.Store or Op.StoreRef ? i.Mem : i.Sub)}");
                    if (i.Scale != 0)
                        s.Append($" *{i.Scale}");
                    if (i.Imm != 0 || i.Op == Op.Const)
                        s.Append($" imm={i.Imm}");
                    if (i.Sym is CallInfo call)
                    {
                        s.Append($" {call.Kind} {call.Method?.ToString() ?? call.Target?.ToString()} [");
                        for (int k = 0; k < call.ArgCount; k++)
                            s.Append($" {call.Args[k].Place}{call.Args[k].Loc}");
                        s.Append(" ]");
                    }
                    else if (i.Sym != null)
                    {
                        s.Append($" {i.Sym}");
                    }
                    if (i.Flags != 0)
                        s.Append($" <{i.Flags}>");
                    s.AppendLine($" x{i.Uses}");
                    if (ra != null)
                    {
                        Moves(s, ra, ra.Edge[ra.Index[id]], "ребро");
                        Moves(s, ra, ra.After[ra.Index[id]], "после");
                    }
                }
            }
            if (ra != null)
            {
                for (int k = 1; k < ra.IntervalCount; k++)
                {
                    ref RegAlloc.Interval i = ref ra.Intervals[k];
                    if (i.Parent == k)
                        s.AppendLine($"  #{i.Value}: {ra.Describe(k)}");
                }
            }
            to.Write(s.ToString());
        }

        private static string Place(int loc) => loc < 0 ? "?" : loc < 16 ? ((Reg)loc).ToString() : loc < 32 ? "X" + (loc - 16) : "S" + (loc - 32);

        private static void Moves(StringBuilder s, RegAlloc ra, int at, string when)
        {
            if (at == 0)
                return;
            s.Append($"        {when}:");
            for (; at != 0; at = ra.Moves[at].Next)
            {
                Move m = ra.Moves[at];
                s.Append($" #{m.Value} {(m.Leaf != 0 ? "=#" + m.Leaf : Place(m.From))}->{Place(m.To)};");
            }
            s.AppendLine();
        }
    }
}
