// Инструкции X86 по именам методов: SSE до SSE4.2, POPCNT, а LZCNT, BMI, AES и PCLMULQDQ — они в программе стоят за проверкой IsSupported.
using System;
using System.Collections.Generic;

using ILCompiler;

using Internal.JitInterface;
using Internal.TypeSystem;

namespace Sfah.Direct
{
    internal sealed unsafe partial class Importer
    {
        // Столбцы по El: I8, U8, I16, U16, I32, U32, I64, U64, F32, F64. None — такого варианта нет.
        private static readonly Dictionary<string, SseOp[]> s_binary = new()
        {
            ["Add"] = s_add,
            ["Subtract"] = s_sub,
            ["AddSaturate"] = [SseOp.Paddsb, SseOp.Paddusb, SseOp.Paddsw, SseOp.Paddusw, 0, 0, 0, 0, 0, 0],
            ["SubtractSaturate"] = [SseOp.Psubsb, SseOp.Psubusb, SseOp.Psubsw, SseOp.Psubusw, 0, 0, 0, 0, 0, 0],
            ["AddScalar"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Addss, SseOp.Addsd],
            ["SubtractScalar"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Subss, SseOp.Subsd],
            ["MultiplyScalar"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Mulss, SseOp.Mulsd],
            ["DivideScalar"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Divss, SseOp.Divsd],
            ["MaxScalar"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Maxss, SseOp.Maxsd],
            ["MinScalar"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Minss, SseOp.Minsd],
            ["AddSubtract"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Addsubps, SseOp.Addsubpd],
            ["Divide"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Divps, SseOp.Divpd],
            ["Average"] = [0, SseOp.Pavgb, 0, SseOp.Pavgw, 0, 0, 0, 0, 0, 0],
            ["Max"] = s_max,
            ["Min"] = s_min,
            ["CompareEqual"] = [.. s_eq, 0, 0],
            ["CompareGreaterThan"] = [.. s_gt, 0, 0],
            ["UnpackLow"] = s_low,
            ["UnpackHigh"] = s_high,
            ["Multiply"] = [0, 0, 0, 0, SseOp.Pmuldq, SseOp.Pmuludq, 0, 0, SseOp.Mulps, SseOp.Mulpd],
            ["MultiplyLow"] = [0, 0, SseOp.Pmullw, SseOp.Pmullw, SseOp.Pmulld, SseOp.Pmulld, 0, 0, 0, 0],
            ["MultiplyHigh"] = [0, 0, SseOp.Pmulhw, SseOp.Pmulhuw, 0, 0, 0, 0, 0, 0],
            ["MultiplyHighRoundScale"] = [0, 0, SseOp.Pmulhrsw, 0, 0, 0, 0, 0, 0, 0],
            ["MultiplyAddAdjacent"] = [0, SseOp.Pmaddubsw, SseOp.Pmaddwd, 0, 0, 0, 0, 0, 0, 0],
            ["PackSignedSaturate"] = [0, 0, SseOp.Packsswb, 0, SseOp.Packssdw, 0, 0, 0, 0, 0],
            ["PackUnsignedSaturate"] = [0, 0, SseOp.Packuswb, 0, SseOp.Packusdw, 0, 0, 0, 0, 0],
            ["SumAbsoluteDifferences"] = [0, SseOp.Psadbw, 0, 0, 0, 0, 0, 0, 0, 0],
            ["HorizontalAdd"] = [0, 0, SseOp.Phaddw, 0, SseOp.Phaddd, 0, 0, 0, SseOp.Haddps, SseOp.Haddpd],
            ["HorizontalSubtract"] = [0, 0, SseOp.Phsubw, 0, SseOp.Phsubd, 0, 0, 0, SseOp.Hsubps, SseOp.Hsubpd],
            ["HorizontalAddSaturate"] = [0, 0, SseOp.Phaddsw, 0, 0, 0, 0, 0, 0, 0],
            ["HorizontalSubtractSaturate"] = [0, 0, SseOp.Phsubsw, 0, 0, 0, 0, 0, 0, 0],
            ["Sign"] = [SseOp.Psignb, 0, SseOp.Psignw, 0, SseOp.Psignd, 0, 0, 0, 0, 0],
            ["Shuffle"] = [SseOp.Pshufb, SseOp.Pshufb, 0, 0, 0, 0, 0, 0, 0, 0],
            ["MoveHighToLow"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Movhlps, 0],
            ["MoveLowToHigh"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Movlhps, 0],
            ["MoveScalar"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.MovssMerge, SseOp.MovsdMerge],
            ["ShiftLeftLogical"] = [0, 0, SseOp.Psllw, SseOp.Psllw, SseOp.Pslld, SseOp.Pslld, SseOp.Psllq, SseOp.Psllq, 0, 0],
            ["ShiftRightLogical"] = [0, 0, SseOp.Psrlw, SseOp.Psrlw, SseOp.Psrld, SseOp.Psrld, SseOp.Psrlq, SseOp.Psrlq, 0, 0],
            ["ShiftRightArithmetic"] = [0, 0, SseOp.Psraw, 0, SseOp.Psrad, 0, 0, 0, 0, 0],
            ["Decrypt"] = [0, SseOp.Aesdec, 0, 0, 0, 0, 0, 0, 0, 0],
            ["DecryptLast"] = [0, SseOp.Aesdeclast, 0, 0, 0, 0, 0, 0, 0, 0],
            ["Encrypt"] = [0, SseOp.Aesenc, 0, 0, 0, 0, 0, 0, 0, 0],
            ["EncryptLast"] = [0, SseOp.Aesenclast, 0, 0, 0, 0, 0, 0, 0, 0],
        };

