// Async: метод, который может приостановиться, сохранить живые переменные в продолжение и начаться снова с той же точки.
// Всё делается при чтении IL, до SSA: точка приостановки становится обычными блоками, и остальные шаги об async не знают.
using System;
using System.Collections.Generic;
using System.Numerics;

using ILCompiler;
using ILCompiler.DependencyAnalysis;

using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;

namespace Sfah.Direct
{
    /// <summary>Что делать с контекстом при продолжении.</summary>
    internal enum Resume : byte
    {
        /// <summary>Вызов не ждёт Task: решает сам вызванный.</summary>
        Plain,
        Captured,
        ThreadPool,
    }

    /// <summary>Одна точка приостановки. Блоки Suspend и Restore заполняются, когда прочитан весь метод и известно, что живо.</summary>
    internal sealed class Suspension
    {
        public Block Suspend, Restore, Next;
        public int Continuation, Result;
        public TypeInfo Ret;
        public Resume Resume;
        public bool Tail, AsTask, InTry;
    }

    internal sealed unsafe partial class Importer
    {
        // Раскладка Continuation: Next в 8, затем ResumeInfo, Flags, State и данные.
        private const int ContResumeInfo = 16, ContFlags = 24, ContState = 28, ContData = 32;
        private const int FlagThreadPool = 1, FlagAsTask = 8;

        /// <summary>Метод собирается по соглашению async; это тело синхронного метода, который возвращает Task; сохраняются ли контексты.</summary>
        private bool _async, _asyncVersion, _saveContexts;
        private int _contParam;
        private int _resumedVar = -1, _threadVar = -1, _execVar = -1, _syncVar = -1, _asyncRetVar = -1;
        private Block _dispatch, _asyncRet;
        private readonly List<Suspension> _suspensions = [];
        /// <summary>Пока выпускается async-вызов: переменная для его rcx, продолжение-аргумент и сами вызовы (у толстого указателя их два).</summary>
        private int _callCont = -1, _callContArg;
        private readonly List<CallInfo> _callInfos = [];
        /// <summary>Приказы SetNextCallAsyncContinuation и TailAwait; rcx последнего вызова в обычном методе.</summary>
        private int _nextCont, _lastCont = -1;
        private bool _nextTail, _awaited;

        // ---------- Вход ----------

        private void PrepareAsync(MethodDesc method)
        {
            _async = _ee.DIsAsync;
            if (!_async)
                return;
            _f.Async = true;
            _asyncVersion = method.SupportsAsyncVersionCodegen();
            _saveContexts = method.RequiresSaveRestoreOfAsyncContexts();
        }

        /// <summary>Развилка на входе: продолжение не null — сразу к месту, где метод остановился. Дальше чтение идёт по обычному пути.</summary>
        private void EnterAsync(Frame fr)
        {
            _dispatch = _f.NewBlock();
            _dispatch.Cold = true;
            Block fresh = _f.NewBlock();
            Branch(Cmp(Cond.Ne, _contParam, Const(0, Ty.Ref)), _dispatch, fresh);
            Enter(fresh);
            if (!_saveContexts)
                return;
            _resumedVar = _f.NewVar(Ty.I32, null);
            StoreVar(_resumedVar, Const(0));
            _threadVar = ContextVar();
            _execVar = ContextVar();
            _syncVar = ContextVar();
            CallAsyncHelper(_ee.DAsyncHelper("CaptureContexts"u8), AddrOf(_threadVar), AddrOf(_execVar), AddrOf(_syncVar));
            // Всё тело лежит в try: при исключении контексты возвращает обработчик fault, при возврате — общий выход.
            var clause = new EhClause { Kind = EhKind.Fault, IL = fr.IL, Order = -1, ZoneId = this, Funclet = _f.FuncletCount++ };
            fr.Root.Try = _f.Eh.Count;
            _f.Eh.Add(clause);
            Block handler = _f.NewBlock();
            handler.Handler = fr.Root.Try;
            handler.Funclet = clause.Funclet;
            handler.IsHandlerEntry = handler.ReloadsFrame = true;
            clause.HandlerBlock = handler.Id;
            Block cur = _cur;
            Enter(handler);
            RestoreContexts();
            End(Op.EndFinally);
            _cur = cur;
            _asyncRet = _f.NewBlock();
            if (fr.Ret.Ty != Ty.Void)
                _asyncRetVar = NewTemp(fr.Ret);
        }

