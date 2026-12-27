package sfah.kotlin;

import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.FileVisitResult;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.SimpleFileVisitor;
import java.nio.file.attribute.BasicFileAttributes;
import java.nio.file.attribute.FileTime;
import java.time.Duration;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Comparator;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;
import java.util.TreeSet;
import java.util.concurrent.Semaphore;
import java.util.concurrent.TimeUnit;

/**
 * Планы сборок. Gradle спрашивается снова, только когда изменилось то, что он прочёл: скрипты сборки, записанные им самим входы
 * ({@link BuildInputs}), входы генераторов исходников или набор файлов. Если входы сборки до конца не известны, в счёт идёт
 * любой файл, кроме исходников Kotlin и Java в папках модулей.
 */
final class Projects {
    /** @param values при каких значениях входа план верен */
    private record Expected(BuildInputs.Input input, List<String> values) {
    }

    /**
     * @param names   имена файлов, не считая исходников: сборка может перебирать папки, и об этом Gradle не сообщает
     * @param logic   содержимое скриптов сборки и включённых сборок
     * @param any     содержимое всех файлов и коммит; пусто — входы известны
     * @param reason  почему входы не известны
     * @param refusal почему воркер не берётся за эту сборку; тогда модулей нет
     */
    private record Known(String outside, List<String> names, List<String> logic, List<String> any, String reason, List<Expected> inputs, List<String> folders,
                         List<String> sourceRoots, List<Plan.Unit> units, String refusal) {
    }

    /** Файлы worktree и то, чему они равны: сейчас или в запомненный момент. Каждая величина считается, только когда понадобится. */
    private final class Tree {
        final Path root, base;
        final Map<String, String> environment;
        final List<String> files;
        /** Содержимое до вопроса к Gradle; null — смотреть на диск. */
        private Map<String, String> saved;
        private Set<String> ignored;
        private final Map<String, String> digests = new HashMap<>();
        private List<String> everything;
        private String commit;

        Tree(Path root, Map<String, String> environment) throws IOException, InterruptedException {
            this.root = root;
            this.base = base(root);
            this.environment = environment;
            files = list(root);
        }

        /** Запоминает всё, что не исходники, и ещё названные файлы. */
        void save(Set<String> more) throws IOException, InterruptedException {
            var now = new HashMap<String, String>();
            for (var file : everything())
                now.put(file, value(file));
            for (var file : files)
                now.put(file, value(file));
            for (var file : more)
                now.put(file, value(file));
            // Его нет ни среди файлов git, ни среди скрытых.
            now.put(".git", value(".git"));
            commit();
            ignored = Projects.ignored(root);
            saved = now;
        }

        /** Содержимое файла, absent — его нет, null — это неизвестно. */
        String value(String file) {
            if (saved == null)
                return BuildInputs.value(new BuildInputs.Input(BuildInputs.Kind.FILE, file), root, hashes, Map.of());
            if (saved.get(file) instanceof String known)
                return known;
            return file.startsWith("/") || file.startsWith("../") || ignored.contains(file) || Plan.under(file, List.copyOf(ignored)) ? null : "absent";
        }

        /** Файлы, которые не исходники модулей. */
        List<String> plain(List<String> all, List<String> sourceRoots) {
            return all.stream().filter(f -> !((f.endsWith(".kt") || f.endsWith(".java")) && Plan.under(f, sourceRoots))).toList();
        }

        /** Файлы всего worktree, если сборка занимает только одну его папку. Пути от корня сборки. */
        private List<String> everything() {
            if (everything == null)
                try {
                    everything = base.equals(root) ? files : list(base).stream().map(f -> root.relativize(base.resolve(f)).toString()).sorted().toList();
                } catch (IOException | InterruptedException error) {
                    throw new IllegalStateException(error);
                }
            return everything;
        }

        String names(List<String> sourceRoots) {
            return digests.computeIfAbsent("names " + sourceRoots, k -> Hashes.of(plain(files, sourceRoots).stream().filter(f -> !"absent".equals(value(f))).toList()));
        }

        String logic(List<String> sourceRoots, List<String> folders) {
            return digests.computeIfAbsent("logic " + sourceRoots + folders, k -> contents(logicFiles(sourceRoots, folders)));
        }

