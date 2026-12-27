package sfah.kotlin;

import org.jetbrains.kotlin.buildtools.api.BaseCompilationOperation;
import org.jetbrains.kotlin.buildtools.api.BaseIncrementalCompilationConfiguration;
import org.jetbrains.kotlin.buildtools.api.CompilationResult;
import org.jetbrains.kotlin.buildtools.api.CompilerMessageRenderer;
import org.jetbrains.kotlin.buildtools.api.KotlinLogger;
import org.jetbrains.kotlin.buildtools.api.KotlinToolchains;
import org.jetbrains.kotlin.buildtools.api.SharedApiClassesClassLoader;
import org.jetbrains.kotlin.buildtools.api.SourcesChanges;
import org.jetbrains.kotlin.buildtools.api.jvm.JvmPlatformToolchain;
import org.jetbrains.kotlin.buildtools.api.jvm.JvmSnapshotBasedIncrementalCompilationConfiguration;
import org.jetbrains.kotlin.buildtools.api.jvm.operations.JvmCompilationOperation;

import java.io.IOException;
import java.net.URL;
import java.net.URLClassLoader;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Set;
import java.util.concurrent.atomic.AtomicLong;

/**
 * Один компилятор в этом процессе, вызывается через открытый Build Tools API. Сессия не закрывается, пока жив воркер:
 * вместе с ней живут прогретый код, открытые jar библиотек и загруженные плагины компилятора.
 */
final class Compiler {
    /** @param path путь относительно корня worktree; null — сообщение без места */
    record Message(boolean error, String path, int line, int column, String text) {
        /** Так же строку печатает плагин Gradle. */
        String render(Path root) {
            var head = error ? "e: " : "w: ";
            if (path == null)
                return head + text;
            return head + "file://" + (path.startsWith("/") ? path : root + "/" + path) + ":" + line + ":" + column + " " + text;
        }
    }

    /**
     * @param messages    сообщения по порядку, для частичной компиляции — от последнего прохода каждого файла
     * @param recompiled  какие файлы компилировались; null — все
     * @param last        файлы последнего прохода: у красной сборки все ошибки оттуда
     * @param rebuild     частичная компиляция не удалась, компилятор сам пересобрал всё; здесь причина
     */
    record Outcome(CompilationResult result, List<Message> messages, Set<String> recompiled, Set<String> last, String rebuild) {
        boolean green() {
            return result == CompilationResult.COMPILATION_SUCCESS;
        }
    }

    /** Сбой компилятора, а не ошибка в исходниках. Вызывающий запускает Gradle. */
    static final class Broken extends RuntimeException {
        Broken(String reason) {
            super(reason);
        }
    }

    private final KotlinToolchains toolchains;
    private final JvmPlatformToolchain jvm;
    private final KotlinToolchains.BuildSession session;
    final Shape.Lexer lexer;
    final AtomicLong compilations = new AtomicLong();

    Compiler(List<String> classpath) throws IOException, ReflectiveOperationException {
        var urls = new URL[classpath.size()];
        for (var i = 0; i < urls.length; i++)
            urls[i] = Path.of(classpath.get(i)).toUri().toURL();
        var loader = new URLClassLoader(urls, SharedApiClassesClassLoader.newInstance());
        toolchains = KotlinToolchains.loadImplementation(loader);
        // До 2.4 сообщения приходят другим путём и модуль без предупреждений всё же проходил, а частичная компиляция 2.3 с нашими настройками
        // ходит по кругу и затирает классы чужих файлов.
        var version = toolchains.getCompilerVersion().split("[.-]");
        if (Integer.parseInt(version[0]) == 2 && Integer.parseInt(version[1]) < 4 || Integer.parseInt(version[0]) < 2)
            throw new Broken("Kotlin " + toolchains.getCompilerVersion() + ", and 2.4 or newer is needed");
        jvm = JvmPlatformToolchain.from(toolchains);
        session = toolchains.createBuildSession();
        lexer = new Shape.Lexer(loader);
    }

    /** Что в папке классов или в jar видно тем, кто от них зависит. По этому компилятор решает, что пересобрать. */
    void snapshot(Path entry, Path target) throws IOException {
        Files.deleteIfExists(target);
        var operation = jvm.classpathSnapshottingOperationBuilder(entry).build();
        var temp = Files.createTempFile(target.getParent(), "snapshot", ".tmp");
        session.executeOperation(operation, toolchains.createInProcessExecutionPolicy(), new Log()).saveSnapshot(temp);
        Files.move(temp, target, java.nio.file.StandardCopyOption.ATOMIC_MOVE);
    }

