package org.gradle.internal.sfah.configuration;

import org.gradle.internal.configuration.problems.PropertyTrace;
import org.gradle.internal.sfah.Composition;
import org.gradle.internal.sfah.Engine;

import java.util.Arrays;
import java.util.Map;
import java.util.TreeMap;
import java.util.concurrent.ConcurrentHashMap;

/**
 * Состав записи по полям. Порядок значений не важен: обход HashMap с путями в ключах в двух папках разный, а состав одинаковый.
 * По имени поля видно, что именно зависит от папки.
 */
final class Values {
    private record Place(String file, String owner, String name) {
        @Override
        public String toString() {
            return file + " " + owner + "." + name;
        }
    }

    private static final class Sum {
        private long count;
        private long sum;
        private long[] hashes = new long[4];
        final Map<String, Integer> all = Engine.keepsValues() ? new ConcurrentHashMap<>() : null;

        synchronized void add(long hash) {
            if (count == Composition.KEPT) {
                hashes = null;
            } else if (hashes != null) {
                if (count == hashes.length) {
                    hashes = Arrays.copyOf(hashes, hashes.length * 2);
                }
                hashes[(int) count] = hash;
            }
            count++;
            sum += hash;
        }

        synchronized void to(Composition composition, String name) {
            composition.add(name, count, sum, hashes == null ? null : Arrays.copyOf(hashes, (int) count));
        }
    }

    private final ConcurrentHashMap<Place, Sum> sums = new ConcurrentHashMap<>();

    private Sum sum(String file, PropertyTrace trace) {
        String owner = "Gradle";
        String name = "";
        if (trace instanceof PropertyTrace.Property property) {
            name = property.getName();
            trace = property.getTrace();
        }
        if (trace instanceof PropertyTrace.Bean bean) {
            owner = bean.getType().getName();
        } else if (trace instanceof PropertyTrace.Task task) {
            owner = task.getType().getName();
        }
        return sums.computeIfAbsent(new Place(file, owner, name), p -> new Sum());
    }

    void add(String file, PropertyTrace trace, char kind, String text) {
        long a = 0xcbf29ce484222325L ^ kind;
        for (int i = 0; i < text.length(); i++) {
            a = (a ^ text.charAt(i)) * 0x100000001b3L;
        }
        Sum sum = sum(file, trace);
        sum.add(mix(a));
        if (sum.all != null) {
            sum.all.merge(kind + text, 1, Integer::sum);
        }
    }

    void add(String file, PropertyTrace trace, char kind, long value) {
        Sum sum = sum(file, trace);
        sum.add(mix(value * 31 + kind));
        if (sum.all != null) {
            sum.all.merge(kind + Long.toString(value), 1, Integer::sum);
        }
    }

    private static long mix(long z) {
        z = (z ^ (z >>> 30)) * 0xbf58476d1ce4e5b9L;
        z = (z ^ (z >>> 27)) * 0x94d049bb133111ebL;
        return z ^ (z >>> 31);
    }

    Composition composition() {
        Composition composition = new Composition();
        sums.forEach((place, sum) -> sum.to(composition, place.toString()));
        return composition;
    }

    /** Сами значения, только для разбора. */
    Map<String, Map<String, Integer>> all() {
        Map<String, Map<String, Integer>> all = new TreeMap<>();
        sums.forEach((place, sum) -> all.put(place.toString(), sum.all));
        return all;
    }
}
