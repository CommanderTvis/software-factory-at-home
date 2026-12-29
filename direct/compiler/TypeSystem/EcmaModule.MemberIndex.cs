// Два вопроса к метаданным, которые анализ задаёт на каждый вызов: чьё это свойство или событие и есть ли на элементе
// атрибут Requires*. Ответ искался перебором свойств типа и двоичным поиском по таблицам, почти всегда впустую.
// Здесь таблицы модуля читаются один раз, при первом вопросе.
using System;
using System.Collections.Generic;
using System.Reflection.Metadata;
using System.Threading;

namespace Internal.TypeSystem.Ecma
{
    public partial class EcmaModule
    {
        private MemberIndex _memberIndex;
        private readonly Lock _memberIndexLock = new Lock();

        public MemberIndex Members
        {
            get
            {
                if (Volatile.Read(ref _memberIndex) is { } ready)
                    return ready;
                lock (_memberIndexLock)
                {
                    if (_memberIndex == null)
                        Volatile.Write(ref _memberIndex, new MemberIndex(MetadataReader));
                    return _memberIndex;
                }
            }
        }

        public sealed class MemberIndex
        {
            private readonly Dictionary<MethodDefinitionHandle, PropertyDefinitionHandle> _properties = new();
            private readonly Dictionary<MethodDefinitionHandle, EventDefinitionHandle> _events = new();
            private readonly HashSet<EntityHandle> _requires = new();

            internal MemberIndex(MetadataReader reader)
            {
                // Если метод указан дважды, побеждает первое свойство, как и при переборе.
                foreach (PropertyDefinitionHandle handle in reader.PropertyDefinitions)
                {
                    PropertyAccessors accessors = reader.GetPropertyDefinition(handle).GetAccessors();
                    if (!accessors.Getter.IsNil)
                        _properties.TryAdd(accessors.Getter, handle);
                    if (!accessors.Setter.IsNil)
                        _properties.TryAdd(accessors.Setter, handle);
                }
                foreach (EventDefinitionHandle handle in reader.EventDefinitions)
                {
                    EventAccessors accessors = reader.GetEventDefinition(handle).GetAccessors();
                    if (!accessors.Adder.IsNil)
                        _events.TryAdd(accessors.Adder, handle);
                    if (!accessors.Remover.IsNil)
                        _events.TryAdd(accessors.Remover, handle);
                    if (!accessors.Raiser.IsNil)
                        _events.TryAdd(accessors.Raiser, handle);
                }

                // Конструкторов атрибутов в модуле сотни, а самих атрибутов десятки тысяч: имя сверяется раз на конструктор.
                var constructors = new Dictionary<EntityHandle, bool>();
                foreach (CustomAttributeHandle handle in reader.CustomAttributes)
                {
                    CustomAttribute attribute = reader.GetCustomAttribute(handle);
                    if (!constructors.TryGetValue(attribute.Constructor, out bool requires))
                    {
                        requires = reader.GetAttributeNamespaceAndName(handle, out _, out StringHandle name)
                            && reader.StringComparer.StartsWith(name, "Requires");
                        constructors.Add(attribute.Constructor, requires);
                    }
                    if (requires)
                        _requires.Add(attribute.Parent);
                }
            }

            /// <summary>Есть ли на элементе хоть один атрибут, чьё имя начинается с Requires. Ложь - точно нет.</summary>
            public bool MayRequire(EntityHandle member) => _requires.Contains(member);

            public bool TryGetProperty(MethodDefinitionHandle accessor, out PropertyDefinitionHandle property) => _properties.TryGetValue(accessor, out property);
            public bool TryGetEvent(MethodDefinitionHandle accessor, out EventDefinitionHandle @event) => _events.TryGetValue(accessor, out @event);
        }
    }
}