        // Два вектора и константа.
        private static readonly Dictionary<string, SseOp[]> s_binaryImm = new()
        {
            ["Shuffle"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Shufps, SseOp.Shufpd],
            ["Blend"] = [0, 0, SseOp.Pblendw, SseOp.Pblendw, 0, 0, 0, 0, SseOp.Blendps, SseOp.Blendpd],
            ["DotProduct"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Dpps, SseOp.Dppd],
            ["Insert"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Insertps, 0],
            ["MultipleSumAbsoluteDifferences"] = [0, SseOp.Mpsadbw, 0, 0, 0, 0, 0, 0, 0, 0],
            ["CarrylessMultiply"] = [0, 0, 0, 0, 0, 0, SseOp.Pclmulqdq, SseOp.Pclmulqdq, 0, 0],
        };

        private static readonly Dictionary<string, SseOp[]> s_unary = new()
        {
            ["Abs"] = [SseOp.Pabsb, 0, SseOp.Pabsw, 0, SseOp.Pabsd, 0, 0, 0, 0, 0],
            ["Sqrt"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Sqrtps, SseOp.Sqrtpd],
            ["Reciprocal"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Rcpps, 0],
            ["ReciprocalSqrt"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Rsqrtps, 0],
            ["MinHorizontal"] = [0, 0, 0, SseOp.Phminposuw, 0, 0, 0, 0, 0, 0],
            ["InverseMixColumns"] = [0, SseOp.Aesimc, 0, 0, 0, 0, 0, 0, 0, 0],
            ["MoveAndDuplicate"] = [0, 0, 0, 0, 0, 0, 0, 0, 0, SseOp.Movddup],
            ["MoveHighAndDuplicate"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Movshdup, 0],
            ["MoveLowAndDuplicate"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Movsldup, 0],
            ["ConvertToVector128Double"] = [0, 0, 0, 0, SseOp.Cvtdq2pd, 0, 0, 0, SseOp.Cvtps2pd, 0],
            ["ConvertToVector128Single"] = [0, 0, 0, 0, SseOp.Cvtdq2ps, 0, 0, 0, 0, SseOp.Cvtpd2ps],
            ["ConvertToVector128Int32WithTruncation"] = [0, 0, 0, 0, 0, 0, 0, 0, SseOp.Cvttps2dq, SseOp.Cvttpd2dq],
            ["ConvertToVector128Int16"] = [SseOp.Pmovsxbw, SseOp.Pmovzxbw, 0, 0, 0, 0, 0, 0, 0, 0],
            ["ConvertToVector128Int32"] = [SseOp.Pmovsxbd, SseOp.Pmovzxbd, SseOp.Pmovsxwd, SseOp.Pmovzxwd, 0, 0, 0, 0, SseOp.Cvtps2dq, SseOp.Cvtpd2dq],
            ["ConvertToVector128Int64"] = [SseOp.Pmovsxbq, SseOp.Pmovzxbq, SseOp.Pmovsxwq, SseOp.Pmovzxwq, SseOp.Pmovsxdq, SseOp.Pmovzxdq, 0, 0, 0, 0],
        };

