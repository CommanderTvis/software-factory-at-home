// Сборка одного метода: чтение IL, упрощение, распределение регистров, машинный код.
using System;
using System.Collections.Generic;

using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;

namespace Sfah.Direct
{
    internal sealed class DirectCompiler
    {
        private readonly CorInfoImpl _ee;
        private readonly Func _f = new();
        private readonly Flow _flow;
        private readonly Locals _locals;
        private readonly Optimizer _optimizer;
        private readonly Loops _loops;
        private readonly Branches _branches;
        private readonly Quiet _quiet;
        private readonly Lowering _lowering;
        private readonly RegAlloc _regs;
        private readonly Emitter _emitter;

        public DirectCompiler(CorInfoImpl ee)
        {
            _ee = ee;
            _flow = new Flow(_f);
            _locals = new Locals(_f, _flow);
            _optimizer = new Optimizer(_f, _flow);
            _loops = new Loops(_f, _flow);
            _branches = new Branches(_f, _flow);
            _quiet = new Quiet(_f, _flow);
            _lowering = new Lowering(_f, _flow);
            _regs = new RegAlloc(_f, _flow);
            _emitter = new Emitter(_ee, _f, _flow, _regs);
        }

        /// <summary>null — метод собран и передан ILC. Иначе причина, по которой он остаётся другому генератору.</summary>
        public string Compile(MethodIL il)
        {
            _f.Reset();
            bool dump = _dump = DirectOptions.Trace == null && DirectOptions.Dumps(_ee.DMethod);
            Trace trace = _trace = DirectOptions.Traces(_ee.DMethod) ? new Trace(_ee, _f, _flow, il) : null;
            IWatcher watcher = Watchers.Of(trace, _ee, _f, _flow, il);
            try
            {
                Import(il);
                // Дальше инструкции только переделываются: новая относится к той же строке, что и соседняя.
                _f.At = -1;
                if (trace != null)
                {
                    // До первого обхода предшественники ещё не посчитаны; дальше их считает обход, порядок тот же.
                    _flow.Compute();
                    trace.Stage("import", _flow.Live.ToArray());
                }
                Optimize();
                _flow.Refresh(_f);
                if (dump)
                {
                    Console.WriteLine("== " + _ee.DMethod);
                    Dumper.Print(Console.Out, _f, _flow.Live.ToArray());
                }
                _lowering.Run();
                trace?.Stage("lowering", _flow.Live.ToArray());
                _regs.Run();
                watcher?.Allocation(_regs);
                if (dump)
                    Dumper.Print(Console.Out, _f, _regs.Order, _regs);
                if (DirectOptions.Check)
                    new Verifier(_f, _flow, _regs).Run();
                _emitter.Run(trace, watcher);
                trace?.Save(DirectOptions.Trace);
                return null;
            }
            catch (Exception bug) when (bug is not NotSupportedYet && Named(bug))
            {
                throw;
            }
            catch (NotSupportedYet no)
            {
                return no.Message;
            }
            catch (InvalidOperationException) when (dump)
            {
                Dumper.Print(Console.Out, _f, _flow.Live.ToArray());
                throw;
            }
            catch (Exception bug) when (!DirectOptions.Strict && bug is InvalidOperationException or ArgumentException or IndexOutOfRangeException or NullReferenceException or KeyNotFoundException)
            {
                return "внутренняя ошибка: " + bug.Message;
            }
        }

        private void Import(MethodIL il)
        {
            var joints = new Dictionary<(int, int), Joint>();
            for (int turn = 0; ; turn++)
            {
                (_f.Lined, _f.At) = (_ee.DLined, 0);
                try
                {
                    new Importer(_ee, _f, joints).ImportRoot(il);
                    return;
                }
                catch (NotSupportedYet no) when (no.Again && turn < 32)
                {
                    // Каждое чтение узнаёт о стеке что-то новое. Столько общих мест, чтобы дойти до предела, у настоящего метода не бывает.
                    _f.Reset();
                    _ee.DForget();
                }
            }
        }

        // Имя метода при поломке самого генератора. Исключение идёт дальше.
        private bool Named(Exception bug)
        {
            Console.Error.WriteLine($"прямой генератор: {bug.GetType().Name} в {_ee.DMethod}{bug.StackTrace?.Split('\n')[0]}");
            return false;
        }

        private bool _dump;
        private Trace _trace;

        private void Check(string after, string stage)
        {
            _trace?.Stage(stage, _flow.Live.ToArray());
            if (_dump && DirectOptions.Stages)
            {
                Console.WriteLine("-- " + after);
                Dumper.Print(Console.Out, _f, _flow.Live.ToArray());
            }
            if (DirectOptions.Check)
                Verifier.Ssa(_f, _flow, after);
        }

        private void Optimize()
        {
            _flow.Compute();
            if (_quiet.Run())
            {
                _flow.Compute();
                _quiet.Forget();
            }
            _loops.Shape();
            _trace?.Stage("shape", _flow.Live.ToArray());
            _locals.PromotePlain();
            _locals.ForgetVars();
            Check("переменные", "vars");
            _optimizer.Run();
            Check("упрощение", "simplify");
            _locals.PromoteFields();
            _locals.ForgetVars();
            Check("переменные", "fields");
            int more = 1;
            for (int round = 0; round < 3 && more != 0; round++)
            {
                more = _optimizer.Run() ? 1 : 0;
                Check("упрощение " + round, "simplify" + round);
                if (round == 0 && _loops.Hoist(_optimizer))
                {
                    more = 1;
                    Check("циклы", "loops");
                }
                if (round < 2 && _branches.Run())
                {
                    more = 1;
                    Check("ветвления", "branches" + round);
                }
            }
            // Последний круг ничего не изменил: лишнее он уже убрал сам.
            if (more != 0)
                _optimizer.RemoveDead();
            if (new TailCalls(_f, _flow).Run(_ee.DMethod))
            {
                _flow.Refresh(_f);
                _optimizer.RemoveDead();
            }
            if (_loops.OpenStatics(_ee.DStaticReady))
            {
                _flow.Refresh(_f);
                _optimizer.RemoveDead();
            }
            if (_loops.Merge())
                _flow.Refresh(_f);
            Check("чистка", "cleanup");
        }
    }
}
