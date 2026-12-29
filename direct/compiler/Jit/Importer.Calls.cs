// Вызовы: соглашение SysV, виды диспетчеризации, девиртуализация, встраивание, пролог метода.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

using ILCompiler;
using ILCompiler.DependencyAnalysis;

using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;

namespace Sfah.Direct
{
    internal static class Abi
    {
        // Порядок целых аргументов: rdi, rsi, rdx, rcx, r8, r9.
        public static readonly byte[] Gpr = [7, 6, 2, 1, 8, 9];
        public const int MaxGpr = 6, MaxXmm = 8;
    }

    /// <summary>Раскладка аргументов одного вызова или входа в метод.</summary>
    internal struct ArgWalker
    {
        public int Gprs, Xmms, Stack;

        public int Gpr() => Gprs < Abi.MaxGpr ? Gprs++ : -1;
        public int Xmm() => Xmms < Abi.MaxXmm ? Xmms++ : -1;

        public int OnStack(int size)
        {
            int at = Stack;
            Stack += (size + 7) & ~7;
            return at;
        }

        /// <summary>Структура идёт в регистрах, только если туда помещаются все её половины.</summary>
        public readonly bool Fits(TypeInfo type)
        {
            if (!type.InRegs)
                return false;
            int g = Gprs, x = Xmms;
            Count(type.Reg0, ref g, ref x);
            if (type.EightBytes > 1)
                Count(type.Reg1, ref g, ref x);
            return g <= Abi.MaxGpr && x <= Abi.MaxXmm;
        }

        private static void Count(Mem mem, ref int g, ref int x)
        {
            if (mem.ToTy().IsXmm())
                x++;
            else
                g++;
        }
    }

    internal sealed unsafe partial class Importer
    {
        // ---------- Выпуск вызова ----------

        internal int DirectCall(ISymbolNode target, Ty ret, params ReadOnlySpan<int> args)
        {
            var call = new CallInfo { Target = target, Ret = ret, IlOffset = _opStart };
            var walker = new ArgWalker();
            foreach (int arg in args)
                AddValue(call, ref walker, arg, _f.Ins[arg].Ty);
            return Finish(call, ref walker);
        }

        internal int CallHelper(CorInfoHelpFunc helper, Ty ret, params ReadOnlySpan<int> args)
        {
            int id = DirectCall(_ee.DHelper(helper), ret, args);
            var call = (CallInfo)_f.Ins[id].Sym;
            call.Helper = helper;
            call.NoReturn = helper is CorInfoHelpFunc.CORINFO_HELP_THROW or CorInfoHelpFunc.CORINFO_HELP_RETHROW or CorInfoHelpFunc.CORINFO_HELP_THROWEXACT;
            return id;
        }

        /// <summary>Вызов, который можно объединить с таким же и поднять из цикла.</summary>
        private int PureCall(ISymbolNode target, Ty ret, params ReadOnlySpan<int> args)
        {
            int id = DirectCall(target, ret, args);
            MarkPure(id);
            if (ret == Ty.Ref)
                _f.Ins[id].Flags |= InsFlags.NonNull;
            return id;
        }

        private void MarkPure(int id) => ((CallInfo)_f.Ins[id].Sym).Pure = true;

        private void AddValue(CallInfo call, ref ArgWalker walker, int val, Ty ty)
        {
            if (ty.IsVector())
            {
                call.Add(val, ty, ArgPlace.Stack, walker.OnStack(ty.Size()));
                return;
            }
            int reg = ty.IsFloat() ? walker.Xmm() : walker.Gpr();
            if (reg >= 0)
                call.Add(val, ty, ty.IsFloat() ? ArgPlace.Xmm : ArgPlace.Gpr, reg);
            else
                call.Add(val, ty, ArgPlace.Stack, walker.OnStack(8));
        }

        private void AddArg(CallInfo call, ref ArgWalker walker, TypeInfo type, Slot slot)
        {
            if (!type.IsStruct)
            {
                int val = Coerce(slot.Kind == SlotKind.Struct ? StructAsValue(ref slot) : slot.Val, type.Ty);
                // Старшие биты короткого целого не обещаны: как у RyuJIT, их убирает вызываемый, см. Prologue.
                AddValue(call, ref walker, val, type.Ty);
                return;
            }
            if (slot.Kind != SlotKind.Struct)
            {
                int var = NewTemp(type);
                StoreSlot(type, AddrOf(var), slot);
                slot = StructSlot(var, type, true);
            }
            if (walker.Fits(type))
            {
                AddValue(call, ref walker, Load(type.Reg0, AddrOf(slot.Val, slot.Off), flags: InsFlags.NonFaulting), type.Reg0.ToTy());
                if (type.EightBytes > 1)
                    AddValue(call, ref walker, Load(type.Reg1, AddrOf(slot.Val, slot.Off + type.Off1), flags: InsFlags.NonFaulting), type.Reg1.ToTy());
                return;
            }
            call.Add(StructAddr(slot), Ty.Struct, ArgPlace.StackCopy, walker.OnStack(type.Size), type.Size, type);
        }

        /// <summary>Короткое целое на стеке IL всегда расширено до 32 бит. Возвращённое расширяет вызываемый, аргумент — тоже он.</summary>
        internal int Extend(int val, Mem mem)
        {
            Op op = mem switch { Mem.I8 => Op.Sext8, Mem.U8 => Op.Zext8, Mem.I16 => Op.Sext16, Mem.U16 => Op.Zext16, _ => Op.Nop };
            if (op == Op.Nop)
                return val;
            ref Ins i = ref _f.Ins[val];
            if (i.Op == Op.Const)
            {
                long v = op switch { Op.Sext8 => (sbyte)i.Imm, Op.Zext8 => (byte)i.Imm, Op.Sext16 => (short)i.Imm, _ => (ushort)i.Imm };
                return v == i.Imm ? val : Const(v);
            }
            if (i.Op == op || (i.Op is Op.Load or Op.LdVar && i.Mem == mem) || (i.Op == Op.Cmp && mem != Mem.I8) || (i.Op == Op.Call && i.Sym is CallInfo { Small: var small } && small == mem))
                return val;
            return Emit(op, Ty.I32, val);
        }

        private bool AtTail()
        {
            if (_tail && _fr.Parent != null)
            {
                // Встраивание с настоящим хвостовым вызовом внутри потеряло бы прыжок. RyuJIT такое тоже не встраивает.
                Abort("tail. во встроенном методе");
                return false;
            }
            // Из synchronized и из точки входа для неуправляемого кода не прыгают: им есть что сделать после вызова. ECMA велит считать, что tail. там не написан.
            _tailPrefix = _tail &= _lockVar < 0 && _f.ReverseFrame < 0;
            _tailSite = _tail || (_il < _fr.Code.Length && _fr.Code[_il] == (byte)ILOpcode.ret && (_fr.Parent == null || _fr.TailSite));
            return true;
        }

        private int Finish(CallInfo call, ref ArgWalker walker)
        {
            call.StackSize = walker.Stack;
            call.RetInXmm = call.Ret.IsXmm();
            _f.HasCalls = true;
            SaveExposed();
            return Emit(Op.Call, call.Ret, call.TargetVal, sym: call);
        }

        /// <summary>Вызов с сигнатурой IL. Скрытые аргументы идут в порядке: this, буфер результата, контекст дженерика.</summary>
        private Slot EmitCall(CallInfo call, TypeInfo ret, TypeInfo[] types, Slot[] args, bool hasThis, int inst)
        {
            var walker = new ArgWalker();
            int from = 0;
            if (hasThis)
            {
                AddArg(call, ref walker, types[0], args[0]);
                from = 1;
            }
            int buffer = -1;
            bool viaBuffer = ret.Ty.IsVector() || (ret.IsStruct && !ret.InRegs);
            call.MustJump = _tailPrefix && WouldJump(call, ret, types, hasThis, viaBuffer, inst != 0);
            if (viaBuffer && call.MustJump)
            {
                // Возврата сюда не будет: результат пишет сразу тот, кому передали управление. Своя переменная остаётся пустой.
                buffer = NewTemp(ret);
                AddValue(call, ref walker, LoadVar(_f.RetBuffer), Ty.I64);
            }
            else if (viaBuffer)
            {
                buffer = NewTemp(ret);
                _f.Vars[buffer].Escapes = true;
                AddValue(call, ref walker, AddrOf(buffer), Ty.I64);
                call.BufferVar = buffer;
            }
            if (inst != 0)
                AddValue(call, ref walker, inst, Ty.I64);
            AddContinuation(call, ref walker);
            for (int i = from; i < args.Length; i++)
                AddArg(call, ref walker, types[i], args[i]);
            if (call.Unmanaged)
                call.XmmCount = walker.Xmms;
            call.IlOffset = _opStart;
            call.TailSite = _tailSite && (!_tailPrefix || call.MustJump);
            // Прыжок ничем не заменить: ни прошлым ответом, ни пропуском.
            call.Pure &= !call.MustJump;
            if (viaBuffer || ret.Ty == Ty.Void)
            {
                call.Ret = Ty.Void;
                TakeContinuation(call, Finish(call, ref walker));
                return viaBuffer ? ret.IsStruct ? StructSlot(buffer, ret, true) : new Slot { Val = LoadVar(buffer), T = ret } : default;
            }
            if (!ret.IsStruct)
            {
                call.Ret = ret.Ty;
                call.Small = ret.Mem;
                int id = Finish(call, ref walker);
                TakeContinuation(call, id);
                if (call.Unmanaged && ret.Mem is Mem.I8 or Mem.U8 or Mem.I16 or Mem.U16 && call.Unmanaged)
                {
                    call.Small = Mem.None;
                    id = Extend(id, ret.Mem);
                }
                return new Slot { Val = id, T = ret, Cls = ret.Ty == Ty.Ref ? ret.Type : null, Exact = ret.Ty == Ty.Ref && IsExact(ret.Type) };
            }
            call.Ret = ret.Reg0.ToTy();
            if (ret.EightBytes > 1)
            {
                call.RetHi = ret.Reg1.ToTy();
                call.RetHiInXmm = call.RetHi.IsXmm();
            }
            int lo = Finish(call, ref walker), hi = 0;
            if (ret.EightBytes > 1)
                hi = Emit(Op.RetHi, call.RetHi, lo);
            TakeContinuation(call, lo);
            int var = NewTemp(ret);
            Store(ret.Reg0, AddrOf(var), lo, 0, InsFlags.NonFaulting);
            if (hi != 0)
                Store(ret.Reg1, AddrOf(var, ret.Off1), hi, 0, InsFlags.NonFaulting);
            return StructSlot(var, ret, true);
        }

