package sfah.kotlin;

import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Comparator;
import java.util.List;
import java.util.Map;
import java.util.concurrent.TimeUnit;

/**
 * Планы сборок. Gradle запускается, только если изменился хоть один файл, кроме исходников Kotlin и Java в известных папках:
 * какие файлы на самом деле читают скрипты сборки, снаружи не узнать.
 */
final class Projects {
    /** @param refusal почему прототип не берётся за эту сборку; тогда плана нет */
    private record Known(String key, List<String> sourceRoots, Plan plan, String refusal) {
    }

    private static final int KEPT = 16;

    private final Path cache, script;
    private final Hashes hashes;
    private final List<Known> known = new ArrayList<>();
    private final Map<String, Object> locks = new java.util.concurrent.ConcurrentHashMap<>();
    long gradleRuns;

    Projects(Path cache, Path script, Hashes hashes) {
        this.cache = cache;
        this.script = script;
        this.hashes = hashes;
    }

    Plan find(Path root, List<String> gradle, String javaHome) throws IOException, InterruptedException {
        var files = List.of(run(root, null, List.of("git", "ls-files", "-co", "--exclude-standard", "-z"), 60).split("\0"));
        var outside = outside(root, gradle, javaHome);
        if (search(root, files, outside) instanceof Known found)
            return answer(found);
        // Два агента с одинаковой новой сборкой не должны спрашивать Gradle дважды.
        synchronized (locks.computeIfAbsent(outside, o -> new Object())) {
            if (search(root, files, outside) instanceof Known found)
                return answer(found);
            var raw = ask(root, gradle, javaHome);
            Plan plan = null;
            String refusal = null;
            try {
                plan = Plan.of(raw, root.toString());
            } catch (Plan.Unsupported reason) {
                refusal = reason.getMessage();
            }
            var sourceRoots = Plan.sourceRoots(raw, root.toString());
            var fresh = new Known(key(root, files, sourceRoots, outside), sourceRoots, plan, refusal);
            synchronized (known) {
                known.addFirst(fresh);
                if (known.size() > KEPT)
                    known.removeLast();
            }
            return answer(fresh);
        }
    }

    private static Plan answer(Known found) {
        if (found.plan == null)
            throw new Plan.Unsupported(found.refusal);
        return found.plan;
    }

    private Known search(Path root, List<String> files, String outside) {
        List<Known> candidates;
        synchronized (known) {
            candidates = List.copyOf(known);
        }
        for (var candidate : candidates)
            if (candidate.key.equals(key(root, files, candidate.sourceRoots, outside)))
                return candidate;
        return null;
    }

    private String key(Path root, List<String> files, List<String> sourceRoots, String outside) {
        var parts = new ArrayList<String>();
        parts.add(outside);
        files.stream().sorted().forEach(file -> {
            if ((file.endsWith(".kt") || file.endsWith(".java")) && Plan.under(file, sourceRoots))
                return;
            parts.add(file);
            parts.add(hashes.file(root.resolve(file)));
        });
        return Hashes.of(parts);
    }

    /** Всё, что влияет на Gradle помимо файлов git. */
    private String outside(Path root, List<String> gradle, String javaHome) {
        var home = System.getenv("GRADLE_USER_HOME") instanceof String set ? Path.of(set) : Path.of(System.getProperty("user.home"), ".gradle");
        var parts = new ArrayList<>(gradle);
        parts.add(javaHome);
        parts.add(hashes.file(root.resolve("local.properties")));
        parts.add(hashes.file(home.resolve("gradle.properties")));
        parts.add(hashes.file(home.resolve("init.gradle")));
        parts.add(hashes.file(home.resolve("init.gradle.kts")));
        for (var i = 0; i < gradle.size(); i++)
            if (gradle.get(i).equals("--init-script") || gradle.get(i).equals("-I"))
                parts.add(hashes.file(Path.of(gradle.get(i + 1))));
        return Hashes.of(parts);
    }

    private List<Map<String, Object>> ask(Path root, List<String> gradle, String javaHome) throws IOException, InterruptedException {
        gradleRuns++;
        var answers = Files.createTempDirectory(cache, "plan");
        try {
            var command = new ArrayList<>(List.of(root.resolve("gradlew").toString()));
            command.addAll(gradle);
            // Демон Gradle ради одного вопроса не нужен: он занял бы память надолго.
            command.addAll(List.of("--no-daemon", "--no-configuration-cache", "--warning-mode=summary", "--init-script", script.toString(), "-Psfah.plan=" + answers, "--console=plain", "-q", "sfahPlan"));
            run(root, javaHome, command, 1800);
            var raw = new ArrayList<Map<String, Object>>();
            try (var files = Files.list(answers)) {
                for (var file : files.sorted().toList())
                    raw.add(Json.object(Files.readString(file)));
            }
            return raw;
        } finally {
            delete(answers);
        }
    }

    private static String run(Path folder, String javaHome, List<String> command, int seconds) throws IOException, InterruptedException {
        var errors = Files.createTempFile("sfah-kotlin", ".err");
        try {
            var builder = new ProcessBuilder(command).directory(folder.toFile()).redirectError(errors.toFile());
            if (javaHome != null)
                builder.environment().put("JAVA_HOME", javaHome);
            var process = builder.start();
            process.getOutputStream().close();
            var output = new String(process.getInputStream().readAllBytes(), StandardCharsets.UTF_8);
            if (!process.waitFor(seconds, TimeUnit.SECONDS)) {
                process.destroyForcibly();
                throw new IOException(command.getFirst() + " не закончил за " + seconds + " с");
            }
            if (process.exitValue() != 0)
                throw new IOException(command.getFirst() + " вернул " + process.exitValue() + ": " + Files.readString(errors));
            return output;
        } finally {
            Files.deleteIfExists(errors);
        }
    }

    static void delete(Path folder) {
        if (!Files.exists(folder))
            return;
        try (var files = Files.walk(folder)) {
            for (var file : files.sorted(Comparator.reverseOrder()).toList())
                Files.deleteIfExists(file);
        } catch (IOException error) {
            throw new UncheckedIOException(error);
        }
    }
}
