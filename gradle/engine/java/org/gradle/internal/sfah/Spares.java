package org.gradle.internal.sfah;

import net.rubygrapefruit.platform.ProcessLauncher;

import java.io.File;
import java.io.FilterOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.attribute.BasicFileAttributes;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.HashSet;
import java.util.Iterator;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.UUID;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ScheduledThreadPoolExecutor;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.locks.ReentrantLock;
import java.util.stream.Stream;

/**
 * Запасные рабочие процессы. Команда теста от сборки к сборке одна и та же, поэтому следующий такой процесс запускается заранее: JVM
 * поднялась, классы самого Gradle загружены, и он ждёт задания на stdin. Кода приложения в нём ещё нет. То, что JVM узнаёт о class path до задания, записано при
 * запуске и сверяется перед работой: если оно изменилось, процесс не годится. Каждый процесс делает одно задание, как и у стока.
 */
public final class Spares {
    private static final int MOST = 8;
    private static final long KEEP = TimeUnit.MINUTES.toNanos(10);
    private static final long FREE_MEMORY_KB = 2L << 20;

    /** Начало stdin по файлу с class path: этот файл у каждого процесса свой. */
    private static final Map<String, byte[]> HEADS = new ConcurrentHashMap<>();
    private static final Map<List<Object>, Wanted> WANTED = new LinkedHashMap<>();
    private static final Map<List<Object>, Spare> READY = new HashMap<>();
    /** Процесс, который после работы не уходит, а ждёт следующей, в запасном не нуждается. */
    private static final Map<List<Object>, Process> LAST = new HashMap<>();

    private static final ScheduledThreadPoolExecutor TIMER = new ScheduledThreadPoolExecutor(1, work -> {
        Thread thread = new Thread(work, "sfah spares");
        thread.setDaemon(true);
        return thread;
    });

    private Spares() {
    }

    private record Wanted(List<String> command, File directory, Map<String, String> environment, byte[] head, String classPath, int file, ProcessLauncher launcher) {
    }

    private record Spare(Process process, Path options, Object seen, long since) {
        void close() {
            process.destroyForcibly();
            delete(options);
        }
    }

    /** Объявляет процесс, у которого есть неизменное начало задания. */
    public static void worker(List<String> jvmArguments, byte[] head) {
        if (!Engine.isActive()) {
            return;
        }
        for (String argument : jvmArguments) {
            if (argument.startsWith("@")) {
                HEADS.put(argument, head);
            }
        }
    }

    public static Process start(ProcessBuilder builder, ProcessLauncher launcher) {
        Wanted wanted = Engine.isActive() ? wanted(builder, launcher) : null;
        if (wanted == null) {
            return launcher.start(builder);
        }
        List<Object> key = key(wanted);
        Spare spare;
        synchronized (Spares.class) {
            WANTED.remove(key);
            WANTED.put(key, wanted);
            spare = READY.remove(key);
        }
        Process process = null;
        if (spare != null) {
            delete(spare.options);
            if (spare.process.isAlive() && spare.seen.equals(seen(wanted)) && !hasOpened(spare.process, wanted)) {
                process = new Taken(spare.process, wanted.head);
            } else {
                spare.process.destroyForcibly();
            }
        }
        if (process == null) {
            process = launcher.start(builder);
        }
        Process last = process;
        synchronized (Spares.class) {
            LAST.put(key, last);
        }
        return process;
    }

    private static Wanted wanted(ProcessBuilder builder, ProcessLauncher launcher) {
        List<String> command = builder.command();
        for (int i = 1; i < command.size(); i++) {
            byte[] head = HEADS.remove(command.get(i));
            if (head == null) {
                continue;
            }
            try {
                String classPath = Files.readString(Path.of(command.get(i).substring(1)));
                return isQuiet(command, builder.environment(), null)
                    ? new Wanted(List.copyOf(command), builder.directory(), Map.copyOf(builder.environment()), head, classPath, i, launcher) : null;
            } catch (IOException e) {
                return null;
            }
        }
        return null;
    }