        private int ContextVar()
        {
            int var = _f.NewVar(Ty.Ref, null);
            _f.Vars[var].Escapes = true;
            return var;
        }

        private void RestoreContexts() => CallAsyncHelper(_ee.DAsyncHelper("RestoreContexts"u8), LoadVar(_resumedVar), LoadVar(_threadVar), LoadVar(_execVar), LoadVar(_syncVar));

        private int CallAsyncHelper(MethodDesc method, params ReadOnlySpan<int> values)
        {
            MethodSignature sig = method.Signature;
            if (sig.Length != values.Length)
                throw new NotSupportedYet("помощник async: " + method);
            var call = new CallInfo { Target = _ee.DFactory.MethodEntrypoint(method), Method = method };
            var types = new TypeInfo[values.Length];
            var args = new Slot[values.Length];
            for (int i = 0; i < values.Length; i++)
                args[i] = new Slot { Val = values[i], T = types[i] = TypeInfo.Of(sig[i]) };
            return EmitCall(call, TypeInfo.Of(sig.ReturnType), types, args, false, 0).Val;
        }

        // ---------- Вызов ----------

        private void AsyncCall(ref CORINFO_RESOLVED_TOKEN resolved, ref CORINFO_CALL_INFO info, MethodDesc declared, MethodDesc method, Slot[] args, MethodSignature sig, bool await, in AwaitPattern pattern)
        {
            TypeInfo ret = TypeInfo.Of(sig.ReturnType);
            bool tail = _nextTail;
            _nextTail = false;
            BeginAsyncCall();
            Slot result = DoCall(ref resolved, ref info, declared, method, args, sig);
            if (await)
            {
                _il = pattern.End;
                tail = pattern.Tail && !pattern.AsTask && ret.Ty == _fr.Ret.Ty && _ee.DCanTailAwait(method, info.kind != CORINFO_CALL_KIND.CORINFO_CALL);
            }
            result = EndAsyncCall(result, ret, await ? pattern.Resume : Resume.Plain, tail, await && pattern.AsTask);
            if (ret.Ty != Ty.Void)
                Push(result);
            if (!await || !pattern.Tail)
                return;
            // Вместе с вызовом прочитан и ret. Метод без результата мог вернуть Task<T>: значение лишнее.
            if (_fr.Ret.Ty == Ty.Void && _sp > _base)
                Pop();
            _awaited = true;
            Return();
        }

        private void BeginAsyncCall()
        {
            if (_fr.Parent != null)
                throw new NotSupportedYet("вызов async во встроенном методе");
            if (_async && _cur.Handler >= 0)
                throw new NotSupportedYet("await в обработчике");
            _callCont = _f.NewVar(Ty.Ref, null);
            _callContArg = _nextCont;
            _nextCont = 0;
            _callInfos.Clear();
        }

        /// <summary>Скрытый аргумент-продолжение: у обычного вызова null.</summary>
        private void AddContinuation(CallInfo call, ref ArgWalker walker)
        {
            if (_callCont < 0)
                return;
            AddValue(call, ref walker, _callContArg != 0 ? Coerce(_callContArg, Ty.Ref) : Const(0, Ty.Ref), Ty.Ref);
            call.Async = true;
            _callInfos.Add(call);
        }

        /// <summary>Третий результат async-вызова приходит в rcx. Стоит сразу за вызовом.</summary>
        private void TakeContinuation(CallInfo call, int id)
        {
            if (call.Async)
                StoreVar(_callCont, Emit(Op.RetHi, Ty.Ref, id, imm: 1));
        }