        // Один вектор и константа.
        private static readonly Dictionary<string, SseOp[]> s_unaryImm = new()
        {
            ["Shuffle"] = [0, 0, 0, 0, SseOp.Pshufd, SseOp.Pshufd, 0, 0, 0, 0],
            ["ShuffleHigh"] = [0, 0, SseOp.Pshufhw, SseOp.Pshufhw, 0, 0, 0, 0, 0, 0],
            ["ShuffleLow"] = [0, 0, SseOp.Pshuflw, SseOp.Pshuflw, 0, 0, 0, 0, 0, 0],
            ["KeygenAssist"] = [0, SseOp.Aeskeygenassist, 0, 0, 0, 0, 0, 0, 0, 0],
        };

        private static readonly Dictionary<string, SseOp[]> s_shiftImm = new()
        {
            ["ShiftLeftLogical"] = [0, 0, SseOp.PsllwI, SseOp.PsllwI, SseOp.PslldI, SseOp.PslldI, SseOp.PsllqI, SseOp.PsllqI, 0, 0],
            ["ShiftRightLogical"] = [0, 0, SseOp.PsrlwI, SseOp.PsrlwI, SseOp.PsrldI, SseOp.PsrldI, SseOp.PsrlqI, SseOp.PsrlqI, 0, 0],
            ["ShiftRightArithmetic"] = [0, 0, SseOp.PsrawI, 0, SseOp.PsradI, 0, 0, 0, 0, 0],
            ["ShiftLeftLogical128BitLane"] = [SseOp.Pslldq, SseOp.Pslldq, SseOp.Pslldq, SseOp.Pslldq, SseOp.Pslldq, SseOp.Pslldq, SseOp.Pslldq, SseOp.Pslldq, 0, 0],
            ["ShiftRightLogical128BitLane"] = [SseOp.Psrldq, SseOp.Psrldq, SseOp.Psrldq, SseOp.Psrldq, SseOp.Psrldq, SseOp.Psrldq, SseOp.Psrldq, SseOp.Psrldq, 0, 0],
        };

        private static bool Find(Dictionary<string, SseOp[]> table, string name, El el, out SseOp op)
        {
            op = 0;
            return el != El.None && table.TryGetValue(name, out SseOp[] row) && (op = row[(int)el]) != 0;
        }

