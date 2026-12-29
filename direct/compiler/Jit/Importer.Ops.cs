// Инструкции IL.
using System;
using System.Collections.Generic;

using ILCompiler;
using ILCompiler.DependencyAnalysis;

using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;

namespace Sfah.Direct
{
    /// <summary>Разрешённый токен типа: по нему отложенно строится typeof или ручка типа.</summary>
    internal sealed unsafe class TypeToken
    {
        public CORINFO_RESOLVED_TOKEN Token;
        public TypeDesc Type;
        public Frame Frame;
        public int Handle;
        public Block Where;
    }

    internal sealed unsafe partial class Importer
    {
        private TypeInfo _object, _int, _long, _nint, _byref, _string, _double, _float;

        private TypeInfo Known(ref TypeInfo cache, WellKnownType type) => cache ??= TypeInfo.Of(_ee.DContext.GetWellKnownType(type));
        internal TypeInfo TObject => Known(ref _object, WellKnownType.Object);
        internal TypeInfo TInt => Known(ref _int, WellKnownType.Int32);
        internal TypeInfo TLong => Known(ref _long, WellKnownType.Int64);
        internal TypeInfo TNint => Known(ref _nint, WellKnownType.IntPtr);
        internal TypeInfo TString => Known(ref _string, WellKnownType.String);
        internal TypeInfo TDouble => Known(ref _double, WellKnownType.Double);
        internal TypeInfo TFloat => Known(ref _float, WellKnownType.Single);
        internal TypeInfo TByRef => _byref ??= TypeInfo.Of(_ee.DContext.GetWellKnownType(WellKnownType.Byte).MakeByRefType());

        internal TypeInfo TOf(Ty ty) => ty switch
        {
            Ty.I32 => TInt, Ty.I64 => TNint, Ty.F32 => TFloat, Ty.F64 => TDouble, Ty.Ref => TObject, Ty.ByRef => TByRef, _ => throw new NotSupportedYet("нет типа для " + ty),
        };

        internal void PushVal(int val) => Push(new Slot { Val = val, T = TOf(_f.Ins[val].Ty) });

        private int I4(byte[] c) => BitConverter.ToInt32(c, _il - 4);

        internal CORINFO_RESOLVED_TOKEN Resolve(int token, CorInfoTokenKind kind)
        {
            var resolved = new CORINFO_RESOLVED_TOKEN { tokenContext = _fr.Context, tokenScope = _fr.Scope, token = (mdToken)token, tokenType = kind };
            _ee.DResolveToken(ref resolved);
            return resolved;
        }

        private TypeDesc ResolveType(int token) => ResolveType(token, out _);

        private TypeDesc ResolveType(int token, out CORINFO_RESOLVED_TOKEN resolved, CorInfoTokenKind kind = CorInfoTokenKind.CORINFO_TOKENKIND_Class)
        {
            resolved = Resolve(token, kind);
            return _ee.DTypeOf(resolved.hClass);
        }

        private InsFlags MemFlags()
        {
            InsFlags flags = (_volatile ? InsFlags.Volatile : 0) | (_unaligned ? InsFlags.Unaligned : 0);
            _volatile = _unaligned = false;
            return flags;
        }