    /** Последний аргумент — имя вроде «Gradle Test Executor 7», номер в нём случаен и для самой программы ничего не значит. */
    private static List<Object> key(Wanted wanted) {
        List<String> command = new ArrayList<>(wanted.command.subList(0, wanted.command.size() - 1));
        command.set(wanted.file, wanted.classPath);
        return List.of(command, String.valueOf(wanted.directory), wanted.environment, new String(wanted.head, StandardCharsets.ISO_8859_1));
    }

    /** До первого задания такая JVM ничего, кроме себя, не читает и не пишет. Прочие агенты, журналы и чужие загрузчики это делают. */
    private static boolean isQuiet(List<String> command, Map<String, String> environment, File directory) {
        for (String argument : command.subList(1, command.size() - 1)) {
            if (argument.startsWith("-") && !isQuiet(argument) && !isCoverage(argument, directory)) {
                return false;
            }
        }
        for (String name : new String[]{"JAVA_TOOL_OPTIONS", "_JAVA_OPTIONS", "JDK_JAVA_OPTIONS"}) {
            for (String argument : environment.getOrDefault(name, "").trim().split("\\s+")) {
                if (!argument.isEmpty() && !isQuiet(argument)) {
                    return false;
                }
            }
        }
        return true;
    }

    /**
     * Агент JaCoCo в том виде, в каком его задаёт сам Gradle: при старте он открывает свой файл на дозапись и закрывает, а пишет при выходе.
     * Если файл уже есть, до начала работы от агента ничего не меняется.
     *
     * @param directory null, если файл ещё появится: перед тестом Gradle его удаляет
     */
    private static boolean isCoverage(String argument, File directory) {
        int options = argument.indexOf("/jacocoagent.jar=");
        if (!argument.startsWith("-javaagent:") || options < 0) {
            return false;
        }
        String destination = null;
        Set<String> rest = new HashSet<>(Set.of("append=true", "dumponexit=true", "output=file", "jmx=false"));
        for (String option : argument.substring(options + "/jacocoagent.jar=".length()).split(",")) {
            if (option.startsWith("destfile=")) {
                destination = option.substring("destfile=".length());
            } else if (!rest.remove(option) && !option.startsWith("includes=") && !option.startsWith("excludes=") && !option.startsWith("exclclassloader=")
                && !option.startsWith("inclnolocationclasses=") && !option.startsWith("inclbootstrapclasses=")) {
                return false;
            }
        }
        return rest.isEmpty() && destination != null && (directory == null || directory.toPath().resolve(destination).toFile().isFile());
    }

    private static boolean isQuiet(String argument) {
        if (argument.startsWith("-D")) {
            return !argument.startsWith("-Djava.system.class.loader") && !argument.startsWith("-Djava.security.manager") && !argument.startsWith("-Dcom.sun.management");
        }
        if (argument.startsWith("-XX:")) {
            return !argument.contains("File") && !argument.contains("Flight") && !argument.contains("Archive") && !argument.contains("Path") && !argument.contains("OnError")
                && !argument.contains("OnOutOfMemory") && !argument.contains("Flags=");
        }
        return argument.startsWith("-Xmx") || argument.startsWith("-Xms") || argument.startsWith("-Xss") || argument.startsWith("-Xmn")
            || argument.startsWith("-ea") || argument.startsWith("-da") || argument.startsWith("-enableassertions")
            || argument.startsWith("--add-opens") || argument.startsWith("--add-exports") || argument.startsWith("--enable-native-access");
    }

    /** Сборка кончилась. Запуск JVM не должен отнимать время у следующей: если она уже идёт, запас пополнится после неё. */
    static void finished(ReentrantLock queue) {
        TIMER.schedule(() -> {
            if (!queue.isLocked()) {
                refill();
            }
        }, 200, TimeUnit.MILLISECONDS);
        // Ненужные процессы уходят и тогда, когда сборок больше нет.
        TIMER.schedule(Spares::expire, KEEP + TimeUnit.SECONDS.toNanos(1), TimeUnit.NANOSECONDS);
    }