        /// <summary>Прыгнул бы RyuJIT по tail. (fgCanFastTailCall): аргументы помещаются на место наших, а результат возвращается так же. Иначе это обычный вызов.</summary>
        private bool WouldJump(CallInfo call, TypeInfo ret, TypeInfo[] types, bool hasThis, bool viaBuffer, bool inst)
        {
            if (call.Unmanaged || viaBuffer && _f.RetBuffer < 0)
                return false;
            if (call.Method is { IsIntrinsic: true })
                throw new NotSupportedYet("tail. перед встроенным методом");
            var walker = new ArgWalker();
            if (hasThis)
                walker.Gpr();
            if (viaBuffer)
                walker.Gpr();
            if (inst)
                walker.Gpr();
            for (int i = hasThis ? 1 : 0; i < types.Length; i++)
            {
                TypeInfo type = types[i];
                if (type.IsStruct && walker.Fits(type))
                {
                    _ = type.Reg0.ToTy().IsXmm() ? walker.Xmm() : walker.Gpr();
                    if (type.EightBytes > 1)
                        _ = type.Reg1.ToTy().IsXmm() ? walker.Xmm() : walker.Gpr();
                    continue;
                }
                if (type.IsStruct || type.Ty.IsVector() || (type.Ty.IsFloat() ? walker.Xmm() : walker.Gpr()) < 0)
                    walker.OnStack(type.IsStruct || type.Ty.IsVector() ? type.Size : 8);
            }
            return walker.Stack <= _f.IncomingStack && SameReturn(_fr.Ret, ret);
        }

        // Те же правила, что в impTailCallRetTypeCompatible.
        private static bool SameReturn(TypeInfo mine, TypeInfo theirs)
        {
            if (mine.Ty == Ty.Void)
                return true;
            if (theirs.Ty == Ty.Void)
                return false;
            if (mine.IsStruct || theirs.IsStruct)
                return mine.Type == theirs.Type && mine.Type != null ? true : throw new NotSupportedYet("tail. с другой структурой в ответе");
            return mine.Ty == theirs.Ty && !(mine.Ty is Ty.I32 && mine.Mem.Size() != theirs.Mem.Size());
        }

        /// <summary>jmp: управление переходит к другому методу с теми же аргументами, какие они сейчас.</summary>
        private void JumpAway(int token)
        {
            if (_fr.Parent != null)
            {
                Abort("jmp");
                return;
            }
            if (_sp != _base || _cur.Try >= 0 || _cur.Handler >= 0 || _f.ReverseFrame >= 0)
                ThrowHelper.ThrowInvalidProgramException();
            // У async-варианта метода другой тип ответа, чем в его IL.
            if (_async)
                throw new NotSupportedYet("jmp в async");
            CORINFO_RESOLVED_TOKEN resolved = Resolve(token, CorInfoTokenKind.CORINFO_TOKENKIND_Method);
            MethodDesc target = _ee.DMethodOf(resolved.hMethod);
            MethodSignature mine = _fr.Method.Signature, theirs = target.Signature;
            if (mine.Length != theirs.Length || mine.IsStatic != theirs.IsStatic || TypeInfo.Of(theirs.ReturnType) is var ret && (ret.Ty != _fr.Ret.Ty || ret.Mem != _fr.Ret.Mem))
                throw new NotSupportedYet("jmp с другой сигнатурой");
            // Где стандартный генератор считает такую программу негодной, а где нет, решает он сам.
            if (target.HasInstantiation || _fr.Method.HasInstantiation || target.RequiresInstArg() || _ctxVar >= 0 || target.IsPInvoke || target.IsAbstract || target.IsAsyncCall())
                throw new NotSupportedYet("jmp в общий код или к неуправляемому методу");
            TypeInfo[] types = _fr.ArgTypes;
            for (int i = mine.IsStatic ? 0 : 1; i < types.Length; i++)
            {
                // Аргументы не перекладываются: места у обоих методов обязаны совпасть.
                TypeInfo other = TypeInfo.Of(theirs[i - (mine.IsStatic ? 0 : 1)]);
                if (other != types[i] && (other.IsStruct || types[i].IsStruct || other.Ty.IsXmm() != types[i].Ty.IsXmm() || other.Ty.IsVector()))
                    throw new NotSupportedYet("jmp с другими аргументами");
            }
            var args = new Slot[types.Length];
            for (int i = 0; i < args.Length; i++)
            {
                LdArg(i);
                args[i] = Pop();
            }
            var call = new CallInfo { Target = _ee.DEntry(target), Method = target, IlOffset = _opStart, MustJump = true, Ret = Ty.Void };
            var walker = new ArgWalker();
            int from = 0;
            if (!mine.IsStatic)
            {
                AddArg(call, ref walker, types[0], args[0]);
                from = 1;
            }
            if (_f.RetBuffer >= 0)
                AddValue(call, ref walker, LoadVar(_f.RetBuffer), Ty.I64);
            for (int i = from; i < args.Length; i++)
                AddArg(call, ref walker, types[i], args[i]);
            Finish(call, ref walker);
            DeadEnd();
        }

        private Slot[] PopArgs(int count)
        {
            var args = new Slot[count];
            for (int i = count - 1; i >= 0; i--)
                args[i] = PopSlot();
            return args;
        }

        // ---------- call и callvirt ----------

        private void Call(int token, bool isVirtual)
        {
            _tail = false;
            _readonly = false;
            TypeDesc constrained = _constrained;
            _constrained = null;
            // Ожидание Task, которую метод вернул бы, заменяется вызовом его async-варианта.
            bool await = MatchAwait(out AwaitPattern pattern);
            CORINFO_RESOLVED_TOKEN resolved = await ? Resolve(token, CorInfoTokenKind.CORINFO_TOKENKIND_Await) : default;
            if (resolved.hMethod == null)
            {
                await = false;
                resolved = Resolve(token, CorInfoTokenKind.CORINFO_TOKENKIND_Method);
            }
            CORINFO_RESOLVED_TOKEN constraint = _constrainedResolved;
            MethodDesc declared = _ee.DMethodOf(resolved.hMethod);
            var flags = CORINFO_CALLINFO_FLAGS.CORINFO_CALLINFO_ALLOWINSTPARAM | CORINFO_CALLINFO_FLAGS.CORINFO_CALLINFO_SECURITYCHECKS;
            if (isVirtual)
                flags |= CORINFO_CALLINFO_FLAGS.CORINFO_CALLINFO_CALLVIRT;
            CORINFO_CALL_INFO info;
            _ee.DGetCallInfo(ref resolved, constrained != null ? &constraint : null, flags, &info);
            MethodDesc method = _ee.DMethodOf(info.hMethod);
            bool async = method.IsAsyncCall();
            if (await && !async)
                throw new NotSupportedYet("нет async-варианта");

            MethodSignature sig = declared.Signature;
            bool hasThis = !sig.IsStatic;
            int count = sig.Length + (hasThis ? 1 : 0);
            if (_sp - _base < count)
                throw new NotSupportedYet("плохой стек IL");
            if (!await && TryIntrinsic(method, declared, ref resolved, ref info, constrained, count))
                return;
            if (_abort != null)
                return;
            Slot[] args = PopArgs(count);
            if (hasThis)
            {
                if (info.thisTransform == CORINFO_THIS_TRANSFORM.CORINFO_DEREF_THIS)
                {
                    args[0] = LoadSlot(TypeInfo.Of(constrained), args[0].Val);
                }
                else if (info.thisTransform == CORINFO_THIS_TRANSFORM.CORINFO_BOX_THIS)
                {
                    constraint.tokenType = CorInfoTokenKind.CORINFO_TOKENKIND_Constrained;
                    args[0] = BoxValue(constrained, ref constraint, LoadSlot(TypeInfo.Of(constrained), args[0].Val));
                    if (_abort != null)
                        return;
                }
                if (args[0].Kind == SlotKind.Struct)
                    throw new NotSupportedYet("структура вместо this");
            }
            if (async)
            {
                AsyncCall(ref resolved, ref info, declared, method, args, sig, await, pattern);
                return;
            }
            Slot result = DoCall(ref resolved, ref info, declared, method, args, sig);
            if (_abort == null && _cur != null && !sig.ReturnType.IsVoid)
                Push(result);
        }

