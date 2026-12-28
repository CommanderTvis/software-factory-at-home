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
        private readonly Lowering _lowering;
        private readonly RegAlloc _regs;
        private readonly Emitter _emitter;

        public DirectCompiler(CorInfoImpl ee)
        {
            _ee = ee;
            _flow = new Flow(_f);
            _locals = new Locals(_f, _flow);
            _optimizer = new Optimizer(_f, _flow);
            _lowering = new Lowering(_f, _flow);
            _regs = new RegAlloc(_f, _flow);
            _emitter = new Emitter(_ee, _f, _flow, _regs);
        }

        /// <summary>null — метод собран и передан ILC. Иначе причина, по которой он остаётся другому генератору.</summary>
        public string Compile(MethodIL il)
        {
            _f.Reset();
            bool dump = _dump = DirectOptions.Dumps(_ee.DMethod);
            try
            {
                new Importer(_ee, _f).ImportRoot(il);
                Optimize();
                _flow.Refresh(_f);
                if (dump)
                {
                    Console.WriteLine("== " + _ee.DMethod);
                    Dumper.Print(Console.Out, _f, _flow.Live.ToArray());
                }
                _lowering.Run();
                _regs.Run();
                if (dump)
                    Dumper.Print(Console.Out, _f, _regs.Order, _regs);
                if (DirectOptions.Check)
                    new Verifier(_f, _flow, _regs).Run();
                _emitter.Run();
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

        // Имя метода при поломке самого генератора. Исключение идёт дальше.
        private bool Named(Exception bug)
        {
            Console.Error.WriteLine($"прямой генератор: {bug.GetType().Name} в {_ee.DMethod}");
            return false;
        }

        private bool _dump;

        private void Check(string after)
        {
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
            _locals.PromotePlain();
            _locals.ForgetVars();
            Check("переменные");
            _optimizer.Run();
            Check("упрощение");
            _locals.PromoteFields();
            _locals.ForgetVars();
            Check("переменные");
            for (int round = 0, more = 1; round < 3 && more != 0; round++)
            {
                more = _optimizer.Run() ? 1 : 0;
                Check("упрощение " + round);
            }
            _optimizer.RemoveDead();
            if (new TailCalls(_f, _flow).Run(_ee.DMethod))
            {
                _flow.Refresh(_f);
                _optimizer.RemoveDead();
            }
            Check("чистка");
        }
    }
}