        private bool X86(MethodDesc method, string name)
        {
            if (name == "get_IsSupported")
                return false;
            string set = Outer(method.OwningType).GetName();
            bool isa = set is "X86Base" or "Sse" or "Sse2" or "Sse3" or "Ssse3" or "Sse41" or "Sse42" or "Popcnt" or "Lzcnt" or "Bmi1" or "Bmi2" or "Aes" or "Pclmulqdq";
            MethodSignature sig = method.Signature;
            if (!isa || !sig.IsStatic || ((MetadataType)method.OwningType).GetName() is not ("X64" or "X86Base" or "Sse" or "Sse2" or "Sse3" or "Ssse3" or "Sse41" or "Sse42" or "Popcnt" or "Lzcnt" or "Bmi1" or "Bmi2" or "Aes" or "Pclmulqdq"))
                return false;
            int count = sig.Length;
            TypeInfo ret = TypeInfo.Of(sig.ReturnType);
            bool first = count > 0 && Is128(sig[0], out El el);
            if (!first)
                return X86Scalar(set, name, sig, count, ret);
            _ = Is128(sig[0], out el);
            bool second = count > 1 && Is128(sig[1], out _);
            bool vector = ret.Ty == Ty.V128;
            SseOp op;
            if (count == 2 && second)
            {
                switch (name)
                {
                    case "And" when vector: return Two(ret, And);
                    case "Or" when vector: return Two(ret, Or);
                    case "Xor" when vector: return Two(ret, Xor);
                    case "AndNot" when vector: return Two(ret, (a, b) => V2(SseOp.Pandn, a, b));
                    case "CompareLessThan" when !el.IsFloat(): return Two(ret, (a, b) => VGt(el, b, a));
                    case "TestZ": return Two(ret, (a, b) => HwIns(HwForm.Test, SseOp.Ptest, Ty.I32, a, b, extra: (int)Cc.E));
                    case "TestC": return Two(ret, (a, b) => HwIns(HwForm.Test, SseOp.Ptest, Ty.I32, a, b, extra: (int)Cc.B));
                    case "TestNotZAndNotC": return Two(ret, (a, b) => HwIns(HwForm.Test, SseOp.Ptest, Ty.I32, a, b, extra: (int)Cc.A));
                    case "ConvertScalarToVector128Double" when el == El.F64: return Two(ret, (a, b) => V2(SseOp.Cvtss2sd, a, b));
                    case "ConvertScalarToVector128Single" when el == El.F32: return Two(ret, (a, b) => V2(SseOp.Cvtsd2ss, a, b));
                    case "SqrtScalar": return Two(ret, (a, b) => V2(el == El.F32 ? SseOp.Sqrtss : SseOp.Sqrtsd, a, b));
                    case "ReciprocalScalar": return Two(ret, (a, b) => V2(SseOp.Rcpss, a, b));
                    case "ReciprocalSqrtScalar": return Two(ret, (a, b) => V2(SseOp.Rsqrtss, a, b));
                }
                if (el.IsFloat() && name.StartsWith("Compare", StringComparison.Ordinal))
                    return FloatCompare(name, el, ret);
                if (el.IsFloat() && RoundMode(name, true) is >= 0 and int mode)
                    return Two(ret, (a, b) => V2(el == El.F32 ? SseOp.Roundss : SseOp.Roundsd, a, b, mode));
                if (Find(s_binary, name, el, out op) && vector)
                    return Two(ret, (a, b) => V2(op, a, b));
                return false;
            }
            if (count == 1)
            {
                switch (name)
                {
                    case "MoveMask": return One(ret, v => HwIns(HwForm.ToGpr, el.Size() == 1 ? SseOp.Pmovmskb : el == El.F32 ? SseOp.Movmskps : SseOp.Movmskpd, Ty.I32, v));
                    case "MoveScalar": return One(ret, v => V1(SseOp.Movq, v));
                    case "SqrtScalar": return One(ret, v => V2(el == El.F32 ? SseOp.Sqrtss : SseOp.Sqrtsd, v, v));
                    case "ReciprocalScalar": return One(ret, v => V2(SseOp.Rcpss, v, v));
                    case "ReciprocalSqrtScalar": return One(ret, v => V2(SseOp.Rsqrtss, v, v));
                    case "ConvertToInt32" or "ConvertToUInt32" or "ConvertToInt64" or "ConvertToUInt64" when !el.IsFloat(): return One(ret, v => Element(el, v, 0));
                    case "ConvertToInt32": return One(ret, v => HwIns(HwForm.ToGpr, el == El.F32 ? SseOp.Cvtss2si32 : SseOp.Cvtsd2si32, Ty.I32, v));
                    case "ConvertToInt64": return One(ret, v => HwIns(HwForm.ToGpr, el == El.F32 ? SseOp.Cvtss2si64 : SseOp.Cvtsd2si64, Ty.I64, v));
                    case "ConvertToInt32WithTruncation": return One(ret, v => HwIns(HwForm.ToGpr, el == El.F32 ? SseOp.Cvttss2si32 : SseOp.Cvttsd2si32, Ty.I32, v));
                    case "ConvertToInt64WithTruncation": return One(ret, v => HwIns(HwForm.ToGpr, el == El.F32 ? SseOp.Cvttss2si64 : SseOp.Cvttsd2si64, Ty.I64, v));
                }
                if (el.IsFloat() && RoundMode(name, false) is >= 0 and int whole)
                    return One(ret, v => V1(el == El.F32 ? SseOp.Roundps : SseOp.Roundpd, v, whole));
                if (el.IsFloat() && RoundMode(name, true) is >= 0 and int one)
                    return One(ret, v => V2(el == El.F32 ? SseOp.Roundss : SseOp.Roundsd, v, v, one));
                if (Find(s_unary, name, el, out op) && vector)
                    return One(ret, v => V1(op, v));
                return false;
            }
            if (count == 3 && second && Is128(sig[2], out _) && name == "BlendVariable")
            {
                int mask = PopVal(), b = PopVal(), a = PopVal();
                // Выбирает старший бит элемента маски; целые инструкция делит на байты.
                mask = el switch
                {
                    El.F32 => VShift(SseOp.PsradI, mask, 31),
                    El.F64 => V2(SseOp.Pcmpgtq, VZero(), mask),
                    _ => V2(SseOp.Pcmpgtb, VZero(), mask),
                };
                Push(VSelect(mask, b, a), ret);
                return true;
            }
            // Дальше у метода второй аргумент — число или последний — константа.
            bool constant = Top().Kind == SlotKind.Value && IsConst(Top().Val, out long _);
            int imm = constant ? (int)_f.Ins[Top().Val].Imm & 255 : -1;
            if (count == 2 && name is "ConvertScalarToVector128Single" or "ConvertScalarToVector128Double")
            {
                El by = Els.Of(sig[1]);
                bool wide = by == El.I64;
                if (by is not (El.I32 or El.I64))
                    return false;
                int value = Coerce(PopVal(), wide ? Ty.I64 : Ty.I32);
                op = el == El.F32 ? wide ? SseOp.Cvtsi2ss64 : SseOp.Cvtsi2ss32 : wide ? SseOp.Cvtsi2sd64 : SseOp.Cvtsi2sd32;
                return One(ret, v => HwIns(HwForm.Insert, op, Ty.V128, v, value));
            }
            if (count == 2 && name is "LoadLow" or "LoadHigh")
            {
                int at = PopVal();
                int part = HwIns(HwForm.Cast, 0, Ty.V128, Load(Mem.F64, at));
                return One(ret, v => name == "LoadLow" ? V2(SseOp.MovsdMerge, v, part) : V2(SseOp.Movlhps, v, part));
            }
            if (!constant)
                return false;
            if (count == 2)
            {
                if (Find(s_unaryImm, name, el, out op) && vector)
                {
                    Pop();
                    return One(ret, v => V1(op, v, imm));
                }
                if (Find(s_shiftImm, name, el, out op) && vector)
                {
                    Pop();
                    return One(ret, v => VShift(op, v, imm));
                }
                if (name == "Extract")
                {
                    Pop();
                    int index = imm & (16 / el.Size() - 1);
                    return One(ret, v => Element(el, v, index));
                }
                return false;
            }
            if (count != 3)
                return false;
            if (second && name == "AlignRight")
            {
                Pop();
                return Two(ret, (a, b) => V2(SseOp.Palignr, a, b, imm));
            }
            if (second && Find(s_binaryImm, name, el, out op))
            {
                Pop();
                return Two(ret, (a, b) => V2(op, a, b, imm));
            }
            if (!second && name == "Insert" && Els.Of(sig[1]) == el && !el.IsFloat())
            {
                Pop();
                int value = Coerce(PopVal(), el.Mem().ToTy());
                int index = imm & (16 / el.Size() - 1);
                return One(ret, v => Put(el, v, index, value));
            }
            return false;
        }