        private TypeInfo[] ArgTypes(MethodDesc method, MethodSignature sig, bool hasThis)
        {
            var types = new TypeInfo[sig.Length + (hasThis ? 1 : 0)];
            int at = 0;
            if (hasThis)
                types[at++] = method == null ? TObject : method.OwningType.IsValueType ? TByRef : TObject;
            for (int i = 0; i < sig.Length; i++)
                types[at + i] = TypeInfo.Of(sig[i]);
            return types;
        }

        private Slot DoCall(ref CORINFO_RESOLVED_TOKEN resolved, ref CORINFO_CALL_INFO info, MethodDesc declared, MethodDesc method, Slot[] args, MethodSignature sig)
        {
            bool hasThis = !sig.IsStatic;
            TypeInfo ret = TypeInfo.Of(sig.ReturnType);
            TypeInfo[] types = ArgTypes(method, sig, hasThis);
            switch (info.kind)
            {
                case CORINFO_CALL_KIND.CORINFO_CALL:
                    break;
                case CORINFO_CALL_KIND.CORINFO_CALL_CODE_POINTER:
                {
                    if (hasThis && info.nullInstanceCheck)
                        NullCheck(args[0].Val);
                    int target = LookupValue(ref info.codePointerOrStubLookup);
                    return _abort != null ? default : FatCall(target, ret, types, args, hasThis);
                }
                case CORINFO_CALL_KIND.CORINFO_VIRTUALCALL_VTABLE:
                case CORINFO_CALL_KIND.CORINFO_VIRTUALCALL_STUB:
                case CORINFO_CALL_KIND.CORINFO_VIRTUALCALL_LDVIRTFTN:
                {
                    if (Devirtualize(ref resolved, ref info, method, args, ret, types, out Slot result) || _abort != null)
                        return result;
                    if (Guess(ref resolved, ref info, method, args, ret, types, out result) || _abort != null)
                        return result;
                    return VirtualCall(ref info, method, ret, types, args);
                }
                default:
                    throw new NotSupportedYet("вызов " + info.kind);
            }

            if (hasThis && info.nullInstanceCheck)
                NullCheck(args[0].Val);
            int inst = _nextContext;
            if (inst != 0)
            {
                // Контекст задан явно: тело с ним не встраивается, аргумент передаётся как есть.
                _nextContext = 0;
                if (!method.RequiresInstArg())
                    throw new NotSupportedYet("явный контекст у метода без скрытого аргумента");
                return Conclude(new CallInfo { Target = _ee.DSymbol(info.codePointerOrStubLookup.constLookup.addr), Method = method }, method, ret, types, args, hasThis, inst);
            }
            bool wantsInst = method.RequiresInstArg() || method.IsArrayAddressMethod();
            CORINFO_CONST_LOOKUP instLookup = info.instParamLookup;
            if (!info.exactContextNeedsRuntimeLookup || !wantsInst)
            {
                // Встраиваться может и метод, которому нужен контекст: он известен при сборке.
                if (TryInline(method, info.contextHandle, args, out Slot inlined))
                    return inlined;
                if (_abort != null)
                    return default;
                if (wantsInst)
                    inst = Sym(_ee.DSymbol(instLookup.addr));
            }
            else
            {
                if (TryInline(method, info.contextHandle, args, out Slot inlined))
                    return inlined;
                if (_abort != null)
                    return default;
                inst = method.RequiresInstMethodDescArg() ? MethodDictionary(ref resolved) : ParentHandle(ref resolved, CorInfoTokenKind.CORINFO_TOKENKIND_Method);
                if (_abort != null)
                    return default;
            }
            if (method.IsPInvoke && !_ee.DPInvokeStubRequired(method))
                return UnmanagedCall(_ee.DPInvokeTarget(method), 0, method, sig, ret, types, args);
            var call = new CallInfo { Target = _ee.DSymbol(info.codePointerOrStubLookup.constLookup.addr), Method = method };
            return Conclude(call, method, ret, types, args, hasThis, inst);
        }

        private Slot Conclude(CallInfo call, MethodDesc method, TypeInfo ret, TypeInfo[] types, Slot[] args, bool hasThis, int inst)
        {
            call.NoReturn = _callCont < 0 && DoesNotReturn(method);
            call.Pure = IsLibm(method);
            Slot result = EmitCall(call, ret, types, args, hasThis, inst);
            if (call.NoReturn)
            {
                _cur.Cold = true;
                DeadEnd();
            }
            return result;
        }

        /// <summary>Функция математической библиотеки: ответ зависит только от аргументов, как считает и RyuJIT (IsMathIntrinsic).</summary>
        private static bool IsLibm(MethodDesc method)
        {
            if (!method.IsIntrinsic && !method.IsInternalCall || method.OwningType is not MetadataType { Module: var module } type || module != method.Context.SystemModule)
                return false;
            if (type.GetName() is not ("Math" or "MathF" or "RuntimeImports"))
                return false;
            return method.GetName().ToLowerInvariant() is "acos" or "acosf" or "acosh" or "acoshf" or "asin" or "asinf" or "asinh" or "asinhf" or "atan" or "atanf" or "atanh" or "atanhf"
                or "atan2" or "atan2f" or "cbrt" or "cbrtf" or "cos" or "cosf" or "cosh" or "coshf" or "exp" or "expf" or "log" or "logf" or "log2" or "log2f" or "log10" or "log10f"
                or "pow" or "powf" or "sin" or "sinf" or "sinh" or "sinhf" or "tan" or "tanf" or "tanh" or "tanhf";
        }

        private int MethodDictionary(ref CORINFO_RESOLVED_TOKEN resolved)
        {
            CORINFO_RESOLVED_TOKEN token = resolved;
            // У async-варианта свой словарь с другой раскладкой: вид токена терять нельзя.
            if (token.tokenType != CorInfoTokenKind.CORINFO_TOKENKIND_Await)
                token.tokenType = CorInfoTokenKind.CORINFO_TOKENKIND_Method;
            return TokenValue(ref token);
        }

        private static readonly ConcurrentDictionary<MethodDesc, bool> s_noReturn = new();

        /// <summary>Короткий метод без ret: он всегда бросает исключение.</summary>
        private bool DoesNotReturn(MethodDesc method)
        {
            if (method.IsPInvoke || method.IsIntrinsic || method.IsAbstract || method.IsInternalCall || method.IsRuntimeImplemented || method.IsNoInlining)
                return false;
            MethodDesc key = method.GetTypicalMethodDefinition();
            // Тело, которое может измениться, постоянный компилятор обязан читать каждый раз: так он узнаёт, кого правка задела.
            bool keep = !ILCompiler.Resident.Enabled || key is Internal.TypeSystem.Ecma.EcmaMethod { Module.IsTracked: false };
            if (keep && s_noReturn.TryGetValue(key, out bool known))
                return known;
            bool result = false;
            MethodIL il = null;
            try
            {
                il = method.IsUnboxingThunk() ? null : _ee.DCompilation.GetMethodIL(method);
            }
            catch (TypeSystemException)
            {
                // Тело без IL бросит при вызове, но это дело самого метода.
            }
            if (il != null && il.GetILBytes() is { Length: < 200 } code)
            {
                result = true;
                int at = 0;
                while (at < code.Length && result)
                {
                    int op = IlOp.Next(code, ref at, out _);
                    result = (ILOpcode)op is not (ILOpcode.ret or ILOpcode.jmp);
                }
            }
            if (keep)
                s_noReturn[key] = result;
            return result;
        }