        /// <summary>После async-вызова: в обычном методе продолжение запоминается, в async ставится точка приостановки.</summary>
        private Slot EndAsyncCall(Slot result, TypeInfo ret, Resume resume, bool tail, bool asTask = false)
        {
            int cont = _callCont;
            _callCont = -1;
            if (_callInfos.Count == 0)
                throw new NotSupportedYet("async-вызов без вызова");
            if (!_async)
            {
                _lastCont = cont;
                return result;
            }
            int var = -1;
            if (ret.IsStruct)
            {
                if (result.Kind != SlotKind.Struct)
                    throw new NotSupportedYet("результат await не структура");
                if (!result.Owned || result.Off != 0)
                    Detach(ref result);
                var = result.Val;
            }
            else if (ret.Ty != Ty.Void)
            {
                var = NewTemp(ret);
                StoreVar(var, Coerce(result.Val, ret.Ty));
            }
            List<(int At, Ins Leaf, int Var)> stack = SpillStack();
            var point = new Suspension { Continuation = cont, Result = var, Ret = ret, Resume = resume, Tail = tail, AsTask = asTask };
            for (int t = _cur.Try; t >= 0; t = _f.Eh[t].EnclosingTry)
                point.InTry |= !_saveContexts || t != 0;
            point.Suspend = _f.NewBlock();
            point.Suspend.Cold = true;
            point.Next = NewBlockLike(_cur);
            if (!tail)
            {
                point.Restore = _f.NewBlock();
                point.Restore.Cold = true;
                _suspensions.Add(point);
                foreach (CallInfo call in _callInfos)
                    call.AsyncState = _suspensions.Count;
            }
            Branch(Cmp(Cond.Ne, LoadVar(cont), Const(0, Ty.Ref)), point.Suspend, point.Next);
            if (tail)
            {
                // Самому методу после этого вызова делать нечего: ждать его продолжения будет вызвавший.
                Enter(point.Suspend);
                ReturnSuspended(LoadVar(cont));
            }
            Enter(point.Next);
            foreach ((int at, Ins leaf, int spilled) in stack)
                _stack[at].Val = spilled >= 0 ? LoadVar(spilled) : Emit(leaf.Op, leaf.Ty, leaf.A, imm: leaf.Imm, sub: leaf.Sub, sym: leaf.Sym, flags: leaf.Flags);
            if (ret.IsStruct)
                return StructSlot(var, ret, true);
            if (var >= 0)
                result.Val = LoadVar(var);
            return result;
        }

        // Значения на стеке переживают приостановку в переменных; константы и адреса просто выпускаются заново.
        private List<(int, Ins, int)> SpillStack()
        {
            var stack = new List<(int, Ins, int)>();
            for (int i = _base; i < _sp; i++)
            {
                ref Slot slot = ref _stack[i];
                if (slot.Kind is SlotKind.TypeOf or SlotKind.TypeHandle or SlotKind.Struct)
                    continue;
                Ins ins = _f.Ins[slot.Val];
                if (ins.Op is Op.Const or Op.ConstF or Op.ConstV or Op.SymAddr or Op.LclAddr)
                {
                    stack.Add((i, ins, -1));
                    continue;
                }
                int var = _f.NewVar(ins.Ty, null);
                StoreVar(var, slot.Val);
                stack.Add((i, default, var));
            }
            return stack;
        }

        // ---------- Возврат ----------

        /// <summary>Выход при приостановке: продолжение в rcx, место результата не хранит ссылок.</summary>
        private void ReturnSuspended(int continuation)
        {
            int a = _f.Ret0.IsGc() || _f.RetBuffer >= 0 ? Const(0, _f.Ret0) : 0, b = _f.Ret1.IsGc() ? Const(0, _f.Ret1) : 0;
            End(Op.Ret, a: a, b: b);
            _f.Ins[_cur.Last].C = continuation;
            _cur = null;
        }

        /// <summary>ret async-метода. Ложь — дальше обычный возврат.</summary>
        private bool AsyncReturn()
        {
            if (!_async || _fr.Parent != null || _cur == _asyncRet)
                return false;
            if (_cur.Handler >= 0)
                throw new NotSupportedYet("ret из обработчика");
            if (_asyncVersion && !_awaited)
                AwaitTask();
            _awaited = false;
            if (!_saveContexts)
                return false;
            if (_fr.Ret.Ty != Ty.Void)
                StoreTo(_asyncRetVar, _fr.Ret, PopSlot());
            if (_sp != _base)
                ThrowHelper.ThrowInvalidProgramException();
            JumpTo(_asyncRet);
            return true;
        }

        // Тело синхронного метода кладёт на стек Task: вместо возврата её надо дождаться.
        private void AwaitTask()
        {
            MethodDesc await = _ee.DAwaitReturnCall(out CORINFO_LOOKUP lookup);
            Slot task = PopSlot();
            int inst = await.RequiresInstArg() ? LookupValue(ref lookup) : 0;
            TypeInfo ret = TypeInfo.Of(await.Signature.ReturnType);
            BeginAsyncCall();
            Slot result = EmitCall(new CallInfo { Target = _ee.DEntry(await), Method = await }, ret, [TypeInfo.Of(await.Signature[0])], [task], false, inst);
            result = EndAsyncCall(result, ret, Resume.Plain, tail: true);
            if (ret.Ty != Ty.Void)
                Push(result);
        }

