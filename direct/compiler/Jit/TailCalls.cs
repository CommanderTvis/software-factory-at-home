using ILCompiler;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Sfah.Direct
{
    /// <summary>
    /// Вызов, за которым сразу идёт возврат его же результата, становится прыжком: кадр снимается до него.
    /// Так делает и RyuJIT, и это видно снаружи: по стекам исключений и по глубине рекурсии.
    /// </summary>
    internal sealed class TailCalls(Func f, Flow flow)
    {
        private readonly Func _f = f;
        private readonly Flow _flow = flow;

        public bool Run(MethodDesc root)
        {
            bool changed = false;
            // Из точки входа и из NoInlining не прыгают: их ждут увидеть в стеке.
            bool allowed = !root.IsNoInlining && !(root is EcmaMethod em && em.Module.EntryPoint == root);
            // Async-метод обязан сам вернуть rcx: ноль или своё продолжение. После прыжка там был бы мусор вызванного.
            bool possible = !_f.Async && _f.Eh.Count == 0 && !_f.HasLocAlloc && !_f.HasPInvoke && _f.ReverseFrame < 0;
            for (int v = 0; v < _f.VarCount && possible; v++)
                // С кадром исчезло бы и закрепление, а вызванному могли передать указатель на закреплённое. RyuJIT отказывается так же.
                possible = !_f.Vars[v].Exposed && !_f.Vars[v].Pinned;
            foreach (Block b in _flow.Live)
            {
                for (int id = b.Last; id != 0; id = _f.Ins[id].Prev)
                {
                    if (_f.Ins[id].Op != Op.Call)
                        continue;
                    var call = (CallInfo)_f.Ins[id].Sym;
                    if (call.MustJump)
                    {
                        // Вызванный оставил бы в rcx мусор, а вызвавший прочёл бы его как продолжение.
                        if (_f.Async)
                            throw new NotSupportedYet("прыжок из async");
                        // Адреса своих переменных после прыжка — забота того, кто написал tail. или jmp.
                        // С localloc RyuJIT зовёт по tail. обычным образом, но только если localloc не стал переменной.
                        if (_f.HasLocAlloc && call.TailSite)
                            throw new NotSupportedYet("tail. рядом с localloc");
                        // RyuJIT прыгает и отсюда, но закрепление исчезает вместе с кадром. Наш код так не делает никогда.
                        for (int v = 0; v < _f.VarCount; v++)
                        {
                            if (_f.Vars[v].Pinned)
                                throw new NotSupportedYet("прыжок рядом с закреплённой переменной");
                        }
                        if (b.Funclet != 0)
                            throw new NotSupportedYet("прыжок из обработчика");
                        Cut(b, id);
                        changed = true;
                    }
                    else if (call.TailSite && possible && allowed && Fits(call) && Returns(b, id))
                    {
                        Cut(b, id);
                        changed = true;
                    }
                }
            }
            return changed;
        }

        // Аргументы в стеке ложатся на место наших собственных.
        private bool Fits(CallInfo call) =>
            call.StackSize <= _f.IncomingStack && !call.NoReturn && !call.Unmanaged && !call.KillAll && !call.NoGc && call.Kind != CallKind.Tail && !(call.Method?.RequireSecObject ?? false);

        // После вызова до самого ret нет ничего, кроме пустых переходов и переноса результата.
        private bool Returns(Block b, int id)
        {
            var call = (CallInfo)_f.Ins[id].Sym;
            int lo = call.Ret == Ty.Void ? 0 : id, hi = 0;
            int at = _f.Ins[id].Next;
            for (int guard = 0; guard < 64; guard++)
            {
                for (; at != 0; at = _f.Ins[at].Next)
                {
                    ref Ins i = ref _f.Ins[at];
                    switch (i.Op)
                    {
                        case Op.RetHi when i.A == id:
                            hi = at;
                            continue;
                        case Op.Mov when i.A == lo && i.Ty == call.Ret:
                            lo = at;
                            continue;
                        case Op.Nop: case Op.Phi: case Op.Const: case Op.SymAddr:
                            continue;
                        case Op.Ret:
                            return i.A == lo && i.B == hi && (call.RetHi == Ty.Void || hi != 0);
                        case Op.Jump:
                            break;
                        default:
                            return false;
                    }
                    break;
                }
                if (at == 0)
                    return false;
                Block next = _f.Blocks[b.Succ[0]];
                if (next.Funclet != b.Funclet || next.IsLoopHead)
                    return false;
                int from = next.Preds.IndexOf(b.Id), newLo = lo, newHi = hi;
                for (int p = next.First; p != 0 && _f.Ins[p].Op == Op.Phi; p = _f.Ins[p].Next)
                {
                    int value = _f.PhiArgs[_f.Ins[p].A + from];
                    if (value == lo && lo != 0)
                        newLo = p;
                    else if (value == hi && hi != 0)
                        newHi = p;
                }
                (lo, hi, b, at) = (newLo, newHi, next, next.First);
            }
            return false;
        }

        private void Cut(Block b, int id)
        {
            var call = (CallInfo)_f.Ins[id].Sym;
            call.Jump = true;
            for (int at = b.Last; at != id;)
            {
                int prev = _f.Ins[at].Prev;
                _f.Remove(at);
                at = prev;
            }
            int end = _f.NewIns(Op.Unreachable, Ty.Void);
            _f.Append(b, end);
            b.Succ = [];
        }
    }
}