        private void Step()
        {
            byte[] c = _fr.Code;
            var op = (ILOpcode)IlOp.Next(c, ref _il, out int arg);
            switch (op)
            {
                case ILOpcode.nop:
                case ILOpcode.break_:
                    break;

                case ILOpcode.ldarg_0: case ILOpcode.ldarg_1: case ILOpcode.ldarg_2: case ILOpcode.ldarg_3: LdArg(op - ILOpcode.ldarg_0); break;
                case ILOpcode.ldarg_s: LdArg(c[arg]); break;
                case ILOpcode.ldarg: LdArg(BitConverter.ToUInt16(c, arg)); break;
                case ILOpcode.ldloc_0: case ILOpcode.ldloc_1: case ILOpcode.ldloc_2: case ILOpcode.ldloc_3: LdLoc(op - ILOpcode.ldloc_0); break;
                case ILOpcode.ldloc_s: LdLoc(c[arg]); break;
                case ILOpcode.ldloc: LdLoc(BitConverter.ToUInt16(c, arg)); break;
                case ILOpcode.stloc_0: case ILOpcode.stloc_1: case ILOpcode.stloc_2: case ILOpcode.stloc_3: StLoc(op - ILOpcode.stloc_0); break;
                case ILOpcode.stloc_s: StLoc(c[arg]); break;
                case ILOpcode.stloc: StLoc(BitConverter.ToUInt16(c, arg)); break;
                case ILOpcode.ldloca_s: LdLocA(c[arg]); break;
                case ILOpcode.ldloca: LdLocA(BitConverter.ToUInt16(c, arg)); break;
                case ILOpcode.ldarga_s: LdArgA(c[arg]); break;
                case ILOpcode.ldarga: LdArgA(BitConverter.ToUInt16(c, arg)); break;
                case ILOpcode.starg_s: StArg(c[arg]); break;
                case ILOpcode.starg: StArg(BitConverter.ToUInt16(c, arg)); break;

                case ILOpcode.ldnull: Push(new Slot { Val = Const(0, Ty.Ref), T = TObject }); break;
                case ILOpcode.ldc_i4_m1: case ILOpcode.ldc_i4_0: case ILOpcode.ldc_i4_1: case ILOpcode.ldc_i4_2: case ILOpcode.ldc_i4_3: case ILOpcode.ldc_i4_4:
                case ILOpcode.ldc_i4_5: case ILOpcode.ldc_i4_6: case ILOpcode.ldc_i4_7: case ILOpcode.ldc_i4_8: PushVal(Const(op - ILOpcode.ldc_i4_0)); break;
                case ILOpcode.ldc_i4_s: PushVal(Const((sbyte)c[arg])); break;
                case ILOpcode.ldc_i4: PushVal(Const(BitConverter.ToInt32(c, arg))); break;
                case ILOpcode.ldc_i8: Push(Const(BitConverter.ToInt64(c, arg), Ty.I64), TLong); break;
                case ILOpcode.ldc_r4: PushVal(Emit(Op.ConstF, Ty.F32, imm: BitConverter.ToInt32(c, arg))); break;
                case ILOpcode.ldc_r8: PushVal(Emit(Op.ConstF, Ty.F64, imm: BitConverter.ToInt64(c, arg))); break;

                case ILOpcode.dup: Dup(); break;
                case ILOpcode.pop: Pop(); break;
                case ILOpcode.jmp: JumpAway(I4(c)); break;

                case ILOpcode.call: if (AtTail()) Call(I4(c), false); _tailSite = _tailPrefix = false; break;
                case ILOpcode.callvirt: if (AtTail()) Call(I4(c), true); _tailSite = _tailPrefix = false; break;
                case ILOpcode.calli: if (AtTail()) CallIndirect(I4(c)); _tailSite = _tailPrefix = false; break;
                case ILOpcode.newobj: NewObj(I4(c)); break;
                case ILOpcode.ret: Return(); break;

                case ILOpcode.br_s: JumpTo(Goto(_work.Zone, _il + (sbyte)c[arg])); break;
                case ILOpcode.br: JumpTo(Goto(_work.Zone, _il + BitConverter.ToInt32(c, arg))); break;
                case ILOpcode.brfalse_s: case ILOpcode.brfalse: BranchZero(op, c, arg, Cond.Eq); break;
                case ILOpcode.brtrue_s: case ILOpcode.brtrue: BranchZero(op, c, arg, Cond.Ne); break;
                case >= ILOpcode.beq_s and <= ILOpcode.blt_un_s: BranchCmp(op - ILOpcode.beq_s, _il + (sbyte)c[arg]); break;
                case >= ILOpcode.beq and <= ILOpcode.blt_un: BranchCmp(op - ILOpcode.beq, _il + BitConverter.ToInt32(c, arg)); break;
                case ILOpcode.switch_: Switch(c, arg); break;
                case ILOpcode.leave_s: Leave(_il + (sbyte)c[arg]); break;
                case ILOpcode.leave: Leave(_il + BitConverter.ToInt32(c, arg)); break;
                case ILOpcode.endfinally: EndFinally(); break;
                case ILOpcode.endfilter:
                {
                    int result = PopVal();
                    End(Op.EndFilter, a: result);
                    _cur = null;
                    break;
                }

                case ILOpcode.ldind_i1: LdInd(Mem.I8); break;
                case ILOpcode.ldind_u1: LdInd(Mem.U8); break;
                case ILOpcode.ldind_i2: LdInd(Mem.I16); break;
                case ILOpcode.ldind_u2: LdInd(Mem.U16); break;
                case ILOpcode.ldind_i4: case ILOpcode.ldind_u4: LdInd(Mem.I32); break;
                case ILOpcode.ldind_i8: case ILOpcode.ldind_i: LdInd(Mem.I64); break;
                case ILOpcode.ldind_r4: LdInd(Mem.F32); break;
                case ILOpcode.ldind_r8: LdInd(Mem.F64); break;
                case ILOpcode.ldind_ref: LdInd(Mem.Ref); break;
                case ILOpcode.stind_i1: StInd(Mem.I8); break;
                case ILOpcode.stind_i2: StInd(Mem.I16); break;
                case ILOpcode.stind_i4: StInd(Mem.I32); break;
                case ILOpcode.stind_i8: case ILOpcode.stind_i: StInd(Mem.I64); break;
                case ILOpcode.stind_r4: StInd(Mem.F32); break;
                case ILOpcode.stind_r8: StInd(Mem.F64); break;
                case ILOpcode.stind_ref: StInd(Mem.Ref); break;

                case ILOpcode.add: Arith(Op.Add); break;
                case ILOpcode.sub: Arith(Op.Sub); break;
                case ILOpcode.mul: Arith(Op.Mul); break;
                case ILOpcode.div: Arith(Op.Div); break;
                case ILOpcode.div_un: Arith(Op.DivU); break;
                case ILOpcode.rem: Arith(Op.Rem); break;
                case ILOpcode.rem_un: Arith(Op.RemU); break;
                case ILOpcode.and: Arith(Op.And); break;
                case ILOpcode.or: Arith(Op.Or); break;
                case ILOpcode.xor: Arith(Op.Xor); break;
                case ILOpcode.add_ovf: Arith(Op.AddOvf); break;
                case ILOpcode.add_ovf_un: Arith(Op.AddOvfU); break;
                case ILOpcode.sub_ovf: Arith(Op.SubOvf); break;
                case ILOpcode.sub_ovf_un: Arith(Op.SubOvfU); break;
                case ILOpcode.mul_ovf: Arith(Op.MulOvf); break;
                case ILOpcode.mul_ovf_un: Arith(Op.MulOvfU); break;
                case ILOpcode.shl: Shift(Op.Shl); break;
                case ILOpcode.shr: Shift(Op.Sar); break;
                case ILOpcode.shr_un: Shift(Op.Shr); break;
                case ILOpcode.neg:
                {
                    int a = PopVal();
                    Ty ty = _f.Ins[a].Ty;
                    PushVal(ty.IsFloat() ? Emit(Op.FNeg, ty, a) : IsConst(a, out long v) ? Const(-v, ty) : Emit(Op.Neg, ty, a));
                    break;
                }
                case ILOpcode.not:
                {
                    int a = PopVal();
                    Ty ty = _f.Ins[a].Ty;
                    PushVal(IsConst(a, out long v) ? Const(~v, ty) : Emit(Op.Not, ty, a));
                    break;
                }

                case ILOpcode.conv_i1: Conv(Op.Sext8); break;
                case ILOpcode.conv_u1: Conv(Op.Zext8); break;
                case ILOpcode.conv_i2: Conv(Op.Sext16); break;
                case ILOpcode.conv_u2: Conv(Op.Zext16); break;
                case ILOpcode.conv_i4: ConvInt32(false); break;
                case ILOpcode.conv_u4: ConvInt32(true); break;
                case ILOpcode.conv_i8: ConvInt64(false, TLong); break;
                case ILOpcode.conv_u8: ConvInt64(true, TLong); break;
                case ILOpcode.conv_i: ConvInt64(false, TNint); break;
                case ILOpcode.conv_u: ConvInt64(true, TNint); break;
                case ILOpcode.conv_r4: ConvFloat(Ty.F32, false); break;
                case ILOpcode.conv_r8: ConvFloat(Ty.F64, false); break;
                case ILOpcode.conv_r_un: ConvFloat(Ty.F64, true); break;
                case ILOpcode.conv_ovf_i1: ConvOvf(Mem.I8, false); break;
                case ILOpcode.conv_ovf_i2: ConvOvf(Mem.I16, false); break;
                case ILOpcode.conv_ovf_i4: ConvOvf(Mem.I32, false); break;
                case ILOpcode.conv_ovf_i8: case ILOpcode.conv_ovf_i: ConvOvf(Mem.I64, false); break;
                case ILOpcode.conv_ovf_u1: ConvOvf(Mem.U8, false); break;
                case ILOpcode.conv_ovf_u2: ConvOvf(Mem.U16, false); break;
                case ILOpcode.conv_ovf_u4: ConvOvf(Mem.F32, false); break;
                case ILOpcode.conv_ovf_u8: case ILOpcode.conv_ovf_u: ConvOvf(Mem.F64, false); break;
                case ILOpcode.conv_ovf_i1_un: ConvOvf(Mem.I8, true); break;
                case ILOpcode.conv_ovf_i2_un: ConvOvf(Mem.I16, true); break;
                case ILOpcode.conv_ovf_i4_un: ConvOvf(Mem.I32, true); break;
                case ILOpcode.conv_ovf_i8_un: case ILOpcode.conv_ovf_i_un: ConvOvf(Mem.I64, true); break;
                case ILOpcode.conv_ovf_u1_un: ConvOvf(Mem.U8, true); break;
                case ILOpcode.conv_ovf_u2_un: ConvOvf(Mem.U16, true); break;
                case ILOpcode.conv_ovf_u4_un: ConvOvf(Mem.F32, true); break;
                case ILOpcode.conv_ovf_u8_un: case ILOpcode.conv_ovf_u_un: ConvOvf(Mem.F64, true); break;

                case ILOpcode.ceq: Compare(0); break;
                case ILOpcode.cgt: Compare(2); break;
                case ILOpcode.cgt_un: Compare(7); break;
                case ILOpcode.clt: Compare(4); break;
                case ILOpcode.clt_un: Compare(9); break;

                case ILOpcode.ldobj: LdObj(I4(c)); break;
                case ILOpcode.stobj: StObj(I4(c)); break;
                case ILOpcode.cpobj:
                {
                    TypeInfo type = TypeInfo.Of(ResolveType(I4(c)));
                    int src = PopVal(), dst = PopVal();
                    StoreSlot(type, dst, LoadSlot(type, src));
                    break;
                }
                case ILOpcode.initobj:
                {
                    TypeInfo type = TypeInfo.Of(ResolveType(I4(c)));
                    int dst = PopVal();
                    SaveExposed();
                    if (type.IsStruct)
                        Zero(dst, type);
                    else
                        Store(type.Mem, dst, Default(type));
                    break;
                }
                case ILOpcode.cpblk:
                {
                    int size = PopVal(), src = PopVal(), dst = PopVal();
                    MemFlags();
                    NullCheckBlock(dst, src);
                    CallHelper(CorInfoHelpFunc.CORINFO_HELP_MEMCPY, Ty.Void, dst, src, ToNative(size, false));
                    break;
                }
                case ILOpcode.initblk:
                {
                    int size = PopVal(), value = PopVal(), dst = PopVal();
                    MemFlags();
                    CallHelper(CorInfoHelpFunc.CORINFO_HELP_MEMSET, Ty.Void, dst, Emit(Op.Zext8, Ty.I32, Narrow(value)), ToNative(size, false));
                    break;
                }

                case ILOpcode.ldstr: LdStr(I4(c)); break;
                case ILOpcode.castclass: Cast(I4(c), true); break;
                case ILOpcode.isinst: Cast(I4(c), false); break;
                case ILOpcode.box: Box(I4(c)); break;
                case ILOpcode.unbox: Unbox(I4(c), false); break;
                case ILOpcode.unbox_any: Unbox(I4(c), true); break;
                case ILOpcode.newarr: NewArr(I4(c)); break;
                case ILOpcode.throw_:
                {
                    int ex = PopVal();
                    CallHelper(CorInfoHelpFunc.CORINFO_HELP_THROW, Ty.Void, ex);
                    DeadEnd();
                    break;
                }
                case ILOpcode.rethrow:
                    CallHelper(CorInfoHelpFunc.CORINFO_HELP_RETHROW, Ty.Void);
                    DeadEnd();
                    break;

                case ILOpcode.ldfld: LdFld(I4(c), false); break;
                case ILOpcode.ldflda: LdFld(I4(c), true); break;
                case ILOpcode.stfld: StFld(I4(c)); break;
                case ILOpcode.ldsfld: LdSFld(I4(c), false); break;
                case ILOpcode.ldsflda: LdSFld(I4(c), true); break;
                case ILOpcode.stsfld: StSFld(I4(c)); break;

                case ILOpcode.ldlen:
                {
                    int array = PopVal();
                    PushVal(ArrayLength(array));
                    break;
                }
                case ILOpcode.ldelema: LdElemA(I4(c)); break;
                case ILOpcode.ldelem_i1: LdElem(Mem.I8); break;
                case ILOpcode.ldelem_u1: LdElem(Mem.U8); break;
                case ILOpcode.ldelem_i2: LdElem(Mem.I16); break;
                case ILOpcode.ldelem_u2: LdElem(Mem.U16); break;
                case ILOpcode.ldelem_i4: case ILOpcode.ldelem_u4: LdElem(Mem.I32); break;
                case ILOpcode.ldelem_i8: case ILOpcode.ldelem_i: LdElem(Mem.I64); break;
                case ILOpcode.ldelem_r4: LdElem(Mem.F32); break;
                case ILOpcode.ldelem_r8: LdElem(Mem.F64); break;
                case ILOpcode.ldelem_ref: LdElem(Mem.Ref); break;
                case ILOpcode.ldelem: LdElem(TypeInfo.Of(ResolveType(I4(c)))); break;
                case ILOpcode.stelem_i1: StElem(Mem.I8); break;
                case ILOpcode.stelem_i2: StElem(Mem.I16); break;
                case ILOpcode.stelem_i4: StElem(Mem.I32); break;
                case ILOpcode.stelem_i8: case ILOpcode.stelem_i: StElem(Mem.I64); break;
                case ILOpcode.stelem_r4: StElem(Mem.F32); break;
                case ILOpcode.stelem_r8: StElem(Mem.F64); break;
                case ILOpcode.stelem_ref: StElem(Mem.Ref); break;
                case ILOpcode.stelem: StElem(TypeInfo.Of(ResolveType(I4(c)))); break;

                case ILOpcode.ldtoken: LdToken(I4(c)); break;
                case ILOpcode.ldftn: LdFtn(I4(c)); break;
                case ILOpcode.ldvirtftn: LdVirtFtn(I4(c)); break;
                case ILOpcode.sizeof_: PushVal(Const(TypeInfo.Of(ResolveType(I4(c))).Size)); break;
                case ILOpcode.localloc: LocAlloc(); break;
                case ILOpcode.mkrefany: MakeRefAny(I4(c)); break;
                case ILOpcode.refanytype: RefAnyType(); break;
                case ILOpcode.refanyval: RefAnyValue(I4(c)); break;
                case ILOpcode.ckfinite: CheckFinite(); break;

                case ILOpcode.constrained:
                    _constrainedToken = I4(c);
                    _constrained = ResolveType(_constrainedToken, out _constrainedResolved, CorInfoTokenKind.CORINFO_TOKENKIND_Constrained);
                    break;
                case ILOpcode.volatile_: _volatile = true; break;
                case ILOpcode.unaligned: _unaligned = true; break;
                case ILOpcode.readonly_: _readonly = true; break;
                case ILOpcode.tail: _tail = true; break;
                case ILOpcode.no: break;

                default: throw new NotSupportedYet("IL " + op);
            }
        }

