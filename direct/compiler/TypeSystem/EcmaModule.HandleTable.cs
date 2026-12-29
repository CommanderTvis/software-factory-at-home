// Объекты модуля по номеру строки метаданных. В исходном ILC это хеш-таблица, где каждая проверка читает сам объект
// через интерфейс, то есть почти всегда промахивается мимо кэша процессора. Номера строк плотные, поэтому хватает массивов.
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Threading;

namespace Internal.TypeSystem.Ecma
{
    public partial class EcmaModule
    {
        internal sealed class HandleTable
        {
            private readonly EcmaObjectLookupHashtable _other;
            private readonly MetadataReader _reader;
            private readonly IEntityHandleObject[][] _rows = new IEntityHandleObject[(int)TableIndex.MethodSpec + 1][];

            public HandleTable(EcmaModule module, MetadataReader reader)
            {
                _other = new EcmaObjectLookupHashtable(module);
                _reader = reader;
            }

            /// <summary>Место объекта или null, если таблица не из частых либо номер неверный: тогда всё решает хеш-таблица.</summary>
            private IEntityHandleObject[] Rows(EntityHandle handle, out int index)
            {
                index = MetadataTokens.GetRowNumber(handle) - 1;
                int kind = (int)handle.Kind;
                if (kind >= _rows.Length)
                    return null;
                IEntityHandleObject[] rows = Volatile.Read(ref _rows[kind]) ?? Create(kind);
                return (uint)index < (uint)rows.Length ? rows : null;
            }

            private IEntityHandleObject[] Create(int kind)
            {
                int count = (TableIndex)kind switch
                {
                    TableIndex.TypeRef or TableIndex.TypeDef or TableIndex.Field or TableIndex.MethodDef or TableIndex.MemberRef
                        or TableIndex.TypeSpec or TableIndex.MethodSpec => _reader.GetTableRowCount((TableIndex)kind),
                    _ => 0,
                };
                var rows = new IEntityHandleObject[count];
                return Interlocked.CompareExchange(ref _rows[kind], rows, null) ?? rows;
            }

            public bool TryGetValue(EntityHandle handle, out IEntityHandleObject value)
            {
                if (Rows(handle, out int index) is not { } rows)
                    return _other.TryGetValue(handle, out value);
                value = Volatile.Read(ref rows[index]);
                return value != null;
            }

            public IEntityHandleObject AddOrGetExisting(IEntityHandleObject value)
            {
                if (Rows(value.Handle, out int index) is not { } rows)
                    return _other.AddOrGetExisting(value);
                return Interlocked.CompareExchange(ref rows[index], value, null) ?? value;
            }

            public IEntityHandleObject GetOrCreateValue(EntityHandle handle)
            {
                if (Rows(handle, out int index) is not { } rows)
                    return _other.GetOrCreateValue(handle);
                if (Volatile.Read(ref rows[index]) is { } ready)
                    return ready;
                IEntityHandleObject created = _other.Create(handle);
                return Interlocked.CompareExchange(ref rows[index], created, null) ?? created;
            }
        }
    }
}
