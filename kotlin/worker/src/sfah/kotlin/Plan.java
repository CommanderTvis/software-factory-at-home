package sfah.kotlin;

import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.file.FileVisitOption;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeSet;

/**
 * Что Gradle рассказал о сборке: модули в порядке зависимостей. Путей внутри worktree
 * в нём нет, поэтому план один для всех worktree с теми же файлами сборки.
 */
final class Plan {
    /**
     * @param args     аргументы компилятора без исходников, путей классов и папки вывода
     * @param entries  путь классов по порядку: {@code unit:имя} — модуль этого же плана, иначе внешний файл
     * @param friends  модули, чьи internal видны этому
     * @param roots     папки, все .kt из которых входят в модуль
     * @param generated исходники, которые Gradle создаёт из одних файлов сборки: место относительно корня и текст
     */
    record Unit(String path, List<String> args, List<String> entries, List<String> friends, List<String> plugins, List<String> roots,
                Map<String, String> generated, List<String> compiler) {
        List<String> needs() {
            return entries.stream().filter(e -> e.startsWith("unit:")).map(e -> e.substring(5)).toList();
        }
    }

    final List<Unit> units;

    Plan(List<Unit> units) {
        this.units = units;
    }

    /** Модуль, который прототип не берётся проверять. Вызывающий запускает Gradle. */
    static final class Unsupported extends RuntimeException {
        Unsupported(String reason) {
            super(reason, null, false, false);
        }
    }

    /**
     * @param raw     ответы задачи sfahPlan
     * @param root    worktree, где её запускали
     */
    static Plan of(List<Map<String, Object>> raw, String root) {
        var outputs = new HashMap<String, String>();
        var byPath = new HashMap<String, Map<String, Object>>();
        for (var unit : raw) {
            var path = (String) unit.get("path");
            byPath.put(path, unit);
            if (unit.get("output") instanceof String output)
                outputs.put(output, path);
        }
        var units = new LinkedHashMap<String, Unit>();
        for (var unit : raw)
            if ("compileKotlin".equals(unit.get("name")))
                add(unit, byPath, outputs, root, units, new LinkedHashSet<>());
        if (units.isEmpty())
            throw new Unsupported("the build has no compileKotlin tasks for the JVM");
        return new Plan(new ArrayList<>(units.values()));
    }

    /** Папки исходников всех компиляций, тестовых тоже: правка .kt и .java в них план не меняет. */
    static List<String> sourceRoots(List<Map<String, Object>> raw, String root) {
        // Папка, из которой сборка берёт не всё, сюда не входит: любая правка в ней задаёт вопрос о плане заново.
        var chosen = raw.stream().filter(unit -> Boolean.TRUE.equals(unit.get("filtered"))).flatMap(unit -> Json.strings(unit.get("roots")).stream()).toList();
        return raw.stream().flatMap(unit -> Json.strings(unit.get("roots")).stream()).filter(r -> !chosen.contains(r)).map(r -> relative(r, root)).distinct().toList();
    }

    private static void add(Map<String, Object> raw, Map<String, Map<String, Object>> byPath, Map<String, String> outputs, String root,
                            Map<String, Unit> done, Set<String> open) {
        var path = (String) raw.get("path");
        if (done.containsKey(path))
            return;
        if (!open.add(path))
            throw new Unsupported(path + ": the modules depend on each other in a circle");
        if (raw.get("error") instanceof String error)
            throw new Unsupported(path + ": " + error);
        if (!Json.strings(raw.get("java")).isEmpty())
            throw new Unsupported(path + ": Java or scripts are compiled together with Kotlin");
        if (!Json.strings(raw.get("refused")).isEmpty())
            throw new Unsupported(path + ": the build generates sources: " + String.join("; ", Json.strings(raw.get("refused"))));
        // Настройка с путём внутри worktree может указывать на файл, за которым мы не следим.
        if (Json.strings(raw.get("args")).stream().anyMatch(a -> a.contains(root)))
            throw new Unsupported(path + ": a compiler option has a path inside the project");

        var entries = new ArrayList<String>();
        for (var entry : Json.strings(raw.get("classpath"))) {
            var jar = ((Map<?, ?>) raw.get("jars")).get(entry);
            if ((jar == null ? outputs.get(entry) : jar) instanceof String unit && byPath.containsKey(unit)) {
                add(byPath.get(unit), byPath, outputs, root, done, open);
                entries.add("unit:" + unit);
            } else if (!inside(entry, root)) {
                entries.add(entry);
            } else if (!isEmptyOutput(entry)) {
                throw new Unsupported(path + ": an unknown build output on the classpath: " + relative(entry, root));
            }
        }
        var friends = Json.strings(raw.get("friends")).stream().filter(outputs::containsKey).map(outputs::get).filter(f -> !f.equals(path)).toList();
        var made = Json.strings(raw.get("madeRoots"));
        var roots = Json.strings(raw.get("roots")).stream().filter(r -> !made.contains(r)).map(r -> relative(r, root)).toList();
        var generated = new LinkedHashMap<String, String>();
        ((Map<?, ?>) raw.get("generated")).forEach((file, text) -> generated.put(relative((String) file, root), (String) text));

        // Набор исходников дальше выбираем сами. Модели верим, только если сейчас она даёт ровно то же, что Gradle.
        var expected = new LinkedHashSet<>(Json.strings(raw.get("sources")).stream().map(s -> relative(s, root)).toList());
        var model = sources(roots, Path.of(root));
        model.addAll(generated.keySet());
        if (!expected.equals(model))
            throw new Unsupported(path + ": Gradle selects sources otherwise than every .kt in " + roots);
        done.put(path, new Unit(path, Json.strings(raw.get("args")), entries, friends,
            Json.strings(raw.get("plugins")), roots, generated, Json.strings(raw.get("compiler"))));
        open.remove(path);
    }

    /**
     * Все .kt из папок модуля относительно корня, по алфавиту. Обходим сами папки, а не список git:
     * Gradle компилирует и файлы, скрытые через .gitignore. Скрытые файлы редакторов Gradle пропускает.
     */
    static Set<String> sources(List<String> roots, Path root) {
        var found = new TreeSet<String>();
        for (var name : roots) {
            var folder = root.resolve(name);
            if (!Files.isDirectory(folder))
                continue;
            try (var files = Files.walk(folder, FileVisitOption.FOLLOW_LINKS)) {
                files.forEach(file -> {
                    var text = file.toString();
                    var own = file.getFileName().toString();
                    if (own.startsWith(".#") || own.startsWith("._"))
                        return;
                    if (text.endsWith(".java") || text.endsWith(".kts"))
                        throw new Unsupported("Java or scripts are compiled together with Kotlin: " + file);
                    if (text.endsWith(".kt"))
                        found.add(root.relativize(file).toString());
                });
            } catch (IOException error) {
                throw new UncheckedIOException(error);
            }
        }
        return found;
    }

    static boolean under(String file, List<String> roots) {
        for (var root : roots)
            if (file.startsWith(root) && file.length() > root.length() && file.charAt(root.length()) == '/')
                return true;
        return false;
    }

    private static boolean inside(String path, String root) {
        return path.startsWith(root + "/");
    }

    private static String relative(String path, String root) {
        return inside(path, root) ? path.substring(root.length() + 1) : path;
    }

    /** Папки классов Java и ресурсов: Java в поддержанных модулях нет, а ресурсы компилятору не видны. */
    private static boolean isEmptyOutput(String entry) {
        return entry.contains("/build/classes/java/") || entry.contains("/build/resources/");
    }
}
