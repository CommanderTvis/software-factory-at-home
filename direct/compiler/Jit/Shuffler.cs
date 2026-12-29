// Порядок параллельной пересылки: из набора «одновременно» — по одному шагу, со всеми запасными регистрами. Выпуск кода его исполняет, проверка проигрывает.
using System.Collections.Generic;

namespace Sfah.Direct
{
    /// <summary>Одна пересылка. Through — запасной регистр, через который она идёт и который портит, -1 — никакого.</summary>
    internal readonly record struct Step(Move Move, int Through);

    internal static class Shuffler
    {
        public const int Scratch = (int)Reg.R11, ScratchX = 16 + (int)Xmm.X15;

        /// <summary>Ни один источник не теряется, кольца рвутся через запасной регистр. Константы пишутся последними, когда запасные уже свободны. pending пустеет.</summary>
        public static void Order(List<Move> pending, List<Step> steps)
        {
            steps.Clear();
            // Запасной регистр, в котором лежит разорванное кольцо. Больше одного сразу не бывает: новое рвут, когда прежнее кончилось.
            int held = -1;
            int places = 0;
            foreach (Move m in pending)
                places += m.Leaf == 0 ? 1 : 0;
            while (pending.Count != 0)
            {
                bool moved = false;
                for (int k = 0; k < pending.Count; k++)
                {
                    Move m = pending[k];
                    if (m.Leaf != 0 && places != 0 && m.To != RegAlloc.None)
                        continue;
                    if (m.Leaf == 0 && m.From == m.To || m.To == RegAlloc.None)
                    {
                        pending.RemoveAt(k--);
                        places -= m.Leaf == 0 ? 1 : 0;
                        moved = true;
                        continue;
                    }
                    bool busy = false;
                    for (int j = 0; j < pending.Count && !busy; j++)
                        busy = j != k && pending[j].Leaf == 0 && pending[j].From == m.To;
                    if (busy)
                        continue;
                    int through = -1;
                    if (m.To >= RegAlloc.FirstSlot && (m.Leaf != 0 || m.From >= RegAlloc.FirstSlot))
                    {
                        // Из кадра в кадр слово идёт через свой запасной, а если тот занят кольцом — через другой. Константа всегда через свой, см. LeafTo.
                        bool xmm = m.Leaf != 0 || held < 0 ? m.Ty.IsXmm() : held == Scratch;
                        if (!xmm && m.Ty.IsVector())
                            throw new NotSupportedYet("кольцо векторов в кадре");
                        through = xmm ? ScratchX : Scratch;
                    }
                    steps.Add(new Step(m, through));
                    pending.RemoveAt(k--);
                    places -= m.Leaf == 0 ? 1 : 0;
                    if (m.Leaf == 0 && m.From == held && !pending.Exists(o => o.Leaf == 0 && o.From == held))
                        held = -1;
                    moved = true;
                }
                if (moved || pending.Count == 0)
                    continue;
                // Кольцо: первый источник уходит в запасной регистр.
                Move c = pending.Find(m => m.Leaf == 0);
                held = c.Ty.IsXmm() ? ScratchX : Scratch;
                steps.Add(new Step(c with { To = held }, -1));
                for (int k = 0; k < pending.Count; k++)
                {
                    if (pending[k].Leaf == 0 && pending[k].From == c.From)
                        pending[k] = pending[k] with { From = held };
                }
            }
        }
    }
}