        List<String> logicFiles(List<String> sourceRoots, List<String> folders) {
            var result = new TreeSet<>(plain(files, sourceRoots).stream().filter(f -> isLogic(f) || Plan.under(f, folders)).toList());
            // Обычно этот файл скрыт от git.
            result.add("local.properties");
            folders.forEach(folder -> result.add(folder + "/local.properties"));
            return List.copyOf(result);
        }

        List<String> anyFiles(List<String> sourceRoots) {
            return plain(everything(), sourceRoots);
        }

        String any(List<String> sourceRoots) {
            return digests.computeIfAbsent("any " + sourceRoots, k -> Hashes.of(contents(anyFiles(sourceRoots)), commit()));
        }

        private String contents(List<String> chosen) {
            var parts = new ArrayList<String>();
            for (var file : chosen) {
                parts.add(file);
                parts.add(value(file));
            }
            return Hashes.of(parts);
        }

        private String commit() {
            if (commit == null)
                try {
                    commit = run(root, Map.of(), List.of("git", "rev-parse", "HEAD"), 60);
                } catch (IOException | InterruptedException none) {
                    commit = "";
                }
            return commit;
        }

        /** Что изменилось с тех пор, как план получен. null — ничего, план годится. */
        String difference(Known known) {
            if (!known.names.contains(names(known.sourceRoots)))
                return "a file was added or removed";
            if (!known.logic.contains(logic(known.sourceRoots, known.folders)))
                return "a build script changed";
            if (!known.any.isEmpty() && !known.any.contains(any(known.sourceRoots)))
                return "a file changed, and what the build reads is not known: " + known.reason;
            if (!faults.contains(Checks.Fault.INPUTS))
                for (var expected : known.inputs)
                    if (!expected.values.contains(BuildInputs.value(expected.input, root, hashes, environment)))
                        return "the build reads " + expected.input.kind() + " " + expected.input.name();
            return known.units == null || known.units.stream().allMatch(Tree::isReachable) ? null : "a library is gone from the Gradle cache";
        }

        /** Gradle чистит свой кэш библиотек. Без них план бесполезен, и его надо спросить заново. */
        private static boolean isReachable(Plan.Unit unit) {
            return unit.entries().stream().allMatch(e -> e.startsWith("unit:") || Files.exists(Path.of(e)))
                && unit.plugins().stream().allMatch(f -> Files.exists(Path.of(f))) && unit.compiler().stream().allMatch(f -> Files.exists(Path.of(f)));
        }
    }

    /** @param before что было на диске перед вопросом */
    private record Asked(List<Map<String, Object>> raw, Tree before) {
    }

    private static final int KEPT = 64, ATTEMPTS = 3;
    private static final Duration AGE = Duration.ofDays(14);

    private final Path cache, folder;
    private final List<Path> scripts;
    private final Hashes hashes;
    private final Set<Checks.Fault> faults;
    private final List<Known> known = new ArrayList<>();
    private final Map<String, Object> locks = new java.util.concurrent.ConcurrentHashMap<>();
    /** Gradle занимает гигабайты, поэтому двух сразу воркер не запускает. */
    private final Semaphore turn = new Semaphore(1, true);
    long gradleRuns;

    Projects(Path cache, String format, List<Path> scripts, Hashes hashes, Set<Checks.Fault> faults) throws IOException {
        this.cache = cache;
        this.scripts = scripts;
        this.hashes = hashes;
        this.faults = faults;
        var all = Files.createDirectories(cache.resolve("plans"));
        folder = Files.createDirectories(all.resolve(format.substring(0, 16)));
        // Остались от воркеров, которых остановили посреди вопроса.
        try (var files = Files.list(cache)) {
            for (var file : files.filter(f -> f.getFileName().toString().startsWith("plan-") && age(f).toDays() > 0).toList())
                delete(file);
        }
        try (var files = Files.walk(all)) {
            for (var file : files.filter(Files::isRegularFile).sorted(Comparator.comparing(Projects::age)).toList()) {
                if (age(file).compareTo(AGE) > 0)
                    Files.deleteIfExists(file);
                else if (file.startsWith(folder) && known.size() < KEPT && States.record(file, Known.class) instanceof Known ready)
                    known.add(ready);
            }
        }
    }