        // ---------- Разбор IL вокруг вызова ----------

        // Те же правила, что у просмотра в ILC (ILImporter.Scanner.cs): он заказывает только то, что по ним нужно.
        private struct AwaitPattern
        {
            public Resume Resume;
            public bool Tail, AsTask;
            public int End;
        }

        private bool MatchAwait(out AwaitPattern found)
        {
            found = default;
            if (!_async || _fr.Parent != null)
                return false;
            byte[] code = _fr.Code;
            int end = _il;
            while (end < code.Length && !_fr.Leader[end])
                end++;
            return end != _il && (_asyncVersion ? MatchTail(code, end, ref found) : MatchTaskAwait(code, end, ref found));
        }

        private bool MatchTaskAwait(byte[] code, int end, ref AwaitPattern found)
        {
            int at = _il, op, arg;
            found.Resume = Resume.Captured;
            if (end - at > 2 * (1 + sizeof(int)))
            {
                bool viaLocal = MatchStoreAddress(code, end, ref at);
                op = IlOp.Next(code, ref at, out _);
                if ((ILOpcode)op is ILOpcode.ldc_i4_0 or ILOpcode.ldc_i4_1)
                {
                    if ((ILOpcode)op == ILOpcode.ldc_i4_0)
                        found.Resume = Resume.ThreadPool;
                    op = IlOp.Next(code, ref at, out arg);
                    if ((ILOpcode)op is not (ILOpcode.call or ILOpcode.callvirt) || !IsTaskMethod(code, arg, "ConfigureAwait", "Task", "Task`1", "ValueTask", "ValueTask`1") || at >= end)
                        return false;
                }
                else if (viaLocal)
                {
                    return false;
                }
                else
                {
                    at = _il;
                }
            }
            op = IlOp.Next(code, ref at, out arg);
            if ((ILOpcode)op != ILOpcode.call || !IsAwait(code, arg))
                return false;
            found.End = at;
            return true;
        }

        private bool MatchTail(byte[] code, int end, ref AwaitPattern found)
        {
            found.Tail = true;
            int at = _il;
            int op = IlOp.Next(code, ref at, out int arg);
            if ((ILOpcode)op == ILOpcode.ret)
            {
                found.End = at;
                return true;
            }
            if ((ILOpcode)op == ILOpcode.newobj)
            {
                if (at >= end || (ILOpcode)code[at] != ILOpcode.ret || !IsTaskMethod(code, arg, ".ctor", "ValueTask", "ValueTask`1"))
                    return false;
                MethodSignature sig = ((MethodDesc)Token(code, arg)).GetTypicalMethodDefinition().Signature;
                if (sig.Length != 1 || sig[0] is not MetadataType task || !IsTaskType(task))
                    return false;
                found.End = at + 1;
                return true;
            }
            at = _il;
            if (!MatchStoreAddress(code, end, ref at) || at >= end || (ILOpcode)IlOp.Next(code, ref at, out arg) != ILOpcode.call)
                return false;
            if (at >= end || (ILOpcode)code[at] != ILOpcode.ret || !IsTaskMethod(code, arg, "AsTask", "ValueTask", "ValueTask`1"))
                return false;
            found.AsTask = true;
            found.End = at + 1;
            return true;
        }

        // stloc X; ldloca X
        private static bool MatchStoreAddress(byte[] code, int end, ref int at)
        {
            int next = at;
            if (next >= end)
                return false;
            int op = IlOp.Next(code, ref next, out int arg);
            int stored = (ILOpcode)op switch
            {
                >= ILOpcode.stloc_0 and <= ILOpcode.stloc_3 => op - (int)ILOpcode.stloc_0, ILOpcode.stloc_s => code[arg], ILOpcode.stloc => BitConverter.ToUInt16(code, arg), _ => -1,
            };
            if (stored < 0 || next >= end)
                return false;
            op = IlOp.Next(code, ref next, out arg);
            int taken = (ILOpcode)op switch { ILOpcode.ldloca_s => code[arg], ILOpcode.ldloca => BitConverter.ToUInt16(code, arg), _ => -1 };
            if (stored != taken)
                return false;
            at = next;
            return true;
        }

