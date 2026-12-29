// Сборку пересобрали, но изменились только тела методов. Определения типов, методов и полей остаются в прежнем модуле,
// а тела, ссылки, строки и отладочные данные читаются из нового файла.
using System;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Internal.TypeSystem.Ecma
{
    public partial class EcmaModule
    {
        private EcmaModule _original;
        private EcmaModule _latest;

        public EcmaModule Latest => _latest ?? this;

        /// <summary>Файл модуля может измениться, пока процесс живёт: чтения тел записываются.</summary>
        public bool IsTracked { get; set; }

        /// <summary>Открывает новую версию этого же модуля. Она начинает действовать после <see cref="UseVersion"/>.</summary>
        public EcmaModule OpenVersion(PEReader peReader, PdbSymbolReader pdbReader)
        {
            MetadataReader metadataReader = CreateMetadataReader(Context, peReader);
            return new EcmaModule(Context, peReader, metadataReader, Assembly, pdbReader, _moduleResolver) { _original = this };
        }

        public void UseVersion(EcmaModule version) => _latest = version;

        /// <summary>Определения новой версии это объекты прежнего модуля.</summary>
        private IEntityHandleObject FromOriginal(EntityHandle handle)
        {
            if (_original == null)
                return null;
            return handle.Kind switch
            {
                HandleKind.TypeDefinition or HandleKind.MethodDefinition or HandleKind.FieldDefinition => _original._resolvedTokens.GetOrCreateValue(handle),
                HandleKind.ModuleDefinition => new EcmaObjectLookupWrapper(handle, _original),
                _ => null,
            };
        }
    }
}

namespace Internal.IL
{
    public sealed partial class EcmaMethodIL
    {
        /// <summary>Сюда постоянный компилятор ставит журнал чтений.</summary>
        public static Action<Internal.TypeSystem.Ecma.EcmaMethod> Reading;
    }
}