    private static synchronized void expire() {
        for (Iterator<Map.Entry<List<Object>, Spare>> all = READY.entrySet().iterator(); all.hasNext(); ) {
            Map.Entry<List<Object>, Spare> next = all.next();
            if (!next.getValue().process.isAlive() || System.nanoTime() - next.getValue().since > KEEP) {
                next.getValue().close();
                all.remove();
                WANTED.remove(next.getKey());
            }
        }
    }

    private static void refill() {
        expire();
        List<List<Object>> wanted;
        synchronized (Spares.class) {
            while (WANTED.size() > MOST) {
                List<Object> oldest = WANTED.keySet().iterator().next();
                WANTED.remove(oldest);
                Spare spare = READY.remove(oldest);
                if (spare != null) {
                    spare.close();
                }
            }
            wanted = WANTED.keySet().stream().filter(key -> !READY.containsKey(key) && !isAtWork(key)).toList();
            LAST.keySet().retainAll(WANTED.keySet());
        }
        for (List<Object> key : wanted) {
            Wanted next;
            synchronized (Spares.class) {
                next = WANTED.get(key);
            }
            if (next == null || Engine.freeMemoryKb() < FREE_MEMORY_KB || !isQuiet(next.command, next.environment, next.directory)) {
                continue;
            }
            Spare spare = launch(next);
            synchronized (Spares.class) {
                if (spare != null && READY.putIfAbsent(key, spare) != null) {
                    spare.close();
                }
            }
        }
    }

    private static boolean isAtWork(List<Object> key) {
        Process last = LAST.get(key);
        return last != null && last.isAlive();
    }

    private static boolean hasAgent(Wanted wanted) {
        return wanted.command.stream().anyMatch(argument -> argument.startsWith("-javaagent:"));
    }

    /**
     * Что JVM могла узнать до начала работы. Папка это или jar, решается один раз при старте. Свои классы агент ищет по всему class path, и
     * все jar при этом открываются: изменённый потом jar такой процесс прочёл бы по старому оглавлению.
     */
    private static Object seen(Wanted wanted) {
        boolean opened = hasAgent(wanted);
        List<Object> seen = new ArrayList<>();
        seen.add(stamp(Path.of(wanted.command.get(0)), true));
        seen.add(stamp(wanted.directory == null ? Path.of("") : wanted.directory.toPath(), false));
        for (Path entry : classPath(wanted)) {
            seen.add(stamp(entry, opened));
        }
        return seen;
    }

    private static List<Path> classPath(Wanted wanted) {
        List<Path> entries = new ArrayList<>();
        Path directory = wanted.directory == null ? Path.of("") : wanted.directory.toPath();
        for (String line : wanted.classPath.split("\\R")) {
            if (line.startsWith("\"") && line.endsWith("\"") && line.length() > 1) {
                line = line.substring(1, line.length() - 1).replace("\\\\", "\\");
            }
            for (String entry : line.split(File.pathSeparator)) {
                if (!entry.isEmpty()) {
                    entries.add(directory.resolve(entry));
                }
            }
        }
        return entries;
    }

    private static Object stamp(Path file, boolean content) {
        try {
            Path real = file.toRealPath();
            BasicFileAttributes attributes = Files.readAttributes(real, BasicFileAttributes.class);
            if (attributes.isDirectory()) {
                return List.of(real, "folder", String.valueOf(attributes.fileKey()));
            }
            return content ? List.of(real, attributes.size(), attributes.lastModifiedTime(), String.valueOf(attributes.fileKey())) : List.of(real, "file");
        } catch (IOException e) {
            return List.of(file, "none");
        }
    }