        private object Token(byte[] code, int arg) => _fr.IL.GetObject(BitConverter.ToInt32(code, arg));

        private bool IsTaskMethod(byte[] code, int arg, string name, params ReadOnlySpan<string> types) =>
            Token(code, arg) is MethodDesc { IsIntrinsic: true, OwningType: MetadataType owner } method && method.GetName() == name && owner.Module == owner.Context.SystemModule
                && owner.GetNamespace() == "System.Threading.Tasks" && types.Contains(owner.GetName());

        private static bool IsTaskType(MetadataType type) =>
            type.Module == type.Context.SystemModule && type.GetNamespace() == "System.Threading.Tasks" && type.GetName() is "Task" or "Task`1";

        private bool IsAwait(byte[] code, int arg) =>
            Token(code, arg) is MethodDesc { IsIntrinsic: true, OwningType: MetadataType owner } method && method.GetName() == "Await" && IsAsyncHelpers(owner);

        private static bool IsAsyncHelpers(MetadataType type) =>
            type.Module == type.Context.SystemModule && type.GetName() == "AsyncHelpers" && type.GetNamespace() == "System.Runtime.CompilerServices";

        /// <summary>Приказы генератору из AsyncHelpers.</summary>
        private bool AsyncIntrinsic(string name)
        {
            switch (name)
            {
                case "AsyncCallContinuation":
                    if (_lastCont < 0 || _fr.Parent != null)
                        throw new NotSupportedYet("AsyncCallContinuation без async-вызова");
                    PushVar(_lastCont, TObject);
                    return true;
                case "AsyncSuspend":
                    if (!_async || _fr.Parent != null || _saveContexts || _cur.Handler >= 0)
                        throw new NotSupportedYet("AsyncSuspend");
                    ReturnSuspended(Coerce(PopVal(), Ty.Ref));
                    return true;
                case "TailAwait":
                    if (!_async || _fr.Parent != null || _saveContexts)
                        throw new NotSupportedYet("TailAwait");
                    _nextTail = true;
                    return true;
            }
            return false;
        }

        // ---------- Приостановка и продолжение ----------

        /// <summary>Весь IL прочитан: заполняются общий выход, развилка на входе и блоки приостановок.</summary>
        private void FinishAsync(Frame fr)
        {
            if (!_async)
                return;
            _sp = _base = 0;
            // Вход читается первым: до развилки в нём только аргументы.
            if (_suspensions.Count == 0)
            {
                Block first = _f.Blocks[0];
                ref Ins br = ref _f.Ins[first.Last];
                br.Op = Op.Jump;
                br.A = 0;
                first.Succ = [first.Succ[1]];
            }
            if (_saveContexts)
            {
                Enter(_asyncRet);
                RestoreContexts();
                if (fr.Ret.Ty != Ty.Void)
                    PushVar(_asyncRetVar, fr.Ret);
                Return();
            }
            if (_suspensions.Count == 0)
                return;
            _f.AsyncStates = _suspensions.Count;
            var live = new AsyncLiveness(_f);
            live.Run();
            for (int k = 0; k < _suspensions.Count; k++)
                Transform(_suspensions[k], k, live);
            Enter(_dispatch);
            if (_suspensions.Count == 1)
            {
                JumpTo(_suspensions[0].Restore);
                return;
            }
            var targets = new int[_suspensions.Count];
            for (int k = 0; k < targets.Length; k++)
                targets[k] = _suspensions[k].Restore.Id;
            End(Op.Switch, a: Load(Mem.I32, _contParam, ContState, InsFlags.NonFaulting), many: targets);
            _cur = null;
        }

        private struct Saved
        {
            public int Var, Offset;
        }

