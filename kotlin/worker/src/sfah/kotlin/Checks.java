package sfah.kotlin;

import org.jetbrains.kotlin.buildtools.api.SourcesChanges;
import sfah.kotlin.Compiler.Message;

import java.io.File;
import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.CompletionException;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicLong;

/**
 * Проверяет модули worktree. Для каждого модуля хранит несколько состояний: классы и данные частичной компиляции, адресованные
 * содержимым исходников, настройками и видимой частью зависимостей. Чужое состояние копируется, а компилируются только отличия.
 */
final class Checks {
    /** Нарочно вносимые ошибки: ими проверяется, что сверка со стоковым компилятором их находит. */
    enum Fault {
        /** Настройки компилятора не входят в ключ. */
        OPTIONS,
        /** Изменения в соседних модулях не входят в ключ. */
        UPSTREAM,
        /** Предупреждения перекомпилированного файла остаются прежними. */
        WARNINGS,
        /** Ошибки частичной компиляции отдаются без полной проверки. */
        RED,
        /** Библиотеку подменили под тем же именем, а компилятор держит открытой прежнюю. */
        LIBRARY,
    }

    private static final int STATES_KEPT = 8, REDS_KEPT = 64, SHAPES_KEPT = 100_000;

    /** @param externals внешние файлы пути классов; {@code upstream} — видимая часть соседних модулей по порядку */
    private record Inputs(Map<String, String> sources, String options, String externals, List<String> upstream) {
        String key() {
            var parts = new ArrayList<>(List.of(options, externals));
            parts.addAll(upstream);
            parts.add("");
            sources.forEach((file, hash) -> {
                parts.add(file);
                parts.add(hash);
            });
            return Hashes.of(parts);
        }
    }

    private static final class State {
        final Module module;
        Path folder;
        Inputs inputs;
        /** Содержимое снимка классов: пока он тот же, зависящие модули ничего не заметят. */
        String abi;
        List<Message> warnings;
        int users;
        long used;

        State(Module module) {
            this.module = module;
        }
    }

    /** Состояния одного модуля при одном компиляторе. */
    private static final class Module {
        final Map<String, State> states = new HashMap<>();
        final Map<String, List<Message>> reds = new LinkedHashMap<>();
        final Object root = new Object();
    }

    private record Answer(State state, List<Message> messages, String how) {
        boolean red() {
            return state == null;
        }
    }

    private final Path cache;
    private final Set<Fault> faults;
    private final Hashes hashes = new Hashes();
    private final Projects projects;
    private final ExecutorService pool;
    private final Map<String, Compiler> compilers = new HashMap<>();
    private final Map<String, Module> modules = new ConcurrentHashMap<>();
    private final Map<String, Shape> shapes = new ConcurrentHashMap<>();
    private final Map<String, String> libraries = new ConcurrentHashMap<>();
    private final Map<String, Object> snapshotLocks = new ConcurrentHashMap<>();
    private final AtomicLong folders = new AtomicLong(), clock = new AtomicLong();
    private final Map<String, AtomicLong> counts = new ConcurrentHashMap<>();

    Checks(Path cache, Path script, int cores, Set<Fault> faults) throws IOException {
        this.cache = cache;
        this.faults = faults;
        projects = new Projects(cache, script, hashes);
        Files.createDirectories(cache.resolve("snapshots"));
        Files.createDirectories(cache.resolve("states"));
        // Компилятор рекурсивный, обычного стека ему мало на длинных выражениях.
        pool = Executors.newFixedThreadPool(cores, task -> {
            var thread = new Thread(null, task, "check", 64L << 20);
            thread.setDaemon(true);
            return thread;
        });
    }

