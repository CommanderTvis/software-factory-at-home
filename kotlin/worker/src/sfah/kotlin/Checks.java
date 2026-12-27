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
        /** Входы, которые записал Gradle, не сверяются. */
        INPUTS,
        /** Состояния с диска берутся без сверки с описанием. */
        DAMAGED,
        /** Первым ошибкам верят, даже если нетронутые файлы могли устареть. */
        HASTY,
        /** С плагинами компилятора частичной компиляции верят и тогда, когда правку видят другие файлы. Этим же меряется цена правила. */
        PLUGINS,
    }

    private static final int STATES_KEPT = 8, REDS_KEPT = 64, LOOKS_KEPT = 30_000;
    /** Как часто искать состояния, оставшиеся от завершившихся воркеров, мс. */
    private static final long ADOPT_PAUSE = 60_000;

    /** @param externals внешние файлы пути классов; {@code upstream} — видимая часть соседних модулей по порядку */
    record Inputs(Map<String, String> sources, String options, String externals, List<String> upstream) {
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
        /** Описание с диска, пока файлы с ним не сверены. */
        States.Entry unchecked;
        long bytes;
        int users;
        long used, touched;
        /** Из модуля уже убрано; папку удалит последний, кто им пользуется. */
        boolean gone;

        State(Module module) {
            this.module = module;
        }
    }

    /** Состояния одного модуля при одном компиляторе и одних настройках. */
    private static final class Module {
        final String name;
        final Map<String, State> states = new HashMap<>();
        final Map<String, Red> reds = new LinkedHashMap<>();
        final Object root = new Object();

        Module(String name) {
            this.name = name;
        }
    }

    /** @param incomplete это только первые ошибки, могут быть и другие */
    private record Red(List<Message> messages, boolean incomplete) {
    }

    private record Answer(State state, List<Message> messages, String how, boolean incomplete) {
        boolean red() {
            return state == null;
        }
    }

    /** @param reach null — разобрать объявления не удалось */
    private record Look(Shape shape, Reach.File reach) {
    }

    private final Set<Fault> faults;
    private final Hashes hashes = new Hashes();
    private final Projects projects;
    private final ExecutorService pool;
    private final Map<String, Compiler> compilers = new HashMap<>();
    private final Map<String, Module> modules = new ConcurrentHashMap<>();
    private final Map<String, Look> looks = new ConcurrentHashMap<>();
    private final Map<String, Boolean> generators = new ConcurrentHashMap<>();
    /** По хешу jar: регистрирует ли он плагин, который работает с файлами .kt. */
    private final Map<String, Boolean> plugins = new ConcurrentHashMap<>();
    private final Map<String, String> libraries = new ConcurrentHashMap<>();
    private final Map<String, Object> snapshotLocks = new ConcurrentHashMap<>();
    private final AtomicLong clock = new AtomicLong();
    private final States states;
    private final ExecutorService publisher = Executors.newSingleThreadExecutor(task -> {
        var thread = new Thread(task, "publish");
        thread.setDaemon(true);
        return thread;
    });
    private long adopted;
    private final Map<String, AtomicLong> counts = new ConcurrentHashMap<>();

    /**
     * @param format версия программы: с другой версией сохранённое не годится
     * @param limit  сколько байт могут занимать состояния на диске
     */
    Checks(Path cache, String format, List<Path> scripts, long limit, int cores, Set<Fault> faults) throws IOException {
        this.faults = faults;
        projects = new Projects(cache, format, scripts, hashes, faults);
        states = new States(cache, format, limit, faults.contains(Fault.DAMAGED), hashes);
        // Потоков больше, чем ядер: сколько из них компилирует, решает Turn, остальные ждут.
        // Компилятор рекурсивный, обычного стека ему мало на длинных выражениях.
        pool = Executors.newFixedThreadPool(cores * 4, task -> {
            var thread = new Thread(null, task, "check", 64L << 20);
            thread.setDaemon(true);
            return thread;
        });
    }

    /** Окружение, отмену и желаемую полноту ответа несёт {@link Call#current}. */
    Map<String, Object> check(Path given, List<String> gradle, boolean verbose) throws IOException, InterruptedException {
        var started = System.nanoTime();
        var root = given.toRealPath();
        adopt();
        var call = Call.current();
        var plan = projects.find(root, gradle, call.environment);
        var planned = System.nanoTime();
        var held = Collections.synchronizedList(new ArrayList<State>());
        var futures = new LinkedHashMap<String, CompletableFuture<Answer>>();
        try {
            for (var unit : plan.units) {
                var needs = unit.needs().stream().map(futures::get).toArray(CompletableFuture[]::new);
                futures.put(unit.path(), CompletableFuture.allOf(needs).thenApplyAsync(done -> {
                    call.enter();
                    return check(unit, root, futures, held);
                }, pool));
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
            held.forEach(this::release);
        }
    }

    private Map<String, Object> response(Path root, Map<String, CompletableFuture<Answer>> futures, boolean verbose, long started, long planned) {
        var output = new StringBuilder();
        int checked = 0, cached = 0, red = 0;
        boolean incremental = false, incomplete = false;
        for (var entry : futures.entrySet()) {
            var answer = entry.getValue().join();
            if (answer == null)
                continue;
            checked++;
            if (answer.how.equals("cache"))
                cached++;
            incremental |= answer.how.startsWith("partial");
            incomplete |= answer.incomplete;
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
        result.put("incomplete", incomplete);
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
        try {
            generate(unit, root);
            for (var attempt = 0; attempt < 3; attempt++) {
                var inputs = inputs(unit, root, upstream);
                var module = module(unit.path() + " " + Hashes.of(unit.compiler()) + " " + inputs.options);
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
        throw new Plan.Unsupported(unit.path() + ": the sources change faster than they are checked");
    }

    private Inputs inputs(Plan.Unit unit, Path root, Map<String, State> upstream) {
        var sources = new TreeMap<String, String>();
        for (var file : files(unit, root))
            if (hashes.file(root.resolve(file)) instanceof String hash)
                sources.put(file, hash);
        var options = new ArrayList<>(faults.contains(Fault.OPTIONS) ? List.of() : unit.args());
        for (var file : unit.plugins())
            options.add(external(unit, file));
        // Состояния живут неделями, а под тем же именем за это время может оказаться другой компилятор или JDK.
        for (var file : unit.compiler())
            options.add(external(unit, file));
        var jdk = unit.args().indexOf("-jdk-home");
        if (jdk >= 0)
            options.add(hashes.file(Path.of(unit.args().get(jdk + 1), "release")));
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
        throw new Plan.Unsupported(unit.path() + ": a folder or a missing file on the class path: " + file);
    }

    /** null — исходники изменились, пока шла компиляция: ответ относится неизвестно к чему. */
    private Answer answer(Plan.Unit unit, Path root, Map<String, State> upstream, Compiler compiler, Module module, Inputs inputs) throws IOException {
        var call = Call.current();
        var key = inputs.key();
        if (call.noCache) {
            forget(module, key);
            return full(unit, root, upstream, compiler, module, inputs, "full: asked to");
        }
        if (known(module, key) instanceof Answer answer)
            return answer;
        if (!call.hasty && isIncomplete(module, key))
            return confirm(unit, root, upstream, compiler, module, inputs);
        if (nearest(compiler, root, module, inputs) instanceof State base)
            return incremental(unit, root, upstream, compiler, module, inputs, base);
        // Первое состояние модуля собирает кто-то один, остальные потом берут его за основу.
        synchronized (module.root) {
            call.check();
            if (known(module, key) instanceof Answer answer)
                return answer;
            if (!(nearest(compiler, root, module, inputs) instanceof State base))
                return full(unit, root, upstream, compiler, module, inputs, "full: no state to start from");
            return incremental(unit, root, upstream, compiler, module, inputs, base);
        }
    }

    private Module module(String name) {
        return modules.computeIfAbsent(name, Module::new);
    }

    private Answer known(Module module, String key) {
        while (true) {
            State state;
            synchronized (module) {
                state = module.states.get(key);
                if (state == null) {
                    if (module.reds.get(key) instanceof Red red && (!red.incomplete || Call.current().hasty))
                        return new Answer(null, red.messages, "cache", red.incomplete);
                    return null;
                }
                hold(state);
            }
            if (isIntact(state))
                return new Answer(state, state.warnings, "cache", false);
            release(state);
        }
    }

    private static boolean isIncomplete(Module module, String key) {
        synchronized (module) {
            return module.reds.get(key) instanceof Red red && red.incomplete;
        }
    }

    private void forget(Module module, String key) {
        synchronized (module) {
            module.reds.remove(key);
            if (module.states.get(key) instanceof State state)
                drop(state);
        }
    }

    /** Состояние с диска сверяется с описанием один раз. Испорченное выбрасывается. */
    private boolean isIntact(State state) {
        synchronized (state) {
            if (state.unchecked == null)
                return true;
            if (states.intact(state.folder, state.unchecked)) {
                state.unchecked = null;
                return true;
            }
        }
        count("damaged");
        synchronized (state.module) {
            drop(state);
        }
        return false;
    }

    /** Вызывается под блокировкой модуля. */
    private void drop(State state) {
        if (state.gone)
            return;
        state.gone = true;
        state.module.states.remove(state.inputs.key(), state);
        if (state.users == 0)
            Projects.delete(state.folder);
    }

    /** Забирает состояния завершившихся воркеров. Прежний мог закончиться уже после запуска этого. */
    private synchronized void adopt() throws IOException {
        if (adopted != 0 && System.currentTimeMillis() - adopted < ADOPT_PAUSE)
            return;
        adopted = System.currentTimeMillis();
        for (var found : states.adopt()) {
            var entry = found.entry();
            var module = module(entry.module());
            var state = new State(module);
            state.folder = found.folder();
            state.inputs = entry.inputs();
            state.abi = entry.abi();
            state.warnings = entry.warnings();
            state.unchecked = new States.Entry(entry.format(), entry.module(), entry.inputs(), entry.abi(), entry.warnings(), Map.of(), Map.of(), entry.files(), entry.bytes());
            state.bytes = entry.bytes();
            state.used = found.used();
            remember(entry);
            synchronized (module) {
                if (states.isOld(found.used()) || module.states.putIfAbsent(state.inputs.key(), state) != null)
                    Projects.delete(state.folder);
            }
        }
        trim();
    }

    /** Удаляет старые состояния и давно не нужные, пока остальные не уместятся в предел. */
    private void trim() throws IOException {
        var room = states.room();
        var all = new ArrayList<State>();
        for (var module : modules.values())
            synchronized (module) {
                all.addAll(module.states.values());
            }
        all.sort(Comparator.comparingLong(s -> s.used));
        var taken = all.stream().mapToLong(s -> s.bytes).sum();
        for (var state : all)
            synchronized (state.module) {
                if (state.users == 0 && !state.gone && (taken > room || states.isOld(state.used))) {
                    drop(state);
                    taken -= state.bytes;
                }
            }
    }

    /** Самое близкое состояние с теми же настройками и библиотеками; его нельзя удалять, пока не вызван {@link #release}. */
    private State nearest(Compiler compiler, Path root, Module module, Inputs inputs) {
        while (true) {
            var found = closest(compiler, root, module, inputs);
            if (found == null)
                return null;
            if (isIntact(found)) {
                recall(found, inputs);
                return found;
            }
            release(found);
        }
    }

    /** Возвращает с диска разбор прежних исходников, если он вытеснен из памяти: самих исходников уже нет. */
    private void recall(State state, Inputs inputs) {
        var lost = state.inputs.sources.entrySet().stream().anyMatch(e -> !e.getValue().equals(inputs.sources.get(e.getKey())) && !looks.containsKey(e.getValue()));
        if (lost && States.read(state.folder) instanceof States.Entry entry)
            remember(entry);
    }

    private void remember(States.Entry entry) {
        entry.shapes().forEach((file, shape) -> looks.putIfAbsent(entry.inputs().sources().get(file), new Look(new Shape(shape), entry.reach().get(file))));
    }

    private State closest(Compiler compiler, Path root, Module module, Inputs inputs) {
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
        var folder = states.fresh();
        var kept = false;
        try {
            var changed = differ(base.inputs, inputs);
            var removed = removed(base.inputs, inputs);
            var sameUpstream = inputs.upstream.equals(base.inputs.upstream);
            var inside = sameUpstream && removed.isEmpty() && changed.stream().allMatch(f -> inside(compiler, root, f, base.inputs, inputs));
            // Частичная компиляция следит за тем, что читает сам компилятор, но не за тем, на что в других файлах смотрят плагины.
            if (!inside && !faults.contains(Fault.PLUGINS) && acting(unit))
                return full(unit, root, upstream, compiler, module, inputs, "full: a compiler plugin and an edit that other files can see");
            var started = System.nanoTime();
            copy(base.folder, folder);
            var copied = System.nanoTime();
            var outcome = compiler.compile(args(unit, root, upstream), root, paths(root, inputs.sources.keySet()), folder,
                new SourcesChanges.Known(files(root, changed), files(root, removed)), snapshots(unit, compiler, upstream));
            if (!same(unit, root, inputs))
                return null;
            var recompiled = outcome.recompiled();
            var times = " (copy " + (copied - started) / 1_000_000 + ", compiler " + (System.nanoTime() - copied) / 1_000_000 + " ms)";
            if (outcome.green() && (recompiled == null || recompiled.containsAll(changed))) {
                kept = true;
                return keep(compiler, root, module, inputs, folder, merge(base, inputs, outcome), "partial: " + (recompiled == null ? "all, " + outcome.rebuild() : recompiled.size()) + times);
            }
            // Компилятор останавливается на первом проходе с ошибками. Если правка целиком внутри тел функций, в других файлах ошибок быть не может.
            if (!outcome.green() && recompiled != null && !recompiled.isEmpty() && (inside || faults.contains(Fault.RED)))
                return red(module, inputs, outcome.messages(), "partial, with errors: " + recompiled.size() + times, false);
            if (!outcome.green() && recompiled != null && !recompiled.isEmpty() && sameUpstream && Call.current().hasty
                && first(unit, root, upstream, compiler, module, inputs, base, outcome) instanceof Answer answer)
                return answer;
        } finally {
            if (!kept)
                Projects.delete(folder);
            release(base);
        }
        return confirm(unit, root, upstream, compiler, module, inputs);
    }

    /**
     * Первые ошибки, если они точно настоящие. Полный список потребовал бы собрать весь модуль.
     * null — ручаться нельзя.
     */
    private Answer first(Plan.Unit unit, Path root, Map<String, State> upstream, Compiler compiler, Module module, Inputs inputs, State base, Compiler.Outcome outcome) throws IOException {
        if (faults.contains(Fault.HASTY))
            return red(module, inputs, outcome.messages(), "first errors", true);
        // Объявления, созданные плагином, по тексту не увидеть.
        if (unit.plugins().stream().anyMatch(this::declares) || inputs.sources.keySet().stream().anyMatch(f -> !f.endsWith(".kt")))
            return null;
        var changed = differ(base.inputs, inputs);
        Map<String, Reach.File> before = new HashMap<>(), now = new HashMap<>(), others = new TreeMap<>();
        for (var file : base.inputs.sources.keySet())
            if (!base.inputs.sources.get(file).equals(inputs.sources.get(file))) {
                if (!(looks.get(base.inputs.sources.get(file)) instanceof Look(var shape, var reach)) || reach == null)
                    return null;
                before.put(file, reach);
            }
        for (var file : inputs.sources.entrySet()) {
            if (look(compiler, root, file.getKey(), file.getValue()).reach instanceof Reach.File reach)
                (changed.contains(file.getKey()) ? now : others).put(file.getKey(), reach);
            else
                return null;
        }
        var needed = Reach.of(before, now, others);
        if (needed == null)
            return null;
        if (outcome.last().containsAll(needed))
            return red(module, inputs, outcome.messages(), "first errors: " + needed.size(), true);
        // Почти весь модуль быстрее собрать целиком: тогда и список будет полный.
        if (needed.size() > Math.max(1, inputs.sources.size() / 3))
            return null;
        var folder = states.fresh();
        var kept = false;
        try {
            copy(base.folder, folder);
            var again = compiler.compile(args(unit, root, upstream), root, paths(root, inputs.sources.keySet()), folder,
                new SourcesChanges.Known(files(root, needed), files(root, removed(base.inputs, inputs))), snapshots(unit, compiler, upstream));
            if (again.recompiled() == null || !same(unit, root, inputs))
                return null;
            if (again.green() && again.recompiled().containsAll(needed)) {
                kept = true;
                return keep(compiler, root, module, inputs, folder, merge(base, inputs, again), "partial: " + again.recompiled().size() + " on the second try");
            }
            return !again.green() && again.last().containsAll(needed) ? red(module, inputs, again.messages(), "first errors: " + needed.size(), true) : null;
        } finally {
            if (!kept)
                Projects.delete(folder);
        }
    }

    /** Умеет ли плагин добавлять объявления. Для этого он обязан назвать этот класс компилятора. */
    private boolean declares(String plugin) {
        return generators.computeIfAbsent(plugin + " " + hashes.file(Path.of(plugin)), k -> {
            try (var jar = new java.util.zip.ZipFile(plugin)) {
                for (var entry : Collections.list(jar.entries()))
                    if (entry.getName().endsWith(".class"))
                        try (var input = jar.getInputStream(entry)) {
                            if (new String(input.readAllBytes(), StandardCharsets.ISO_8859_1).contains("FirDeclarationGenerationExtension"))
                                return true;
                        }
                return false;
            } catch (IOException unreadable) {
                return true;
            }
        });
    }


    /** Работают ли в модуле плагины компилятора. Плагин скриптов Gradle подключает к каждому модулю, но он касается только .kts, а такие модули не принимаются. */
    private boolean acting(Plan.Unit unit) {
        return unit.plugins().stream().anyMatch(file -> plugins.computeIfAbsent(external(unit, file), hash -> registers(file)))
            || unit.args().stream().anyMatch(a -> a.startsWith("-Xplugin") || a.startsWith("-Xcompiler-plugin"));
    }

    private static boolean registers(String file) {
        try (var jar = new java.util.zip.ZipFile(file)) {
            for (var service : List.of("CompilerPluginRegistrar", "ComponentRegistrar")) {
                var entry = jar.getEntry("META-INF/services/org.jetbrains.kotlin.compiler.plugin." + service);
                if (entry == null)
                    continue;
                var names = new String(jar.getInputStream(entry).readAllBytes(), StandardCharsets.UTF_8).lines().map(l -> l.replaceAll("#.*", "").strip()).filter(l -> !l.isEmpty()).toList();
                if (!names.stream().allMatch(n -> n.startsWith("org.jetbrains.kotlin.scripting.compiler.plugin.")))
                    return true;
            }
            return false;
        } catch (IOException unreadable) {
            return true;
        }
    }

    /** Частичной компиляции верить нельзя: собираем модуль целиком, как стоковый компилятор. */
    private Answer confirm(Plan.Unit unit, Path root, Map<String, State> upstream, Compiler compiler, Module module, Inputs inputs) throws IOException {
        var folder = states.fresh();
        try {
            var outcome = compiler.compile(args(unit, root, upstream), root, paths(root, inputs.sources.keySet()), folder, null, null);
            if (!same(unit, root, inputs))
                return null;
            if (!outcome.green())
                return red(module, inputs, outcome.messages(), "full: errors", false);
        } finally {
            Projects.delete(folder);
        }
        return full(unit, root, upstream, compiler, module, inputs, "full: the partial one was wrong");
    }

    private Answer full(Plan.Unit unit, Path root, Map<String, State> upstream, Compiler compiler, Module module, Inputs inputs, String how) throws IOException {
        var folder = states.fresh();
        var kept = false;
        try {
            // Формы нужны следующим проверкам: с их помощью видно, кого заденет правка.
            inputs.sources.entrySet().parallelStream().forEach(e -> look(compiler, root, e.getKey(), e.getValue()));
            var outcome = compiler.compile(args(unit, root, upstream), root, paths(root, inputs.sources.keySet()), folder, null, snapshots(unit, compiler, upstream));
            if (!same(unit, root, inputs))
                return null;
            if (!outcome.green())
                return red(module, inputs, outcome.messages(), how, false);
            kept = true;
            return keep(compiler, root, module, inputs, folder, outcome.messages(), how);
        } finally {
            if (!kept)
                Projects.delete(folder);
        }
    }

    private boolean same(Plan.Unit unit, Path root, Inputs inputs) {
        var now = files(unit, root);
        return now.equals(inputs.sources.keySet()) && now.stream().allMatch(f -> inputs.sources.get(f).equals(hashes.file(root.resolve(f))));
    }

    private Answer red(Module module, Inputs inputs, List<Message> messages, String how, boolean incomplete) {
        synchronized (module) {
            module.reds.put(inputs.key(), new Red(messages, incomplete));
            if (module.reds.size() > REDS_KEPT)
                module.reds.remove(module.reds.keySet().iterator().next());
        }
        return new Answer(null, messages, how, incomplete);
    }

    private Answer keep(Compiler compiler, Path root, Module module, Inputs inputs, Path folder, List<Message> messages, String how) throws IOException {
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
                return new Answer(first, first.warnings, how, false);
            }
            hold(state);
            // Второй раз — пока состояние записывается.
            hold(state);
            module.states.put(inputs.key(), state);
            while (module.states.size() > STATES_KEPT) {
                var oldest = module.states.entrySet().stream().filter(e -> e.getValue().users == 0).min(Comparator.comparingLong(e -> e.getValue().used));
                if (oldest.isEmpty())
                    break;
                drop(oldest.get().getValue());
            }
        }
        publisher.execute(() -> publish(state));
        return new Answer(state, messages, how, false);
    }

    /** Ответ этого не ждёт. Не записанное состояние служит, пока жив воркер. */
    private void publish(State state) {
        try {
            var shapes = new TreeMap<String, String>();
            var reach = new TreeMap<String, Reach.File>();
            state.inputs.sources.forEach((file, hash) -> {
                if (looks.get(hash) instanceof Look look) {
                    shapes.put(file, look.shape.outside());
                    if (look.reach != null)
                        reach.put(file, look.reach);
                }
            });
            state.bytes = states.publish(state.folder, state.module.name, state.inputs, state.abi, state.warnings, shapes, reach);
        } catch (IOException | RuntimeException error) {
            System.err.println("the state was not written: " + error);
        } finally {
            release(state);
        }
        try {
            trim();
        } catch (IOException | RuntimeException error) {
            System.err.println("old states were not removed: " + error);
        }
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
        return old.sources.get(file) instanceof String hash && looks.get(hash) instanceof Look before
            && before.shape.equals(look(compiler, root, file, now.sources.get(file)).shape);
    }

    private Look look(Compiler compiler, Path root, String file, String hash) {
        if (looks.get(hash) instanceof Look ready)
            return ready;
        try {
            var bytes = Files.readAllBytes(root.resolve(file));
            var text = new String(bytes, StandardCharsets.UTF_8);
            Reach.File reach = null;
            try {
                reach = Reach.of(compiler.lexer, text);
            } catch (RuntimeException unclear) {
                // Без объявлений первым ошибкам не верим, остальное работает.
            }
            var look = new Look(Shape.of(compiler.lexer, text), reach);
            // Файл мог измениться после подсчёта хеша: тогда форма не от того содержимого.
            if (Hashes.bytes(bytes).equals(hash)) {
                if (looks.size() > LOOKS_KEPT)
                    looks.clear();
                looks.put(hash, look);
            }
            return look;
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
            synchronized (snapshotLocks.computeIfAbsent(name, n -> new Object())) {
                var file = states.snapshot(name);
                if (file == null) {
                    file = states.snapshotTarget(name);
                    compiler.snapshot(Path.of(entry), file);
                    states.snapshotDone(name);
                }
                result.add(file);
            }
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
                throw new Compiler.Broken("the compiler did not load: " + error);
            }
        }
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

    /** Вызывается под блокировкой модуля. */
    private void hold(State state) {
        state.users++;
        state.used = clock.updateAndGet(last -> Math.max(last + 1, System.currentTimeMillis()));
        if (state.used - state.touched > 60_000) {
            state.touched = state.used;
            states.touch(state.folder);
        }
    }

    private void release(State state) {
        synchronized (state.module) {
            state.users--;
            if (state.gone && state.users == 0)
                Projects.delete(state.folder);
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

    /** Отдаёт то, что можно собрать заново, если сейчас ничего не проверяется: прогретый компилятор и разбор исходников. */
    void shed() {
        synchronized (compilers) {
            compilers.clear();
        }
        looks.clear();
        System.gc();
    }

    /** Имена полей — те, что ждёт демон. Сам размер процесса меряет он. */
    Map<String, Object> stats() {
        var runtime = Runtime.getRuntime();
        var checks = new TreeMap<String, Object>();
        counts.forEach((how, count) -> checks.put(how, count.get()));
        var hits = counts.get("cache") instanceof AtomicLong count ? count.get() : 0;
        var all = counts.entrySet().stream().filter(e -> !e.getKey().equals("damaged")).mapToLong(e -> e.getValue().get()).sum();
        var result = new LinkedHashMap<String, Object>();
        result.put("busyCores", (double) Turn.running());
        result.put("waitingProjects", Turn.waiting());
        result.put("managedBytes", runtime.totalMemory() - runtime.freeMemory());
        result.put("committedBytes", runtime.totalMemory());
        result.put("resultHits", hits);
        result.put("resultMisses", all - hits);
        result.put("roots", modules.values().stream().mapToInt(m -> {
            synchronized (m) {
                return m.states.size();
            }
        }).sum());
        result.put("compilers", compilers.size());
        result.put("gradleRuns", projects.gradleRuns);
        result.put("checks", checks);
        return result;
    }
}