        private void Transform(Suspension point, int state, AsyncLiveness live)
        {
            // Данные: контексты, исключение, результат, переменные. Первые места малы: их номера хранятся в битах Flags.
            int size = 8, captured = -1, exception = -1, result = -1;
            if (point.Resume == Resume.Captured)
            {
                captured = size;
                size += 8;
            }
            if (point.InTry)
            {
                exception = size;
                size += 8;
            }
            if (point.Result >= 0 && point.Ret.Size != 0)
            {
                result = size;
                size += point.Ret.Size + 7 & ~7;
            }
            List<Saved> saved = Place(point, live, ref size);
            size = size + 7 & ~7;
            var refs = new bool[size / 8];
            refs[0] = true;
            if (captured >= 0)
                refs[captured / 8] = true;
            if (exception >= 0)
                refs[exception / 8] = true;
            if (result >= 0)
                MarkRefs(refs, result, point.Ret, point.Ret.Mem);
            foreach (Saved s in saved)
                MarkRefs(refs, s.Offset, _f.Vars[s.Var].Type, _f.Vars[s.Var].Mem);
            int flags = Index(0, 4, 2) | (captured >= 0 ? Index(captured, 6, 2) : 0) | (exception >= 0 ? Index(exception, 8, 3) : 0) | (result >= 0 ? Index(result, 11, 21) : 0);
            if (point.Resume == Resume.ThreadPool)
                flags |= FlagThreadPool;
            if (point.AsTask)
                flags |= FlagAsTask;

            Enter(point.Suspend);
            int cont = CallHelper(CorInfoHelpFunc.CORINFO_HELP_ALLOC_CONTINUATION, Ty.Ref, LoadVar(point.Continuation), Sym(_ee.DContinuationType(size, refs)));
            _f.Ins[cont].Flags |= InsFlags.NonNull;
            Store(Mem.I64, cont, Sym(_ee.DReadWriteNode(), state * 16), ContResumeInfo, InsFlags.NonFaulting);
            Store(Mem.I32, cont, Const(state), ContState, InsFlags.NonFaulting);
            Store(Mem.I32, cont, Const(flags), ContFlags, InsFlags.NonFaulting);
            foreach (Saved s in saved)
            {
                ref Var var = ref _f.Vars[s.Var];
                if (var.Ty == Ty.Struct)
                    Copy(AddImm(cont, ContData + s.Offset), AddrOf(s.Var), var.Type, InsFlags.NonFaulting);
                else
                    StoreGc(var.Mem, cont, LoadVar(s.Var), ContData + s.Offset, InsFlags.NonFaulting);
            }
            if (_saveContexts && captured >= 0)
                CallAsyncHelper(_ee.DAsyncHelper("FinishSuspensionWithContinuationContext"u8), AddImm(cont, ContData + captured), AddImm(cont, ContFlags), AddImm(cont, ContData), LoadVar(_resumedVar), LoadVar(_execVar), LoadVar(_syncVar));
            else if (_saveContexts)
                CallAsyncHelper(_ee.DAsyncHelper("FinishSuspensionNoContinuationContext"u8), AddImm(cont, ContData), LoadVar(_resumedVar), LoadVar(_execVar), LoadVar(_syncVar));
            else
            {
                if (captured >= 0)
                    CallAsyncHelper(_ee.DAsyncHelper("CaptureContinuationContext"u8), AddImm(cont, ContData + captured), AddImm(cont, ContFlags));
                StoreGc(Mem.Ref, cont, CallAsyncHelper(_ee.DAsyncHelper("CaptureExecutionContext"u8)), ContData, InsFlags.NonFaulting);
            }
            ReturnSuspended(cont);

            Enter(point.Restore);
            foreach (Saved s in saved)
            {
                ref Var var = ref _f.Vars[s.Var];
                if (var.Ty == Ty.Struct)
                    Copy(AddrOf(s.Var), AddImm(_contParam, ContData + s.Offset), var.Type, InsFlags.NonFaulting);
                else
                    StoreVar(s.Var, Load(var.Mem, _contParam, ContData + s.Offset, InsFlags.NonFaulting));
            }
            if (_resumedVar >= 0)
                StoreVar(_resumedVar, Const(1));
            if (exception >= 0)
            {
                int thrown = Load(Mem.Ref, _contParam, ContData + exception, InsFlags.NonFaulting);
                Store(Mem.Ref, _contParam, Const(0, Ty.Ref), ContData + exception, InsFlags.NonFaulting);
                // Бросок стоит в той же области try, что и сам await.
                Block fail = NewBlockLike(point.Next, cold: true), good = _f.NewBlock();
                good.Cold = true;
                Branch(Cmp(Cond.Ne, thrown, Const(0, Ty.Ref)), fail, good);
                Enter(fail);
                CallHelper(CorInfoHelpFunc.CORINFO_HELP_THROWEXACT, Ty.Void, thrown);
                DeadEnd();
                Enter(good);
            }
            if (result >= 0)
            {
                if (point.Ret.IsStruct)
                    Copy(AddrOf(point.Result), AddImm(_contParam, ContData + result), point.Ret, InsFlags.NonFaulting);
                else
                    StoreVar(point.Result, Load(point.Ret.Mem, _contParam, ContData + result, InsFlags.NonFaulting));
                // Продолжение может прожить дольше результата.
                foreach (int at in point.Ret.IsStruct ? point.Ret.GcRefs : point.Ret.Ty == Ty.Ref ? [0] : [])
                    Store(Mem.Ref, _contParam, Const(0, Ty.Ref), ContData + result + at, InsFlags.NonFaulting);
            }
            JumpTo(point.Next);
        }

