// Методы synchronized: монитор берётся после пролога и отпускается на каждом выходе. Устройство то же, что у RyuJIT
// в fgAddSyncMethodEnterExit: тело обёрнуто в try с обработчиком fault, а флаг в кадре говорит, взят ли монитор.
using System;

using ILCompiler;
using ILCompiler.DependencyAnalysis;

using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;

namespace Sfah.Direct
{
    internal sealed unsafe partial class Importer
    {
        /// <summary>Объект, на котором стоит монитор, и флаг «взят». -1 — метод обычный.</summary>
        private int _lockVar = -1, _heldVar = -1;

        /// <summary>Открывает область try вокруг всего тела и берёт монитор. Дальше блоки метода попадают в неё сами.</summary>
        private void EnterLock(Frame fr, MethodDesc method)
        {
            if (!method.Signature.IsStatic && fr.ArgTypes[0].Ty != Ty.Ref)
                throw new NotSupportedYet("synchronized у структуры");
            int owner = method.Signature.IsStatic ? ClassLock(method) : fr.Args[0].Val;
            _lockVar = _f.NewVar(Ty.Ref, null);
            StoreVar(_lockVar, owner);
            _heldVar = _f.NewVar(Ty.I64, null);
            _f.Vars[_heldVar].Escapes = true;
            StoreVar(_heldVar, Const(0, Ty.I64));

            var clause = new EhClause { Kind = EhKind.Fault, IL = fr.IL, Order = fr.Regions.Length, ZoneId = fr.Root, Funclet = _f.FuncletCount++ };
            int region = _f.Eh.Count;
            _f.Eh.Add(clause);
            fr.Root.Try = region;

            Block start = _cur, handler = _f.NewBlock();
            handler.Handler = region;
            handler.Funclet = clause.Funclet;
            handler.IsHandlerEntry = handler.ReloadsFrame = handler.Reachable = true;
            clause.HandlerBlock = handler.Id;
            _cur = handler;
            LeaveLock();
            End(Op.EndFinally);

            _cur = start;
            Block body = _f.NewBlock();
            body.Try = region;
            body.Reachable = true;
            JumpTo(body);
            _cur = body;
            CallHelper(CorInfoHelpFunc.CORINFO_HELP_MON_ENTER, Ty.Void, LoadVar(_lockVar), AddrOf(_heldVar));
        }

        /// <summary>Отпускает монитор, если он взят.</summary>
        private void LeaveLock() => CallHelper(CorInfoHelpFunc.CORINFO_HELP_MON_EXIT, Ty.Void, LoadVar(_lockVar), AddrOf(_heldVar));

        /// <summary>Перед ret: сам возврат стоит уже вне области try.</summary>
        private void ReleaseLock()
        {
            if (_lockVar < 0)
                return;
            LeaveLock();
            Block exit = _f.NewBlock();
            exit.Reachable = true;
            exit.IlOffset = _opStart;
            JumpTo(exit);
            _cur = exit;
        }

        // Статический метод стоит на объекте Type своего класса. В общем коде класс известен только из скрытого аргумента.
        private int ClassLock(MethodDesc method)
        {
            int handle;
            if (method.IsSharedByGenericInstantiations)
            {
                handle = GenericContext();
                if (method.RequiresInstMethodDescArg())
                    handle = CallHelper(CorInfoHelpFunc.CORINFO_HELP_GETCLASSFROMMETHODPARAM, Ty.I64, handle);
            }
            else
            {
                ISymbolNode ready = _ee.DRuntimeType(method.OwningType);
                if (ready != null)
                    return StringObject(ready);
                ISymbolNode type = _ee.DMethodTable(method.OwningType);
                handle = type.RepresentsIndirectionCell ? Load(Mem.I64, Sym(type), flags: InsFlags.NonFaulting | InsFlags.Invariant) : Sym(type);
            }
            return CallHelper(CorInfoHelpFunc.CORINFO_HELP_GETSYNCFROMCLASSHANDLE, Ty.Ref, handle);
        }
    }
}