        private Slot VirtualCall(ref CORINFO_CALL_INFO info, MethodDesc method, TypeInfo ret, TypeInfo[] types, Slot[] args)
        {
            int self = Coerce(args[0].Val, Ty.Ref);
            args[0].Val = self;
            switch (info.kind)
            {
                case CORINFO_CALL_KIND.CORINFO_VIRTUALCALL_VTABLE:
                {
                    if ((info.methodFlags & (uint)CorInfoFlag.CORINFO_FLG_DELEGATE_INVOKE) != 0)
                        return DelegateInvoke(ret, types, args);
                    int table = Load(Mem.I64, self, 0, InsFlags.Invariant);
                    var call = new CallInfo { Kind = CallKind.IndirectMem, TargetVal = table, TargetDisp = (int)_ee.DVTableOffset(method), Method = method };
                    return EmitCall(call, ret, types, args, true, 0);
                }
                case CORINFO_CALL_KIND.CORINFO_VIRTUALCALL_STUB:
                {
                    int cell;
                    if (info.codePointerOrStubLookup.lookupKind.needsRuntimeLookup)
                    {
                        cell = LookupValue(ref info.codePointerOrStubLookup);
                        if (_abort != null)
                            return default;
                    }
                    else
                    {
                        cell = Sym(_ee.DSymbol(info.codePointerOrStubLookup.constLookup.addr));
                    }
                    var call = new CallInfo { Target = _ee.DHelper(CorInfoHelpFunc.CORINFO_HELP_INTERFACEDISPATCH_FOR_SLOT), CellVal = cell, Method = method };
                    return EmitCall(call, ret, types, args, true, 0);
                }
                default:
                {
                    int target = VirtualTarget(ref info, method, self);
                    return _abort != null ? default : FatCall(target, ret, types, args, true, method.HasInstantiation);
                }
            }
        }

        private int VirtualTarget(ref CORINFO_CALL_INFO info, MethodDesc method, int self)
        {
            NullCheck(self);
            if (method.HasInstantiation)
            {
                int cell = LookupValue(ref info.codePointerOrStubLookup);
                return _abort != null ? 0 : CallHelper(CorInfoHelpFunc.CORINFO_HELP_GVMLOOKUP_FOR_SLOT, Ty.I64, self, cell);
            }
            if (info.exactContextNeedsRuntimeLookup)
                throw new NotSupportedYet("ldvirtftn в общем коде");
            return DirectCall(_ee.DSymbol(info.codePointerOrStubLookup.constLookup.addr), Ty.I64, self);
        }

        private Slot DelegateInvoke(TypeInfo ret, TypeInfo[] types, Slot[] args)
        {
            int self = args[0].Val;
            args[0] = new Slot { Val = Load(Mem.Ref, self, 16), T = TObject };
            return EmitCall(new CallInfo { Kind = CallKind.IndirectMem, TargetVal = self, TargetDisp = 24 }, ret, types, args, true, 0);
        }

        /// <summary>Вызов по указателю, который может быть «толстым»: бит 2 означает пару из адреса и контекста дженерика.</summary>
        private Slot FatCall(int target, TypeInfo ret, TypeInfo[] types, Slot[] args, bool hasThis, bool fat = true)
        {
            if (!fat)
                return EmitCall(new CallInfo { Kind = CallKind.Indirect, TargetVal = target }, ret, types, args, hasThis, 0);
            SaveExposed();
            int result = ret.Ty == Ty.Void ? -1 : NewTemp(ret);
            Block thick = NewBlockLike(_cur), thin = NewBlockLike(_cur), next = NewBlockLike(_cur);
            Branch(Cmp(Cond.Eq, Bin(Op.And, Ty.I64, target, Const(2, Ty.I64)), Const(0, Ty.I64)), thin, thick);
            for (int i = 0; i < args.Length; i++)
                args[i].Owned = false;
            Enter(thin);
            Slot value = EmitCall(new CallInfo { Kind = CallKind.Indirect, TargetVal = target }, ret, types, (Slot[])args.Clone(), hasThis, 0);
            if (result >= 0)
                StoreTo(result, ret, value);
            JumpTo(next);
            Enter(thick);
            int real = Load(Mem.I64, target, -2, InsFlags.NonFaulting | InsFlags.Invariant);
            int inst = Load(Mem.I64, target, 6, InsFlags.NonFaulting | InsFlags.Invariant);
            value = EmitCall(new CallInfo { Kind = CallKind.Indirect, TargetVal = real }, ret, types, args, hasThis, inst);
            if (result >= 0)
                StoreTo(result, ret, value);
            JumpTo(next);
            Enter(next);
            if (result < 0)
                return default;
            return ret.IsStruct ? StructSlot(result, ret, true) : new Slot { Val = LoadVar(result), T = ret, Cls = ret.Ty == Ty.Ref ? ret.Type : null, Exact = ret.Ty == Ty.Ref && IsExact(ret.Type) };
        }

        private bool Devirtualize(ref CORINFO_RESOLVED_TOKEN resolved, ref CORINFO_CALL_INFO info, MethodDesc method, Slot[] args, TypeInfo ret, TypeInfo[] types, out Slot result)
        {
            result = default;
            if (_plain || args[0].Cls is not { } cls || cls.IsCanonicalDefinitionType(CanonicalFormKind.Any) || cls.IsInterface)
                return false;
            bool exact = args[0].Exact || (_ee.DClassAttribs(cls) & (uint)CorInfoFlag.CORINFO_FLG_FINAL) != 0;
            var devirt = new CORINFO_DEVIRTUALIZATION_INFO { virtualMethod = info.hMethod, objClass = _ee.DHandle(cls), context = info.contextHandle, pResolvedTokenVirtualMethod = null };
            if (!_ee.DResolveVirtual(&devirt))
                return false;
            MethodDesc target = _ee.DMethodOf(devirt.devirtualizedMethod);
            uint attribs = _ee.DMethodAttribs(target);
            if (!exact && (method.OwningType.IsInterface || (attribs & (uint)CorInfoFlag.CORINFO_FLG_FINAL) == 0))
                return false;
            if (target.IsAsyncCall() || target.IsAbstract)
                return false;
            CORINFO_CONTEXT_STRUCT* context = devirt.tokenLookupContext;
            bool unbox = target.IsUnboxingThunk();
            MethodDesc direct = unbox ? target.GetUnboxedMethod() : target;
            int inst = 0;
            if (direct.RequiresInstMethodDescArg())
                return false;
            NullCheck(args[0].Val);
            _f.Ins[args[0].Val].Flags |= 0;
            if (direct.RequiresInstMethodTableArg())
                inst = unbox ? Load(Mem.I64, args[0].Val, 0, InsFlags.NonFaulting | InsFlags.Invariant) : LookupValue(ref devirt.instParamLookup);
            if (unbox)
                args[0] = new Slot { Val = AddImmTyped(args[0].Val, 8, Ty.ByRef), T = TByRef };
            types[0] = unbox ? TByRef : TObject;
            if (TryInline(direct, context, args, out result))
                return true;
            if (_abort != null)
                return false;
            var call = new CallInfo { Target = _ee.DCompilation.NodeFactory.MethodEntrypointOrTentativeMethod(direct), Method = direct };
            result = Conclude(call, direct, ret, types, args, true, inst);
            return true;
        }

        private const int MaxGuess = 3;

        /// <summary>Когда у типа всего несколько классов на всю программу, вместо таблицы методов — сравнения и прямые вызовы. После последнего сравнения других классов не бывает.</summary>
        private bool Guess(ref CORINFO_RESOLVED_TOKEN resolved, ref CORINFO_CALL_INFO info, MethodDesc method, Slot[] args, TypeInfo ret, TypeInfo[] types, out Slot result)
        {
            result = default;
            if (_plain || _cur.Cold || info.kind == CORINFO_CALL_KIND.CORINFO_VIRTUALCALL_LDVIRTFTN || method.HasInstantiation || (info.methodFlags & (uint)CorInfoFlag.CORINFO_FLG_DELEGATE_INVOKE) != 0)
                return false;
            TypeDesc known = args[0].Cls is { IsInterface: false, IsObject: false, IsArray: false } own && !own.IsCanonicalSubtype(CanonicalFormKind.Any) ? own : method.OwningType;
            if (known.IsCanonicalSubtype(CanonicalFormKind.Any) || _ee.DExactClasses(known, MaxGuess) is not { } classes)
                return false;
            foreach (TypeDesc cls in classes)
            {
                var devirt = new CORINFO_DEVIRTUALIZATION_INFO { virtualMethod = info.hMethod, objClass = _ee.DHandle(cls), context = info.contextHandle, pResolvedTokenVirtualMethod = null };
                if (!_ee.DResolveVirtual(&devirt) || _ee.DMethodOf(devirt.devirtualizedMethod) is var target && (target.IsAbstract || target.IsAsyncCall()) || _ee.DMethodTable(cls).RepresentsIndirectionCell)
                    return false;
            }
            int self = Coerce(args[0].Val, Ty.Ref);
            args[0].Val = self;
            SaveExposed();
            for (int i = 0; i < args.Length; i++)
                args[i].Owned = false;
            int temp = ret.Ty == Ty.Void ? -1 : NewTemp(ret);
            Block next = NewBlockLike(_cur);
            bool alive = false;
            int table = classes.Length > 1 ? Load(Mem.I64, self, 0, InsFlags.Invariant) : 0;
            for (int k = 0; k < classes.Length; k++)
            {
                Block miss = null;
                if (k < classes.Length - 1)
                {
                    Block hit = NewBlockLike(_cur);
                    miss = NewBlockLike(_cur);
                    Branch(Cmp(Cond.Eq, table, Sym(_ee.DMethodTable(classes[k]))), hit, miss);
                    Enter(hit);
                }
                var mine = (Slot[])args.Clone();
                mine[0].Cls = classes[k];
                mine[0].Exact = true;
                var kinds = (TypeInfo[])types.Clone();
                if (!Devirtualize(ref resolved, ref info, method, mine, ret, kinds, out Slot value))
                {
                    if (_abort != null)
                        return false;
                    value = VirtualCall(ref info, method, ret, types, (Slot[])args.Clone());
                }
                if (_cur != null)
                {
                    if (temp >= 0)
                        StoreTo(temp, ret, value);
                    JumpTo(next);
                    alive = true;
                }
                if (miss != null)
                    Enter(miss);
            }
            if (!alive)
                return true;
            Enter(next);
            if (temp >= 0)
                result = ret.IsStruct ? StructSlot(temp, ret, true) : new Slot { Val = LoadVar(temp), T = ret, Cls = ret.Ty == Ty.Ref ? ret.Type : null, Exact = ret.Ty == Ty.Ref && IsExact(ret.Type) };
            return true;
        }