        private static MetadataType Outer(TypeDesc type)
        {
            var md = (MetadataType)type;
            while (md.ContainingType is MetadataType outer)
                md = outer;
            return md;
        }

        // Разрешён ли набор командной строкой. Те, что сверх базового, стоят за проверкой процессора, которую подставляет ILC.
        private bool Allowed(MethodDesc method)
        {
            InstructionSet set = InstructionSetParser.LookupPlatformIntrinsicInstructionSet(TargetArchitecture.X64, method.OwningType);
            return set != InstructionSet.ILLEGAL && _ee.DCompilation.InstructionSetSupport.IsInstructionSetOptimisticallySupported(set);
        }

        // Тело инструкции, которой в этой сборке нет. Так же поступает стандартный генератор.
        private void NotHere()
        {
            int id = CallHelper(CorInfoHelpFunc.CORINFO_HELP_THROW_PLATFORM_NOT_SUPPORTED, Ty.Void);
            ((CallInfo)_f.Ins[id].Sym).NoReturn = true;
            DeadEnd();
        }

        private static int RoundMode(string name, bool scalar)
        {
            if (name.EndsWith("Scalar", StringComparison.Ordinal) != scalar)
                return -1;
            return (scalar ? name[..^6] : name) switch
            {
                "Floor" or "RoundToNegativeInfinity" => 9, "Ceiling" or "RoundToPositiveInfinity" => 10, "RoundToZero" => 11, "RoundToNearestInteger" => 8, "RoundCurrentDirection" => 4, _ => -1,
            };
        }