        private CORINFO_RESOLVED_TOKEN _constrainedResolved;

        internal int Default(TypeInfo type) => type.Ty.IsFloat() ? ConstF(0, type.Ty) : type.Ty.IsVector() ? Emit(Op.ConstV, type.Ty) : Const(0, type.Ty);

        // ---------- Переменные ----------

        private void LdArg(int index)
        {
            Frame fr = _fr;
            if (index >= fr.ArgTypes.Length)
                throw new NotSupportedYet("номер аргумента");
            TypeInfo type = fr.ArgTypes[index];
            if (fr.ArgVars[index] < 0)
            {
                // Аргумент встроенного метода, который тот не меняет: берётся само значение.
                Slot slot = fr.Args[index];
                slot.Owned = false;
                if (IsConst(slot.Val, out long value) && slot.Kind == SlotKind.Value)
                    slot.Val = Const(value, _f.Ins[slot.Val].Ty);
                Push(slot);
                return;
            }
            PushVar(fr.ArgVars[index], type, fr.Args[index].Cls, fr.Args[index].Exact);
        }

        private void PushVar(int var, TypeInfo type, TypeDesc cls = null, bool exact = false)
        {
            if (type.IsStruct)
                Push(StructSlot(var, type, false));
            else
                Push(LoadVar(var), type, cls, exact);
        }

        private void LdLoc(int index)
        {
            if (index >= _fr.Locals.Length)
                throw new NotSupportedYet("номер переменной");
            int var = _fr.Locals[index];
            TypeInfo type = _fr.LocalTypes[index];
            // Единственная запись в переменную: класс известен точнее, чем объявлен.
            if (type.Ty == Ty.Ref && _fr.LocalStores[index] == 1 && !_fr.LocalAddr[index] && _f.Vars[var].ExactType is { } known)
                Push(LoadVar(var), type, known, _f.Vars[var].ExactKnown);
            else
                PushVar(var, type);
        }

        private void StLoc(int index)
        {
            if (index >= _fr.Locals.Length)
                throw new NotSupportedYet("номер переменной");
            int var = _fr.Locals[index];
            TypeInfo type = _fr.LocalTypes[index];
            Slot slot = PopSlot();
            if (type.Ty == Ty.Ref && _fr.LocalStores[index] == 1 && slot.Cls != null && slot.Kind == SlotKind.Value && (slot.Exact || _ee.DCompareForCast(slot.Cls, type.Type) == TypeCompareState.Must))
            {
                _f.Vars[var].ExactType = slot.Cls;
                _f.Vars[var].ExactKnown = slot.Exact;
            }
            StoreTo(var, type, slot);
        }

        private void StoreTo(int var, TypeInfo type, Slot slot)
        {
            if (type.IsStruct)
            {
                SaveAliases(var);
                if (slot.Kind == SlotKind.Struct && slot.Val == var)
                    return;
                StoreSlot(type, AddrOf(var), slot);
                return;
            }
            StoreVar(var, Coerce(slot.Kind == SlotKind.Struct ? StructAsValue(ref slot) : slot.Val, type.Ty));
        }

        private void LdLocA(int index)
        {
            int var = _fr.Locals[index];
            _f.Vars[var].Escapes = true;
            SaveAliases(var);
            Push(new Slot { Val = AddrOf(var), T = TByRef });
        }

        private void LdArgA(int index)
        {
            int var = _fr.ArgVars[index];
            _f.Vars[var].Escapes = true;
            SaveAliases(var);
            Push(new Slot { Val = AddrOf(var), T = TByRef });
        }

        private void StArg(int index)
        {
            Slot slot = PopSlot();
            StoreTo(_fr.ArgVars[index], _fr.ArgTypes[index], slot);
        }

        private void Dup()
        {
            ref Slot slot = ref Top();
            if (slot.Kind == SlotKind.Struct)
                slot.Owned = false;
            Push(slot);
        }

        // ---------- Память ----------

        private void LdInd(Mem mem)
        {
            InsFlags flags = MemFlags();
            Slot at = PopSlot();
            int addr = at.Kind == SlotKind.Struct ? StructAsValue(ref at) : at.Val;
            Push(new Slot { Val = Load(mem, addr, flags: flags), T = TOf(mem.ToTy()) });
        }

        private void StInd(Mem mem)
        {
            InsFlags flags = MemFlags();
            int value = PopVal(), addr = PopVal();
            SaveExposed();
            Ty have = _f.Ins[value].Ty;
            if (mem == Mem.I64 && have == Ty.ByRef)
                mem = Mem.ByRef;
            StoreGc(mem, addr, Coerce(value, mem.ToTy()), 0, flags);
        }

        private void LdObj(int token)
        {
            TypeInfo type = TypeInfo.Of(ResolveType(token));
            InsFlags flags = MemFlags();
            int addr = PopVal();
            Push(LoadSlot(type, addr, 0, flags));
        }

        private void StObj(int token)
        {
            TypeInfo type = TypeInfo.Of(ResolveType(token));
            InsFlags flags = MemFlags();
            Slot value = PopSlot();
            int addr = PopVal();
            SaveExposed();
            StoreSlot(type, addr, value, 0, flags);
        }

        private void NullCheckBlock(int dst, int src)
        {
            // Копирование нулевой длины по нулевому адресу законно, проверку сделает сам помощник.
        }

        // ---------- Арифметика ----------

        private void Arith(Op op)
        {
            int b = PopVal(), a = PopVal();
            Ty x = _f.Ins[a].Ty, y = _f.Ins[b].Ty;
            if (x.IsFloat() || y.IsFloat())
            {
                Ty ty = x == Ty.F64 || y == Ty.F64 ? Ty.F64 : Ty.F32;
                a = Coerce(a, ty);
                b = Coerce(b, ty);
                if (op == Op.Rem)
                {
                    PushVal(CallHelper(ty == Ty.F32 ? CorInfoHelpFunc.CORINFO_HELP_FLTREM : CorInfoHelpFunc.CORINFO_HELP_DBLREM, ty, a, b));
                    return;
                }
                PushVal(Emit(op switch { Op.Add => Op.FAdd, Op.Sub => Op.FSub, Op.Mul => Op.FMul, Op.Div => Op.FDiv, _ => throw new NotSupportedYet("дробная операция " + op) }, ty, a, b));
                return;
            }
            Ty result = x == Ty.I32 && y == Ty.I32 ? Ty.I32 : Ty.I64;
            if (result != Ty.I32)
            {
                a = ToNative(a, op is not (Op.AddOvfU or Op.SubOvfU or Op.MulOvfU));
                b = ToNative(b, op is not (Op.AddOvfU or Op.SubOvfU or Op.MulOvfU));
                if (op is Op.Add or Op.AddOvfU or Op.AddOvf && x.IsGc() != y.IsGc())
                    result = Ty.ByRef;
                else if (op is Op.Sub or Op.SubOvfU or Op.SubOvf && x.IsGc() && !y.IsGc())
                    result = Ty.ByRef;
                if (result == Ty.ByRef && y.IsGc())
                    (a, b) = (b, a);
                // Адрес своей переменной — число, и сумма с ним тоже.
                if (result == Ty.ByRef && _f.Ins[a].Op == Op.LclAddr)
                    result = Ty.I64;
            }
            int id = Bin(op, result, a, b);
            PushVal(id);
        }

        private void Shift(Op op)
        {
            int count = Narrow(PopVal()), a = PopVal();
            Ty ty = _f.Ins[a].Ty == Ty.I32 ? Ty.I32 : Ty.I64;
            PushVal(IsConst(count, out long value) ? Bin(op, ty, a, Const(value & (ty == Ty.I32 ? 31 : 63))) : Emit(op, ty, a, count));
        }

        private void Conv(Op op)
        {
            int a = PopVal();
            if (_f.Ins[a].Ty.IsFloat())
            {
                // Насыщение идёт до границ самого короткого типа.
                a = FloatToInt(a, Op.F2I);
                (int lo, int hi) = op switch { Op.Sext8 => (-128, 127), Op.Zext8 => (0, 255), Op.Sext16 => (-32768, 32767), _ => (0, 65535) };
                a = Emit(Op.Select, Ty.I32, Cmp(Cond.Lt, a, Const(lo)), Const(lo), c: a);
                a = Emit(Op.Select, Ty.I32, Cmp(Cond.Gt, a, Const(hi)), Const(hi), c: a);
            }
            a = Narrow(a);
            if (IsConst(a, out long v))
            {
                PushVal(Const(op switch { Op.Sext8 => (sbyte)v, Op.Zext8 => (byte)v, Op.Sext16 => (short)v, _ => (ushort)v }));
                return;
            }
            // Чтение уже расширило значение так же.
            ref Ins i = ref _f.Ins[a];
            if (i.Op == op || (i.Op == Op.Load && (i.Mem, op) is (Mem.U8, Op.Zext8) or (Mem.I8, Op.Sext8) or (Mem.U16, Op.Zext16) or (Mem.I16, Op.Sext16) or (Mem.U8, Op.Zext16) or (Mem.U8, Op.Sext16)) || (i.Op == Op.Cmp))
            {
                PushVal(a);
                return;
            }
            PushVal(Emit(op, Ty.I32, a));
        }

        // Перевод дробного в целое: с .NET 9 результат насыщается, NaN даёт 0.
        internal int FloatToInt(int a, Op op) => Emit(op, op is Op.F2I or Op.F2UI ? Ty.I32 : Ty.I64, a, sub: (byte)_f.Ins[a].Ty);

        private void ConvInt32(bool unsigned)
        {
            int a = PopVal();
            PushVal(_f.Ins[a].Ty.IsFloat() ? FloatToInt(a, unsigned ? Op.F2UI : Op.F2I) : Narrow(a));
        }

