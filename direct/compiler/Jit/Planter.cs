// Портит распределение регистров: так проверяются сами проверки (mise run direct:check -- proven). В обычной сборке выключен.
//   SFAH_DIRECT_PLANT=вид:файл   виды: drop, dropleaf, leaf, narrow, from, to; в файл — метод, что испорчено, и ответ Verifier.cs
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

using Internal.TypeSystem;

namespace Sfah.Direct
{
    internal sealed class Planter(Func f, Flow flow, MethodDesc method) : IWatcher
    {
        private static readonly string[] s_plan = Environment.GetEnvironmentVariable("SFAH_DIRECT_PLANT")?.Split(':');
        private static readonly StreamWriter s_log = s_plan != null ? new StreamWriter(s_plan[1]) { AutoFlush = true } : null;
        private static readonly Lock s_lock = new();

        public static bool Enabled => s_plan != null;

        /// <summary>Портит одну пересылку, которую выбирает хеш имени, и спрашивает Verifier. Нечего портить — метод остаётся как есть.</summary>
        public void Allocation(RegAlloc ra)
        {
            string kind = s_plan[0], name = method.ToString();
            var found = new List<(int[] Where, int Index, int Move)>();
            foreach (int[] where in new[] { ra.Before, ra.Edge, ra.After, ra.Start })
            {
                for (int n = 0; n < (where == ra.Start ? ra.Order.Length : ra.InsTotal); n++)
                {
                    for (int at = where[n]; at != 0; at = ra.Moves[at].Next)
                    {
                        Move m = ra.Moves[at];
                        bool fits = kind switch
                        {
                            "drop" => m.Leaf == 0,
                            "dropleaf" => m.Leaf != 0,
                            "leaf" => m.Leaf != 0 && Other(f, m.Leaf) != 0,
                            "narrow" => m.Leaf == 0 && m.Ty.Is64(),
                            "from" => m.Leaf == 0,
                            "to" => Alone(ra, where[n], Beside(m.To)),
                            _ => throw new InvalidOperationException("вид порчи " + kind),
                        };
                        if (fits)
                            found.Add((where, n, at));
                    }
                }
            }
            if (found.Count == 0)
                return;
            (int[] list, int index, int bad) = found[(int)(DirectOptions.HashOf(name) % (uint)found.Count)];
            ref Move move = ref ra.Moves[bad];
            string what = $"{f.Ins[move.Value].Op} #{move.Value} {move.Ty} {(move.Leaf != 0 ? "=#" + move.Leaf : move.From)}->{move.To} {(list == ra.Before ? "перед" : list == ra.Edge ? "ребро" : list == ra.After ? "после" : "начало")} {index}";
            switch (kind)
            {
                case "drop": case "dropleaf":
                {
                    ref int link = ref list[index];
                    while (link != bad)
                        link = ref ra.Moves[link].Next;
                    link = move.Next;
                    break;
                }
                case "leaf": move.Leaf = Other(f, move.Leaf); break;
                case "narrow": move.Ty = Ty.I32; break;
                case "from": move.From = Beside(move.From); break;
                case "to": move.To = Beside(move.To); break;
            }
            string answer = "принял";
            try
            {
                new Verifier(f, flow, ra).Run();
            }
            catch (InvalidOperationException e)
            {
                answer = "отверг\t" + e.Message;
            }
            lock (s_lock)
                s_log.WriteLine($"{name}\t{what}\t{answer}");
        }

        // Двух пересылок в одно место RegAlloc не выдаёт.
        private static bool Alone(RegAlloc ra, int at, int to)
        {
            for (; at != 0; at = ra.Moves[at].Next)
            {
                if (ra.Moves[at].To == to)
                    return false;
            }
            return true;
        }

        // Константа того же типа с другим числом.
        private static int Other(Func f, int leaf)
        {
            for (int id = 1; id < f.InsCount; id++)
            {
                if (f.Ins[id].Op == Op.Const && f.Ins[leaf].Op == Op.Const && f.Ins[id].Ty == f.Ins[leaf].Ty && f.Ins[id].Imm != f.Ins[leaf].Imm)
                    return id;
            }
            return 0;
        }

        // Соседний регистр того же рода; место в кадре превращается в регистр.
        private static int Beside(int loc) => loc switch { 0 => 1, < 16 => 0, 16 => 17, < 32 => 16, _ => 0 };
    }
}