    Map<String, Object> check(Path given, List<String> gradle, String javaHome, boolean verbose) throws IOException, InterruptedException {
        var started = System.nanoTime();
        var root = given.toRealPath();
        var plan = projects.find(root, gradle, javaHome);
        var planned = System.nanoTime();
        var held = Collections.synchronizedList(new ArrayList<State>());
        var futures = new LinkedHashMap<String, CompletableFuture<Answer>>();
        try {
            for (var unit : plan.units) {
                var needs = unit.needs().stream().map(futures::get).toArray(CompletableFuture[]::new);
                futures.put(unit.path(), CompletableFuture.allOf(needs).thenApplyAsync(done -> check(unit, root, futures, held), pool));
            }
            CompletableFuture.allOf(futures.values().toArray(CompletableFuture[]::new)).join();
            return response(root, futures, verbose, started, planned);
        } catch (CompletionException error) {
            // Пока хоть один модуль компилируется, его зависимости удалять нельзя.
            futures.values().forEach(f -> f.handle((a, e) -> null).join());
            if (error.getCause() instanceof RuntimeException cause)
                throw cause;
            throw error;
        } finally {
            held.forEach(Checks::release);
        }
    }

    private Map<String, Object> response(Path root, Map<String, CompletableFuture<Answer>> futures, boolean verbose, long started, long planned) {
        var output = new StringBuilder();
        int checked = 0, cached = 0, red = 0;
        var incremental = false;
        for (var entry : futures.entrySet()) {
            var answer = entry.getValue().join();
            if (answer == null)
                continue;
            checked++;
            if (answer.how.equals("кэш"))
                cached++;
            incremental |= answer.how.startsWith("частично");
            if (answer.red())
                red++;
            for (var message : answer.messages)
                output.append(message.render(root)).append('\n');
            if (verbose)
                output.append("# ").append(entry.getKey()).append(": ").append(answer.how).append('\n');
        }
        var result = new LinkedHashMap<String, Object>();
        result.put("exitCode", red > 0 ? 1 : 0);
        result.put("output", output.toString());
        result.put("fromCache", cached == checked);
        result.put("projects", checked);
        result.put("cachedProjects", cached);
        result.put("incremental", incremental);
        result.put("milliseconds", (System.nanoTime() - started) / 1e6);
        result.put("planMilliseconds", (planned - started) / 1e6);
        return result;
    }

    /** null — модуль не проверен, потому что красный тот, от которого он зависит. Gradle поступает так же. */
    private Answer check(Plan.Unit unit, Path root, Map<String, CompletableFuture<Answer>> done, List<State> held) {
        var upstream = new HashMap<String, State>();
        for (var need : unit.needs()) {
            var answer = done.get(need).join();
            if (answer == null || answer.red())
                return null;
            upstream.put(need, answer.state);
        }
        var module = modules.computeIfAbsent(unit.path() + " " + Hashes.of(unit.compiler()), k -> new Module());
        try {
            generate(unit, root);
            for (var attempt = 0; attempt < 3; attempt++) {
                var inputs = inputs(unit, root, upstream);
                // Только после inputs: там выясняется, годится ли прежний компилятор.
                var answer = answer(unit, root, upstream, compiler(unit), module, inputs);
                if (answer != null) {
                    if (!answer.red())
                        held.add(answer.state);
                    count(answer.how);
                    return answer;
                }
            }
        } catch (IOException error) {
            throw new UncheckedIOException(error);
        }
        throw new Plan.Unsupported(unit.path() + ": исходники меняются быстрее, чем идёт проверка");
    }

    private Inputs inputs(Plan.Unit unit, Path root, Map<String, State> upstream) {
        var sources = new TreeMap<String, String>();
        for (var file : files(unit, root))
            if (hashes.file(root.resolve(file)) instanceof String hash)
                sources.put(file, hash);
        var options = new ArrayList<>(faults.contains(Fault.OPTIONS) ? List.of() : unit.args());
        for (var file : unit.plugins())
            options.add(external(unit, file));
        options.addAll(unit.friends());
        var externals = new ArrayList<String>();
        var near = new ArrayList<String>();
        for (var entry : unit.entries()) {
            if (entry.startsWith("unit:")) {
                externals.add(entry);
                near.add(faults.contains(Fault.UPSTREAM) ? "" : upstream.get(entry.substring(5)).abi);
            } else {
                externals.add(external(unit, entry));
            }
        }
        return new Inputs(sources, Hashes.of(options), Hashes.of(externals), near);
    }

