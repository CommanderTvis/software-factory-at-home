package org.gradle.internal.sfah;

import org.gradle.internal.fingerprint.FileCollectionFingerprint;
import org.gradle.internal.fingerprint.FileSystemLocationFingerprint;
import org.jspecify.annotations.Nullable;

import java.io.BufferedInputStream;
import java.io.BufferedOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.HashMap;
import java.util.HashSet;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;
import java.util.concurrent.ConcurrentHashMap;
import java.util.regex.Matcher;
import java.util.regex.Pattern;
import java.util.zip.ZipFile;

/**
 * Связи между файлами, которых инкрементальный компилятор не видит. В новом worktree сток собрал бы модуль целиком и ответил верно, а чужое
 * состояние принесло бы туда его известные ошибки. Поэтому при таких правках модуль и здесь собирается целиком:
 * плагин компилятора смотрит из одного файла в другой, компилятор до 2.4 не следит за аннотациями, два файла создают один класс JVM.
 */
final class Links {
    static final String FILE = "outlines";
    /** Один и тот же файл читается один раз, в скольких бы worktree он ни лежал. */
    private static final Map<String, Outline> KNOWN = new ConcurrentHashMap<>();
    private static final int MOST = 100_000;
    /** Эти плагины узнают класс по аннотации на нём или по аннотации на его аннотации. */
    private static final Pattern BY_ANNOTATION = Pattern.compile("^kotlin(x)?-(allopen|noarg|sam-with-receiver|serialization|parcelize-compiler)\\b.*");
    /** Скриптовый плагин Gradle добавляет каждому модулю, работает он только с .kts. Power Assert переписывает вызов на месте, kapt делает заготовку из каждого файла отдельно. */
    private static final Pattern IDLE = Pattern.compile("^kotlin-(scripting|power-assert|annotation-processing)-.*");
    /** Плагины среди jar: на пути плагинов лежат и их обычные библиотеки. */
    private static final Map<String, Boolean> PLUGINS = new ConcurrentHashMap<>();
    private static final Pattern COMPILER = Pattern.compile("^kotlin-(?:build-tools-impl|compiler-embeddable|compiler-runner|build-tools-cri-impl)-(\\d+)\\.(\\d+)\\..*");

    private Links() {
    }

    /** Чертежи файлов Kotlin по их местам в worktree. */
    static Map<String, Outline> outlines(Map<String, ? extends FileCollectionFingerprint> inputs, Path root) throws IOException {
        Map<String, Outline> outlines = new TreeMap<>();
        FileCollectionFingerprint sources = inputs.get("sources");
        if (sources == null) {
            throw new IOException("the task does not name its sources");
        }
        if (KNOWN.size() > MOST) {
            KNOWN.clear();
        }
        for (Map.Entry<String, FileSystemLocationFingerprint> source : sources.getFingerprints().entrySet()) {
            Path file = Path.of(source.getKey());
            if (!source.getKey().endsWith(".kt") || !Files.isRegularFile(file)) {
                continue;
            }
            String key = file.getFileName() + "\0" + source.getValue().getNormalizedContentHash();
            Outline outline = KNOWN.get(key);
            if (outline == null) {
                outline = Outline.of(source.getKey(), Files.readString(file));
                KNOWN.put(key, outline);
            }
            outlines.put(root.relativize(file).toString(), outline);
        }
        return outlines;
    }

    /** Компилятор находит плагин по файлу служб внутри jar. Папку и нечитаемый файл безопаснее счесть плагином. */
    private static boolean isPlugin(String path, FileSystemLocationFingerprint file) {
        if (!path.endsWith(".jar")) {
            return true;
        }
        return PLUGINS.computeIfAbsent(file.getNormalizedContentHash().toString(), key -> {
            try (ZipFile jar = new ZipFile(path)) {
                return jar.stream().anyMatch(entry -> entry.getName().startsWith("META-INF/services/org.jetbrains.kotlin.compiler."));
            } catch (IOException e) {
                return true;
            }
        });
    }

    static void write(Path target, Map<String, Outline> outlines) throws IOException {
        try (DataOutputStream out = new DataOutputStream(new BufferedOutputStream(Files.newOutputStream(target)))) {
            out.writeInt(outlines.size());
            for (Map.Entry<String, Outline> one : outlines.entrySet()) {
                out.writeUTF(one.getKey());
                one.getValue().write(out);
            }
        }
    }

    static Map<String, Outline> read(Path source) throws IOException {
        Map<String, Outline> outlines = new HashMap<>();
        try (DataInputStream in = new DataInputStream(new BufferedInputStream(Files.newInputStream(source)))) {
            for (int count = in.readInt(); count > 0; count--) {
                String name = in.readUTF();
                outlines.put(name, Outline.read(in));
            }
        }
        return outlines;
    }

    private static Set<String> twice(Map<String, Outline> outlines) {
        Set<String> names = new HashSet<>();
        Set<String> twice = new HashSet<>();
        for (Outline outline : outlines.values()) {
            for (String name : outline.names()) {
                if (!names.add(name)) {
                    twice.add(name);
                }
            }
        }
        return twice;
    }

    /**
     * @param others изменились ли классы, которые модуль берёт у других
     * @return почему начинать с этого состояния нельзя, или null
     */
    static @Nullable String risk(Map<String, Outline> before, Map<String, Outline> now, Map<String, ? extends FileCollectionFingerprint> files, boolean others) {
        if (!twice(before).containsAll(twice(now))) {
            return "two files declare one class";
        }
        boolean byAnnotation = false;
        String linking = null;
        boolean old = true;
        for (Map.Entry<String, ? extends FileCollectionFingerprint> input : files.entrySet()) {
            // Kotlin дописывает к имени внутреннего свойства имя своего модуля, а в нём есть слово «plugin».
            String property = input.getKey().replaceFirst("\\$.*", "").toLowerCase(java.util.Locale.ROOT);
            if (!property.contains("classpath")) {
                continue;
            }
            for (Map.Entry<String, FileSystemLocationFingerprint> one : input.getValue().getFingerprints().entrySet()) {
                String path = one.getKey();
                String jar = path.substring(path.lastIndexOf('/') + 1);
                if (property.contains("plugin")) {
                    if (BY_ANNOTATION.matcher(jar).matches()) {
                        byAnnotation = true;
                    } else if (!IDLE.matcher(jar).matches() && isPlugin(path, one.getValue())) {
                        linking = jar;
                    }
                    continue;
                }
                Matcher version = COMPILER.matcher(jar);
                if (version.matches()) {
                    old = Integer.parseInt(version.group(1)) < 2 || Integer.parseInt(version.group(1)) == 2 && Integer.parseInt(version.group(2)) < 4;
                }
            }
        }
        if (linking != null && others) {
            return "other modules have changed, and a compiler plugin may link files: " + linking;
        }
        Set<String> all = new HashSet<>(before.keySet());
        all.addAll(now.keySet());
        for (String name : all) {
            Outline was = before.get(name);
            Outline is = now.get(name);
            if (was != null && is != null && was.visible() == is.visible()) {
                continue;
            }
            if (linking != null) {
                return "a declaration has changed, and a compiler plugin may link files: " + linking;
            }
            if (byAnnotation && (was != null && was.makesAnnotations() || is != null && is.makesAnnotations())) {
                return "an annotation class has changed, and a compiler plugin looks at annotations";
            }
            if (old && was != null && is != null && was.annotations() != is.annotations()) {
                return "annotations have changed, and this compiler does not follow them";
            }
        }
        return null;
    }
}
