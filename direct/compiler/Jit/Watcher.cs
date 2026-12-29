// Кто следит за распределением регистров и выпуском кода одного метода: запись Trace и внешние проверки из verified/. Не включён никто — генератор видит null.
using System;
using System.Collections.Generic;

using Internal.IL;
using Internal.JitInterface;

namespace Sfah.Direct
{
    /// <summary>Каждый берёт те вызовы, которые ему нужны. NotSupportedYet из любого отдаёт метод RyuJIT, причина попадает в журнал.</summary>
    internal interface IWatcher
    {
        /// <summary>Вызывается до выпуска кода: выпуск забирает перестановки из распределителя.</summary>
        void Allocation(RegAlloc ra) { }

        /// <summary>Всё, что будет выпущено с этого места, пришло отсюда.</summary>
        void From(int pos, Origin origin, int ins = 0) { }

        /// <summary>Один шаг перестановки: внутри происхождения, которое идёт сейчас.</summary>
        void Step(int pos, in Step step) { }
        void StepEnd(int pos) { }

        /// <summary>Инструкция с номером pos / 4 прочла значение там, куда его положил распределитель.</summary>
        void Read(int pos, int value) { }

        /// <summary>Байты готовы, ILC ещё ничего не получил.</summary>
        void Finished(byte[] code, ReadOnlySpan<Reloc> relocs) { }
    }

    internal sealed class Watchers(List<IWatcher> all) : IWatcher
    {
        public static IWatcher Of(Trace trace, CorInfoImpl ee, Func f, Flow flow, MethodIL il)
        {
            if (trace == null && !Planter.Enabled && !Exporter.Enabled && !PairExporter.Enabled)
                return null;
            var all = new List<IWatcher>();
            // Порча первой: остальные должны увидеть её.
            if (Planter.Enabled)
                all.Add(new Planter(f, flow, ee.DMethod));
            if (trace != null)
                all.Add(trace);
            if (Exporter.Enabled)
                all.Add(new Exporter(f, flow, ee.DMethod.ToString()));
            if (PairExporter.Enabled)
                all.Add(new PairExporter(ee.DMethod, il));
            return all.Count == 1 ? all[0] : new Watchers(all);
        }

        public void Allocation(RegAlloc ra) => all.ForEach(w => w.Allocation(ra));
        public void From(int pos, Origin origin, int ins) => all.ForEach(w => w.From(pos, origin, ins));
        public void StepEnd(int pos) => all.ForEach(w => w.StepEnd(pos));
        public void Read(int pos, int value) => all.ForEach(w => w.Read(pos, value));

        public void Step(int pos, in Step step)
        {
            foreach (IWatcher w in all)
                w.Step(pos, step);
        }

        public void Finished(byte[] code, ReadOnlySpan<Reloc> relocs)
        {
            foreach (IWatcher w in all)
                w.Finished(code, relocs);
        }
    }
}