    private static Duration age(Path file) {
        try {
            return Duration.ofMillis(System.currentTimeMillis() - Files.getLastModifiedTime(file).toMillis());
        } catch (IOException gone) {
            return Duration.ZERO;
        }
    }

    Plan find(Path root, List<String> gradle, Map<String, String> environment) throws IOException, InterruptedException {
        var call = Call.current();
        var outside = outside(root, gradle, environment);
        if (!call.noCache && search(new Tree(root, environment), outside, false) instanceof Known found)
            return answer(found);
        // Два агента с одинаковой новой сборкой не должны спрашивать Gradle дважды.
        synchronized (locks.computeIfAbsent(outside, o -> new Object())) {
            if (!call.noCache && search(new Tree(root, environment), outside, true) instanceof Known found)
                return answer(found);
            return answer(ask(root, gradle, environment, outside));
        }
    }

    private static Plan answer(Known found) {
        if (found.units == null)
            throw new Plan.Unsupported(found.refusal);
        return new Plan(found.units);
    }

    /** @param last дальше спрашивается Gradle, и причина идёт в журнал */
    private Known search(Tree tree, String outside, boolean last) {
        List<Known> candidates;
        synchronized (known) {
            candidates = List.copyOf(known);
        }
        var reasons = new LinkedHashSet<String>();
        for (var candidate : candidates) {
            var difference = candidate.outside.equals(outside) ? tree.difference(candidate) : "the environment or the user settings of Gradle changed";
            if (difference != null) {
                reasons.add(difference);
            } else {
                synchronized (known) {
                    known.remove(candidate);
                    known.addFirst(candidate);
                }
                touch(candidate);
                return candidate;
            }
        }
        if (last)
            System.err.println("the plan of " + tree.root + " is asked from Gradle; plans known: " + candidates.size() + "; " + String.join("; ", reasons));
        return null;
    }

    /** Время файла — время последнего использования плана. */
    private void touch(Known used) {
        try {
            var file = file(used);
            if (Files.exists(file) && age(file).toHours() > 0)
                Files.setLastModifiedTime(file, FileTime.fromMillis(System.currentTimeMillis()));
        } catch (IOException gone) {
            // План остаётся в памяти.
        }
    }

    private Path file(Known plan) {
        return folder.resolve(Hashes.of(plan.outside, plan.names.getFirst(), plan.logic.getFirst(), plan.any.toString(), plan.inputs.toString()).substring(0, 32) + ".json");
    }

    /** Скрипты, свойства, каталоги версий и всё, что лежит в папках сборки. */
    private static boolean isLogic(String file) {
        var name = file.substring(file.lastIndexOf('/') + 1);
        return name.endsWith(".gradle") || name.endsWith(".gradle.kts") || name.endsWith(".gradle.dcl") || name.endsWith(".versions.toml") || name.endsWith(".lockfile")
            || name.equals("gradle.properties") || name.equals("gradlew") || file.startsWith("gradle/") || file.contains("/gradle/wrapper/")
            || file.startsWith("buildSrc/") || file.contains("/buildSrc/");
    }

    /** Всё, что влияет на Gradle помимо файлов проекта. */
    private String outside(Path root, List<String> gradle, Map<String, String> environment) throws IOException {
        var home = environment.get("GRADLE_USER_HOME") instanceof String set && !set.isEmpty() ? Path.of(set) : Path.of(System.getProperty("user.home"), ".gradle");
        var java = environment.get("JAVA_HOME");
        var parts = new ArrayList<>(gradle);
        scripts.forEach(script -> parts.add(hashes.file(script)));
        parts.add(home.toString());
        parts.add(java);
        // Пакетный менеджер обновляет JDK на том же месте.
        parts.add(java == null ? null : hashes.file(Path.of(java, "release")));
        new TreeMap<>(environment).forEach((name, value) -> {
            if (name.startsWith("ORG_GRADLE_PROJECT_") || Set.of("GRADLE_OPTS", "JAVA_OPTS", "JAVA_TOOL_OPTIONS", "_JAVA_OPTIONS", "JDK_JAVA_OPTIONS").contains(name))
                parts.add(name + "=" + value);
        });
        for (var name : List.of("gradle.properties", "init.gradle", "init.gradle.kts"))
            parts.add(hashes.file(home.resolve(name)));
        if (Files.isDirectory(home.resolve("init.d")))
            try (var files = Files.list(home.resolve("init.d"))) {
                files.sorted().forEach(file -> parts.add(file + " " + hashes.file(file)));
            }
        for (var i = 0; i < gradle.size(); i++)
            if (gradle.get(i).equals("--init-script") || gradle.get(i).equals("-I"))
                parts.add(hashes.file(Path.of(gradle.get(i + 1))));
        return Hashes.of(parts);
    }