    /**
     * @param state     папка с classes и ic; для частичной компиляции там уже лежит копия прежнего состояния
     * @param changes   null — собрать всё
     * @param snapshots снимки пути классов; null — состояние для следующих проверок не нужно
     */
    Outcome compile(List<String> args, Path root, List<Path> sources, Path state, SourcesChanges changes, List<Path> snapshots) {
        compilations.incrementAndGet();
        var log = new Log();
        var classes = state.resolve("classes");
        var builder = jvm.jvmCompilationOperationBuilder(sources, classes);
        builder.getCompilerArguments().applyArgumentStrings(args);
        builder.set(BaseCompilationOperation.COMPILER_MESSAGE_RENDERER, new Renderer(root));
        if (snapshots != null) {
            var ic = state.resolve("ic");
            var configuration = builder.snapshotBasedIcConfigurationBuilder(ic, changes == null ? SourcesChanges.Unknown.INSTANCE : changes, snapshots);
            // С этими двумя папками пути внутри состояния относительные: его можно скопировать в другое место и для другого worktree.
            configuration.set(BaseIncrementalCompilationConfiguration.ROOT_PROJECT_DIR, root);
            configuration.set(BaseIncrementalCompilationConfiguration.MODULE_BUILD_DIR, state);
            configuration.set(BaseIncrementalCompilationConfiguration.OUTPUT_DIRS, Set.of(classes, ic));
            // Откат не нужен: при неудаче выбрасывается вся копия.
            configuration.set(BaseIncrementalCompilationConfiguration.BACKUP_CLASSES, false);
            configuration.set(BaseIncrementalCompilationConfiguration.KEEP_IC_CACHES_IN_MEMORY, true);
            JvmSnapshotBasedIncrementalCompilationConfiguration built = configuration.build();
            builder.set(JvmCompilationOperation.INCREMENTAL_COMPILATION, built);
        }
        var operation = builder.build();
        CompilationResult result;
        try (var turn = Turn.take(sources.size(), operation::cancel)) {
            result = session.executeOperation(operation, toolchains.createInProcessExecutionPolicy(), log);
        } catch (RuntimeException error) {
            // Прерванный компилятор сообщает об этом по-своему.
            Call.current().check();
            throw error;
        }
        Call.current().check();
        return log.outcome(result, changes != null);
    }

    /** Поля сообщения разделены символом, которого нет в исходниках; так разбор строк не нужен. */
    private static final char MARK = '\u0001';

    private record Renderer(Path root) implements CompilerMessageRenderer {
        @Override
        public String render(Severity severity, String message, SourceLocation location) {
            var path = location == null ? "" : location.getPath();
            if (path.startsWith(root + "/"))
                path = path.substring(root.toString().length() + 1);
            return MARK + severity.name() + MARK + path + MARK + (location == null ? 0 : location.getLine()) + MARK + (location == null ? 0 : location.getColumn())
                + MARK + message;
        }
    }

    /** Собирает сообщения и узнаёт, какие файлы компилировались: перед сообщениями прохода компилятор печатает их список. */
    private static final class Log implements KotlinLogger {
        private final List<List<Message>> rounds = new ArrayList<>();
        private final List<Set<String>> files = new ArrayList<>();
        private String rebuild, broken;
        private boolean listing;

        Log() {
            begin();
        }

        private void begin() {
            rounds.add(new ArrayList<>());
            files.add(new LinkedHashSet<>());
        }

        private synchronized void accept(String text, boolean own) {
            if (!text.isEmpty() && text.charAt(0) == MARK) {
                listing = false;
                var parts = text.split(String.valueOf(MARK), 6);
                if (parts[1].equals("ERROR") || parts[1].equals("WARNING"))
                    rounds.getLast().add(new Message(parts[1].equals("ERROR"), parts[2].isEmpty() ? null : parts[2], Integer.parseInt(parts[3]),
                        Integer.parseInt(parts[4]), parts[5]));
            } else if (own) {
                broken = text;
            }
        }

        @Override
        public boolean isDebugEnabled() {
            return true;
        }

        @Override
        public void error(String text, Throwable error) {
            if (error != null)
                broken = text + "\n" + error;
            accept(text, true);
        }

        @Override
        public void warn(String text, Throwable error) {
            accept(text, true);
        }

        @Override
        public void info(String text) {
            if (text.startsWith("Non-incremental compilation will be performed")) {
                rebuild = text.substring(text.indexOf(':') + 1).strip();
                rounds.clear();
                files.clear();
                begin();
            }
            accept(text, false);
        }

        @Override
        public synchronized void debug(String text) {
            if (text.equals("Compile iteration:")) {
                begin();
                listing = true;
            } else if (listing && text.startsWith("  ")) {
                var end = text.indexOf(" <- ");
                files.getLast().add(end < 0 ? text.substring(2) : text.substring(2, end));
            } else {
                listing = false;
            }
        }

        @Override
        public void lifecycle(String text) {
        }

        Outcome outcome(CompilationResult result, boolean incremental) {
            if (broken != null || result == CompilationResult.COMPILATION_OOM_ERROR || result == CompilationResult.COMPILER_INTERNAL_ERROR)
                throw new Broken("the compiler failed: " + (broken == null ? result : broken));
            if (!incremental || rebuild != null)
                return new Outcome(result, rounds.stream().flatMap(List::stream).distinct().toList(), null, null, incremental ? rebuild : null);
            var recompiled = new LinkedHashSet<String>();
            var messages = new ArrayList<Message>();
            for (var i = files.size() - 1; i >= 0; i--) {
                var last = i == files.size() - 1;
                for (var message : rounds.get(i)) {
                    if (message.path == null ? last : !recompiled.contains(message.path))
                        messages.add(message);
                    // Сообщение о файле, которого в проходе не было: разобрали что-то не так, верить нельзя.
                    if (message.path != null && !files.get(i).contains(message.path))
                        return new Outcome(CompilationResult.COMPILATION_ERROR, List.of(), Set.of(), Set.of(), "the compiler log is not understood");
                }
                recompiled.addAll(files.get(i));
            }
            return new Outcome(result, messages.stream().distinct().toList(), recompiled, files.getLast(), null);
        }
    }
}
