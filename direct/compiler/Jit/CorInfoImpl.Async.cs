// Мост для async-методов: вопросы к ILC о вариантах методов, типах продолжений и заглушках возобновления.
using System;
using System.Collections.Generic;

using ILCompiler;
using ILCompiler.DependencyAnalysis;

using Internal.IL;
using Internal.TypeSystem;

namespace Internal.JitInterface
{
    unsafe partial class CorInfoImpl
    {
        /// <summary>Собирается ли метод по соглашению async: то же условие, что ставит RyuJIT флаг CORJIT_FLAG_ASYNC.</summary>
        internal bool DIsAsync
        {
            get
            {
                MethodDesc method = MethodBeingCompiled;
                CompilerTypeSystemContext context = _compilation.TypeSystemContext;
                return method.IsAsyncCall()
                    || (context.IsSpecialUnboxingThunk(method) && context.GetTargetOfSpecialUnboxingThunk(method).IsAsyncCall())
                    || (context.IsDefaultInterfaceMethodImplementationInstantiationThunk(method) && context.GetTargetOfDefaultInterfaceMethodImplementationInstantiationThunk(method).IsAsyncCall());
            }
        }

        internal MethodDesc DAsyncHelper(ReadOnlySpan<byte> name) =>
            _compilation.TypeSystemContext.SystemModule.GetKnownType("System.Runtime.CompilerServices"u8, "AsyncHelpers"u8).GetKnownMethod(name, null);

        /// <summary>Метод AsyncHelpers, который ждёт Task, возвращённый телом синхронного метода.</summary>
        internal MethodDesc DAwaitReturnCall(out CORINFO_LOOKUP instance)
        {
            instance = default;
            CORINFO_CONTEXT_STRUCT* context;
            try { return HandleToObject(getAwaitReturnCall(ObjectToHandle(MethodBeingCompiled), &context, ref instance)); }
            catch (InvalidOperationException e) { throw new Sfah.Direct.NotSupportedYet("поиск в словаре: " + e.Message); }
        }

        internal bool DCanTailAwait(MethodDesc callee, bool isVirtual) =>
            canTailCall(ObjectToHandle(MethodBeingCompiled), ObjectToHandle(callee), isVirtual ? null : ObjectToHandle(callee), false);

        /// <summary>Класс продолжения с данными такого размера; refs — какие слова данных хранят ссылки.</summary>
        internal ISymbolNode DContinuationType(int size, bool[] refs)
        {
            TypeDesc type = HandleToObject(getContinuationType((nuint)size, ref refs[0], (nuint)refs.Length));
            return _compilation.NodeFactory.ConstructedTypeSymbol(type);
        }

        private ISymbolNode DResumptionStub()
        {
            void* entry = null;
            getAsyncResumptionStub(ref entry);
            return DSymbol(entry);
        }

        /// <summary>Таблица ResumeInfo: на каждую точку приостановки адрес заглушки и адрес в коде метода для трассировки стека.</summary>
        internal void DResumeInfo(ReadOnlySpan<int> offsets)
        {
            var data = new byte[offsets.Length * 16];
            var relocs = new List<Relocation>();
            ISymbolNode stub = DResumptionStub();
            for (int k = 0; k < offsets.Length; k++)
            {
                BitConverter.TryWriteBytes(data.AsSpan(k * 16 + 8), (long)offsets[k]);
                relocs.Add(new Relocation(RelocType.IMAGE_REL_BASED_DIR64, k * 16, stub));
                relocs.Add(new Relocation(RelocType.IMAGE_REL_BASED_DIR64, k * 16 + 8, DMethodSymbol));
            }
            DReadWriteNode();
            DReadWriteData(data, 8, relocs);
        }
    }
}
