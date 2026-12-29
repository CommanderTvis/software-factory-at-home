// TypedReference: адрес значения и его тип. Раскладку этой структуры знают и RyuJIT, и CoreLib.
using ILCompiler;

using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;

namespace Sfah.Direct
{
    internal sealed unsafe partial class Importer
    {
        private const int RefAnyAddress = 0, RefAnyType8 = 8;

        private TypeInfo TRefAny => TypeInfo.Of(_ee.DContext.GetWellKnownType(WellKnownType.TypedReference));

        private void MakeRefAny(int token)
        {
            CORINFO_RESOLVED_TOKEN resolved = Resolve(token, CorInfoTokenKind.CORINFO_TOKENKIND_Class);
            int handle = TokenValue(ref resolved);
            if (_abort != null)
                return;
            int address = ToNative(PopVal());
            TypeInfo type = TRefAny;
            int var = NewTemp(type);
            Store(Mem.ByRef, AddrOf(var, RefAnyAddress), Coerce(address, Ty.ByRef), 0, InsFlags.NonFaulting);
            Store(Mem.I64, AddrOf(var, RefAnyType8), handle, 0, InsFlags.NonFaulting);
            Push(StructSlot(var, type, true));
        }

        private Slot PopRefAny()
        {
            Slot value = PopSlot();
            if (value.Kind != SlotKind.Struct || value.T.Size != TRefAny.Size)
                ThrowHelper.ThrowInvalidProgramException();
            return value;
        }

        private void RefAnyType()
        {
            Slot value = PopRefAny();
            int handle = Load(Mem.I64, AddrOf(value.Val, value.Off + RefAnyType8), flags: InsFlags.NonFaulting);
            Push(HelperStruct(CorInfoHelpFunc.CORINFO_HELP_TYPEHANDLE_TO_RUNTIMETYPEHANDLE_MAYBENULL, TypeInfo.Of(_ee.DContext.SystemModule.GetKnownType("System"u8, "RuntimeTypeHandle"u8)), handle));
        }

        /// <summary>Адрес значения. Если тип в ссылке не тот, помощник бросает InvalidCastException.</summary>
        private void RefAnyValue(int token)
        {
            CORINFO_RESOLVED_TOKEN resolved = Resolve(token, CorInfoTokenKind.CORINFO_TOKENKIND_Class);
            int handle = TokenValue(ref resolved);
            if (_abort != null)
                return;
            Slot value = PopRefAny();
            var call = new CallInfo { Target = _ee.DHelper(CorInfoHelpFunc.CORINFO_HELP_GETREFANY), Helper = CorInfoHelpFunc.CORINFO_HELP_GETREFANY };
            Push(EmitCall(call, TByRef, [TNint, TRefAny], [new Slot { Val = handle, T = TNint }, value], false, 0));
        }
    }
}