    private static Set<String> files(Plan.Unit unit, Path root) {
        var files = Plan.sources(unit.roots(), root);
        files.addAll(unit.generated().keySet());
        return files;
    }

    /** Кладёт созданные сборкой исходники туда же, куда их положил бы Gradle: в новом worktree их ещё нет. */
    private static void generate(Plan.Unit unit, Path root) throws IOException {
        for (var file : unit.generated().entrySet()) {
            var path = root.resolve(file.getKey());
            var text = file.getValue().getBytes(StandardCharsets.UTF_8);
            if (Files.exists(path) && java.util.Arrays.equals(Files.readAllBytes(path), text))
                continue;
            Files.createDirectories(path.getParent());
            Files.write(path, text);
        }
    }

    private String external(Plan.Unit unit, String file) {
        if (hashes.file(Path.of(file)) instanceof String hash) {
            // Компилятор держит jar открытыми по имени. Если под тем же именем лежит другое содержимое, нужен новый компилятор.
            if (libraries.put(file, hash) instanceof String old && !old.equals(hash) && !faults.contains(Fault.LIBRARY))
                synchronized (compilers) {
                    compilers.clear();
                }
            return hash;
        }
        throw new Plan.Unsupported(unit.path() + ": на пути классов папка или пропавший файл " + file);
    }

    /** null — исходники изменились, пока шла компиляция: ответ относится неизвестно к чему. */
    private Answer answer(Plan.Unit unit, Path root, Map<String, State> upstream, Compiler compiler, Module module, Inputs inputs) throws IOException {
        var key = inputs.key();
        if (known(module, key) instanceof Answer answer)
            return answer;
        if (nearest(compiler, root, module, inputs) instanceof State base)
            return incremental(unit, root, upstream, compiler, module, inputs, base);
        // Первое состояние модуля собирает кто-то один, остальные потом берут его за основу.
        synchronized (module.root) {
            if (known(module, key) instanceof Answer answer)
                return answer;
            if (!(nearest(compiler, root, module, inputs) instanceof State base))
                return full(unit, root, upstream, compiler, module, inputs, "полностью: нет близкого состояния");
            return incremental(unit, root, upstream, compiler, module, inputs, base);
        }
    }

    private Answer known(Module module, String key) {
        synchronized (module) {
            if (module.states.get(key) instanceof State state) {
                hold(state);
                return new Answer(state, state.warnings, "кэш");
            }
            if (module.reds.get(key) instanceof List<Message> messages)
                return new Answer(null, messages, "кэш");
            return null;
        }
    }

    /** Самое близкое состояние с теми же настройками и библиотеками; его нельзя удалять, пока не вызван {@link #release}. */
    private State nearest(Compiler compiler, Path root, Module module, Inputs inputs) {
        synchronized (module) {
            State best = null;
            var least = Math.max(1, inputs.sources.size() / 2) + 1;
            var bestVisible = Integer.MAX_VALUE;
            for (var state : module.states.values()) {
                if (!state.inputs.options.equals(inputs.options) || !state.inputs.externals.equals(inputs.externals))
                    continue;
                var changed = differ(state.inputs, inputs);
                var count = changed.size() + removed(state.inputs, inputs).size();
                if (count > least || count == least && best == null)
                    continue;
                // При равном числе файлов лучше основа, от которой правка отличается только внутри функций: её ошибкам можно верить сразу.
                var visible = (int) changed.stream().filter(f -> !inside(compiler, root, f, state.inputs, inputs)).count() + (state.inputs.upstream.equals(inputs.upstream) ? 0 : 1);
                if (count < least || visible < bestVisible || visible == bestVisible && state.used > best.used) {
                    best = state;
                    least = count;
                    bestVisible = visible;
                }
            }
            if (best != null)
                hold(best);
            return best;
        }
    }

