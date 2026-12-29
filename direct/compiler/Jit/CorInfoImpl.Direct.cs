// Мост между генератором и ILC. Решения о вызовах, полях и словарях принимает тот же код, что отвечает RyuJIT,
// поэтому граф зависимостей получается таким же.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using ILCompiler;
using ILCompiler.DependencyAnalysis;

using Internal.IL;
using Internal.ReadyToRunConstants;
using Internal.TypeSystem;

using Sfah.Direct;

namespace Internal.JitInterface
{
    unsafe partial class CorInfoImpl
    {
        private DirectCompiler _direct;
        private bool _directActive;
        private MethodIL _directBody;

        internal RyuJitCompilation DCompilation => _compilation;
        internal NodeFactory DFactory => _compilation.NodeFactory;
        /// <summary>Программе нужны номера строк: ILC читал её pdb.</summary>
        internal bool DLined => JitConfigProvider.Instance.HasFlag(CorJitFlag.CORJIT_FLAG_DEBUG_INFO);
        internal MethodDesc DMethod => MethodBeingCompiled;
        internal CompilerTypeSystemContext DContext => _compilation.TypeSystemContext;

        /// <summary>Собирает метод нашим генератором. Ложь — метод остаётся RyuJIT, состояние возвращено к исходному.</summary>
        private bool DirectCompile(MethodIL methodIL)
        {
            if (!DirectOptions.Enabled || !DirectOptions.Selects(MethodBeingCompiled))
                return false;
            _direct ??= new DirectCompiler(this);
            string refusal;
            _directActive = true;
            try { refusal = _direct.Compile(methodIL); }
            finally { _directActive = false; }
            DirectOptions.Log(MethodBeingCompiled, refusal);
            if (refusal == null)
                return true;
            DForget();
            if (DirectOptions.NoFallback)
                throw new CodeGenerationFailedException(MethodBeingCompiled, new NotSupportedException("direct: " + refusal));
            return false;
        }

        /// <summary>Убирает всё, что незаконченная сборка метода успела оставить.</summary>
        internal void DForget()
        {
            _codeRelocs = default;
            _roDataRelocs = default;
            _rwDataRelocs = default;
            _code = _roData = _rwData = _gcInfo = null;
            _roDataBlob = null;
            _rwDataBlob = null;
            _frameInfos = null;
            _numFrameInfos = _usedFrameInfos = 0;
            _ehClauses = null;
            _additionalDependencies = null;
            _debugLocInfos = null;
            _debugVarInfos = null;
            _lastException = null;
        }

        internal CORINFO_MODULE_STRUCT_* DScope(MethodIL il) => ObjectToHandle((MethodILScope)il);
        internal static CORINFO_CONTEXT_STRUCT* DRootContext => contextFromMethodBeingCompiled();
        internal CORINFO_METHOD_STRUCT_* DHandle(MethodDesc method) => ObjectToHandle(method);
        internal CORINFO_CLASS_STRUCT_* DHandle(TypeDesc type) => ObjectToHandle(type);
        internal CORINFO_FIELD_STRUCT_* DHandle(FieldDesc field) => ObjectToHandle(field);
        internal MethodDesc DMethodOf(CORINFO_METHOD_STRUCT_* handle) => handle == null ? null : HandleToObject(handle);
        internal TypeDesc DTypeOf(CORINFO_CLASS_STRUCT_* handle) => handle == null ? null : HandleToObject(handle);
        internal FieldDesc DFieldOf(CORINFO_FIELD_STRUCT_* handle) => handle == null ? null : HandleToObject(handle);
        internal ISymbolNode DSymbol(void* handle) => (ISymbolNode)HandleToObject(handle);
        internal object DObject(void* handle) => HandleToObject(handle);

