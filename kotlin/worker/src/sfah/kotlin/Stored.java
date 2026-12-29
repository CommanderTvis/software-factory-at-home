package sfah.kotlin;

import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.ParameterizedType;
import java.lang.reflect.Type;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * Записи (record) в JSON и обратно по их полям. Новое поле в записи сохраняется само.
 * Старые файлы при этом не читаются: в адрес хранилища входит хеш самой программы.
 */
final class Stored {
    static String write(Record value) {
        return Json.write(plain(value));
    }

    static <T extends Record> T read(Class<T> type, String text) {
        return type.cast(restore(type, Json.parse(text)));
    }

    private static Object plain(Object value) {
        return switch (value) {
            case null -> null;
            case Record record -> {
                var map = new LinkedHashMap<String, Object>();
                try {
                    for (var part : record.getClass().getRecordComponents()) {
                        part.getAccessor().setAccessible(true);
                        map.put(part.getName(), plain(part.getAccessor().invoke(record)));
                    }
                } catch (IllegalAccessException | InvocationTargetException error) {
                    throw new IllegalStateException(error);
                }
                yield map;
            }
            case Map<?, ?> map -> {
                var result = new LinkedHashMap<String, Object>();
                map.forEach((name, item) -> result.put((String) name, plain(item)));
                yield result;
            }
            case Iterable<?> items -> {
                var result = new ArrayList<>();
                items.forEach(item -> result.add(plain(item)));
                yield result;
            }
            case Enum<?> name -> name.name();
            default -> value;
        };
    }

    @SuppressWarnings({"unchecked", "rawtypes"})
    private static Object restore(Type type, Object value) {
        if (value == null)
            return null;
        if (type instanceof ParameterizedType generic) {
            var raw = (Class<?>) generic.getRawType();
            var item = generic.getActualTypeArguments()[generic.getActualTypeArguments().length - 1];
            if (raw == Map.class) {
                var result = new LinkedHashMap<String, Object>();
                ((Map<String, Object>) value).forEach((name, one) -> result.put(name, restore(item, one)));
                return result;
            }
            if (raw == Set.class || raw == List.class) {
                var result = raw == Set.class ? new LinkedHashSet<>() : new ArrayList<>();
                ((List<?>) value).forEach(one -> result.add(restore(item, one)));
                return result;
            }
            throw new IllegalStateException("field of this type cannot be saved: " + type);
        }
        var plain = (Class<?>) type;
        if (plain == String.class || plain == boolean.class || plain == Boolean.class || plain == double.class)
            return value;
        if (plain == int.class)
            return ((Double) value).intValue();
        if (plain == long.class)
            return ((Double) value).longValue();
        if (plain.isEnum())
            return Enum.valueOf((Class) plain, (String) value);
        if (!plain.isRecord())
            throw new IllegalStateException("field of this type cannot be saved: " + type);
        var parts = plain.getRecordComponents();
        var types = new Class<?>[parts.length];
        var values = new Object[parts.length];
        for (var i = 0; i < parts.length; i++) {
            types[i] = parts[i].getType();
            values[i] = restore(parts[i].getGenericType(), ((Map<String, Object>) value).get(parts[i].getName()));
        }
        try {
            var constructor = plain.getDeclaredConstructor(types);
            constructor.setAccessible(true);
            return constructor.newInstance(values);
        } catch (ReflectiveOperationException error) {
            throw new IllegalStateException(error);
        }
    }
}