    private static List<String> differ(Inputs old, Inputs now) {
        return now.sources.entrySet().stream().filter(e -> !e.getValue().equals(old.sources.get(e.getKey()))).map(Map.Entry::getKey).toList();
    }

    private static List<String> removed(Inputs old, Inputs now) {
        return old.sources.keySet().stream().filter(f -> !now.sources.containsKey(f)).toList();
    }

    private Answer incremental(Plan.Unit unit, Path root, Map<String, State> upstream, Compiler compiler, Module module, Inputs inputs, State base) throws IOException {
        var folder = folder();
        var kept = false;
        try {
            var changed = differ(base.inputs, inputs);
            var removed = removed(base.inputs, inputs);
            var sameUpstream = inputs.upstream.equals(base.inputs.upstream);
            var inside = sameUpstream && removed.isEmpty() && changed.stream().allMatch(f -> inside(compiler, root, f, base.inputs, inputs));
            var started = System.nanoTime();
            copy(base.folder, folder);
            var copied = System.nanoTime();
            var outcome = compiler.compile(args(unit, root, upstream), root, paths(root, inputs.sources.keySet()), folder,
                new SourcesChanges.Known(files(root, changed), files(root, removed)), snapshots(unit, compiler, upstream));
            if (!same(unit, root, inputs))
                return null;
            var recompiled = outcome.recompiled();
            var times = " (копия " + (copied - started) / 1_000_000 + ", компилятор " + (System.nanoTime() - copied) / 1_000_000 + " мс)";
            if (outcome.green() && (recompiled == null || recompiled.containsAll(changed))) {
                kept = true;
                return keep(compiler, module, inputs, folder, merge(base, inputs, outcome), "частично: " + (recompiled == null ? "всё, " + outcome.rebuild() : recompiled.size()) + times);
            }
            // Компилятор останавливается на первом проходе с ошибками. Если правка целиком внутри тел функций, в других файлах ошибок быть не может.
            if (!outcome.green() && recompiled != null && !recompiled.isEmpty() && (inside || faults.contains(Fault.RED)))
                return red(module, inputs, outcome.messages(), "частично, с ошибками: " + recompiled.size() + times);
        } finally {
            if (!kept)
                Projects.delete(folder);
            release(base);
        }
        return confirm(unit, root, upstream, compiler, module, inputs);
    }

    /** Частичной компиляции верить нельзя: собираем модуль целиком, как стоковый компилятор. */
    private Answer confirm(Plan.Unit unit, Path root, Map<String, State> upstream, Compiler compiler, Module module, Inputs inputs) throws IOException {
        var folder = folder();
        try {
            var outcome = compiler.compile(args(unit, root, upstream), root, paths(root, inputs.sources.keySet()), folder, null, null);
            if (!same(unit, root, inputs))
                return null;
            if (!outcome.green())
                return red(module, inputs, outcome.messages(), "полностью: ошибки");
        } finally {
            Projects.delete(folder);
        }
        return full(unit, root, upstream, compiler, module, inputs, "полностью: частичная ошиблась");
    }

    private Answer full(Plan.Unit unit, Path root, Map<String, State> upstream, Compiler compiler, Module module, Inputs inputs, String how) throws IOException {
        var folder = folder();
        var kept = false;
        try {
            // Формы нужны следующим проверкам: с их помощью видно, кого заденет правка.
            inputs.sources.entrySet().parallelStream().forEach(e -> shape(compiler, root, e.getKey(), e.getValue()));
            var outcome = compiler.compile(args(unit, root, upstream), root, paths(root, inputs.sources.keySet()), folder, null, snapshots(unit, compiler, upstream));
            if (!same(unit, root, inputs))
                return null;
            if (!outcome.green())
                return red(module, inputs, outcome.messages(), how);
            kept = true;
            return keep(compiler, module, inputs, folder, outcome.messages(), how);
        } finally {
            if (!kept)
                Projects.delete(folder);
        }
    }