        internal void DResolveToken(ref CORINFO_RESOLVED_TOKEN token) => resolveToken(ref token);
        internal void DGetCallInfo(ref CORINFO_RESOLVED_TOKEN token, CORINFO_RESOLVED_TOKEN* constrained, CORINFO_CALLINFO_FLAGS flags, CORINFO_CALL_INFO* info)
        {
            try { getCallInfo(ref token, constrained, ObjectToHandle(MethodBeingCompiled), flags, info); }
            catch (InvalidOperationException e) { throw new NotSupportedYet("поиск в словаре: " + e.Message); }
        }
        internal void DGetFieldInfo(ref CORINFO_RESOLVED_TOKEN token, CORINFO_ACCESS_FLAGS flags, CORINFO_FIELD_INFO* info)
        {
            try { getFieldInfo(ref token, ObjectToHandle(MethodBeingCompiled), flags, info); }
            catch (InvalidOperationException e) { throw new NotSupportedYet("поиск в словаре: " + e.Message); }
        }
        internal void DEmbedGenericHandle(ref CORINFO_RESOLVED_TOKEN token, bool parent, ref CORINFO_GENERICHANDLE_RESULT result)
        {
            try { embedGenericHandle(ref token, parent, ObjectToHandle(MethodBeingCompiled), ref result); }
            catch (InvalidOperationException e) { throw new NotSupportedYet("поиск в словаре: " + e.Message); }
        }
        internal void DExpandRawHandle(ref CORINFO_RESOLVED_TOKEN token, ref CORINFO_GENERICHANDLE_RESULT result)
        {
            try { expandRawHandleIntrinsic(ref token, ObjectToHandle(MethodBeingCompiled), ref result); }
            catch (InvalidOperationException e) { throw new NotSupportedYet("поиск в словаре: " + e.Message); }
        }
        internal void DDelegateCtor(ref CORINFO_RESOLVED_TOKEN target, mdToken constraint, TypeDesc delegateType, ref CORINFO_LOOKUP lookup)
        {
            try { getReadyToRunDelegateCtorHelper(ref target, constraint, ObjectToHandle(delegateType), ObjectToHandle(MethodBeingCompiled), ref lookup); }
            catch (InvalidOperationException e) { throw new NotSupportedYet("поиск в словаре: " + e.Message); }
        }
        internal bool DStaticBaseHelper(ref CORINFO_RESOLVED_TOKEN token, CorInfoHelpFunc id, MethodDesc caller, ref CORINFO_CONST_LOOKUP lookup)
        {
            try { return getReadyToRunHelper(ref token, id, ObjectToHandle(caller), ref lookup); }
            catch (InvalidOperationException e) { throw new NotSupportedYet("поиск в словаре: " + e.Message); }
        }
        internal CorInfoInitClassResult DInitClass(FieldDesc field, MethodDesc method, CORINFO_CONTEXT_STRUCT* context) =>
            initClass(field == null ? null : ObjectToHandle(field), method == null ? null : ObjectToHandle(method), context);
        internal CorInfoHelpFunc DCastHelper(ref CORINFO_RESOLVED_TOKEN token, bool throwing) => getCastingHelper(ref token, throwing);
        internal CorInfoHelpFunc DNewHelper(TypeDesc type)
        {
            bool side = false;
            return getNewHelper(ObjectToHandle(type), ref side);
        }
        internal CorInfoHelpFunc DNewArrayHelper(TypeDesc arrayType) => getNewArrHelper(ObjectToHandle(arrayType));
        internal ISymbolNode DHelper(CorInfoHelpFunc id)
        {
            CORINFO_CONST_LOOKUP lookup = default;
            getHelperFtn(id, &lookup, null);
            return DSymbol(lookup.addr);
        }
        internal ISymbolNode DEntry(MethodDesc method)
        {
            CORINFO_CONST_LOOKUP lookup = default;
            getFunctionEntryPoint(ObjectToHandle(method), ref lookup, CORINFO_ACCESS_FLAGS.CORINFO_ACCESS_ANY);
            return DSymbol(lookup.addr);
        }
        internal uint DVTableOffset(MethodDesc method)
        {
            uint first = 0, second = 0;
            bool relative = false;
            getMethodVTableOffset(ObjectToHandle(method), ref first, ref second, ref relative);
            return second;
        }
        internal uint DMethodAttribs(MethodDesc method) => getMethodAttribsInternal(method);
        internal uint DClassAttribs(TypeDesc type) => getClassAttribsInternal(type);
        internal bool DResolveVirtual(CORINFO_DEVIRTUALIZATION_INFO* info) => resolveVirtualMethod(info);
        internal TypeCompareState DCompareForCast(TypeDesc from, TypeDesc to) => compareTypesForCast(ObjectToHandle(from), ObjectToHandle(to));
        internal TypeCompareState DCompareForEquality(TypeDesc a, TypeDesc b) => compareTypesForEquality(ObjectToHandle(a), ObjectToHandle(b));
        /// <summary>Все классы программы, объекты которых могут оказаться за этим типом. null — их больше предела или они неизвестны.</summary>
        internal TypeDesc[] DExactClasses(TypeDesc type, int limit)
        {
            CORINFO_CLASS_STRUCT_** found = stackalloc CORINFO_CLASS_STRUCT_*[limit];
            int count = getExactClasses(ObjectToHandle(type), limit, found);
            if (count <= 0 || count > limit)
                return null;
            var result = new TypeDesc[count];
            for (int i = 0; i < count; i++)
                result[i] = HandleToObject(found[i]);
            return result;
        }
        internal ISymbolNode DMethodTable(TypeDesc type) => _compilation.NecessaryTypeSymbolIfPossible(type);
        internal bool DIsExact(TypeDesc type) => isExactType(ObjectToHandle(type));
        internal TypeDesc DTypeForBox(TypeDesc type) => HandleToObject(getTypeForBox(ObjectToHandle(type)));
        internal CorInfoHelpFunc DBoxHelper(TypeDesc type) => getBoxHelper(ObjectToHandle(type));
        internal CorInfoHelpFunc DUnboxHelper(TypeDesc type) => getUnBoxHelper(ObjectToHandle(type));
        internal CorInfoInline DCanInline(MethodDesc callee) => canInline(ObjectToHandle(MethodBeingCompiled), ObjectToHandle(callee));
        /// <summary>IL метода для встраивания. null, если тела нет.</summary>
        internal MethodIL DInlineBody(MethodDesc method, CORINFO_CONTEXT_STRUCT* context) =>
            getMethodInfo(ObjectToHandle(method), null, context) ? PairExporter.Body(DMethod, _directBody) : null;
        internal bool DPInvokeStubRequired(MethodDesc method) => pInvokeMarshalingRequired(ObjectToHandle(method), null);
        internal bool DCalliToCall(ref CORINFO_RESOLVED_TOKEN token, bool must) => convertPInvokeCalliToCall(ref token, must);
        internal ISymbolNode DPInvokeTarget(MethodDesc method)
        {
            CORINFO_CONST_LOOKUP lookup = default;
            getAddressOfPInvokeTarget(ObjectToHandle(method), ref lookup);
            return DSymbol(lookup.addr);
        }
        internal bool DSuppressGCTransition(MethodDesc method, MethodSignature signature)
        {
            bool suppress;
            if (method != null)
                GetUnmanagedCallConv(method, out suppress);
            else
                GetUnmanagedCallConv(signature, out suppress);
            return suppress;
        }
        internal ISymbolNode DStringLiteral(MethodIL il, int token) => _compilation.NodeFactory.SerializedStringObject((string)il.GetObject(token));
        internal ISymbolNode DRuntimeType(TypeDesc type)
        {
            CORINFO_OBJECT_STRUCT_* handle = getRuntimeTypePointer(ObjectToHandle(type));
            return handle == null ? null : (ISymbolNode)HandleToObject((void*)handle);
        }
        /// <summary>Где записано, что статический конструктор уже отработал, и где лежат сами статики.</summary>
        internal (ISymbolNode Flag, int Offset, ISymbolNode Base, bool Indirect)? DStaticReady(CallInfo call)
        {
            CORINFO_CLASS_STRUCT_* cls = ObjectToHandle(call.StaticOf);
            CORINFO_CONST_LOOKUP flag = default, at = default;
            int offset = 0;
            if (!getIsClassInitedFlagAddress(cls, ref flag, ref offset) || !getStaticBaseAddress(cls, call.StaticGc, ref at))
                return null;
            return (DSymbol(flag.addr), offset, DSymbol(at.addr), at.accessType == InfoAccessType.IAT_PVALUE);
        }
        internal bool DStaticContent(FieldDesc field, byte* buffer, int size, int offset) =>
            getStaticFieldContent(ObjectToHandle(field), buffer, size, offset, false);
        internal byte* DArrayInitData(FieldDesc field, uint size, out ISymbolNode node)
        {
            void* data = getArrayInitializationData(ObjectToHandle(field), size);
            node = data == null ? null : DSymbol(data);
            return null;
        }
        internal bool DReadRva(FieldDesc field, byte* buffer, int size) => TryReadRvaFieldData(field, buffer, size, 0);
        internal void DThreadStaticInfo(CORINFO_THREAD_STATIC_INFO_NATIVEAOT* info) => getThreadLocalStaticInfo_NativeAOT(info);
        /// <summary>Та же проверка UnmanagedCallersOnly, что и у обычного генератора: неверное применение — ошибка типа.</summary>
        internal void DCheckCallerFlags()
        {
            CORJIT_FLAGS flags = default;
            getJitFlags(ref flags, (uint)sizeof(CORJIT_FLAGS));
        }
        internal int DReversePInvokeFrameSize => SizeOfReversePInvokeTransitionFrame;
        internal int DPInvokeFrameSize => SizeOfPInvokeTransitionFrame;
        internal void* DGetPin(object array) => (void*)GetPin(array);
        internal bool DIsInstructionSetSupported(InstructionSet set, bool supported) => notifyInstructionSetUsage(set, supported);
        internal TypeDesc DDefaultComparer(TypeDesc element) => DTypeOf(getDefaultComparerClass(ObjectToHandle(element)));
        internal TypeDesc DDefaultEqualityComparer(TypeDesc element) => DTypeOf(getDefaultEqualityComparerClass(ObjectToHandle(element)));
        internal MethodDesc DMethodFromContext(CORINFO_CONTEXT_STRUCT* context) => methodFromContext(context);
        internal TypeDesc DTypeFromContext(CORINFO_CONTEXT_STRUCT* context) => typeFromContext(context);
        internal object DResolve(MethodIL il, CORINFO_CONTEXT_STRUCT* context, int token) =>
            ResolveTokenInScope(il, context == contextFromMethodBeingCompiled() ? MethodBeingCompiled : (object)entityFromContext(context), (mdToken)token);
        internal void DDependency(ILCompiler.DependencyAnalysisFramework.DependencyNodeCore<NodeFactory> node, string reason) =>
            (_additionalDependencies ??= new()).Add(node, reason);