    /** Без агента class path до работы никто не открывает. Это правило, а не наблюдение, поэтому там, где можно, оно проверяется. */
    private static boolean hasOpened(Process process, Wanted wanted) {
        if (hasAgent(wanted)) {
            return false;
        }
        Path descriptors = Path.of("/proc", String.valueOf(process.pid()), "fd");
        if (!Files.isDirectory(descriptors)) {
            return false;
        }
        Set<Path> jars = new HashSet<>();
        // Первым стоит jar самого Gradle, из него процесс и запущен.
        classPath(wanted).stream().filter(entry -> !entry.getFileName().toString().equals("gradle-worker.jar")).forEach(entry -> jars.add(entry.normalize()));
        try (Stream<Path> open = Files.list(descriptors)) {
            for (Path descriptor : open.toList()) {
                try {
                    if (jars.contains(Files.readSymbolicLink(descriptor))) {
                        return true;
                    }
                } catch (IOException ignored) {
                    // Уже закрыт.
                }
            }
            return false;
        } catch (IOException e) {
            return true;
        }
    }

    private static Spare launch(Wanted wanted) {
        Path options = Engine.home().resolve("spares").resolve(UUID.randomUUID() + ".txt");
        try {
            Object seen = seen(wanted);
            Files.createDirectories(options.getParent());
            Files.writeString(options, wanted.classPath);
            List<String> command = new ArrayList<>(wanted.command);
            command.set(wanted.file, "@" + options);
            ProcessBuilder builder = new ProcessBuilder(command).directory(wanted.directory);
            builder.environment().clear();
            builder.environment().putAll(wanted.environment);
            Process process = wanted.launcher.start(builder);
            process.getOutputStream().write(wanted.head);
            if (!hasAgent(wanted)) {
                // Агент увидел бы и эти классы, поэтому с ним их никто заранее не грузит.
                process.getOutputStream().write('L');
            }
            process.getOutputStream().flush();
            return new Spare(process, options, seen, System.nanoTime());
        } catch (IOException | RuntimeException e) {
            // Папку worktree удалили. Процесс запустится обычным путём, и об ошибке скажет сам Gradle.
            delete(options);
            return null;
        }
    }

    private static void delete(Path file) {
        try {
            Files.deleteIfExists(file);
        } catch (IOException ignored) {
            // Маленький файл в папке движка.
        }
    }

    /** Начало задания процесс уже получил, поэтому здесь оно пропускается, но сверяется. */
    private static final class Taken extends Process {
        private final Process process;
        private final OutputStream input;

        Taken(Process process, byte[] head) {
            this.process = process;
            input = new FilterOutputStream(process.getOutputStream()) {
                private int at;

                @Override
                public void write(int b) throws IOException {
                    write(new byte[]{(byte) b}, 0, 1);
                }

                @Override
                public void write(byte[] bytes, int off, int len) throws IOException {
                    int skip = Math.min(len, head.length - at);
                    if (!Arrays.equals(bytes, off, off + skip, head, at, at + skip)) {
                        throw new IOException("sfah: the spare process waits for other work");
                    }
                    at += skip;
                    out.write(bytes, off + skip, len - skip);
                }
            };
        }

        @Override
        public OutputStream getOutputStream() {
            return input;
        }

        @Override
        public InputStream getInputStream() {
            return process.getInputStream();
        }

        @Override
        public InputStream getErrorStream() {
            return process.getErrorStream();
        }

        @Override
        public int waitFor() throws InterruptedException {
            return process.waitFor();
        }

        @Override
        public boolean waitFor(long timeout, TimeUnit unit) throws InterruptedException {
            return process.waitFor(timeout, unit);
        }

        @Override
        public int exitValue() {
            return process.exitValue();
        }

        @Override
        public void destroy() {
            process.destroy();
        }

        @Override
        public Process destroyForcibly() {
            process.destroyForcibly();
            return this;
        }

        @Override
        public boolean supportsNormalTermination() {
            return process.supportsNormalTermination();
        }

        @Override
        public boolean isAlive() {
            return process.isAlive();
        }

        @Override
        public long pid() {
            return process.pid();
        }

        @Override
        public CompletableFuture<Process> onExit() {
            return process.onExit().thenApply(p -> this);
        }

        @Override
        public ProcessHandle toHandle() {
            return process.toHandle();
        }
    }
}