    private boolean same(Plan.Unit unit, Path root, Inputs inputs) {
        var now = files(unit, root);
        return now.equals(inputs.sources.keySet()) && now.stream().allMatch(f -> inputs.sources.get(f).equals(hashes.file(root.resolve(f))));
    }

    private Answer red(Module module, Inputs inputs, List<Message> messages, String how) {
        synchronized (module) {
            module.reds.put(inputs.key(), messages);
            if (module.reds.size() > REDS_KEPT)
                module.reds.remove(module.reds.keySet().iterator().next());
        }
        return new Answer(null, messages, how);
    }

    private Answer keep(Compiler compiler, Module module, Inputs inputs, Path folder, List<Message> messages, String how) throws IOException {
        var state = new State(module);
        state.folder = folder;
        state.inputs = inputs;
        state.warnings = messages;
        Files.createDirectories(folder.resolve("classes"));
        compiler.snapshot(folder.resolve("classes"), folder.resolve("abi"));
        state.abi = hashes.file(folder.resolve("abi"));
        synchronized (module) {
            // Тот же ключ мог успеть посчитать другой запрос: тогда наша копия лишняя.
            if (module.states.get(inputs.key()) instanceof State first) {
                hold(first);
                Projects.delete(folder);
                return new Answer(first, first.warnings, how);
            }
            hold(state);
            module.states.put(inputs.key(), state);
            while (module.states.size() > STATES_KEPT) {
                var oldest = module.states.entrySet().stream().filter(e -> e.getValue().users == 0).min(Comparator.comparingLong(e -> e.getValue().used));
                if (oldest.isEmpty())
                    break;
                module.states.remove(oldest.get().getKey());
                Projects.delete(oldest.get().getValue().folder);
            }
        }
        return new Answer(state, messages, how);
    }

    /** Предупреждения нетронутых файлов берём у основы: стоковая частичная сборка их просто теряет. */
    private List<Message> merge(State base, Inputs inputs, Compiler.Outcome outcome) {
        if (outcome.recompiled() == null)
            return outcome.messages();
        var result = new ArrayList<Message>();
        var stale = faults.contains(Fault.WARNINGS);
        for (var message : base.warnings)
            if (message.path() == null ? outcome.recompiled().isEmpty() : inputs.sources.containsKey(message.path()) && (stale || !outcome.recompiled().contains(message.path())))
                result.add(message);
        if (!stale)
            result.addAll(outcome.messages());
        result.sort(Comparator.comparing((Message m) -> m.path() == null ? "" : m.path()).thenComparingInt(Message::line).thenComparingInt(Message::column));
        return result;
    }

    /** Правка файла целиком внутри тел функций. */
    private boolean inside(Compiler compiler, Path root, String file, Inputs old, Inputs now) {
        return old.sources.get(file) instanceof String hash && shapes.get(hash) instanceof Shape before && before.equals(shape(compiler, root, file, now.sources.get(file)));
    }

    private Shape shape(Compiler compiler, Path root, String file, String hash) {
        if (shapes.get(hash) instanceof Shape ready)
            return ready;
        try {
            var bytes = Files.readAllBytes(root.resolve(file));
            var shape = Shape.of(compiler.lexer, new String(bytes, StandardCharsets.UTF_8));
            // Файл мог измениться после подсчёта хеша: тогда форма не от того содержимого.
            if (Hashes.bytes(bytes).equals(hash)) {
                if (shapes.size() > SHAPES_KEPT)
                    shapes.clear();
                shapes.put(hash, shape);
            }
            return shape;
        } catch (IOException error) {
            throw new UncheckedIOException(error);
        }
    }