        private bool FloatCompare(string name, El el, TypeInfo ret)
        {
            string kind = name[7..];
            if (ret.Ty != Ty.V128)
            {
                // Признак: ucomis отличается от comis только исключениями, которые среда не включает.
                if (!kind.StartsWith("ScalarOrdered", StringComparison.Ordinal) && !kind.StartsWith("ScalarUnordered", StringComparison.Ordinal))
                    return false;
                Cond? cond = kind[(kind.StartsWith("ScalarOrdered", StringComparison.Ordinal) ? 13 : 15)..] switch
                {
                    "Equal" => Cond.FEq, "NotEqual" => Cond.FNe, "GreaterThan" => Cond.FGt, "GreaterThanOrEqual" => Cond.FGe, "LessThan" => Cond.FLt, "LessThanOrEqual" => Cond.FLe, _ => null,
                };
                return cond is { } c && Two(ret, (a, b) => Cmp(c, Element(el, a, 0), Element(el, b, 0)));
            }
            bool scalar = kind.StartsWith("Scalar", StringComparison.Ordinal);
            (int code, bool swap) = (scalar ? kind[6..] : kind) switch
            {
                "Equal" => (0, false), "LessThan" => (1, false), "LessThanOrEqual" => (2, false), "Unordered" => (3, false), "NotEqual" => (4, false),
                "NotLessThan" => (5, false), "NotLessThanOrEqual" => (6, false), "Ordered" => (7, false),
                "GreaterThan" => (1, true), "GreaterThanOrEqual" => (2, true), "NotGreaterThan" => (5, true), "NotGreaterThanOrEqual" => (6, true), _ => (-1, false),
            };
            if (code < 0)
                return false;
            if (!scalar)
                return Two(ret, (a, b) => swap ? FCmp(el, b, a, code) : FCmp(el, a, b, code));
            SseOp op = el == El.F32 ? SseOp.Cmpss : SseOp.Cmpsd;
            if (!swap)
                return Two(ret, (a, b) => V2(op, a, b, code));
            // Старшая часть берётся из левого операнда, поэтому одной перестановки мало.
            return Two(ret, (a, b) => V2(el == El.F32 ? SseOp.MovssMerge : SseOp.MovsdMerge, a, V2(op, b, a, code)));
        }