    /**
     * Спрашивает, пока файлы не перестанут меняться во время вопроса: их правит агент или сама сборка, которая пишет что-нибудь
     * в папку проекта. Если до такой записи ответ был тот же, план годится и для worktree, где её ещё не было.
     */
    private Known ask(Path root, List<String> gradle, Map<String, String> environment, String outside) throws IOException, InterruptedException {
        var earlier = new ArrayList<Asked>();
        Set<String> watched = Set.of();
        for (var attempt = 0; attempt < ATTEMPTS; attempt++) {
            var started = System.currentTimeMillis();
            var before = new Tree(root, environment);
            before.save(watched);
            var asked = new Asked(new ArrayList<>(), before);
            var found = run(root, gradle, environment, asked.raw);

            var builds = asked.raw.stream().filter(r -> r.containsKey("folders")).toList();
            asked.raw.removeAll(builds);
            var unknown = found.unknown();
            var folders = new TreeSet<String>();
            for (var folder : builds.stream().flatMap(b -> Json.strings(b.get("folders")).stream()).map(Path::of).toList())
                if (folder.startsWith(root) && !folder.equals(root))
                    folders.add(root.relativize(folder).toString());
                else if (!folder.equals(root))
                    unknown = "an included build in " + folder;
            var included = List.copyOf(folders);
            var inputs = new LinkedHashSet<>(found.inputs());
            for (var file : builds.stream().flatMap(b -> Json.strings(b.get("inputs")).stream()).toList())
                inputs.add(new BuildInputs.Input(BuildInputs.Kind.FILE, root.relativize(Path.of(file)).toString()));
            var sourceRoots = Plan.sourceRoots(asked.raw, root.toString());

            var after = new Tree(root, environment);
            var files = new TreeSet<>(after.logicFiles(sourceRoots, included));
            if (unknown != null)
                files.addAll(after.anyFiles(sourceRoots));
            inputs.stream().filter(i -> i.kind() == BuildInputs.Kind.FILE).forEach(i -> files.add(i.name()));
            // Прежнее содержимое неизвестно только у файлов, о которых ещё не знали: их судит время изменения.
            // Файл, который создала сама сборка, в новом worktree ещё не лежит. Второй вопрос покажет, меняет ли это план.
            var made = inputs.stream().filter(i -> i.kind() == BuildInputs.Kind.ENTRY).map(BuildInputs.Input::name)
                .filter(f -> "absent".equals(before.value(f)) && Files.exists(root.resolve(f))).toList();
            if (!made.isEmpty() || files.stream().anyMatch(f -> before.value(f) instanceof String was ? !was.equals(after.value(f)) : isFresh(root.resolve(f), started))
                || !before.names(sourceRoots).equals(after.names(sourceRoots))) {
                files.addAll(made);
                watched = files;
                earlier.add(asked);
                continue;
            }

            var same = earlier.stream().filter(a -> a.raw.equals(asked.raw)).map(Asked::before).toList();
            var names = new LinkedHashSet<>(List.of(after.names(sourceRoots)));
            var logic = new LinkedHashSet<>(List.of(after.logic(sourceRoots, included)));
            var any = new LinkedHashSet<String>();
            if (unknown != null)
                any.add(after.any(sourceRoots));
            for (var one : same) {
                names.add(one.names(sourceRoots));
                logic.add(one.logic(sourceRoots, included));
                if (unknown != null)
                    any.add(one.any(sourceRoots));
            }
            var expected = inputs.stream().map(input -> {
                var values = new LinkedHashSet<>(List.of(BuildInputs.value(input, root, hashes, environment)));
                for (var one : same)
                    if (input.kind() == BuildInputs.Kind.FILE && one.value(input.name()) instanceof String was)
                        values.add(was);
                    else if (input.kind() == BuildInputs.Kind.ENTRY && "absent".equals(one.value(input.name())))
                        values.add("absent");
                return new Expected(input, List.copyOf(values));
            }).toList();

            List<Plan.Unit> units = null;
            var refusal = builds.stream().map(b -> (String) b.get("missing")).filter(m -> m != null).findFirst().orElse(null);
            if (refusal == null)
                try {
                    units = Plan.of(asked.raw, root.toString()).units;
                    // Такой путь остался бы полным и в другом worktree показывал бы на этот.
                    if (!after.base.equals(root) && units.stream().anyMatch(u -> Stored.write(u).contains(after.base + "/")))
                        throw new Plan.Unsupported("the build uses files of the repository outside its own folder");
                } catch (Plan.Unsupported reason) {
                    refusal = reason.getMessage();
                }
            var fresh = new Known(outside, List.copyOf(names), List.copyOf(logic), List.copyOf(any), unknown, expected, included, sourceRoots, units, refusal);
            // Ошибка внутри модуля бывает и от сети: завтра ответ другой при тех же файлах.
            if (asked.raw.stream().anyMatch(r -> r.get("error") != null))
                return fresh;
            synchronized (known) {
                known.addFirst(fresh);
                if (known.size() > KEPT)
                    known.removeLast();
            }
            States.record(file(fresh), fresh);
            return fresh;
        }
        throw new Plan.Unsupported("the files of the build keep changing while Gradle reads them");
    }