        private void CallIndirect(int token)
        {
            _tail = false;
            var resolved = new CORINFO_RESOLVED_TOKEN { tokenContext = _fr.Context, tokenScope = _fr.Scope, token = (mdToken)token };
            var sig = (MethodSignature)_fr.IL.GetObject(token);
            if (_ee.DCalliToCall(ref resolved, false))
            {
                MethodDesc stub = _ee.DMethodOf(resolved.hMethod);
                // Указатель на функцию — последний аргумент и у заглушки.
                Slot[] all = PopArgs(stub.Signature.Length);
                CORINFO_CALL_INFO info;
                _ee.DGetCallInfo(ref resolved, null, CORINFO_CALLINFO_FLAGS.CORINFO_CALLINFO_ALLOWINSTPARAM, &info);
                Slot stubResult = DoCall(ref resolved, ref info, stub, stub, all, stub.Signature);
                if (_abort == null && _cur != null && !stub.Signature.ReturnType.IsVoid)
                    Push(stubResult);
                return;
            }
            int target = PopVal();
            bool hasThis = !sig.IsStatic;
            Slot[] args = PopArgs(sig.Length + (hasThis ? 1 : 0));
            TypeInfo ret = TypeInfo.Of(sig.ReturnType);
            TypeInfo[] types = ArgTypes(null, sig, hasThis);
            if (hasThis)
                types[0] = args[0].T is { Ty: Ty.ByRef } ? TByRef : TObject;
            Slot result;
            if ((sig.Flags & MethodSignatureFlags.UnmanagedCallingConventionMask) != 0)
                result = UnmanagedCall(null, target, null, sig, ret, types, args);
            else
                result = FatCall(target, ret, types, args, hasThis, _ee.DCompilation.IsFatPointerCandidate(_fr.IL.OwningMethod, sig));
            if (ret.Ty != Ty.Void)
                Push(result);
        }

        // ---------- Неуправляемый вызов ----------