        private void ConvInt64(bool unsigned, TypeInfo type)
        {
            int a = PopVal();
            Ty ty = _f.Ins[a].Ty;
            if (ty.IsFloat())
                a = FloatToInt(a, unsigned ? Op.F2UL : Op.F2L);
            else if (ty.IsGc())
                a = Emit(Op.Mov, Ty.I64, a);
            else
                a = ToNative(a, !unsigned);
            Push(a, type);
        }

        private void ConvFloat(Ty to, bool unsigned)
        {
            int a = PopVal();
            Ty from = _f.Ins[a].Ty;
            if (from.IsFloat())
            {
                PushVal(from == to ? a : Emit(Op.F2F, to, a));
                return;
            }
            // conv.r.un, а затем conv.r4 — это одно преобразование: двойное округление дало бы другой ответ.
            if (unsigned && _il < _fr.Code.Length && _fr.Code[_il] == (byte)ILOpcode.conv_r4 && !_fr.Leader[_il])
            {
                _il++;
                to = Ty.F32;
            }
            Op op = from == Ty.I32 ? unsigned ? Op.U2F : Op.I2F : unsigned ? Op.UL2F : Op.L2F;
            PushVal(Emit(op, to, a));
        }

        // Mem.F32 и Mem.F64 здесь обозначают беззнаковые 32 и 64 бита: отдельного вида памяти для них нет.
        private void ConvOvf(Mem to, bool unsigned)
        {
            int a = PopVal();
            Ty from = _f.Ins[a].Ty;
            TypeInfo type = to is Mem.I64 or Mem.F64 ? TLong : TInt;
            if (from.IsFloat())
            {
                a = Coerce(a, Ty.F64);
                (CorInfoHelpFunc helper, Ty ty) = to switch
                {
                    Mem.I64 => (CorInfoHelpFunc.CORINFO_HELP_DBL2LNG_OVF, Ty.I64), Mem.F64 => (CorInfoHelpFunc.CORINFO_HELP_DBL2ULNG_OVF, Ty.I64),
                    Mem.F32 => (CorInfoHelpFunc.CORINFO_HELP_DBL2UINT_OVF, Ty.I32), _ => (CorInfoHelpFunc.CORINFO_HELP_DBL2INT_OVF, Ty.I32),
                };
                a = CallHelper(helper, ty, a);
                if (to is Mem.I64 or Mem.F64 or Mem.I32 or Mem.F32)
                {
                    Push(a, type);
                    return;
                }
                from = Ty.I32;
                unsigned = false;
            }
            if (from != Ty.I32)
            {
                a = Coerce(a, Ty.I64);
                switch (to)
                {
                    case Mem.I64 when !unsigned: case Mem.F64 when unsigned: Push(a, type); return;
                    case Mem.I64: case Mem.F64: CheckOvf(Cmp(Cond.Lt, a, Const(0, Ty.I64))); Push(a, type); return;
                }
                long lo = 0, hi = 0;
                Limits(to, ref lo, ref hi);
                if (unsigned || lo == 0)
                    CheckOvf(Cmp(Cond.GtU, a, Const(hi, Ty.I64)));
                else
                    CheckOvf(Cmp(Cond.GtU, Bin(Op.Sub, Ty.I64, a, Const(lo, Ty.I64)), Const(hi - lo, Ty.I64)));
                Push(Narrow(a), type);
                return;
            }
            switch (to)
            {
                case Mem.I64: Push(ToNative(a, !unsigned), type); return;
                case Mem.F64:
                    if (!unsigned)
                        CheckOvf(Cmp(Cond.Lt, a, Const(0)));
                    Push(ToNative(a, false), type);
                    return;
                case Mem.I32 when !unsigned: case Mem.F32 when unsigned: Push(a, type); return;
                case Mem.I32: case Mem.F32: CheckOvf(Cmp(Cond.Lt, a, Const(0))); Push(a, type); return;
            }
            long low = 0, high = 0;
            Limits(to, ref low, ref high);
            if (unsigned || low == 0)
                CheckOvf(Cmp(Cond.GtU, a, Const(high)));
            else
                CheckOvf(Cmp(Cond.GtU, Bin(Op.Sub, Ty.I32, a, Const(low)), Const(high - low)));
            Push(a, type);
        }

        private static void Limits(Mem to, ref long lo, ref long hi) => (lo, hi) = to switch
        {
            Mem.I8 => ((long)sbyte.MinValue, (long)sbyte.MaxValue), Mem.U8 => (0L, (long)byte.MaxValue), Mem.I16 => ((long)short.MinValue, (long)short.MaxValue), Mem.U16 => (0L, (long)ushort.MaxValue),
            Mem.I32 => ((long)int.MinValue, (long)int.MaxValue), _ => (0L, (long)uint.MaxValue),
        };

        internal void CheckOvf(int condition)
        {
            if (IsConst(condition, out long value) && value == 0)
                return;
            Emit(Op.CheckOvf, Ty.Void, condition);
        }

        private void CheckFinite()
        {
            int a = PopVal();
            Ty ty = _f.Ins[a].Ty;
            int bits = Emit(Op.Bits, ty == Ty.F32 ? Ty.I32 : Ty.I64, a);
            int exp = ty == Ty.F32 ? Bin(Op.And, Ty.I32, bits, Const(0x7f800000)) : Bin(Op.And, Ty.I64, bits, Const(0x7ff0000000000000, Ty.I64));
            CheckOvf(Cmp(Cond.Eq, exp, ty == Ty.F32 ? Const(0x7f800000) : Const(0x7ff0000000000000, Ty.I64)));
            PushVal(a);
        }

        // ---------- Сравнения и переходы ----------

        // Порядок как в IL: beq, bge, bgt, ble, blt, bne.un, bge.un, bgt.un, ble.un, blt.un.
        private int CompareTop(int kind, bool signed = false)
        {
            if (TryCompareTypes(kind, out int known))
                return known;
            int b = PopVal(), a = PopVal();
            Ty x = _f.Ins[a].Ty, y = _f.Ins[b].Ty;
            if (x.IsFloat() || y.IsFloat())
            {
                Ty ty = x == Ty.F64 || y == Ty.F64 ? Ty.F64 : Ty.F32;
                Cond cond = kind switch
                {
                    0 => Cond.FEq, 1 => Cond.FGe, 2 => Cond.FGt, 3 => Cond.FLe, 4 => Cond.FLt, 5 => Cond.FNe, 6 => Cond.FGeU, 7 => Cond.FGtU, 8 => Cond.FLeU, _ => Cond.FLtU,
                };
                return Emit(Op.Cmp, Ty.I32, Coerce(a, ty), Coerce(b, ty), sub: (byte)cond);
            }
            if (x != Ty.I32 || y != Ty.I32)
            {
                a = ToNative(a, signed || kind < 5);
                b = ToNative(b, signed || kind < 5);
            }
            return Cmp(kind switch
            {
                0 => Cond.Eq, 1 => Cond.Ge, 2 => Cond.Gt, 3 => Cond.Le, 4 => Cond.Lt, 5 => Cond.Ne, 6 => Cond.GeU, 7 => Cond.GtU, 8 => Cond.LeU, _ => Cond.LtU,
            }, a, b);
        }

        // Сравнение на стек расширяет int со знаком и в беззнаковом виде, переход — без знака: так делает RyuJIT.
        private void Compare(int kind) => PushVal(CompareTop(kind, true));

        private void BranchCmp(int kind, int target)
        {
            int cond = CompareTop(kind);
            BranchTo(cond, target);
        }

        private void BranchTo(int cond, int target)
        {
            if (IsConst(cond, out long value))
            {
                JumpTo(Goto(_work.Zone, value != 0 ? target : _il));
                return;
            }
            // Остаток стека кладётся в переменные до самого перехода.
            Block yes = Goto(_work.Zone, target);
            Block no = Goto(_work.Zone, _il);
            Branch(cond, yes, no);
        }

        private void BranchZero(ILOpcode op, byte[] c, int arg, Cond cond)
        {
            int target = op is ILOpcode.brfalse_s or ILOpcode.brtrue_s ? _il + (sbyte)c[arg] : _il + BitConverter.ToInt32(c, arg);
            Slot top = Top();
            if (top.Kind is SlotKind.TypeOf or SlotKind.MethodPtr)
            {
                Pop();
                JumpTo(Goto(_work.Zone, cond == Cond.Ne ? target : _il));
                return;
            }
            int a = PopVal();
            Ty ty = _f.Ins[a].Ty;
            int cmp = ty.IsFloat() ? Emit(Op.Cmp, Ty.I32, a, ConstF(0, ty), sub: (byte)(cond == Cond.Eq ? Cond.FEq : Cond.FNe)) : Cmp(cond, a, Const(0, ty));
            BranchTo(cmp, target);
        }

        private void Switch(byte[] c, int arg)
        {
            int count = BitConverter.ToInt32(c, arg), wide = PopVal(), index = Narrow(wide);
            if (_f.Ins[wide].Ty == Ty.I64 && _f.Ins[wide].Op is not (Op.Sext32 or Op.Zext32))
            {
                // Число длиннее 32 разрядов не попадает ни в одну ветвь.
                int high = Emit(Op.Cmp, Ty.I32, Emit(Op.Shr, Ty.I64, wide, Const(32)), Const(0, Ty.I64), sub: (byte)Cond.Ne);
                index = Emit(Op.Or, Ty.I32, index, Emit(Op.Neg, Ty.I32, high));
            }
            if (IsConst(index, out long value))
            {
                JumpTo(Goto(_work.Zone, value >= 0 && value < count ? _il + BitConverter.ToInt32(c, arg + 4 + 4 * (int)value) : _il));
                return;
            }
            var succ = new int[count + 1];
            for (int i = 0; i < count; i++)
                succ[i] = Goto(_work.Zone, _il + BitConverter.ToInt32(c, arg + 4 + 4 * i)).Id;
            succ[count] = Goto(_work.Zone, _il).Id;
            SaveExposed();
            End(Op.Switch, a: index, many: succ);
            _cur = null;
        }

        // ---------- Массивы ----------

        internal int ArrayLength(int array) => Load(Mem.I32, array, 8, InsFlags.Invariant);