        private bool X86Scalar(string set, string name, MethodSignature sig, int count, TypeInfo ret)
        {
            switch (name)
            {
                case "Pause" when count == 0: Emit(Op.Pause, Ty.Void); return true;
                case "MemoryFence" or "StoreFence" or "LoadFence" when count == 0: Emit(Op.Fence, Ty.Void); return true;
                case "Prefetch0" or "Prefetch1" or "Prefetch2" or "PrefetchNonTemporal":
                    // Подсказка процессору, на ответ не влияет.
                    PopVal();
                    return true;
                case "PopCount" when count == 1: return Integer(ret, a => Emit(Op.Popcnt, ret.Ty, a));
                case "LeadingZeroCount" when count == 1: return Integer(ret, a => Emit(Op.Lzcnt, ret.Ty, a));
                case "TrailingZeroCount" when count == 1: return Integer(ret, a => Emit(Op.Tzcnt, ret.Ty, a));
                case "ResetLowestSetBit" when count == 1: return Integer(ret, a => Emit(Op.And, ret.Ty, a, Emit(Op.Add, ret.Ty, a, Const(-1, ret.Ty))));
                case "GetMaskUpToLowestSetBit" when count == 1: return Integer(ret, a => Emit(Op.Xor, ret.Ty, a, Emit(Op.Add, ret.Ty, a, Const(-1, ret.Ty))));
                case "ExtractLowestSetBit" when count == 1: return Integer(ret, a => Emit(Op.And, ret.Ty, a, Emit(Op.Neg, ret.Ty, a)));
                case "AndNot" when count == 2:
                {
                    int b = Coerce(PopVal(), ret.Ty), a = Coerce(PopVal(), ret.Ty);
                    Push(Emit(Op.And, ret.Ty, b, Emit(Op.Not, ret.Ty, a)), ret);
                    return true;
                }
                case "ParallelBitDeposit" or "ParallelBitExtract" when count == 2:
                {
                    int mask = Coerce(PopVal(), ret.Ty), a = Coerce(PopVal(), ret.Ty);
                    Push(HwIns(HwForm.Bmi, name == "ParallelBitDeposit" ? SseOp.Pdep : SseOp.Pext, ret.Ty, a, mask), ret);
                    return true;
                }
                case "BigMul" when count == 2 && ret.Leaves is { Length: 2 }:
                {
                    // Кортеж: младшая половина, потом старшая.
                    Ty ty = TypeInfo.Of(sig[0]).Ty;
                    int b = Coerce(PopVal(), ty), a = Coerce(PopVal(), ty);
                    int var = NewTemp(ret);
                    Store(ret.Leaves[0].Mem, AddrOf(var, ret.Leaves[0].Offset), Emit(Op.Mul, ty, a, b), flags: InsFlags.NonFaulting);
                    Store(ret.Leaves[1].Mem, AddrOf(var, ret.Leaves[1].Offset), Emit(Els.Of(sig[0]).IsUnsigned() ? Op.MulHiU : Op.MulHi, ty, a, b), flags: InsFlags.NonFaulting);
                    Push(StructSlot(var, ret, true));
                    return true;
                }
                case "DivRem" when count == 3 && ret.Leaves is { Length: 2 }:
                {
                    Ty ty = TypeInfo.Of(sig[2]).Ty;
                    int by = Coerce(PopVal(), ty), high = Coerce(PopVal(), ty), low = Coerce(PopVal(), ty);
                    int var = NewTemp(ret);
                    int quotient = Emit(Op.Hw, ty, low, high, by, imm: Hw.Pack(0, extra: Els.Of(sig[2]).IsUnsigned() ? 1 : 0), sub: (byte)HwForm.Divide);
                    Store(ret.Leaves[0].Mem, AddrOf(var, ret.Leaves[0].Offset), quotient, flags: InsFlags.NonFaulting);
                    // Остаток меньше делителя, поэтому хватает младших половин.
                    Store(ret.Leaves[1].Mem, AddrOf(var, ret.Leaves[1].Offset), Emit(Op.Sub, ty, low, Emit(Op.Mul, ty, quotient, by)), flags: InsFlags.NonFaulting);
                    Push(StructSlot(var, ret, true));
                    return true;
                }
                case "MultiplyNoFlags" when count == 2:
                {
                    int b = Coerce(PopVal(), ret.Ty), a = Coerce(PopVal(), ret.Ty);
                    Push(Emit(Op.MulHiU, ret.Ty, a, b), ret);
                    return true;
                }
                case "Crc32" when count == 2:
                {
                    int size = TypeInfo.Of(sig[1]).Size;
                    int data = Coerce(PopVal(), size == 8 ? Ty.I64 : Ty.I32), crc = Coerce(PopVal(), ret.Ty);
                    Push(HwIns(HwForm.Crc32, 0, ret.Ty, crc, data, extra: size), ret);
                    return true;
                }
                case "StoreNonTemporal" when count == 2:
                {
                    int value = Coerce(PopVal(), TypeInfo.Of(sig[1]).Ty), at = PopVal();
                    SaveExposed();
                    Store(TypeInfo.Of(sig[1]).Mem, at, value);
                    return true;
                }
                case "ConvertScalarToVector128Int32" or "ConvertScalarToVector128UInt32" or "ConvertScalarToVector128Int64" or "ConvertScalarToVector128UInt64" when count == 1:
                    return Is128(sig.ReturnType, out El to) && One(ret, a => FromScalar(to, Coerce(a, to.Mem().ToTy()), true));
            }
            if (count == 0 || sig[0] is not PointerType { ParameterType: { } of } || Els.Of(of) is not (>= El.I8 and < El.None and El el))
                return false;
            if (count == 1 && Is128(sig.ReturnType, out El made))
            {
                switch (name)
                {
                    case "LoadVector128" or "LoadDquVector128" when made == el: return One(ret, at => LoadVec((at, 0, 0)));
                    case "LoadAlignedVector128" or "LoadAlignedVector128NonTemporal" when made == el: return One(ret, at => LoadVec((at, 0, 0), InsFlags.Aligned));
                    case "LoadScalarVector128" when made == el: return One(ret, at => FromScalar(el, Load(el.Mem(), at), true));
                    case "LoadAndDuplicateToVector128" when made == El.F64: return One(ret, at => Broadcast(el, Load(el.Mem(), at)));
                    case "ConvertToVector128Int16" or "ConvertToVector128Int32" or "ConvertToVector128Int64" when Find(s_unary, name, el, out SseOp op):
                    {
                        // Читается ровно столько, сколько расширяется: 8, 4 или 2 байта.
                        int bytes = 16 / made.Size() * el.Size();
                        return One(ret, at => V1(op, bytes switch
                        {
                            8 => FromScalar(El.I64, Load(Mem.I64, at), true),
                            4 => FromScalar(El.I32, Load(Mem.I32, at), true),
                            _ => FromScalar(El.U16, Load(Mem.U16, at), true),
                        }));
                    }
                }
                return false;
            }
            if (count == 2 && Is128(sig[1], out El from) && from == el && ret.Ty == Ty.Void)
            {
                switch (name)
                {
                    case "Store" or "StoreAligned" or "StoreAlignedNonTemporal":
                    {
                        int value = PopVal();
                        StoreVec((PopVal(), 0, 0), value, name == "Store" ? 0 : InsFlags.Aligned);
                        return true;
                    }
                    case "StoreScalar" or "StoreLow" or "StoreHigh":
                    {
                        int value = PopVal(), at = PopVal();
                        SaveExposed();
                        if (name == "StoreScalar")
                            Store(el.Mem(), at, Element(el, value, 0));
                        else
                            Store(Mem.F64, at, Element(El.F64, value, name == "StoreHigh" ? 1 : 0));
                        return true;
                    }
                }
            }
            return false;
        }

