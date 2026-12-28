package org.gradle.internal.sfah;

import java.io.BufferedInputStream;
import java.io.BufferedOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.Map;
import java.util.TreeMap;
import java.util.TreeSet;

/** Из чего состоит запись configuration cache: по каждому полю хеши его значений. Пути worktree в значениях уже заменены меткой. */
public final class Composition {
    /** У поля с большим числом значений остаётся только сумма: равенство по ней видно, а разбирать расхождение не по чему. */
    public static final int KEPT = 4096;

    /** @param hashes по возрастанию или null, если их слишком много. */
    private record Field(long count, long sum, long[] hashes) {
        boolean same(Field other) {
            return other != null && count == other.count && sum == other.sum && Arrays.equals(hashes, other.hashes);
        }
    }

    private final Map<String, Field> fields = new TreeMap<>();

    public void add(String name, long count, long sum, long[] hashes) {
        long[] sorted = hashes == null ? null : hashes.clone();
        if (sorted != null) {
            Arrays.sort(sorted);
        }
        fields.put(name, new Field(count, sum, sorted));
    }

    public void write(Path file) throws IOException {
        try (DataOutputStream out = new DataOutputStream(new BufferedOutputStream(Files.newOutputStream(file)))) {
            out.writeInt(fields.size());
            for (Map.Entry<String, Field> entry : fields.entrySet()) {
                Field field = entry.getValue();
                out.writeUTF(entry.getKey());
                out.writeLong(field.count);
                out.writeLong(field.sum);
                out.writeInt(field.hashes == null ? -1 : field.hashes.length);
                if (field.hashes != null) {
                    for (long hash : field.hashes) {
                        out.writeLong(hash);
                    }
                }
            }
        }
    }

    public static Composition read(Path file) throws IOException {
        Composition result = new Composition();
        try (DataInputStream in = new DataInputStream(new BufferedInputStream(Files.newInputStream(file)))) {
            for (int left = in.readInt(); left > 0; left--) {
                String name = in.readUTF();
                long count = in.readLong();
                long sum = in.readLong();
                int length = in.readInt();
                long[] hashes = length < 0 ? null : new long[length];
                for (int i = 0; i < length; i++) {
                    hashes[i] = in.readLong();
                }
                result.fields.put(name, new Field(count, sum, hashes));
            }
        }
        return result;
    }

    /**
     * Что из постоянного в одной папке не встречается в другой. Значение, которое зависит от папки, есть в каждой её настройке и ни
     * в одной чужой. Счётчики, время и случайные имена постоянными не бывают: чем больше настроек, тем меньше совпадений.
     * Поля складываются вместе: общий объект пишется там, где встретился первым, а порядок обхода бывает разный.
     *
     * @return поля, которые зависят от папки. Пусто — не зависит ничего.
     */
    static List<String> dependent(List<Composition> here, List<Composition> there) {
        TreeSet<String> names = new TreeSet<>();
        List<Composition> all = new ArrayList<>(here);
        all.addAll(there);
        all.forEach(c -> names.addAll(c.fields.keySet()));
        List<String> different = new ArrayList<>();
        List<String> large = new ArrayList<>();
        for (String name : names) {
            Field field = all.get(0).fields.get(name);
            if (field != null && all.stream().allMatch(c -> field.same(c.fields.get(name)))) {
                continue;
            }
            different.add(name);
            if (all.stream().anyMatch(c -> c.isLarge(name))) {
                large.add(name);
            }
        }
        if (!large.isEmpty()) {
            return large;
        }
        long[] unexplained = minus(constant(here, different), any(there, different));
        // Поле, которое меняется и в одной папке, держит, например, миллисекунды: ноль и единица есть всегда, а сколько их — случай.
        // Такому значению довольно встретиться в том же поле другой папки.
        List<String> unstable = different.stream().filter(name -> !isConstant(here, name) || !isConstant(there, name)).toList();
        for (String name : unstable) {
            long[] seen = any(there, List.of(name));
            long[] own = constant(here, List.of(name));
            unexplained = Arrays.stream(unexplained).filter(v -> Arrays.binarySearch(own, v) < 0 || Arrays.binarySearch(seen, v) < 0).toArray();
        }
        if (unexplained.length == 0) {
            return List.of();
        }
        List<String> guilty = new ArrayList<>();
        for (String name : different) {
            if (common(constant(here, List.of(name)), unexplained).length > 0) {
                guilty.add(name);
            }
        }
        return guilty.isEmpty() ? different : guilty;
    }

    private static boolean isConstant(List<Composition> runs, String name) {
        Field first = runs.get(0).fields.get(name);
        return runs.stream().allMatch(run -> first == null ? run.fields.get(name) == null : first.same(run.fields.get(name)));
    }

    /** Лишнего в этой записи не больше, чем непостоянного в каждой из тех. */
    boolean isLike(List<Composition> runs) {
        long total = fields.values().stream().mapToLong(Field::count).sum();
        List<String> names = new ArrayList<>(fields.keySet());
        names.removeIf(name -> runs.stream().allMatch(r -> fields.get(name).same(r.fields.get(name))));
        if (names.stream().anyMatch(this::isLarge)) {
            return false;
        }
        long most = runs.stream().mapToLong(r -> r.fields.values().stream().mapToLong(Field::count).sum()).max().orElse(0);
        return total <= most;
    }

    private static long[] constant(List<Composition> runs, List<String> names) {
        long[] result = null;
        for (Composition run : runs) {
            result = result == null ? run.all(names) : common(result, run.all(names));
        }
        return result;
    }

    /** Наименьшее мультимножество, в котором есть каждая из настроек. */
    private static long[] any(List<Composition> runs, List<String> names) {
        long[] result = {};
        for (Composition run : runs) {
            long[] more = minus(run.all(names), result);
            long[] joined = Arrays.copyOf(result, result.length + more.length);
            System.arraycopy(more, 0, joined, result.length, more.length);
            Arrays.sort(joined);
            result = joined;
        }
        return result;
    }

    private boolean isLarge(String name) {
        Field field = fields.get(name);
        return field != null && field.hashes == null;
    }

    private long[] all(List<String> names) {
        return names.stream().map(fields::get).filter(f -> f != null).flatMapToLong(f -> Arrays.stream(f.hashes)).sorted().toArray();
    }

    /** Общая часть двух упорядоченных мультимножеств. */
    private static long[] common(long[] a, long[] b) {
        long[] result = new long[Math.min(a.length, b.length)];
        int size = 0;
        for (int i = 0, k = 0; i < a.length && k < b.length; ) {
            int order = Long.compare(a[i], b[k]);
            if (order == 0) {
                result[size++] = a[i];
            }
            if (order <= 0) {
                i++;
            }
            if (order >= 0) {
                k++;
            }
        }
        return Arrays.copyOf(result, size);
    }

    private static long[] minus(long[] a, long[] b) {
        long[] result = new long[a.length];
        int size = 0;
        int k = 0;
        for (long value : a) {
            while (k < b.length && b[k] < value) {
                k++;
            }
            if (k < b.length && b[k] == value) {
                k++;
            } else {
                result[size++] = value;
            }
        }
        return Arrays.copyOf(result, size);
    }
}