        private int Index(int array, int index)
        {
            int length = ArrayLength(array);
            if (_f.Ins[index].Ty == Ty.I32)
            {
                Emit(Op.BoundsCheck, Ty.Void, index, length);
                return ToNative(index, false);
            }
            Emit(Op.BoundsCheck, Ty.Void, Coerce(index, Ty.I64), ToNative(length, false));
            return Coerce(index, Ty.I64);
        }

        /// <summary>Адрес элемента: base + index * size + 16. Множители 1, 2, 4, 8 помещаются в адрес.</summary>
        internal (int Index, byte Scale) Scaled(int index, int size)
        {
            if (size is 1 or 2 or 4 or 8)
                return (index, (byte)size);
            for (int scale = 8; scale > 1; scale /= 2)
            {
                if (size % scale == 0 && size / scale is > 1)
                    return (Bin(Op.Mul, Ty.I64, index, Const(size / scale, Ty.I64)), (byte)scale);
            }
            return (Bin(Op.Mul, Ty.I64, index, Const(size, Ty.I64)), 1);
        }

        // Отрицательный номер элемента после проверки границ не исполнится, но в смещение адреса не влезет.
        private static bool Near(long index) => index is >= 0 and < 1 << 20;

        private int ElementAddr(int array, int index, int size)
        {
            if (IsConst(index, out long value) && Near(value))
                return AddImm(array, 16 + value * size);
            (int scaled, byte scale) = Scaled(index, size);
            return Emit(Op.Lea, Ty.ByRef, array, scaled, imm: 16, scale: scale);
        }

        private TypeDesc ElementOf(in Slot array) => array.Cls is ArrayType a ? a.ElementType : null;

        private void LdElem(Mem mem)
        {
            int index = PopVal();
            Slot array = PopSlot();
            int at = Index(array.Val, index);
            int value;
            if (IsConst(at, out long i) && Near(i))
            {
                value = Load(mem, array.Val, 16 + i * mem.Size());
            }
            else
            {
                value = Emit(Op.Load, mem.ToTy(), array.Val, at, imm: 16, sub: (byte)mem, scale: (byte)mem.Size());
            }
            TypeDesc element = mem == Mem.Ref ? ElementOf(array) : null;
            if (element != null)
                Push(value, TypeInfo.Of(element));
            else
                PushVal(value);
        }

        private void LdElem(TypeInfo type)
        {
            if (!type.IsStruct && type.Size <= 8)
            {
                LdElem(type.Mem);
                ref Slot top = ref Top();
                if (type.Mem != Mem.Ref || top.Cls == null)
                {
                    top.T = type;
                    if (type.Mem == Mem.Ref)
                        (top.Cls, top.Exact) = (type.Type, IsExact(type.Type));
                }
                return;
            }
            int index = PopVal(), array = PopVal();
            Push(LoadSlot(type, ElementAddr(array, Index(array, index), type.Size)));
        }

        private void LdElemA(int token)
        {
            TypeDesc element = ResolveType(token, out CORINFO_RESOLVED_TOKEN resolved);
            bool readOnly = _readonly;
            _readonly = false;
            int index = PopVal();
            Slot array = PopSlot();
            if (!element.IsValueType && !readOnly && !(ElementOf(array) is { } known && array.Exact && known == element) && !(ElementOf(array) is { } declared && IsExact(declared)))
            {
                int handle = ParentHandle(ref resolved, CorInfoTokenKind.CORINFO_TOKENKIND_Class);
                Push(CallHelper(CorInfoHelpFunc.CORINFO_HELP_LDELEMA_REF, Ty.ByRef, array.Val, ToNative(index), handle), TByRef);
                return;
            }
            Push(ElementAddr(array.Val, Index(array.Val, index), TypeInfo.Of(element).Size), TByRef);
        }

        private void StElem(Mem mem)
        {
            if (mem == Mem.Ref)
            {
                StElemRef();
                return;
            }
            int value = Coerce(PopVal(), mem.ToTy()), index = PopVal(), array = PopVal();
            SaveExposed();
            int at = Index(array, index);
            if (IsConst(at, out long i) && Near(i))
                Store(mem, array, value, 16 + i * mem.Size());
            else
                Emit(Op.Store, Ty.Void, array, at, value, imm: 16, sub: (byte)mem, scale: (byte)mem.Size());
        }

        private void StElem(TypeInfo type)
        {
            if (!type.IsStruct && type.Size <= 8)
            {
                StElem(type.Mem);
                return;
            }
            Slot value = PopSlot();
            int index = PopVal(), array = PopVal();
            SaveExposed();
            StoreSlot(type, ElementAddr(array, Index(array, index), type.Size), value);
        }

        private void StElemRef()
        {
            Slot value = PopSlot();
            int index = PopVal();
            Slot array = PopSlot();
            SaveExposed();
            TypeDesc element = ElementOf(array);
            // Проверка типа не нужна: null, точный массив или элементы запечатанного класса.
            bool safe = IsNull(value.Val) || (element != null && value.Cls != null && (array.Exact || IsExact(element)) && !element.IsCanonicalSubtype(CanonicalFormKind.Any) && (element == value.Cls || _ee.DCompareForCast(value.Cls, element) == TypeCompareState.Must));
            if (!safe && element != null && element.IsObject && array.Exact)
                safe = true;
            if (safe)
            {
                int at = Index(array.Val, index);
                StoreGc(Mem.Ref, IsConst(at, out long i) && Near(i) ? AddImm(array.Val, 16 + 8 * i) : Emit(Op.Lea, Ty.ByRef, array.Val, at, imm: 16, scale: 8, flags: InsFlags.NonNull), value.Val);
                // Место точно в куче: барьер без проверки адреса.
                ref Ins last = ref _f.Ins[_cur.Last];
                if (last.Op == Op.StoreRef)
                    last.Flags &= ~InsFlags.CheckedBarrier;
                return;
            }
            CallHelper(CorInfoHelpFunc.CORINFO_HELP_ARRADDR_ST, Ty.Void, array.Val, ToNative(index), value.Val);
        }

        private void NewArr(int token)
        {
            CORINFO_RESOLVED_TOKEN resolved = Resolve(token, CorInfoTokenKind.CORINFO_TOKENKIND_Newarr);
            TypeDesc array = _ee.DTypeOf(resolved.hClass);
            int handle = TokenValue(ref resolved);
            if (_abort != null)
                return;
            int length = PopVal();
            int id = CallHelper(_ee.DNewArrayHelper(array), Ty.Ref, handle, ToNative(length));
            ((CallInfo)_f.Ins[id].Sym).NewArray = true;
            _f.Ins[id].Flags |= InsFlags.NonNull;
            Push(id, TypeInfo.Of(array), array, !array.IsCanonicalSubtype(CanonicalFormKind.Any));
        }

        private void LocAlloc()
        {
            int size = PopVal();
            // В обработчике кадр чужой, расти ему некуда, а под непустым стеком у некоторых генераторов лежали бы временные значения. Стандартный генератор считает такой IL неверным.
            if (_cur.Handler >= 0)
                ThrowHelper.ThrowInvalidProgramException();
            if (_sp != _base)
                ThrowHelper.ThrowInvalidProgramException();
            if (_fr.Parent != null)
            {
                // Встроенный в цикл localloc рос бы на каждом шаге.
                _abort = "localloc";
                return;
            }
            _f.HasLocAlloc = true;
            size = ToNative(size, false);
            Push(Emit(Op.LocAlloc, Ty.I64, size, sub: (byte)(_fr.InitLocals ? 1 : 0)), TNint);
        }

        // ---------- Поля ----------

        private void LdFld(int token, bool address)
        {
            CORINFO_RESOLVED_TOKEN resolved = Resolve(token, CorInfoTokenKind.CORINFO_TOKENKIND_Field);
            FieldDesc field = _ee.DFieldOf(resolved.hField);
            if (field.IsStatic)
            {
                Pop();
                StaticField(ref resolved, field, address);
                return;
            }
            InsFlags flags = MemFlags();
            TypeInfo type = TypeInfo.Of(field.FieldType);
            int offset = field.Offset.AsInt;
            Slot obj = PopSlot();
            CORINFO_FIELD_INFO info;
            _ee.DGetFieldInfo(ref resolved, address ? CORINFO_ACCESS_FLAGS.CORINFO_ACCESS_ADDRESS : CORINFO_ACCESS_FLAGS.CORINFO_ACCESS_GET, &info);
            if (info.fieldAccessor != CORINFO_FIELD_ACCESSOR.CORINFO_FIELD_INSTANCE)
                throw new NotSupportedYet("доступ к полю " + info.fieldAccessor);
            if (obj.Kind == SlotKind.Struct)
            {
                // Поле структуры, лежащей на стеке.
                if (type.IsStruct)
                {
                    obj.Off += offset;
                    obj.T = type;
                    Push(obj);
                }
                else
                {
                    Push(LoadSlot(type, AddrOf(obj.Val, obj.Off + offset), 0, InsFlags.NonFaulting));
                }
                return;
            }
            int at = obj.Val;
            Ty kind = _f.Ins[at].Ty;
            if (kind == Ty.V128 && !address && type.Size == 8)
            {
                // Половина вектора: Vector64 или число.
                int half = Element(type.Ty == Ty.F64 ? El.F64 : El.I64, at, offset / 8);
                if (type.IsStruct)
                    Push64(half, type);
                else
                    Push(half, type);
                return;
            }
            if (kind.IsVector() || kind == Ty.I32)
                throw new NotSupportedYet("поле у числа");
            if (address)
            {
                // Для указателя и внутренней ссылки проверка тоже нужна: ref к полю null должен бросить здесь.
                NullCheck(at);
                int id = AddImm(at, offset);
                if (_f.Ins[id].Op == Op.Add)
                    _f.Ins[id].Flags |= InsFlags.NonNull;
                if (offset == 0 && kind == Ty.Ref)
                    id = Emit(Op.Mov, Ty.ByRef, at, flags: InsFlags.NonNull);
                Push(id, kind == Ty.I64 && !Local(id) ? TNint : TByRef);
                return;
            }
            if (offset > MaxFault)
                NullCheck(at);
            Push(LoadSlot(type, at, offset, flags));
        }

