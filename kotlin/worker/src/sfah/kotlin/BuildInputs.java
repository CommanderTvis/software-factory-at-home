package sfah.kotlin;

import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.LinkOption;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;
import java.util.regex.Pattern;

/**
 * Что прочли скрипты сборки. Gradle записывает это сам, когда включён его кэш конфигурации: файлы, папки, переменные окружения.
 * Запись берётся из его отчёта. Вид входа, которого мы не знаем, означает, что план зависит неизвестно от чего.
 */
final class BuildInputs {
    enum Kind {
        /** Содержимое файла. */
        FILE,
        /** Есть ли файл или папка. */
        ENTRY,
        /** Имена в папке. */
        DIRECTORY,
        VARIABLE,
        /** Все переменные с таким началом имени. */
        PREFIX,
    }

    /** @param name для файлов путь от корня сборки, вне worktree полный */
    record Input(Kind kind, String name) {
    }

    /** @param unknown вход, который не проверить; null — таких нет */
    record Found(Set<Input> inputs, String unknown) {
    }

    /** В Gradle 9 данные лежат в отдельном элементе, раньше были между двумя комментариями. */
    private static final List<Pattern> DATA = List.of(
        Pattern.compile("<script type=\"application/json\" id=\"diagnostics\">(.*?)</script>", Pattern.DOTALL),
        Pattern.compile("// begin-report-data\\s*(.*?)\\s*// end-report-data", Pattern.DOTALL));

    /** Источники самого плагина Kotlin. Они смотрят на окружение, local.properties и библиотеки, а это в ключе плана есть и так. */
    private static final Set<String> KOTLIN = Set.of("CustomPropertiesFileValueSource", "IsAttachedToTerminalValueSource", "IsInIdeaEnvironmentValueSource",
        "IsInIdeaSyncValueSource", "StdlibExistenceCheckerValueSource", "DependencyValueSource");

    /** Их меняет любая команда в терминале. */
    private static final Set<String> RESTLESS = Set.of("_", "SHLVL", "PWD", "OLDPWD");

    private static final String GIT = ".git";

    /** Сюда пишут сама сборка и git. */
    private static final Set<String> OUTPUTS = Set.of("build", ".gradle", ".kotlin", GIT);

    /**
     * Разбирает отчёт, в котором упомянут {@code mark}, и удаляет его. По времени отчёт не узнать: Gradle называет папку по содержимому
     * и такой же второй раз не пишет, а рядом может лежать отчёт сборки, которую в это время запустил кто-то другой.
     * Нет отчёта — вход неизвестен.
     */
    static Found read(Path root, String mark) throws IOException {
        var reports = new ArrayList<Path>();
        var folder = root.resolve("build/reports/configuration-cache");
        if (Files.isDirectory(folder))
            try (var files = Files.walk(folder)) {
                for (var file : files.filter(f -> f.toString().endsWith(".html")).toList())
                    if (Files.readString(file).contains(mark))
                        reports.add(file);
            }
        if (reports.isEmpty())
            return new Found(Set.of(), "Gradle left no configuration cache report");
        var inputs = new LinkedHashSet<Input>();
        String unknown = null;
        for (var report : reports) {
            var text = Files.readString(report);
            Object data = null;
            for (var pattern : DATA)
                if (data == null && pattern.matcher(text) instanceof java.util.regex.Matcher found && found.find())
                    data = Json.parse(found.group(1));
            if (data instanceof Map<?, ?> map)
                data = map.get("diagnostics");
            if (!(data instanceof List<?> records))
                return new Found(Set.of(), "the configuration cache report has an unknown format");
            for (var record : records) {
                var reason = add((Map<?, ?>) record, root, inputs);
                unknown = unknown == null ? reason : unknown;
            }
            Projects.delete(report.getParent());
        }
        return new Found(inputs, unknown);
    }

    /** Добавляет вход из записи отчёта. Возвращает причину, если его не проверить. */
    private static String add(Map<?, ?> record, Path root, Set<Input> inputs) {
        if (record.get("problem") instanceof List<?> problem && words(problem).startsWith("external process started"))
            return words(problem);
        if (!(record.get("input") instanceof List<?> input))
            return null;
        var kind = "";
        var name = "";
        for (var part : input) {
            if (((Map<?, ?>) part).get("name") instanceof String text) {
                name = text;
                break;
            }
            kind += ((Map<?, ?>) part).get("text");
        }
        switch (kind.strip()) {
            case "file" -> inputs.add(new Input(Kind.FILE, place(root, name)));
            case "file system entry" -> inputs.add(new Input(Kind.ENTRY, place(root, name)));
            case "directory content" -> inputs.add(new Input(Kind.DIRECTORY, place(root, name)));
            case "environment variable" -> {
                if (!RESTLESS.contains(name))
                    inputs.add(new Input(Kind.VARIABLE, name));
            }
            case "environment variables prefixed by" -> inputs.add(new Input(Kind.PREFIX, name));
            // Их задают командная строка, gradle.properties и переменные вида ORG_GRADLE_PROJECT_, всё это в ключе есть всегда.
            case "Gradle property", "Gradle properties prefixed by", "system property", "system properties prefixed by" -> {
            }
            case "value from custom source" -> {
                if (!KOTLIN.contains(name))
                    return words(input);
            }
            default -> {
                return words(input);
            }
        }
        return null;
    }

    private static String words(List<?> parts) {
        var result = new StringBuilder();
        for (var part : parts)
            result.append(((Map<?, ?>) part).get("text") instanceof String text ? text : ((Map<?, ?>) part).get("name"));
        return result.toString().strip();
    }

    private static String place(Path root, String name) {
        var path = root.resolve(name).normalize();
        // Файл того же worktree вне папки сборки тоже относительный: в другом worktree нужен его файл.
        return path.startsWith(Projects.base(root)) ? root.relativize(path).toString() : path.toString();
    }

    /** Чему вход равен сейчас. */
    static String value(Input input, Path root, Hashes hashes, Map<String, String> environment) {
        // В главной копии это папка, а в каждом worktree файл с его собственным путём. Сборке отсюда нужны ветка и коммит,
        // а файлы с ними Gradle записывает отдельно.
        if (input.name.equals(GIT) && (input.kind == Kind.FILE || input.kind == Kind.ENTRY))
            return entry(root.resolve(GIT)).equals("absent") ? "absent" : "present";
        return switch (input.kind) {
            case VARIABLE -> environment.get(input.name) instanceof String text ? Hashes.of(text) : "absent";
            case PREFIX -> {
                var found = new TreeMap<String, String>(environment);
                found.keySet().removeIf(name -> !name.startsWith(input.name));
                yield Hashes.of(found.toString());
            }
            case FILE -> {
                var file = root.resolve(input.name);
                yield hashes.file(file) instanceof String hash ? hash : entry(file);
            }
            case ENTRY -> entry(root.resolve(input.name));
            case DIRECTORY -> {
                try (var files = Files.list(root.resolve(input.name))) {
                    yield Hashes.of(files.filter(f -> !OUTPUTS.contains(f.getFileName().toString())).map(f -> f.getFileName() + " " + entry(f)).sorted().toList());
                } catch (IOException missing) {
                    yield entry(root.resolve(input.name));
                }
            }
        };
    }

    private static String entry(Path file) {
        return Files.isDirectory(file) ? "directory" : Files.exists(file, LinkOption.NOFOLLOW_LINKS) ? "file" : "absent";
    }
}