        /// <summary>Готовый код метода. Дальше его, как и вывод RyuJIT, публикует PublishCode.</summary>
        internal void DPublish(byte[] code, int alignment, byte[] gcInfo, FrameInfo[] frames, CORINFO_EH_CLAUSE[] clauses, DebugLocInfo[] lines)
        {
            _code = code;
            _codeAlignment = alignment;
            _gcInfo = gcInfo;
            _frameInfos = frames;
            _numFrameInfos = _usedFrameInfos = frames.Length;
            _ehClauses = clauses;
            _debugLocInfos = lines;
            _debugVarInfos = lines == null ? null : [];
        }

        internal void DCodeReloc(int offset, RelocType type, ISymbolNode target) => _codeRelocs.Add(new Relocation(type, offset, target));

        /// <summary>Узел для констант метода. Создаётся до выпуска кода, данные приходят потом.</summary>
        internal ISymbolNode DReadOnlyNode() => _roDataBlob ??= new MethodReadOnlyDataNode(MethodBeingCompiled);
        internal ISymbolNode DReadWriteNode() => _rwDataBlob ??= new MethodReadWriteDataNode(MethodBeingCompiled);
        internal void DReadOnlyData(byte[] data, int alignment)
        {
            _roData = data;
            _roDataAlignment = alignment;
        }
        /// <summary>Таблицы переходов switch: ссылки на код ELF разрешает только в изменяемой секции.</summary>
        internal void DReadWriteData(byte[] data, int alignment, List<Relocation> relocs)
        {
            _rwData = data;
            _rwDataAlignment = alignment;
            foreach (Relocation reloc in relocs)
                _rwDataRelocs.Add(reloc);
        }
        internal ISymbolNode DMethodSymbol => _methodCodeNode;
    }
}