        /// <summary>До какого смещения чтение по null само падает на защищённой странице.</summary>
        private const int MaxFault = 2047;

        private void StFld(int token)
        {
            CORINFO_RESOLVED_TOKEN resolved = Resolve(token, CorInfoTokenKind.CORINFO_TOKENKIND_Field);
            FieldDesc field = _ee.DFieldOf(resolved.hField);
            Slot value = PopSlot();
            if (field.IsStatic)
            {
                Pop();
                StoreStatic(ref resolved, field, value);
                return;
            }
            InsFlags flags = MemFlags();
            int at = PopVal(), offset = field.Offset.AsInt;
            if (offset > MaxFault)
                NullCheck(at);
            SaveExposed();
            StoreSlot(TypeInfo.Of(field.FieldType), at, value, offset, flags);
        }

        private void LdSFld(int token, bool address)
        {
            CORINFO_RESOLVED_TOKEN resolved = Resolve(token, CorInfoTokenKind.CORINFO_TOKENKIND_Field);
            StaticField(ref resolved, _ee.DFieldOf(resolved.hField), address);
        }

        private void StaticField(ref CORINFO_RESOLVED_TOKEN resolved, FieldDesc field, bool address)
        {
            if (!field.IsStatic)
                ThrowHelper.ThrowInvalidProgramException();
            InsFlags flags = MemFlags();
            TypeInfo type = TypeInfo.Of(field.FieldType);
            CORINFO_FIELD_INFO info;
            _ee.DGetFieldInfo(ref resolved, address ? CORINFO_ACCESS_FLAGS.CORINFO_ACCESS_ADDRESS : CORINFO_ACCESS_FLAGS.CORINFO_ACCESS_GET, &info);
            switch (info.fieldAccessor)
            {
                case CORINFO_FIELD_ACCESSOR.CORINFO_FIELD_INTRINSIC_ZERO: PushVal(Const(0, Ty.I64)); return;
                case CORINFO_FIELD_ACCESSOR.CORINFO_FIELD_INTRINSIC_ISLITTLEENDIAN: PushVal(Const(1)); return;
                case CORINFO_FIELD_ACCESSOR.CORINFO_FIELD_INTRINSIC_EMPTY_STRING:
                    Push(StringObject(_ee.DFactory.SerializedStringObject("")), TString);
                    return;
            }
            if (!address && FoldStatic(field, type, info.fieldFlags))
                return;
            int at = StaticAddr(ref resolved, field, ref info);
            if (_abort != null)
                return;
            if (address)
            {
                Push(at, field.HasRva ? TNint : TByRef);
                return;
            }
            Push(LoadSlot(type, at, 0, flags | InsFlags.NonFaulting));
        }

        // Значение static readonly, если класс уже вычислен при сборке.
        private bool FoldStatic(FieldDesc field, TypeInfo type, CORINFO_FIELD_FLAGS fieldFlags)
        {
            if ((fieldFlags & CORINFO_FIELD_FLAGS.CORINFO_FLG_FIELD_FINAL) == 0 || type.IsStruct || type.Ty.IsVector() || field.OwningType.IsCanonicalSubtype(CanonicalFormKind.Any))
                return false;
            byte* buffer = stackalloc byte[8];
            *(long*)buffer = 0;
            if (!_ee.DStaticContent(field, buffer, type.Size, 0))
                return false;
            if (type.Ty == Ty.Ref)
            {
                void* handle = *(void**)buffer;
                if (handle == null)
                {
                    Push(Const(0, Ty.Ref), type);
                    return true;
                }
                if (_ee.DObject(handle) is not FrozenObjectNode node)
                    return false;
                Push(StringObject(node), type, node.ObjectType, !node.ObjectType.IsCanonicalSubtype(CanonicalFormKind.Any));
                return true;
            }
            Push(type.Ty.IsFloat() ? Emit(Op.ConstF, type.Ty, imm: type.Ty == Ty.F32 ? *(int*)buffer : *(long*)buffer) : Const(type.Mem switch
            {
                Mem.I8 => *(sbyte*)buffer, Mem.U8 => *buffer, Mem.I16 => *(short*)buffer, Mem.U16 => *(ushort*)buffer, Mem.I32 => *(int*)buffer, _ => *(long*)buffer,
            }, type.Ty), type);
            return true;
        }

        /// <summary>Объект, который лежит в самом образе: сборщик его не двигает, но ссылка на него остаётся ссылкой.</summary>
        internal int StringObject(ISymbolNode node) => Emit(Op.SymAddr, Ty.Ref, sym: node, flags: InsFlags.NonNull | InsFlags.Invariant);

        private void LdStr(int token)
        {
            string text = (string)_fr.IL.GetObject(token);
            Push(new Slot { Val = StringObject(_ee.DFactory.SerializedStringObject(text)), T = TString, Cls = TString.Type, Exact = true, Extra = text });
        }

        private void StSFld(int token)
        {
            CORINFO_RESOLVED_TOKEN resolved = Resolve(token, CorInfoTokenKind.CORINFO_TOKENKIND_Field);
            StoreStatic(ref resolved, _ee.DFieldOf(resolved.hField), PopSlot());
        }

        private void StoreStatic(ref CORINFO_RESOLVED_TOKEN resolved, FieldDesc field, Slot value)
        {
            if (!field.IsStatic)
                ThrowHelper.ThrowInvalidProgramException();
            InsFlags flags = MemFlags();
            CORINFO_FIELD_INFO info;
            _ee.DGetFieldInfo(ref resolved, CORINFO_ACCESS_FLAGS.CORINFO_ACCESS_SET, &info);
            int at = StaticAddr(ref resolved, field, ref info);
            if (_abort != null)
                return;
            SaveExposed();
            StoreSlot(TypeInfo.Of(field.FieldType), at, value, 0, flags | InsFlags.NonFaulting);
        }

        private int StaticAddr(ref CORINFO_RESOLVED_TOKEN resolved, FieldDesc field, ref CORINFO_FIELD_INFO info)
        {
            if ((info.fieldFlags & CORINFO_FIELD_FLAGS.CORINFO_FLG_FIELD_INITCLASS) != 0)
                InitField(ref resolved, field);
            switch (info.fieldAccessor)
            {
                case CORINFO_FIELD_ACCESSOR.CORINFO_FIELD_STATIC_RVA_ADDRESS:
                {
                    ISymbolNode node = _ee.DSymbol(info.fieldLookup.addr);
                    return info.fieldLookup.accessType == InfoAccessType.IAT_PVALUE ? Load(Mem.I64, Sym(node), flags: InsFlags.NonFaulting | InsFlags.Invariant) : Sym(node);
                }
                case CORINFO_FIELD_ACCESSOR.CORINFO_FIELD_STATIC_RELOCATABLE:
                {
                    ISymbolNode node = _ee.DSymbol(info.fieldLookup.addr);
                    if (info.fieldLookup.accessType == InfoAccessType.IAT_VALUE)
                        return Sym(node, info.offset);
                    int obj = Load(Mem.Ref, Sym(node), flags: InsFlags.NonFaulting | InsFlags.Invariant);
                    _f.Ins[obj].Flags |= InsFlags.NonNull;
                    return StaticOffset(obj, info.offset);
                }
                case CORINFO_FIELD_ACCESSOR.CORINFO_FIELD_STATIC_READYTORUN_HELPER:
                {
                    // Общий код дженерика: базу находит помощник по словарю.
                    if (_fr.Context != CorInfoImpl.DRootContext)
                    {
                        Abort("статик общего кода во встроенном методе");
                        return 0;
                    }
                    int obj = PureCall(_ee.DSymbol(info.fieldLookup.addr), field.HasGCStaticBase || field.IsThreadStatic ? Ty.Ref : Ty.I64, GenericContext());
                    KeepInit(obj, field);
                    return StaticOffset(obj, info.offset);
                }
                case CORINFO_FIELD_ACCESSOR.CORINFO_FIELD_STATIC_SHARED_STATIC_HELPER:
                {
                    int obj = PureCall(_ee.DSymbol(info.fieldLookup.addr), field.HasGCStaticBase || field.IsThreadStatic ? Ty.Ref : Ty.I64);
                    KeepInit(obj, field);
                    if (!field.IsThreadStatic && field.OwningType is MetadataType { HasStaticConstructor: true } owner && !owner.IsCanonicalSubtype(CanonicalFormKind.Any))
                        (((CallInfo)_f.Ins[obj].Sym).StaticOf, ((CallInfo)_f.Ins[obj].Sym).StaticGc) = (owner, field.HasGCStaticBase);
                    return StaticOffset(obj, info.offset);
                }
                case CORINFO_FIELD_ACCESSOR.CORINFO_FIELD_STATIC_TLS_MANAGED:
                    return StaticOffset(ThreadBase(), info.offset);
                default:
                    throw new NotSupportedYet("статик " + info.fieldAccessor);
            }
        }

        // Поиск базы запускает статический конструктор: обращение остаётся, даже если значение не нужно.
        private void KeepInit(int id, FieldDesc field)
        {
            if (field.OwningType.HasStaticConstructor)
                ((CallInfo)_f.Ins[id].Sym).Init = true;
        }

        private int StaticOffset(int obj, uint offset)
        {
            int id = AddImm(obj, offset);
            if (_f.Ins[id].Op == Op.Add)
                _f.Ins[id].Flags |= InsFlags.NonNull;
            return id;
        }

        private void InitField(ref CORINFO_RESOLVED_TOKEN resolved, FieldDesc field)
        {
            if ((_ee.DInitClass(field, null, _fr.Context) & CorInfoInitClassResult.CORINFO_INITCLASS_USE_HELPER) == 0)
                return;
            CORINFO_CONST_LOOKUP lookup = default;
            if (!_ee.DStaticBaseHelper(ref resolved, CorInfoHelpFunc.CORINFO_HELP_READYTORUN_NONGCSTATIC_BASE, _ee.DMethod, ref lookup))
                throw new NotSupportedYet("инициализация класса в общем коде");
            InitCall(lookup, field.OwningType);
        }