    private static boolean isFresh(Path file, long since) {
        try {
            // Время файлов грубее часов.
            return Files.exists(file) && ((FileTime) Files.getAttribute(file, "unix:ctime")).toMillis() >= since - 20;
        } catch (IOException gone) {
            return true;
        }
    }

    /** Корень worktree. Вне git — сама папка сборки. */
    static Path base(Path root) {
        for (var folder = root; folder != null; folder = folder.getParent())
            if (Files.exists(folder.resolve(".git")))
                return folder;
        return root;
    }

    /** Один запуск Gradle. Ответы модулей складывает в {@code raw}, возвращает входы сборки. */
    private BuildInputs.Found run(Path root, List<String> gradle, Map<String, String> environment, List<Map<String, Object>> raw) throws IOException, InterruptedException {
        while (!turn.tryAcquire(100, TimeUnit.MILLISECONDS))
            Call.current().check();
        try {
            // Кэш конфигурации нужен ради записи входов: сам он здесь не сохраняется. С ним работают не все плагины, поэтому есть и второй путь.
            try {
                return BuildInputs.read(root, once(root, gradle, environment, List.of("--configuration-cache", "--configuration-cache-problems=warn"), raw));
            } catch (Failed first) {
                if (!first.getMessage().toLowerCase(java.util.Locale.ROOT).contains("configuration cache"))
                    throw first;
                Call.current().check();
                raw.clear();
                once(root, gradle, environment, List.of("--no-configuration-cache"), raw);
                // Причину пишем целиком в журнал: ею бывает и не сама сборка, а, например, недоступный ключ кэша.
                return new BuildInputs.Found(Set.of(), "the build does not work with the configuration cache: " + first.getMessage().lines().findFirst().orElse(""));
            }
        } finally {
            turn.release();
        }
    }

    /** Возвращает имя, под которым этот запуск записан в отчёте. */
    private String once(Path root, List<String> gradle, Map<String, String> environment, List<String> mode, List<Map<String, Object>> raw) throws IOException, InterruptedException {
        gradleRuns++;
        var answers = Files.createTempDirectory(cache, "plan-");
        try {
            var command = new ArrayList<>(program(root));
            command.addAll(gradle);
            command.addAll(mode);
            for (var script : scripts)
                command.addAll(List.of("--init-script", script.toString()));
            // Демон Gradle ради одного вопроса не нужен: он занял бы память надолго.
            command.addAll(List.of("--no-daemon", "--warning-mode=summary", "-Psfah.plan=" + answers, "--console=plain", "-q", "sfahPlan"));
            run(root, environment, command, 1800);
            try (var files = Files.list(answers)) {
                for (var file : files.sorted().toList())
                    raw.add(Json.object(Files.readString(file)));
            }
            return answers.getFileName().toString();
        } finally {
            delete(answers);
        }
    }