        // Номер слова данных плюс один; ноль означает, что места нет.
        private static int Index(int offset, int first, int bits)
        {
            int index = 1 + offset / 8;
            if (index >= 1 << bits)
                throw new NotSupportedYet("место в продолжении не помещается в Flags");
            return index << first;
        }

        private static void MarkRefs(bool[] refs, int offset, TypeInfo type, Mem mem)
        {
            if (mem == Mem.Ref)
                refs[offset / 8] = true;
            if (type == null || !type.IsStruct)
                return;
            foreach (int at in type.GcRefs)
            {
                if ((offset + at) % 8 != 0)
                    throw new NotSupportedYet("ссылка не на границе слова");
                refs[(offset + at) / 8] = true;
            }
        }

        private List<Saved> Place(Suspension point, AsyncLiveness live, ref int size)
        {
            var found = new List<(int Var, bool Gc, int Size, int Align)>();
            foreach (int v in live.At(point.Next))
            {
                ref Var var = ref _f.Vars[v];
                if (v == point.Result || v == _f.RetBuffer || v == _f.PInvokeFrame || v == _resumedVar || v == _threadVar || v == _execVar || v == _syncVar)
                    continue;
                // Безымянные куски кадра нужны только внутри одной операции. Внутренние ссылки приостановку не переживают: так задано для async.
                if (var.Ty == Ty.ByRef || (var.Ty == Ty.Struct && (var.Type.Type == null || var.Type.GcByRefs.Length != 0 || var.Type.Size == 0)))
                    continue;
                if (var.Pinned)
                    throw new NotSupportedYet("закреплённая переменная живёт через await");
                int bytes = var.Ty == Ty.Struct ? var.Type.Size : var.Mem.Size(), align = Math.Min(8, var.Ty == Ty.Struct ? var.Type.Align : bytes);
                found.Add((v, var.Ty == Ty.Ref || (var.Ty == Ty.Struct && var.Type.HasGc), bytes, align));
            }
            found.Sort((x, y) => x.Gc != y.Gc ? x.Gc ? -1 : 1 : x.Align != y.Align ? y.Align - x.Align : x.Var - y.Var);
            var saved = new List<Saved>();
            foreach ((int v, bool gc, int bytes, int align) in found)
            {
                int step = gc ? 8 : align;
                size = size + step - 1 & -step;
                saved.Add(new Saved { Var = v, Offset = size });
                size += bytes;
            }
            return saved;
        }
    }

    /// <summary>Живость переменных до SSA, по обращениям и к скалярам, и к структурам в памяти.</summary>
    internal sealed class AsyncLiveness(Func f)
    {
        private readonly Func _f = f;
        private int _words;
        private ulong[] _use, _def, _in;
        // Сколько байтов структуры уже записано в текущем блоке: запись по частям тоже начинает новое значение.
        private readonly Dictionary<int, ulong> _written = [];

        public void Run()
        {
            _words = _f.VarCount + 63 >> 6;
            int count = _f.Blocks.Count;
            _use = new ulong[count * _words];
            _def = new ulong[count * _words];
            _in = new ulong[count * _words];
            foreach (Block b in _f.Blocks)
                Scan(b);
            var row = new ulong[_words];
            bool changed = true;
            while (changed)
            {
                changed = false;
                for (int n = count - 1; n >= 0; n--)
                {
                    Block b = _f.Blocks[n];
                    Array.Clear(row);
                    foreach (int s in b.Succ)
                        Or(row, s);
                    Handlers(b, row);
                    int at = n * _words;
                    for (int w = 0; w < _words; w++)
                        row[w] = _use[at + w] | (row[w] & ~_def[at + w]);
                    // Исключение может случиться до любой записи блока.
                    Handlers(b, row);
                    for (int w = 0; w < _words; w++)
                    {
                        if (row[w] != _in[at + w])
                        {
                            _in[at + w] = row[w];
                            changed = true;
                        }
                    }
                }
            }
        }

