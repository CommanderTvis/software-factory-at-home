using System;
using System.Collections.Generic;

namespace Sfah.Direct
{
    internal static class FlowPhis
    {
        /// <summary>Пересчитывает граф после удаления переходов и блоков. Аргументы Phi переставляются под новых предшественников.</summary>
        public static void Refresh(this Flow flow, Func f)
        {
            var old = new List<(Block Block, int[] Preds)>();
            foreach (Block b in flow.Live)
            {
                if (b.First != 0 && f.Ins[b.First].Op == Op.Phi)
                    old.Add((b, [.. b.Preds]));
            }
            flow.Compute();
            foreach ((Block b, int[] before) in old)
            {
                if (!b.Reachable)
                    continue;
                Span<int> places = stackalloc int[0];
                if (b.Preds.Count > 0)
                    places = b.Preds.Count <= 64 ? stackalloc int[b.Preds.Count] : new int[b.Preds.Count];
                bool same = before.Length == places.Length;
                for (int i = 0; i < places.Length; i++)
                {
                    places[i] = Array.IndexOf(before, b.Preds[i]);
                    if (places[i] < 0)
                        throw new InvalidOperationException("новый предшественник у блока с Phi");
                    same &= places[i] == i || before[i] == b.Preds[i];
                }
                if (same)
                    continue;
                for (int id = b.First; id != 0 && f.Ins[id].Op == Op.Phi; id = f.Ins[id].Next)
                {
                    Span<int> args = f.Phi(id);
                    int[] copy = args.ToArray();
                    f.Ins[id].B = places.Length;
                    args = f.Phi(id);
                    for (int i = 0; i < places.Length; i++)
                        args[i] = copy[places[i]];
                }
            }
        }
    }
}