    /** Обёртка проекта, а без неё gradle из PATH. */
    static List<String> program(Path root) {
        var wrapper = root.resolve("gradlew");
        if (!Files.exists(wrapper))
            return List.of("gradle");
        return Files.isExecutable(wrapper) ? List.of(wrapper.toString()) : List.of("sh", wrapper.toString());
    }

    /** Файлы worktree относительно корня по алфавиту. Вне git список собирается обходом. */
    private static List<String> list(Path root) throws IOException, InterruptedException {
        try {
            return Arrays.stream(run(root, Map.of(), List.of("git", "ls-files", "-co", "--exclude-standard", "-z"), 60).split("\0"))
                .filter(f -> !f.isEmpty() && !f.startsWith("build/") && !f.startsWith(".gradle/") && !f.startsWith(".kotlin/")).sorted().distinct().toList();
        } catch (Failed outsideOfGit) {
            var found = new ArrayList<String>();
            Files.walkFileTree(root, new SimpleFileVisitor<>() {
                @Override
                public FileVisitResult preVisitDirectory(Path folder, BasicFileAttributes attributes) {
                    return Set.of("build", ".gradle", ".kotlin", ".git", "node_modules").contains(folder.getFileName().toString()) ? FileVisitResult.SKIP_SUBTREE : FileVisitResult.CONTINUE;
                }

                @Override
                public FileVisitResult visitFile(Path file, BasicFileAttributes attributes) {
                    found.add(root.relativize(file).toString());
                    return FileVisitResult.CONTINUE;
                }
            });
            return found.stream().sorted().toList();
        }
    }

    /** Скрытое от git: файлы и целые папки. Чего нет ни здесь, ни в списке файлов, того нет на диске. */
    private static Set<String> ignored(Path root) throws IOException, InterruptedException {
        try {
            return new HashSet<>(Arrays.stream(run(root, Map.of(), List.of("git", "ls-files", "-oi", "--exclude-standard", "--directory", "-z"), 60).split("\0"))
                .map(f -> f.endsWith("/") ? f.substring(0, f.length() - 1) : f).toList());
        } catch (Failed outsideOfGit) {
            return Set.of("build", ".gradle", ".kotlin");
        }
    }

    /** Программа вернула не ноль. */
    static final class Failed extends IOException {
        Failed(String message) {
            super(message);
        }
    }

    private static String run(Path folder, Map<String, String> environment, List<String> command, int seconds) throws IOException, InterruptedException {
        var errors = Files.createTempFile("sfah-kotlin", ".err");
        try {
            var builder = new ProcessBuilder(command).directory(folder.toFile()).redirectError(errors.toFile());
            if (!environment.isEmpty()) {
                builder.environment().clear();
                builder.environment().putAll(environment);
            }
            var process = builder.start();
            try (var cancelling = Call.current().onCancel(() -> kill(process))) {
                process.getOutputStream().close();
                var output = new String(process.getInputStream().readAllBytes(), StandardCharsets.UTF_8);
                if (!process.waitFor(seconds, TimeUnit.SECONDS))
                    throw new IOException(command.getFirst() + " did not finish in " + seconds + " s");
                Call.current().check();
                if (process.exitValue() != 0)
                    throw new Failed(Path.of(command.getFirst()).getFileName() + " failed: " + reason(Files.readString(errors)));
                return output;
            } catch (IOException | RuntimeException | InterruptedException error) {
                throw error;
            } catch (Exception impossible) {
                throw new IllegalStateException(impossible);
            } finally {
                kill(process);
            }
        } finally {
            Files.deleteIfExists(errors);
        }
    }

    /** Gradle запускает ещё одну JVM, и без потомков останавливать его нет смысла. */
    private static void kill(Process process) {
        if (!process.isAlive())
            return;
        process.descendants().forEach(ProcessHandle::destroyForcibly);
        process.destroyForcibly();
    }

    /** Одна строка из многословного отказа Gradle. */
    private static String reason(String errors) {
        var lines = errors.lines().map(String::strip).filter(l -> !l.isEmpty() && !l.startsWith("Picked up ")).toList();
        var mark = lines.indexOf("* What went wrong:");
        var from = mark < 0 ? 0 : mark + 1;
        return String.join(" ", lines.subList(Math.min(from, lines.size()), Math.min(from + 2, lines.size())));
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