        public List<int> At(Block b)
        {
            var list = new List<int>();
            for (int w = 0; w < _words; w++)
            {
                for (ulong bits = _in[b.Id * _words + w]; bits != 0; bits &= bits - 1)
                    list.Add(w * 64 + BitOperations.TrailingZeroCount(bits));
            }
            return list;
        }

        private void Or(ulong[] row, int block)
        {
            for (int w = 0; w < _words; w++)
                row[w] |= _in[block * _words + w];
        }

        private void Handlers(Block b, ulong[] row)
        {
            for (int t = b.Try; t >= 0; t = _f.Eh[t].EnclosingTry)
            {
                for (int c = 0; c < _f.Eh.Count; c++)
                {
                    EhClause eh = _f.Eh[c];
                    if (c != t && eh.SameTryAs != t)
                        continue;
                    Or(row, eh.HandlerBlock);
                    if (eh.Kind == EhKind.Filter)
                        Or(row, eh.FilterBlock);
                }
            }
        }

        private void Scan(Block b)
        {
            _written.Clear();
            for (int id = b.First; id != 0; id = _f.Ins[id].Next)
            {
                ref Ins i = ref _f.Ins[id];
                switch (i.Op)
                {
                    case Op.LdVar: Use(b, i.A); break;
                    case Op.StVar:
                        Address(b, i.C);
                        Def(b, i.A);
                        break;
                    case Op.Store: case Op.StoreRef:
                        Address(b, i.B);
                        Address(b, i.C);
                        Write(b, i.A, i.B != 0 ? -1 : i.Imm, i.Mem.Size());
                        break;
                    case Op.ZeroBlk:
                        Write(b, i.A, 0, i.Imm);
                        break;
                    case Op.CopyBlk:
                        Address(b, i.B);
                        Write(b, i.A, 0, i.Imm);
                        break;
                    case Op.Call:
                    {
                        var call = (CallInfo)i.Sym;
                        for (int k = 0; k < Operands.Count(i); k++)
                        {
                            int v = Operands.At(ref i, k);
                            if (call.BufferVar < 0 || _f.Ins[v].Op != Op.LclAddr || _f.Ins[v].A != call.BufferVar)
                                Address(b, v);
                        }
                        if (call.BufferVar >= 0)
                            Def(b, call.BufferVar);
                        break;
                    }
                    default:
                        for (int k = 0; k < 3; k++)
                            Address(b, Operands.At(ref i, k));
                        break;
                }
            }
        }

        private void Address(Block b, int value)
        {
            if (value != 0 && _f.Ins[value].Op == Op.LclAddr)
                Use(b, _f.Ins[value].A);
        }

        private void Use(Block b, int var)
        {
            int at = b.Id * _words + (var >> 6);
            if ((_def[at] >> (var & 63) & 1) == 0)
                _use[at] |= 1UL << (var & 63);
        }

        private void Def(Block b, int var)
        {
            int at = b.Id * _words + (var >> 6);
            if ((_use[at] >> (var & 63) & 1) == 0)
                _def[at] |= 1UL << (var & 63);
        }

        private void Write(Block b, int address, long offset, long size)
        {
            if (_f.Ins[address].Op != Op.LclAddr || offset < 0)
            {
                Address(b, address);
                return;
            }
            int var = _f.Ins[address].A;
            offset += _f.Ins[address].Imm;
            ref Var v = ref _f.Vars[var];
            int whole = v.Ty == Ty.Struct ? v.Type.Size : v.Mem.Size();
            if (offset == 0 && size >= whole)
            {
                Def(b, var);
                return;
            }
            if (whole > 64 || offset + size > 64)
                return;
            ulong bytes = _written.GetValueOrDefault(var) | Mask(offset, size);
            _written[var] = bytes;
            ulong need = 0;
            if (v.Type?.Leaves is { Length: > 0 } leaves)
            {
                foreach (Leaf leaf in leaves)
                    need |= Mask(leaf.Offset, leaf.Mem.Size());
            }
            else
            {
                need = Mask(0, whole);
            }
            if ((bytes & need) == need)
                Def(b, var);
        }

        private static ulong Mask(long offset, long size) => (size >= 64 ? ulong.MaxValue : (1UL << (int)size) - 1) << (int)offset;
    }
}