        private void InitCall(in CORINFO_CONST_LOOKUP lookup, TypeDesc type)
        {
            // Не одним выражением: вызов может переложить Ins в новый массив.
            int id = PureCall(_ee.DSymbol(lookup.addr), Ty.I64);
            var call = (CallInfo)_f.Ins[id].Sym;
            call.Init = true;
            if (type is MetadataType owner && !owner.IsCanonicalSubtype(CanonicalFormKind.Any))
                call.StaticOf = owner;
        }

        /// <summary>Точная инициализация класса при входе в метод: статический метод или конструктор без beforefieldinit.</summary>
        private bool InitClass(MethodDesc method, CORINFO_CONTEXT_STRUCT* context)
        {
            CorInfoInitClassResult result = _ee.DInitClass(null, method == _ee.DMethod && _fr.Parent == null ? null : method, context);
            if ((result & CorInfoInitClassResult.CORINFO_INITCLASS_USE_HELPER) == 0)
                return true;
            if (_fr.Parent != null && (result & CorInfoInitClassResult.CORINFO_INITCLASS_DONT_INLINE) != 0)
                return false;
            CORINFO_CONST_LOOKUP lookup = default;
            CORINFO_RESOLVED_TOKEN token = default;
            TypeDesc type = method.OwningType;
            if (type.IsCanonicalSubtype(CanonicalFormKind.Any))
            {
                _ee.DStaticBaseHelper(ref token, CorInfoHelpFunc.CORINFO_HELP_READYTORUN_GENERIC_STATIC_BASE, _ee.DMethod, ref lookup);
                int id = PureCall(_ee.DSymbol(lookup.addr), Ty.I64, GenericContext());
                ((CallInfo)_f.Ins[id].Sym).Init = true;
                return true;
            }
            token.hClass = _ee.DHandle(type);
            _ee.DStaticBaseHelper(ref token, CorInfoHelpFunc.CORINFO_HELP_READYTORUN_NONGCSTATIC_BASE, _ee.DMethod, ref lookup);
            InitCall(lookup, type);
            return true;
        }

        /// <summary>База потоковых статиков: корень TLS, а если его ещё нет — медленный помощник.</summary>
        private int ThreadBase()
        {
            CORINFO_THREAD_STATIC_INFO_NATIVEAOT info;
            _ee.DThreadStaticInfo(&info);
            int root = Emit(Op.TlsAddr, Ty.I64, sym: _ee.DSymbol(info.tlsRootObject.addr));
            int var = _f.NewVar(Ty.Ref, null);
            int fast = Load(Mem.Ref, root, flags: InsFlags.NonFaulting);
            StoreVar(var, fast);
            Block slow = NewBlockLike(_cur, cold: true), next = NewBlockLike(_cur);
            next.Cold = _cur.Cold;
            Branch(Cmp(Cond.Ne, fast, Const(0, Ty.Ref)), next, slow);
            _cur = slow;
            slow.Reachable = true;
            StoreVar(var, DirectCall(_ee.DSymbol(info.threadStaticBaseSlow.addr), Ty.Ref, root));
            JumpTo(next);
            _cur = next;
            next.Reachable = true;
            int id = LoadVar(var);
            _f.Ins[id].Flags |= InsFlags.NonNull;
            return id;
        }

        // ---------- Типы и приведения ----------

        internal void Abort(string reason)
        {
            if (_fr.Parent == null)
                throw new NotSupportedYet(reason);
            _abort ??= reason;
        }

        /// <summary>Значение ручки, на которую указывает токен: сам тип, метод или поле.</summary>
        internal int TokenValue(ref CORINFO_RESOLVED_TOKEN token, bool parent = false)
        {
            CORINFO_GENERICHANDLE_RESULT result = default;
            _ee.DEmbedGenericHandle(ref token, parent, ref result);
            return LookupValue(ref result.lookup);
        }

        private int ParentHandle(ref CORINFO_RESOLVED_TOKEN token, CorInfoTokenKind kind)
        {
            token.tokenType = kind;
            return TokenValue(ref token, true);
        }

        internal int LookupValue(ref CORINFO_LOOKUP lookup)
        {
            if (!lookup.lookupKind.needsRuntimeLookup)
            {
                ISymbolNode node = _ee.DSymbol(lookup.constLookup.addr);
                return lookup.constLookup.accessType switch
                {
                    InfoAccessType.IAT_VALUE => Sym(node),
                    InfoAccessType.IAT_PVALUE => Load(Mem.I64, Sym(node), flags: InsFlags.NonFaulting | InsFlags.Invariant),
                    _ => throw new NotSupportedYet("доступ к ручке " + lookup.constLookup.accessType),
                };
            }
            if (lookup.lookupKind.runtimeLookupKind == CORINFO_RUNTIME_LOOKUP_KIND.CORINFO_LOOKUP_NOT_SUPPORTED)
            {
                Abort("словарь дженерика во встроенном методе");
                return Const(0, Ty.I64);
            }
            ref CORINFO_RUNTIME_LOOKUP run = ref lookup.runtimeLookup;
            if (run.indirections == CORINFO.USENULL)
                return Const(0, Ty.I64);
            int context = GenericContext();
            if (run.indirections == CORINFO.USEHELPER)
                return PureCall(_ee.DSymbol(run.helperEntryPoint.addr), Ty.I64, context);
            int id = context;
            for (int i = 0; i < run.indirections; i++)
                id = Load(Mem.I64, id, i == 0 ? run.offset0 : run.offset1, InsFlags.NonFaulting | InsFlags.Invariant);
            return id;
        }

        /// <summary>Контекст дженерика собираемого метода: MethodTable из this или скрытый аргумент.</summary>
        internal int GenericContext()
        {
            if (_ctxVar >= 0)
                return LoadVar(_ctxVar);
            if (_thisVar < 0)
                throw new NotSupportedYet("нет контекста дженерика");
            return Load(Mem.I64, LoadVar(_thisVar), 0, InsFlags.NonFaulting | InsFlags.Invariant);
        }

        private void LdToken(int token)
        {
            CORINFO_RESOLVED_TOKEN resolved = Resolve(token, CorInfoTokenKind.CORINFO_TOKENKIND_Ldtoken);
            string name = resolved.hMethod != null ? "RuntimeMethodHandle" : resolved.hField != null ? "RuntimeFieldHandle" : "RuntimeTypeHandle";
            TypeInfo type = TypeInfo.Of(_ee.DContext.SystemModule.GetKnownType("System"u8, System.Text.Encoding.UTF8.GetBytes(name)));
            if (resolved.hMethod == null && resolved.hField == null)
            {
                var held = new TypeToken { Token = resolved, Type = _ee.DTypeOf(resolved.hClass), Frame = _fr };
                Push(new Slot { Kind = SlotKind.TypeHandle, T = type, Extra = held });
                return;
            }
            if (resolved.hField != null)
            {
                // Токен поля чаще всего нужен только для InitializeArray и CreateSpan: ручка строится, если понадобится.
                FieldDesc field = _ee.DFieldOf(resolved.hField);
                if (field.HasRva && NextIsCall())
                {
                    Push(new Slot { Kind = SlotKind.Value, Val = 0, T = type, Extra = field });
                    return;
                }
            }
            int handle = TokenValue(ref resolved);
            CorInfoHelpFunc helper = resolved.hMethod != null ? CorInfoHelpFunc.CORINFO_HELP_METHODDESC_TO_STUBRUNTIMEMETHOD : CorInfoHelpFunc.CORINFO_HELP_FIELDDESC_TO_STUBRUNTIMEFIELD;
            Push(HelperStruct(helper, type, handle));
        }

        private bool NextIsCall() => _il < _fr.Code.Length && _fr.Code[_il] == (byte)ILOpcode.call && !_fr.Leader[_il] && ResolveCallName(BitConverter.ToInt32(_fr.Code, _il + 1)) is "InitializeArray" or "CreateSpan";

        private string ResolveCallName(int token) => _fr.IL.GetObject(token) is MethodDesc method ? method.GetName() : null;

        private Slot HelperStruct(CorInfoHelpFunc helper, TypeInfo type, int arg)
        {
            int var = NewTemp(type);
            if (type.Size != 8)
                throw new NotSupportedYet("ручка необычного размера");
            Mem mem = type.Leaves[0].Mem;
            Store(mem, AddrOf(var), CallHelper(helper, mem.ToTy(), arg));
            return StructSlot(var, type, true);
        }

        /// <summary>MethodTable из токена typeof.</summary>
        private int TokenHandle(TypeToken token)
        {
            return TokenValue(ref token.Token);
        }

        private int RuntimeTypeOf(TypeToken token)
        {
            ISymbolNode ready = token.Type.IsCanonicalSubtype(CanonicalFormKind.Any) ? null : _ee.DRuntimeType(token.Type);
            if (ready != null)
                return StringObject(ready);
            int id = CallHelper(CorInfoHelpFunc.CORINFO_HELP_TYPEHANDLE_TO_RUNTIMETYPE, Ty.Ref, TokenHandle(token));
            _f.Ins[id].Flags |= InsFlags.NonNull;
            MarkPure(id);
            return id;
        }

        private bool TryCompareTypes(int kind, out int result)
        {
            result = 0;
            if (kind is not (0 or 5) || _sp - _base < 2)
                return false;
            ref Slot b = ref Top(0);
            ref Slot a = ref Top(1);
            if (a.Kind == SlotKind.TypeOf && b.Kind == SlotKind.TypeOf)
            {
                var x = (TypeToken)a.Extra;
                var y = (TypeToken)b.Extra;
                TypeCompareState state = _ee.DCompareForEquality(x.Type, y.Type);
                _sp -= 2;
                if (state != TypeCompareState.May)
                {
                    result = Const((state == TypeCompareState.Must) == (kind == 0) ? 1 : 0);
                    return true;
                }
                result = Cmp(kind == 0 ? Cond.Eq : Cond.Ne, TokenHandle(x), TokenHandle(y));
                return true;
            }
            if ((a.Kind == SlotKind.TypeOf && b.Kind == SlotKind.Value && IsNull(b.Val)) || (b.Kind == SlotKind.TypeOf && a.Kind == SlotKind.Value && IsNull(a.Val)))
            {
                _sp -= 2;
                result = Const(kind == 0 ? 0 : 1);
                return true;
            }
            return false;
        }

