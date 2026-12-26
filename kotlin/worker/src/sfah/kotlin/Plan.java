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
 * Что Gradle рассказал о сборке: модули в порядке зависимостей. Корень worktree в путях заменён меткой,
 * поэтому план одинаков для всех worktree с теми же файлами сборки.
 */
final class Plan {
    static final String ROOT = "${root}";

    /**
     * @param args     аргументы компилятора без исходников, путей классов и папки вывода
     * @param entries  путь классов по порядку: {@code unit:имя} — модуль этого же плана, иначе внешний файл
     * @param friends  модули, чьи internal видны этому
     * @param roots    папки, все .kt из которых входят в модуль
     */
    record Unit(String path, List<String> args, List<String> entries, List<String> friends, List<String> plugins, List<String> roots, List<String> compiler) {
        List<String> needs() {
            return entries.stream().filter(e -> e.startsWith("unit:")).map(e -> e.substring(5)).toList();
        }
    }

    final List<Unit> units;

    /** Папки исходников всех компиляций, тестовых тоже: правка .kt и .java в них план не меняет. */
    final List<String> sourceRoots;

    private Plan(List<Unit> units, List<String> sourceRoots) {
        this.units = units;
        this.sourceRoots = sourceRoots;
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
        var sourceRoots = new LinkedHashSet<String>();
        for (var unit : raw) {
            var path = (String) unit.get("path");
            byPath.put(path, unit);
            if (unit.get("output") instanceof String output)
                outputs.put(output, path);
            Json.strings(unit.get("roots")).forEach(r -> sourceRoots.add(relative(r, root)));
        }
        var units = new LinkedHashMap<String, Unit>();
        for (var unit : raw)
            if ("compileKotlin".equals(unit.get("name")))
                add(unit, byPath, outputs, root, units, new LinkedHashSet<>());
        if (units.isEmpty())
            throw new Unsupported("в сборке нет задач compileKotlin для JVM");
        return new Plan(new ArrayList<>(units.values()), new ArrayList<>(sourceRoots));
    }

    private static void add(Map<String, Object> raw, Map<String, Map<String, Object>> byPath, Map<String, String> outputs, String root,
                            Map<String, Unit> done, Set<String> open) {
        var path = (String) raw.get("path");
        if (done.containsKey(path))
            return;
        if (!open.add(path))
            throw new Unsupported(path + ": модули зависят друг от друга по кругу");
        if (raw.get("error") instanceof String error)
            throw new Unsupported(path + ": " + error);
        if (!Json.strings(raw.get("java")).isEmpty())
            throw new Unsupported(path + ": вместе с Kotlin компилируются Java или скрипты");
        if (!Json.strings(raw.get("producers")).isEmpty())
            throw new Unsupported(path + ": исходники создают задачи " + String.join(", ", Json.strings(raw.get("producers"))));

        var entries = new ArrayList<String>();
        for (var entry : Json.strings(raw.get("classpath"))) {
            if (outputs.get(entry) instanceof String unit) {
                add(byPath.get(unit), byPath, outputs, root, done, open);
                entries.add("unit:" + unit);
            } else if (!inside(entry, root)) {
                entries.add(entry);
            } else if (!isEmptyOutput(entry)) {
                throw new Unsupported(path + ": на пути классов неизвестный файл сборки " + relative(entry, root));
            }
        }
        var friends = Json.strings(raw.get("friends")).stream().filter(outputs::containsKey).map(outputs::get).filter(f -> !f.equals(path)).toList();
        var roots = Json.strings(raw.get("roots")).stream().map(r -> relative(r, root)).toList();

        // Набор исходников дальше выбираем сами. Модели верим, только если сейчас она даёт ровно то же, что Gradle.
        var expected = new LinkedHashSet<>(Json.strings(raw.get("sources")).stream().map(s -> relative(s, root)).toList());
        var model = sources(roots, Path.of(root));
        if (!expected.equals(model))
            throw new Unsupported(path + ": Gradle выбирает исходники не так, как все .kt из " + roots);
        done.put(path, new Unit(path, Json.strings(raw.get("args")).stream().map(a -> a.replace(root, ROOT)).toList(), entries, friends,
            Json.strings(raw.get("plugins")), roots, Json.strings(raw.get("compiler"))));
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
                        throw new Unsupported("вместе с Kotlin компилируются Java или скрипты: " + file);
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

    String write() {
        var list = new ArrayList<Map<String, Object>>();
        for (var u : units) {
            var map = new LinkedHashMap<String, Object>();
            map.put("path", u.path);
            map.put("args", u.args);
            map.put("entries", u.entries);
            map.put("friends", u.friends);
            map.put("plugins", u.plugins);
            map.put("roots", u.roots);
            map.put("compiler", u.compiler);
            list.add(map);
        }
        return Json.write(Map.of("units", list, "sourceRoots", sourceRoots));
    }

    @SuppressWarnings("unchecked")
    static Plan read(String text) {
        var map = Json.object(text);
        var units = new ArrayList<Unit>();
        for (var u : (List<Map<String, Object>>) map.get("units"))
            units.add(new Unit((String) u.get("path"), Json.strings(u.get("args")), Json.strings(u.get("entries")), Json.strings(u.get("friends")),
                Json.strings(u.get("plugins")), Json.strings(u.get("roots")), Json.strings(u.get("compiler"))));
        return new Plan(units, Json.strings(map.get("sourceRoots")));
    }
}