    private static List<String> args(Plan.Unit unit, Path root, Map<String, State> upstream) {
        var args = new ArrayList<>(unit.args());
        args.add("-classpath");
        args.add(String.join(File.pathSeparator, unit.entries().stream().map(e -> e.startsWith("unit:") ? classes(upstream, e.substring(5)) : e).toList()));
        if (!unit.friends().isEmpty())
            args.add("-Xfriend-paths=" + String.join(",", unit.friends().stream().map(f -> classes(upstream, f)).toList()));
        if (!unit.plugins().isEmpty())
            args.add("-Xplugin=" + String.join(",", unit.plugins()));
        return args;
    }

    private static String classes(Map<String, State> upstream, String unit) {
        return upstream.get(unit).folder.resolve("classes").toString();
    }

    private List<Path> snapshots(Plan.Unit unit, Compiler compiler, Map<String, State> upstream) throws IOException {
        var result = new ArrayList<Path>();
        for (var entry : unit.entries()) {
            if (entry.startsWith("unit:")) {
                result.add(upstream.get(entry.substring(5)).folder.resolve("abi"));
                continue;
            }
            var name = Hashes.of(external(unit, entry), Hashes.of(unit.compiler()));
            var file = cache.resolve("snapshots").resolve(name);
            if (!Files.exists(file))
                synchronized (snapshotLocks.computeIfAbsent(name, n -> new Object())) {
                    if (!Files.exists(file))
                        compiler.snapshot(Path.of(entry), file);
                }
            result.add(file);
        }
        return result;
    }

    private Compiler compiler(Plan.Unit unit) {
        var key = Hashes.of(unit.compiler());
        synchronized (compilers) {
            if (compilers.get(key) instanceof Compiler ready)
                return ready;
            try {
                var fresh = new Compiler(unit.compiler());
                compilers.put(key, fresh);
                return fresh;
            } catch (IOException | ReflectiveOperationException error) {
                throw new Compiler.Broken("компилятор не загрузился: " + error);
            }
        }
    }

    private Path folder() throws IOException {
        return Files.createDirectory(cache.resolve("states").resolve(Long.toString(folders.incrementAndGet())));
    }

    private static void copy(Path from, Path to) throws IOException {
        try (var files = Files.walk(from)) {
            for (var file : files.toList()) {
                var target = to.resolve(from.relativize(file).toString());
                if (Files.isDirectory(file))
                    Files.createDirectories(target);
                else
                    Files.copy(file, target);
            }
        }
    }

    private void hold(State state) {
        state.users++;
        state.used = clock.incrementAndGet();
    }

    private static void release(State state) {
        synchronized (state.module) {
            state.users--;
        }
    }

    private static List<Path> paths(Path root, Iterable<String> files) {
        var result = new ArrayList<Path>();
        files.forEach(f -> result.add(root.resolve(f)));
        return result;
    }

    private static List<File> files(Path root, Iterable<String> files) {
        return paths(root, files).stream().map(Path::toFile).toList();
    }

    private void count(String how) {
        counts.computeIfAbsent(how.replaceAll("[:,].*", ""), k -> new AtomicLong()).incrementAndGet();
    }

    Map<String, Object> stats() {
        var runtime = Runtime.getRuntime();
        var result = new LinkedHashMap<String, Object>();
        result.put("managedBytes", runtime.totalMemory() - runtime.freeMemory());
        result.put("committedBytes", runtime.totalMemory());
        result.put("roots", modules.values().stream().mapToInt(m -> m.states.size()).sum());
        result.put("compilers", compilers.size());
        result.put("gradleRuns", projects.gradleRuns);
        var checks = new TreeMap<String, Object>();
        counts.forEach((how, count) -> checks.put(how, count.get()));
        result.put("checks", checks);
        return result;
    }
}