        private void Cast(int token, bool throwing)
        {
            TypeDesc type = ResolveType(token, out CORINFO_RESOLVED_TOKEN resolved, CorInfoTokenKind.CORINFO_TOKENKIND_Casting);
            Slot slot = PopSlot();
            Slot result = CastTo(slot, type, ref resolved, throwing);
            if (_abort == null)
                Push(result);
        }

        private Slot CastTo(Slot slot, TypeDesc type, ref CORINFO_RESOLVED_TOKEN resolved, bool throwing)
        {
            if (IsNull(slot.Val))
                return slot;
            TypeCompareState known = slot.Cls != null ? _ee.DCompareForCast(slot.Cls, type) : TypeCompareState.May;
            if (known == TypeCompareState.Must)
                return slot;
            if (known == TypeCompareState.MustNot && slot.Exact && !throwing)
            {
                return new Slot { Val = Const(0, Ty.Ref), T = TObject };
            }
            TypeDesc cls = type.IsNullable ? type.Instantiation[0] : type;
            Slot result = new() { T = TypeInfo.Of(cls.IsValueType ? TObject.Type : cls), Cls = cls.IsValueType ? null : cls };
            result.Exact = !cls.IsValueType && IsExact(cls);
            bool exactClass = !type.IsNullable && !type.IsCanonicalSubtype(CanonicalFormKind.Any) && !type.IsArray && (type.IsValueType || type.IsSealed()) && !type.IsInterface && _ee.DIsExact(type);
            if (exactClass)
            {
                resolved.tokenType = CorInfoTokenKind.CORINFO_TOKENKIND_Casting;
                int handle = TokenValue(ref resolved);
                if (_abort != null)
                    return default;
                result.Val = ExactCast(slot.Val, handle, throwing);
                if (type.IsValueType)
                    (result.Cls, result.Exact) = (type, true);
                return result;
            }
            CorInfoHelpFunc helper = _ee.DCastHelper(ref resolved, throwing);
            int target = TokenValue(ref resolved);
            if (_abort != null)
                return default;
            result.Val = CallHelper(helper, Ty.Ref, target, slot.Val);
            if (!throwing)
                MarkPure(result.Val);
            return result;
        }

        // Запечатанный класс: достаточно сравнить MethodTable.
        private int ExactCast(int obj, int handle, bool throwing)
        {
            int var = _f.NewVar(Ty.Ref, null);
            StoreVar(var, obj);
            Block check = NewBlockLike(_cur), miss = NewBlockLike(_cur, throwing), next = NewBlockLike(_cur);
            Branch(Cmp(Cond.Eq, obj, Const(0, Ty.Ref)), next, check);
            if (_cur != null)
                throw new InvalidOperationException();
            Enter(check);
            Branch(Cmp(Cond.Eq, Load(Mem.I64, obj, 0, InsFlags.NonFaulting | InsFlags.Invariant), handle), next, miss);
            Enter(miss);
            if (throwing)
            {
                CallHelper(CorInfoHelpFunc.CORINFO_HELP_CHKCASTANY, Ty.Ref, handle, obj);
                DeadEndAfterCall();
            }
            else
            {
                StoreVar(var, Const(0, Ty.Ref));
                JumpTo(next);
            }
            Enter(next);
            return LoadVar(var);
        }

        internal void Enter(Block block)
        {
            _cur = block;
            block.Reachable = true;
        }

        // Помощник здесь обязан бросить исключение, назад он не вернётся.
        private void DeadEndAfterCall()
        {
            ((CallInfo)_f.Ins[_cur.Last].Sym).NoReturn = true;
            DeadEnd();
        }

        private void Box(int token)
        {
            TypeDesc type = ResolveType(token, out CORINFO_RESOLVED_TOKEN resolved, CorInfoTokenKind.CORINFO_TOKENKIND_Box);
            if (!type.IsValueType)
                return;
            if (BoxPattern(type))
                return;
            if (type.IsByRefLike)
                ThrowHelper.ThrowInvalidProgramException();
            Slot value = PopSlot();
            Slot boxed = BoxValue(type, ref resolved, value);
            if (_abort == null)
                Push(boxed);
        }

        /// <summary>box, сразу за которым идёт проверка на null или isinst: сам объект не нужен.</summary>
        private bool BoxPattern(TypeDesc type)
        {
            byte[] c = _fr.Code;
            if (_il >= c.Length || _fr.Leader[_il] || type.IsNullable)
                return false;
            var next = (ILOpcode)c[_il];
            if (next is ILOpcode.brtrue_s or ILOpcode.brfalse_s or ILOpcode.brtrue or ILOpcode.brfalse)
            {
                Pop();
                PushVal(Const(1));
                return true;
            }
            // box T; ldnull; ceq / cgt.un
            if (next == ILOpcode.ldnull && _il + 2 < c.Length && !_fr.Leader[_il + 1] && c[_il + 1] == 0xfe && c[_il + 2] is 1 or 3)
            {
                Pop();
                PushVal(Const(c[_il + 2] == 3 ? 1 : 0));
                _il += 3;
                return true;
            }
            if (next == ILOpcode.isinst && _il + 5 < c.Length && !_fr.Leader[_il + 5])
            {
                TypeDesc target = ResolveType(BitConverter.ToInt32(c, _il + 1));
                TypeCompareState cast = _ee.DCompareForCast(type, target);
                var after = (ILOpcode)c[_il + 5];
                bool toBranch = after is ILOpcode.brtrue_s or ILOpcode.brfalse_s or ILOpcode.brtrue or ILOpcode.brfalse;
                bool toNull = after == ILOpcode.ldnull && _il + 7 < c.Length && c[_il + 6] == 0xfe && c[_il + 7] is 1 or 3 && !_fr.Leader[_il + 6];
                if (cast != TypeCompareState.May && (toBranch || toNull))
                {
                    Pop();
                    bool yes = cast == TypeCompareState.Must;
                    if (toBranch)
                    {
                        PushVal(Const(yes ? 1 : 0));
                        _il += 5;
                        return true;
                    }
                    PushVal(Const((c[_il + 7] == 3) == yes ? 1 : 0));
                    _il += 8;
                    return true;
                }
                // box T; isinst T; unbox.any T
                if (cast == TypeCompareState.Must && after == ILOpcode.unbox_any && ResolveType(BitConverter.ToInt32(c, _il + 6)) == type)
                {
                    _il += 10;
                    return true;
                }
            }
            if (next == ILOpcode.unbox_any && ResolveType(BitConverter.ToInt32(c, _il + 1)) == type)
            {
                _il += 5;
                return true;
            }
            return false;
        }

        internal Slot BoxValue(TypeDesc type, ref CORINFO_RESOLVED_TOKEN resolved, Slot value)
        {
            TypeInfo info = TypeInfo.Of(type);
            int handle = TokenValue(ref resolved);
            if (_abort != null)
                return default;
            if (type.IsNullable)
            {
                int temp = NewTemp(info);
                StoreSlot(info, AddrOf(temp), value);
                return new Slot { Val = CallHelper(_ee.DBoxHelper(type), Ty.Ref, handle, AddrOf(temp)), T = TObject };
            }
            int obj = CallHelper(_ee.DNewHelper(type), Ty.Ref, handle);
            _f.Ins[obj].Flags |= InsFlags.NonNull;
            StoreSlot(info, AddImmTyped(obj, 8, Ty.ByRef), value, 0, InsFlags.NonFaulting);
            return new Slot { Val = obj, T = TObject, Cls = type, Exact = !type.IsCanonicalSubtype(CanonicalFormKind.Any) };
        }

        private void Unbox(int token, bool load)
        {
            TypeDesc type = ResolveType(token, out CORINFO_RESOLVED_TOKEN resolved);
            if (load && !type.IsValueType)
            {
                resolved.tokenType = CorInfoTokenKind.CORINFO_TOKENKIND_Casting;
                Slot from = PopSlot();
                Slot to = CastTo(from, type, ref resolved, true);
                if (_abort == null)
                    Push(to);
                return;
            }
            int handle = TokenValue(ref resolved);
            if (_abort != null)
                return;
            Slot obj = PopSlot();
            TypeInfo info = TypeInfo.Of(type);
            if (type.IsNullable)
            {
                int temp = NewTemp(info);
                CallHelper(_ee.DUnboxHelper(type), Ty.Void, AddrOf(temp), handle, obj.Val);
                if (load)
                    Push(StructSlot(temp, info, true));
                else
                    Push(AddrOf(temp), TByRef);
                return;
            }
            int data;
            if (obj.Exact && obj.Cls == type)
            {
                NullCheck(obj.Val);
                data = AddImmTyped(obj.Val, 8, Ty.ByRef);
            }
            else
            {
                Block miss = NewBlockLike(_cur, true), next = NewBlockLike(_cur);
                int var = _f.NewVar(Ty.ByRef, null);
                int same = Cmp(Cond.Eq, Load(Mem.I64, obj.Val, 0, InsFlags.Invariant), handle);
                StoreVar(var, AddImmTyped(obj.Val, 8, Ty.ByRef));
                Branch(same, next, miss);
                Enter(miss);
                StoreVar(var, CallHelper(_ee.DUnboxHelper(type), Ty.ByRef, handle, obj.Val));
                JumpTo(next);
                Enter(next);
                data = LoadVar(var);
                _f.Ins[data].Flags |= InsFlags.NonNull;
            }
            if (load)
                Push(LoadSlot(info, data, 0, InsFlags.NonFaulting));
            else
                Push(data, TByRef);
        }
    }
}