        private Slot UnmanagedCall(ISymbolNode target, int pointer, MethodDesc method, MethodSignature sig, TypeInfo ret, TypeInfo[] types, Slot[] args)
        {
            bool suppress = _ee.DSuppressGCTransition(method, sig);
            var call = new CallInfo { Kind = target == null ? CallKind.Indirect : CallKind.Direct, Target = target, TargetVal = pointer, Unmanaged = true };
            foreach (Slot arg in args)
            {
                if (arg.Kind == SlotKind.Struct && arg.T.HasGc)
                    throw new NotSupportedYet("ссылки в неуправляемом вызове");
            }
            if (suppress)
            {
                call.NoGc = true;
                Slot quick = EmitCall(call, ret, types, args, false, 0);
                Emit(Op.GcPoll, Ty.Void);
                return quick;
            }
            _f.HasPInvoke = true;
            if (_f.PInvokeFrame < 0)
            {
                TypeInfo buffer = FrameBuffer(_ee.DPInvokeFrameSize);
                _f.PInvokeFrame = _f.NewVar(Ty.Struct, buffer);
                _f.Vars[_f.PInvokeFrame].Escapes = true;
            }
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Kind == SlotKind.Value && types[i].Ty.IsGc())
                    throw new NotSupportedYet("ссылка в неуправляемом вызове");
            }
            CallHelper(CorInfoHelpFunc.CORINFO_HELP_JIT_PINVOKE_BEGIN, Ty.Void, AddrOf(_f.PInvokeFrame));
            ((CallInfo)_f.Ins[_cur.Last].Sym).PInvokeBegin = true;
            call.KillAll = true;
            call.NoGc = true;
            Slot result = EmitCall(call, ret, types, args, false, 0);
            CallHelper(CorInfoHelpFunc.CORINFO_HELP_JIT_PINVOKE_END, Ty.Void, AddrOf(_f.PInvokeFrame));
            return result;
        }

        private static readonly ConcurrentDictionary<int, TypeInfo> s_buffers = new();

        /// <summary>Безымянный кусок кадра без ссылок.</summary>
        internal static TypeInfo FrameBuffer(int size) => s_buffers.GetOrAdd(size, n => new TypeInfo { Ty = Ty.Struct, Size = n, Align = 8 });

        // ---------- newobj ----------

        private void NewObj(int token)
        {
            CORINFO_RESOLVED_TOKEN resolved = Resolve(token, CorInfoTokenKind.CORINFO_TOKENKIND_NewObj);
            MethodDesc declared = _ee.DMethodOf(resolved.hMethod);
            TypeDesc type = _ee.DTypeOf(resolved.hClass);
            if (type is MetadataType { IsAbstract: true })
                throw new NotSupportedYet("newobj абстрактного класса");
            CORINFO_CALL_INFO info;
            _ee.DGetCallInfo(ref resolved, null, CORINFO_CALLINFO_FLAGS.CORINFO_CALLINFO_ALLOWINSTPARAM | CORINFO_CALLINFO_FLAGS.CORINFO_CALLINFO_SECURITYCHECKS, &info);
            MethodDesc method = _ee.DMethodOf(info.hMethod);
            MethodSignature sig = declared.Signature;
            if (type.IsArray)
            {
                NewMdArray(ref resolved, type, sig.Length);
                return;
            }
            if (type.IsString)
            {
                Slot[] parts = PopArgs(sig.Length);
                TypeInfo[] partTypes = ArgTypes(null, new MethodSignature(MethodSignatureFlags.Static, 0, TString.Type, Params(sig)), false);
                var make = new CallInfo { Target = _ee.DSymbol(info.codePointerOrStubLookup.constLookup.addr) };
                Slot text = EmitCall(make, TString, partTypes, parts, false, 0);
                _f.Ins[text.Val].Flags |= InsFlags.NonNull;
                Push(text);
                return;
            }
            Slot[] own = PopArgs(sig.Length);
            var args = new Slot[own.Length + 1];
            own.CopyTo(args, 1);
            if (type.IsDelegate)
            {
                NewDelegate(ref resolved, type, args);
                return;
            }
            if (type.IsValueType)
            {
                TypeInfo value = TypeInfo.Of(type);
                int var = NewTemp(value);
                if (value.IsStruct)
                    Zero(AddrOf(var), value);
                else
                    StoreVar(var, Default(value));
                _f.Vars[var].Escapes = true;
                args[0] = new Slot { Val = AddrOf(var), T = TByRef };
                DoCall(ref resolved, ref info, declared, method, args, sig);
                if (_abort != null || _cur == null)
                    return;
                // Конструктор мог отдать адрес временной переменной через ссылку в параметрах: тогда значение придётся сохранить до первой чужой записи.
                bool leaks = MayLeakThis(method.Signature);
                _f.Vars[var].Escapes = leaks;
                if (value.IsStruct)
                    Push(StructSlot(var, value, !leaks));
                else
                    Push(LoadVar(var), value);
                return;
            }
            int handle = ParentHandle(ref resolved, CorInfoTokenKind.CORINFO_TOKENKIND_NewObj);
            if (_abort != null)
                return;
            int obj = CallHelper(_ee.DNewHelper(type), Ty.Ref, handle);
            _f.Ins[obj].Flags |= InsFlags.NonNull;
            bool exact = !type.IsCanonicalSubtype(CanonicalFormKind.Any);
            args[0] = new Slot { Val = obj, T = TypeInfo.Of(type), Cls = type, Exact = exact };
            resolved.tokenType = CorInfoTokenKind.CORINFO_TOKENKIND_Method;
            DoCall(ref resolved, ref info, declared, method, args, sig);
            if (_abort != null || _cur == null)
                return;
            Push(new Slot { Val = obj, T = TypeInfo.Of(type), Cls = type, Exact = exact });
        }

        private static bool MayLeakThis(MethodSignature sig)
        {
            for (int i = 0; i < sig.Length; i++)
            {
                if (sig[i].IsByRef || sig[i].IsPointer || sig[i].IsByRefLike)
                    return true;
            }
            return false;
        }

        private static TypeDesc[] Params(MethodSignature sig)
        {
            var types = new TypeDesc[sig.Length];
            for (int i = 0; i < types.Length; i++)
                types[i] = sig[i];
            return types;
        }

        private void NewMdArray(ref CORINFO_RESOLVED_TOKEN resolved, TypeDesc type, int count)
        {
            int handle = ParentHandle(ref resolved, CorInfoTokenKind.CORINFO_TOKENKIND_NewObj);
            if (_abort != null)
                return;
            int var = _f.NewVar(Ty.Struct, FrameBuffer(Math.Max(8, count * 4 + 7 & ~7)));
            _f.Vars[var].Escapes = true;
            int rank = ((ArrayType)type).Rank;
            long elements = 1;
            for (int i = count - 1; i >= 0; i--)
            {
                int size = Narrow(PopVal());
                Store(Mem.I32, AddrOf(var, i * 4), size);
                // Нижние границы, если они заданы, стоят перед длинами.
                if (count == rank || (i & 1) != 0)
                    elements = elements >= 0 && IsConst(size, out long length) && length is >= 0 and <= 1 << 28 && elements * length <= 1 << 28 ? elements * length : -1;
            }
            bool single = rank == 1;
            CorInfoHelpFunc helper = single ? CorInfoHelpFunc.CORINFO_HELP_NEW_MDARR_RARE : CorInfoHelpFunc.CORINFO_HELP_NEW_MDARR;
            int id = CallHelper(helper, Ty.Ref, handle, Const(count), AddrOf(var));
            ((CallInfo)_f.Ins[id].Sym).Elements = elements;
            _f.Ins[id].Flags |= InsFlags.NonNull;
            // Вместо массива одного измерения среда создаёт обычный: про тип такого значения ничего утверждать нельзя.
            Push(id, TypeInfo.Of(type), single ? null : type, !single && !type.IsCanonicalSubtype(CanonicalFormKind.Any));
        }

        private void NewDelegate(ref CORINFO_RESOLVED_TOKEN resolved, TypeDesc type, Slot[] args)
        {
            if (args[2].Extra is not MethodToken target)
                throw new NotSupportedYet("делегат не из ldftn");
            int handle = ParentHandle(ref resolved, CorInfoTokenKind.CORINFO_TOKENKIND_NewObj);
            CORINFO_LOOKUP lookup = default;
            _ee.DDelegateCtor(ref target.Token, (mdToken)target.Constraint, type, ref lookup);
            if (lookup.lookupKind.needsRuntimeLookup && lookup.lookupKind.runtimeLookupKind == CORINFO_RUNTIME_LOOKUP_KIND.CORINFO_LOOKUP_NOT_SUPPORTED)
                Abort("делегат общего кода во встроенном методе");
            if (_abort != null)
                return;
            int obj = CallHelper(_ee.DNewHelper(type), Ty.Ref, handle);
            _f.Ins[obj].Flags |= InsFlags.NonNull;
            int self = Coerce(args[1].Val, Ty.Ref);
            if (lookup.lookupKind.needsRuntimeLookup)
                DirectCall(_ee.DSymbol(lookup.runtimeLookup.helperEntryPoint.addr), Ty.Void, obj, self, GenericContext());
            else
                DirectCall(_ee.DSymbol(lookup.constLookup.addr), Ty.Void, obj, self);
            Push(new Slot { Val = obj, T = TypeInfo.Of(type), Cls = type, Exact = !type.IsCanonicalSubtype(CanonicalFormKind.Any) });
        }

        /// <summary>Дальше создаётся делегат: указатель на метод достанется его конструктору.</summary>
        private bool NextIsNewObj()
        {
            if (_il + 5 > _fr.Code.Length || _fr.Code[_il] != (byte)ILOpcode.newobj || _fr.Leader[_il])
                return false;
            int token = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(_fr.Code.AsSpan(_il + 1));
            return _fr.IL.GetObject(token, NotFoundBehavior.ReturnNull) is MethodDesc { OwningType.IsDelegate: true };
        }

        private void LdFtn(int token)
        {
            TypeDesc constrained = _constrained;
            _constrained = null;
            CORINFO_RESOLVED_TOKEN resolved = Resolve(token, CorInfoTokenKind.CORINFO_TOKENKIND_Method);
            CORINFO_RESOLVED_TOKEN constraint = _constrainedResolved;
            if (NextIsNewObj())
            {
                Push(new Slot { Val = Const(0, Ty.I64), T = TNint, Extra = new MethodToken { Token = resolved, Constraint = constrained != null ? _constrainedToken : 0 } });
                return;
            }
            CORINFO_CALL_INFO info;
            _ee.DGetCallInfo(ref resolved, constrained != null ? &constraint : null, CORINFO_CALLINFO_FLAGS.CORINFO_CALLINFO_SECURITYCHECKS | CORINFO_CALLINFO_FLAGS.CORINFO_CALLINFO_LDFTN, &info);
            if (info.kind is not (CORINFO_CALL_KIND.CORINFO_CALL or CORINFO_CALL_KIND.CORINFO_CALL_CODE_POINTER))
                throw new NotSupportedYet("ldftn " + info.kind);
            int value = LookupValue(ref info.codePointerOrStubLookup);
            if (_abort == null)
                Push(value, TNint);
        }

        private void LdVirtFtn(int token)
        {
            CORINFO_RESOLVED_TOKEN resolved = Resolve(token, CorInfoTokenKind.CORINFO_TOKENKIND_Ldvirtftn);
            int self = PopVal();
            if (NextIsNewObj())
            {
                NullCheck(self);
                Push(new Slot { Val = Const(0, Ty.I64), T = TNint, Extra = new MethodToken { Token = resolved } });
                return;
            }
            CORINFO_CALL_INFO info;
            _ee.DGetCallInfo(ref resolved, null, CORINFO_CALLINFO_FLAGS.CORINFO_CALLINFO_CALLVIRT | CORINFO_CALLINFO_FLAGS.CORINFO_CALLINFO_SECURITYCHECKS | CORINFO_CALLINFO_FLAGS.CORINFO_CALLINFO_LDFTN, &info);
            MethodDesc method = _ee.DMethodOf(info.hMethod);
            int value;
            if (info.kind == CORINFO_CALL_KIND.CORINFO_VIRTUALCALL_LDVIRTFTN)
            {
                value = VirtualTarget(ref info, method, self);
            }
            else
            {
                NullCheck(self);
                value = LookupValue(ref info.codePointerOrStubLookup);
            }
            if (_abort == null)
                Push(value, TNint);
        }

        // ---------- Пролог и возврат ----------

        private int ParamReg(int index, Ty ty) => Emit(Op.Param, ty, imm: ty.IsXmm() ? 100 + index : index);

        private void Prologue(Frame fr)
        {
            MethodDesc method = fr.Method;
            var walker = new ArgWalker();
            var values = new (int A, int B, int Stack)[fr.ArgTypes.Length];
            bool hasThis = !method.Signature.IsStatic;
            int from = 0;
            if (hasThis)
            {
                values[0].A = ParamReg(walker.Gpr(), fr.ArgTypes[0].Ty);
                // Метод структуры вызывают и по нулевому указателю: this там — обычная внутренняя ссылка.
                if (fr.ArgTypes[0].Ty == Ty.Ref)
                    _f.Ins[values[0].A].Flags |= InsFlags.NonNull;
                from = 1;
            }
            TypeInfo ret = fr.Ret;
            _f.Ret0 = Ty.Void;
            if (ret.Ty.IsVector() || (ret.IsStruct && !ret.InRegs))
            {
                _f.RetBuffer = _f.NewVar(Ty.I64, null);
                StoreVar(_f.RetBuffer, ParamReg(walker.Gpr(), Ty.I64));
                _f.Ret0 = Ty.I64;
            }
            else if (ret.IsStruct)
            {
                _f.Ret0 = ret.Reg0.ToTy();
                _f.Ret1 = ret.EightBytes > 1 ? ret.Reg1.ToTy() : Ty.Void;
            }
            else
            {
                _f.Ret0 = ret.Ty;
            }
            if (method.RequiresInstArg() || method.IsArrayAddressMethod())
            {
                _ctxVar = _f.NewVar(Ty.I64, null);
                StoreVar(_ctxVar, ParamReg(walker.Gpr(), Ty.I64));
            }
            if (_async)
                _contParam = ParamReg(walker.Gpr(), Ty.Ref);
            for (int i = from; i < values.Length; i++)
            {
                TypeInfo type = fr.ArgTypes[i];
                values[i].Stack = -1;
                if (type.IsStruct && walker.Fits(type))
                {
                    values[i].A = ParamReg(type.Reg0.ToTy().IsXmm() ? walker.Xmm() : walker.Gpr(), type.Reg0.ToTy());
                    if (type.EightBytes > 1)
                        values[i].B = ParamReg(type.Reg1.ToTy().IsXmm() ? walker.Xmm() : walker.Gpr(), type.Reg1.ToTy());
                    continue;
                }
                int reg = type.IsStruct || type.Ty.IsVector() ? -1 : type.Ty.IsFloat() ? walker.Xmm() : walker.Gpr();
                if (reg >= 0)
                    values[i].A = ParamReg(reg, type.Ty);
                else
                    values[i].Stack = walker.OnStack(type.IsStruct || type.Ty.IsVector() ? type.Size : 8);
            }
            _f.IncomingStack = walker.Stack;
            for (int i = 0; i < values.Length; i++)
            {
                TypeInfo type = fr.ArgTypes[i];
                (int a, int b, int stack) = values[i];
                if (i == 0 && hasThis)
                    stack = -1;
                if (stack >= 0)
                {
                    int home = NewTemp(type);
                    ref Var v = ref _f.Vars[home];
                    v.Incoming = true;
                    v.HasFrame = true;
                    v.Frame = 16 + stack;
                    if (type.IsStruct)
                    {
                        fr.ArgVars[i] = home;
                        v.Escapes = fr.ArgAddr[i];
                        continue;
                    }
                    a = Load(type.Mem, AddrOf(home), flags: InsFlags.NonFaulting);
                }
                else if (!type.IsStruct)
                {
                    a = Extend(a, type.Mem);
                }
                if (type.IsStruct)
                {
                    int var = fr.ArgVars[i] = NewTemp(type);
                    _f.Vars[var].Escapes = fr.ArgAddr[i];
                    Store(type.Reg0, AddrOf(var), a, 0, InsFlags.NonFaulting);
                    if (b != 0)
                        Store(type.Reg1, AddrOf(var, type.Off1), b, 0, InsFlags.NonFaulting);
                    continue;
                }
                bool self = i == 0 && hasThis;
                if (self && method.AcquiresInstMethodTableFromThis())
                {
                    _thisVar = _f.NewVar(Ty.Ref, null);
                    StoreVar(_thisVar, a);
                }
                TypeDesc cls = type.Ty == Ty.Ref ? type.Type : null;
                fr.Args[i] = new Slot { Val = a, T = type, Cls = cls, Exact = IsExactOwner(cls) };
                if (fr.ArgStored[i] || fr.ArgAddr[i] || fr.HasEh || _async)
                {
                    int var = fr.ArgVars[i] = NewTemp(type);
                    _f.Vars[var].Escapes = fr.ArgAddr[i];
                    StoreVar(var, a);
                }
            }
        }

        private bool IsExactOwner(TypeDesc type) => type != null && IsExact(type);

        // Метод зовут из неуправляемого кода: поток входит в управляемый режим до всего остального и выходит перед самым ret.
        private void EnterFromNative()
        {
            _ee.DCheckCallerFlags();
            _f.ReverseFrame = _f.NewVar(Ty.Struct, FrameBuffer(_ee.DReversePInvokeFrameSize));
            _f.Vars[_f.ReverseFrame].Escapes = true;
            CallHelper(CorInfoHelpFunc.CORINFO_HELP_JIT_REVERSE_PINVOKE_ENTER, Ty.Void, AddrOf(_f.ReverseFrame));
            ((CallInfo)_f.Ins[_cur.Last].Sym).NoGc = true;
        }

        private void LeaveToNative()
        {
            if (_f.ReverseFrame < 0)
                return;
            CallHelper(CorInfoHelpFunc.CORINFO_HELP_JIT_REVERSE_PINVOKE_EXIT, Ty.Void, AddrOf(_f.ReverseFrame));
            ((CallInfo)_f.Ins[_cur.Last].Sym).NoGc = true;
        }

        private void Return()
        {
            if (AsyncReturn())
                return;
            Frame fr = _fr;
            TypeInfo ret = fr.Ret;
            Slot value = ret.Ty == Ty.Void ? default : PopSlot();
            if (_sp != _base)
                ThrowHelper.ThrowInvalidProgramException();
            if (fr.Parent != null)
            {
                if (ret.Ty != Ty.Void)
                {
                    if (fr.SingleRet)
                    {
                        if (!ret.IsStruct)
                            value.Val = Extend(Coerce(value.Kind == SlotKind.Struct ? StructAsValue(ref value) : value.Val, ret.Ty), ret.Mem);
                        value.Kind = ret.IsStruct ? value.Kind : SlotKind.Value;
                        fr.RetSlot = value;
                    }
                    else
                    {
                        if (!ret.IsStruct)
                        {
                            value.Val = Extend(Coerce(value.Kind == SlotKind.Struct ? StructAsValue(ref value) : value.Val, ret.Ty), ret.Mem);
                            value.Kind = SlotKind.Value;
                        }
                        if (fr.Rets == 0)
                            (fr.RetSlot.Cls, fr.RetSlot.Exact) = (value.Cls, value.Exact);
                        else if (fr.RetSlot.Cls != value.Cls || fr.RetSlot.Exact != value.Exact)
                            (fr.RetSlot.Cls, fr.RetSlot.Exact) = (null, false);
                        StoreTo(fr.RetVar, ret, value);
                    }
                }
                fr.Rets++;
                JumpTo(fr.RetBlock);
                return;
            }
            if (_cur.Handler >= 0)
                throw new NotSupportedYet("ret из обработчика");
            if (ret.Ty == Ty.Void)
            {
                ReleaseLock();
                LeaveToNative();
                End(Op.Ret);
            }
            else if (_f.RetBuffer >= 0)
            {
                int buffer = LoadVar(_f.RetBuffer);
                // Буфер всегда в кадре вызывающего: барьеры не нужны.
                if (ret.IsStruct)
                    Emit(Op.CopyBlk, Ty.Void, buffer, StructAddr(value), imm: ret.Size, sym: ret, flags: InsFlags.NonFaulting | InsFlags.Stack);
                else
                    Store(ret.Mem, buffer, value.Val, 0, InsFlags.NonFaulting);
                ReleaseLock();
                LeaveToNative();
                End(Op.Ret, a: buffer);
            }
            else if (ret.IsStruct)
            {
                if (value.Kind != SlotKind.Struct)
                {
                    int var = NewTemp(ret);
                    StoreSlot(ret, AddrOf(var), value);
                    value = StructSlot(var, ret, true);
                }
                int lo = Load(ret.Reg0, AddrOf(value.Val, value.Off), flags: InsFlags.NonFaulting);
                int hi = ret.EightBytes > 1 ? Load(ret.Reg1, AddrOf(value.Val, value.Off + ret.Off1), flags: InsFlags.NonFaulting) : 0;
                ReleaseLock();
                LeaveToNative();
                End(Op.Ret, a: lo, b: hi);
            }
            else
            {
                int val = value.Kind == SlotKind.Struct ? StructAsValue(ref value) : value.Val;
                ReleaseLock();
                LeaveToNative();
                End(Op.Ret, a: Extend(Coerce(val, ret.Ty), ret.Mem));
            }
            _cur = null;
        }

        // ---------- Встраивание ----------

        private const int MaxDepth = 20;

        /// <summary>Читает тело метода прямо в текущий блок. При неудаче всё, что успело появиться, убирается.</summary>
        private bool TryInline(MethodDesc method, CORINFO_CONTEXT_STRUCT* context, Slot[] args, out Slot result)
        {
            result = default;
            // Обещанный tail. прыжок RyuJIT не меняет на встраивание, и это видно по стекам исключений.
            if (DirectOptions.NoInline || _plain || _tailPrefix || _callCont >= 0 || _fr.Depth >= MaxDepth || _budget <= 0)
                return false;
            uint attribs = _ee.DMethodAttribs(method);
            if ((attribs & (uint)(CorInfoFlag.CORINFO_FLG_DONT_INLINE | CorInfoFlag.CORINFO_FLG_SYNCH)) != 0 || method.IsAbstract || method.IsInternalCall)
                return false;
            if (method.IsPInvoke && !_ee.DPInvokeStubRequired(method))
                return false;
            bool forced = (attribs & (uint)CorInfoFlag.CORINFO_FLG_FORCEINLINE) != 0;
            for (Frame up = _fr; up != null; up = up.Parent)
            {
                if (up.Method.GetTypicalMethodDefinition() == method.GetTypicalMethodDefinition() && (up.Method == method || up.Depth > 4))
                    return false;
            }
            if (_ee.DCanInline(method) != CorInfoInline.INLINE_PASS)
                return false;
            // Метод, который только бросает, на горячем пути занимал бы место зря.
            if (DoesNotReturn(method))
                return false;
            MethodIL il;
            try
            {
                il = _ee.DInlineBody(method, context);
            }
            catch (TypeSystemException)
            {
                return false;
            }
            if (il == null)
                return false;
            int size = il.GetILBytes().Length;
            if (_cur.Cold && size > 16)
                return false;
            if (!forced && !Worth(method, il, size, args))
                return false;
            if (forced && size > 1500)
                return false;
            foreach (ref ILExceptionRegion r in il.GetExceptionRegions().AsSpan())
            {
                // Из catch управление возвращается через среду, значения на стеке вызывающего этого не переживут.
                if (r.Kind is ILExceptionRegionKind.Catch or ILExceptionRegionKind.Filter)
                    return false;
            }
            if (il.GetExceptionRegions().Length != 0 && !forced && (size > 60 || _cur.Try >= 0))
                return false;
            // ret из try невозможен, а вот пустой метод и метод без ret обрабатываются отдельно.

            // Отметка для отката.
            int insCount = _f.InsCount, blocks = _f.Blocks.Count, vars = _f.VarCount, eh = _f.Eh.Count, funclets = _f.FuncletCount, last = _cur.Last, phi = _f.PhiArgCount;
            bool calls = _f.HasCalls, pinvoke = _f.HasPInvoke;
            (bool, bool) tail = (_tailSite, _tailPrefix);
            int pframe = _f.PInvokeFrame;
            Block cur = _cur;
            bool cold = cur.Cold;
            var saved = new Slot[_sp];
            Array.Copy(_stack, saved, _sp);
            (int sp, int bas, int ilAt, int opStart, BlockWork work, int budget) = (_sp, _base, _il, _opStart, _work, _budget);
            Frame caller = _fr;

            _budget -= size;
            bool ok = SafeBody(il, method, context, args, cur, forced || size <= 32, out result);
            _fr = caller;
            (_sp, _base, _il, _opStart, _work) = (sp, bas, ilAt, opStart, work);
            (_tailSite, _tailPrefix) = tail;
            if (ok)
                return true;

            // Откат.
            _abort = null;
            _nextContext = 0;
            _callCont = -1;
            _budget = budget;
            _cur = cur;
            cur.Cold = cold;
            cur.Succ = [];
            cur.Last = last;
            if (last != 0)
                _f.Ins[last].Next = 0;
            else
                cur.First = 0;
            Array.Clear(_f.Ins, insCount, _f.InsCount - insCount);
            _f.InsCount = insCount;
            _f.Blocks.RemoveRange(blocks, _f.Blocks.Count - blocks);
            Array.Clear(_f.Vars, vars, _f.VarCount - vars);
            _f.VarCount = vars;
            _f.Eh.RemoveRange(eh, _f.Eh.Count - eh);
            _f.FuncletCount = funclets;
            _f.PhiArgCount = phi;
            _f.HasCalls = calls;
            _f.HasPInvoke = pinvoke;
            _f.PInvokeFrame = pframe;
            Array.Copy(saved, _stack, sp);
            return false;
        }

        // Мелочь встраивается всегда. Дальше — если тело сильно упростится от известных аргументов.
        private bool Worth(MethodDesc method, MethodIL il, int size, Slot[] args)
        {
            if (size <= 24)
                return true;
            int limit = 40;
            foreach (Slot arg in args)
            {
                if (arg.Kind == SlotKind.Value && _f.Ins[arg.Val].Op == Op.Const)
                    limit += 20;
                else if (arg.Kind == SlotKind.Value && _f.Ins[arg.Val].Op == Op.LclAddr)
                    limit += 20;
                else if (arg.Kind == SlotKind.Struct && arg.T.Size <= 16)
                    limit += 10;
            }
            // В цикле цена вызова повторяется, а без него счётчики остались бы в регистрах, которые вызов не сохраняет.
            if (_fr.InCycle(_il))
                limit += Calls(il) ? 20 : 50;
            if (method.IsConstructor)
                limit += 20;
            return size <= Math.Min(limit, 100);
        }

        private static bool Calls(MethodIL il)
        {
            byte[] code = il.GetILBytes();
            for (int at = 0; at < code.Length;)
            {
                if ((ILOpcode)IlOp.Next(code, ref at, out _) is ILOpcode.call or ILOpcode.callvirt or ILOpcode.newobj or ILOpcode.calli)
                    return true;
            }
            return false;
        }

        // Тип не загрузился в теле вызываемого: бросать должен он сам, а не весь метод вокруг.
        // Чего не умеем внутри встроенного, то остаётся вызовом. Словаря, которого не видел просмотр, у встроенного общего кода тоже может не быть.
        private bool SafeBody(MethodIL il, MethodDesc method, CORINFO_CONTEXT_STRUCT* context, Slot[] args, Block cur, bool withLoops, out Slot result)
        {
            result = default;
            try
            {
                Shape shape = ShapeOf(il, il.OwningMethod);
                if (shape.Loops && !withLoops)
                    return false;
                Frame fr = NewFrame(il, shape, context);
                fr.TailSite = _tailSite;
                fr.Repeated = _fr.InCycle(_il);
                bool done = InlineBody(fr, method, context, args, cur, out result);
                BlockTables.Return(fr.Root);
                return done;
            }
            catch (Exception no) when (no is NotSupportedYet or InternalCompilerErrorException or TypeSystemException)
            {
                result = default;
                return false;
            }
        }

        private bool InlineBody(Frame fr, MethodDesc method, CORINFO_CONTEXT_STRUCT* context, Slot[] args, Block cur, out Slot result)
        {
            result = default;
            _fr = fr;
            _base = _sp;
            fr.Root.Try = cur.Try;
            fr.Root.Handler = cur.Handler;
            fr.Root.InFilter = cur.IsFilter;
            if (args.Length != fr.ArgTypes.Length)
                throw new NotSupportedYet("число аргументов встроенного метода");
            for (int i = 0; i < args.Length; i++)
            {
                TypeInfo type = fr.ArgTypes[i];
                Slot arg = args[i];
                if (type.IsStruct)
                {
                    bool copy = fr.ArgStored[i] || fr.ArgAddr[i] || arg.Kind != SlotKind.Struct || (!arg.Owned && _f.Vars[arg.Val].Escapes) || (fr.HasEh && arg.Off != 0);
                    if (copy && arg.Kind == SlotKind.Struct && arg.Owned && arg.Off == 0 && _f.Vars[arg.Val].Type.Size == type.Size && !_f.Vars[arg.Val].Incoming)
                    {
                        // Переменная больше никому не нужна: берём её себе.
                        fr.ArgVars[i] = arg.Val;
                        _f.Vars[arg.Val].Escapes |= fr.ArgAddr[i];
                        continue;
                    }
                    if (!copy)
                    {
                        arg.T = type;
                        arg.Owned = false;
                        fr.Args[i] = arg;
                        continue;
                    }
                    int var = fr.ArgVars[i] = NewTemp(type);
                    StoreSlot(type, AddrOf(var), arg);
                    _f.Vars[var].Escapes = fr.ArgAddr[i];
                    continue;
                }
                int val = arg.Kind == SlotKind.Struct ? StructAsValue(ref arg) : arg.Val;
                val = Extend(Coerce(val, type.Ty), type.Mem);
                bool constant = _f.Ins[val].Op is Op.Const or Op.LclAddr or Op.SymAddr or Op.ConstF;
                fr.Args[i] = new Slot { Val = val, T = type, Cls = type.Ty == Ty.Ref ? arg.Cls ?? type.Type : null, Exact = arg.Exact, Extra = arg.Extra };
                if (fr.ArgStored[i] || fr.ArgAddr[i] || (fr.HasEh && !constant))
                {
                    int var = fr.ArgVars[i] = NewTemp(type);
                    _f.Vars[var].Escapes = fr.ArgAddr[i];
                    StoreVar(var, val);
                    if (fr.ArgStored[i] || fr.ArgAddr[i])
                        (fr.Args[i].Cls, fr.Args[i].Exact) = (type.Ty == Ty.Ref ? type.Type : null, false);
                }
            }
            ZeroLocals(fr);
            if (!InitClass(method, context))
            {
                _abort = "инициализация класса";
                return false;
            }
            int rets = 0, at = 0;
            while (at < fr.Code.Length)
            {
                if (IlOp.Next(fr.Code, ref at, out _) == (int)ILOpcode.ret)
                    rets++;
            }
            if (fr.HasEh)
                SaveExposed();
            fr.SingleRet = rets == 1;
            fr.RetBlock = _f.NewBlock();
            Block next = fr.RetBlock;
            next.Try = cur.Try;
            next.Handler = cur.Handler;
            next.IsFilter = cur.IsFilter;
            next.Funclet = cur.Funclet;
            next.Cold = cur.Cold;
            next.IlOffset = cur.IlOffset;
            if (!fr.SingleRet && fr.Ret.Ty != Ty.Void)
                fr.RetVar = NewTemp(fr.Ret);

            // Первый блок встроенного метода продолжает текущий: лишний переход уберёт раскладка.
            JumpTo(Goto(fr.Root, 0));
            Drain(fr);
            if (_abort != null)
                return false;
            if (fr.Rets == 0)
            {
                // Метод всегда бросает.
                _cur = null;
                return true;
            }
            Enter(next);
            if (fr.Ret.Ty == Ty.Void)
                return true;
            if (fr.SingleRet)
            {
                result = fr.RetSlot;
                if (fr.Ret.IsStruct && result.Kind == SlotKind.Struct && !result.Owned && _f.Vars[result.Val].Escapes)
                    Detach(ref result);
            }
            else if (fr.Ret.IsStruct)
            {
                result = StructSlot(fr.RetVar, fr.Ret, true);
            }
            else
            {
                result = new Slot { Val = LoadVar(fr.RetVar), T = fr.Ret, Cls = fr.RetSlot.Cls ?? (fr.Ret.Ty == Ty.Ref ? fr.Ret.Type : null), Exact = fr.RetSlot.Exact };
            }
            result.T = fr.Ret;
            if (result.Cls == null && fr.Ret.Ty == Ty.Ref)
                (result.Cls, result.Exact) = (fr.Ret.Type, IsExact(fr.Ret.Type));
            return true;
        }
    }
}
