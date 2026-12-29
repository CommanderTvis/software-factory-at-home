// try, внутри которого нечему бросить: обработчик никогда не запустится, а переменные больше не обязаны лежать в кадре.
namespace Sfah.Direct
{
    internal sealed class Quiet(Func f, Flow flow)
    {
        private readonly Func _f = f;
        private readonly Flow _flow = flow;

        /// <summary>Истина — какие-то области исчезли, обход блоков надо повторить.</summary>
        public bool Run()
        {
            if (_f.Eh.Count == 0)
                return false;
            var loud = new bool[_f.Eh.Count];
            var used = new bool[_f.Eh.Count];
            foreach (Block b in _flow.Live)
            {
                if (b.Try < 0 || used[b.Try] && loud[b.Try])
                    continue;
                used[b.Try] = true;
                bool throws = false;
                for (int id = b.First; id != 0 && !throws; id = _f.Ins[id].Next)
                    throws = Throws(_f.Ins[id]);
                for (int t = b.Try; throws && t >= 0; t = _f.Eh[t].EnclosingTry)
                    loud[t] = true;
            }
            bool changed = false;
            foreach (Block b in _flow.Live)
            {
                int t = b.Try;
                while (t >= 0 && !loud[t])
                    t = _f.Eh[t].EnclosingTry;
                if (t == b.Try)
                    continue;
                b.Try = t;
                changed = true;
            }
            foreach (EhClause eh in _f.Eh)
            {
                while (eh.EnclosingTry >= 0 && !loud[eh.EnclosingTry])
                    eh.EnclosingTry = _f.Eh[eh.EnclosingTry].EnclosingTry;
            }
            return changed;
        }

        /// <summary>После обхода: если не осталось ни try, ни обработчиков, метод обычный.</summary>
        public void Forget()
        {
            foreach (Block b in _flow.Live)
            {
                if (b.Try >= 0 || b.Handler >= 0 || b.Funclet != 0)
                    return;
            }
            _f.Eh.Clear();
        }

        private bool Throws(in Ins i)
        {
            switch (i.Op)
            {
                case Op.StVar: case Op.Param: case Op.CatchArg: case Op.KeepAlive: case Op.Br: case Op.Jump: case Op.Switch: case Op.EndFinally: case Op.EndFilter: case Op.CatchRet:
                    return false;
                case Op.Store:
                    return !i.Has(InsFlags.NonFaulting) && _f.Ins[i.A].Op != Op.LclAddr;
                case Op.Load:
                    return !i.Has(InsFlags.NonFaulting) && _f.Ins[i.A].Op != Op.LclAddr;
                case Op.Div: case Op.Rem: case Op.DivU: case Op.RemU:
                    return !i.Has(InsFlags.NonFaulting) && !(_f.Ins[i.B] is { Op: Op.Const, Imm: not (0 or -1) });
                case Op.Unreachable: case Op.Ret:
                    return true;
                default:
                    return Operands.HasEffect(i);
            }
        }
    }
}