        // Ответ cvttsd2si как есть, без насыщения. У беззнаковых длиной от четырёх байт инструкции нет: там обычное преобразование.
        private bool NativeConvert(MethodDesc method)
        {
            El from = Els.Of(method.Signature[0]), to = Els.Of(method.Signature.ReturnType);
            if (to is El.None or El.F32 or El.F64)
                return false;
            TypeInfo ret = TypeInfo.Of(method.Signature.ReturnType);
            int a = Coerce(PopVal(), from == El.F32 ? Ty.F32 : Ty.F64);
            if (to is El.U32 or El.U64)
            {
                Push(FloatToInt(a, to == El.U32 ? Op.F2UI : Op.F2UL), ret);
                return true;
            }
            bool wide = to == El.I64;
            SseOp op = from == El.F32 ? wide ? SseOp.Cvttss2si64 : SseOp.Cvttss2si32 : wide ? SseOp.Cvttsd2si64 : SseOp.Cvttsd2si32;
            int id = HwIns(HwForm.ToGpr, op, wide ? Ty.I64 : Ty.I32, HwIns(HwForm.Cast, 0, Ty.V128, a));
            Push(to.Size() < 4 ? Extend(id, to.Mem()) : id, ret);
            return true;
        }

        private bool Integer(TypeInfo ret, Func<int, int> make)
        {
            Push(make(Coerce(PopVal(), ret.Ty)), ret);
            return true;
        }
    }
}
