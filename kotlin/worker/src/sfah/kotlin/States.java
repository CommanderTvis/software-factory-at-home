package sfah.kotlin;

import java.io.IOException;
import java.nio.channels.FileChannel;
import java.nio.channels.FileLock;
import java.nio.channels.OverlappingFileLockException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.NoSuchFileException;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.nio.file.StandardOpenOption;
import java.nio.file.attribute.FileTime;
import java.time.Duration;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;
import java.util.concurrent.atomic.AtomicLong;
import java.util.stream.Stream;

/**
 * Состояния модулей на диске. У каждого процесса воркера своя папка, занятая блокировкой: чужие классы не исчезнут посреди компиляции,
 * сколько бы воркеров ни работало. Папки завершённых процессов новый воркер забирает себе вместе со всеми целыми состояниями.
 *
 * <p>Состояние готово, когда в его папке появилось описание с хешами всех файлов. Перед первым использованием в новом процессе
 * файлы сверяются с описанием, и не совпавшее состояние удаляется.
 */
final class States {
    /** Описание состояния. Пишется последним. */
    private static final String MARK = "state.json";
    private static final Duration AGE = Duration.ofDays(14);

    /**
     * @param format версия программы: состояния других версий не годятся
     * @param files  хеши всех файлов папки
     * @param bytes  сколько они занимают
     */
    record Entry(String format, String module, Checks.Inputs inputs, String abi, List<Compiler.Message> warnings, Map<String, String> shapes,
                 Map<String, Reach.File> reach, Map<String, String> files, long bytes) {
    }

    /** @param used когда состояние понадобилось в последний раз, мс */
    record Found(Path folder, Entry entry, long used) {
    }

    private final Path all, own, snapshots;
    private final String format;
    private final long limit;
    private final boolean trusting;
    private final Hashes hashes;
    private final FileLock lock;
    private final AtomicLong numbers = new AtomicLong();
    private final Set<Path> checked = java.util.concurrent.ConcurrentHashMap.newKeySet();

    /** @param trusting нарочная ошибка: файлы с описанием не сверяются */
    States(Path cache, String format, long limit, boolean trusting, Hashes hashes) throws IOException {
        this.format = format;
        this.limit = limit;
        this.trusting = trusting;
        this.hashes = hashes;
        all = Files.createDirectories(cache.resolve("states"));
        snapshots = Files.createDirectories(cache.resolve("snapshots"));
        var name = Long.toHexString(System.currentTimeMillis()) + "-" + ProcessHandle.current().pid();
        // Сначала блокировка, потом папка: папку без блокировки сосед вправе забрать.
        lock = tryLock(all.resolve(name + ".lock"));
        if (lock == null)
            throw new IOException("не удалось занять " + name);
        own = Files.createDirectory(all.resolve(name));
    }

    private static FileLock tryLock(Path file) throws IOException {
        var channel = FileChannel.open(file, StandardOpenOption.CREATE, StandardOpenOption.WRITE);
        try {
            if (channel.tryLock() instanceof FileLock taken)
                return taken;
        } catch (OverlappingFileLockException ours) {
            // Папка этого же процесса.
        }
        channel.close();
        return null;
    }

    /** Пустая папка под новое состояние. */
    Path fresh() throws IOException {
        return Files.createDirectory(own.resolve(Long.toString(numbers.incrementAndGet())));
    }

    /** Состояния завершённых процессов. Испорченные описания и чужие версии удаляются. */
    List<Found> adopt() throws IOException {
        var result = new ArrayList<Found>();
        for (var file : list(all)) {
            var name = file.getFileName().toString();
            if (!name.endsWith(".lock"))
                continue;
            var folder = all.resolve(name.substring(0, name.length() - ".lock".length()));
            if (folder.equals(own))
                continue;
            // Владелец мог занять файл мгновение назад и ещё не создать папку: тогда забирать нечего, а файл не наш.
            var taken = tryLock(file);
            if (taken == null)
                continue;
            try {
                for (var state : list(folder)) {
                    if (read(state) instanceof Entry entry && entry.format.equals(format)) {
                        var used = Files.getLastModifiedTime(state.resolve(MARK)).toMillis();
                        var target = own.resolve(Long.toString(numbers.incrementAndGet()));
                        Files.move(state, target, StandardCopyOption.ATOMIC_MOVE);
                        result.add(new Found(target, entry, used));
                    }
                }
                Projects.delete(folder);
                Files.deleteIfExists(file);
            } finally {
                taken.channel().close();
            }
        }
        return result;
    }

    private static List<Path> list(Path folder) throws IOException {
        try (var files = Files.list(folder)) {
            return files.sorted().toList();
        } catch (NoSuchFileException gone) {
            return List.of();
        }
    }

    /** Описание: в первой строке хеш остального. null — состояние недописано или испорчено. */
    static Entry read(Path folder) {
        return record(folder.resolve(MARK), Entry.class);
    }

    static <T extends Record> T record(Path file, Class<T> type) {
        try {
            var text = Files.readString(file);
            var line = text.indexOf('\n');
            if (line < 0 || !Hashes.of(text.substring(line + 1)).equals(text.substring(0, line)))
                return null;
            return Stored.read(type, text.substring(line + 1));
        } catch (IOException | RuntimeException broken) {
            return null;
        }
    }

    /** Файл появляется под своим именем уже целым. */
    static void record(Path file, Record value) throws IOException {
        var text = Stored.write(value);
        var temporary = Files.createTempFile(file.getParent(), "new", ".tmp");
        Files.writeString(temporary, Hashes.of(text) + "\n" + text);
        Files.move(temporary, file, StandardCopyOption.ATOMIC_MOVE);
    }

    /** Дописывает описание. До этого состояние живёт только вместе с процессом. */
    long publish(Path folder, String module, Checks.Inputs inputs, String abi, List<Compiler.Message> warnings, Map<String, String> shapes,
                 Map<String, Reach.File> reach) throws IOException {
        var bytes = new long[1];
        var files = contents(folder, bytes);
        record(folder.resolve(MARK), new Entry(format, module, inputs, abi, warnings, shapes, reach, files, bytes[0]));
        return bytes[0];
    }

    private static Map<String, String> contents(Path folder, long[] bytes) throws IOException {
        var result = new TreeMap<String, String>();
        try (Stream<Path> files = Files.walk(folder)) {
            for (var file : files.filter(Files::isRegularFile).toList()) {
                var name = folder.relativize(file).toString();
                if (name.equals(MARK))
                    continue;
                var content = Files.readAllBytes(file);
                bytes[0] += content.length;
                result.put(name, Hashes.bytes(content));
            }
        }
        return result;
    }

    /** Все файлы на месте, лишних нет, содержимое прежнее. */
    boolean intact(Path folder, Entry entry) {
        if (trusting)
            return true;
        try {
            return contents(folder, new long[1]).equals(entry.files) && entry.abi.equals(entry.files.get("abi"));
        } catch (IOException broken) {
            return false;
        }
    }

    /** Время последнего использования — время файла описания. */
    void touch(Path folder) {
        try {
            var mark = folder.resolve(MARK);
            if (Files.exists(mark))
                Files.setLastModifiedTime(mark, FileTime.fromMillis(System.currentTimeMillis()));
        } catch (IOException gone) {
            // Важно только при выборе, что удалить.
        }
    }

    boolean isOld(long used) {
        return System.currentTimeMillis() - used > AGE.toMillis();
    }

    /** Готовый снимок библиотеки или null. Рядом лежит его хеш: недописанный или испорченный файл делается заново. */
    Path snapshot(String name) throws IOException {
        var file = snapshots.resolve(name);
        if (checked.contains(file) && Files.exists(file)) {
            // Нужный снимок не должен состариться, пока жив воркер.
            if (System.currentTimeMillis() - Files.getLastModifiedTime(file).toMillis() > Duration.ofDays(1).toMillis())
                Files.setLastModifiedTime(file, FileTime.fromMillis(System.currentTimeMillis()));
            return file;
        }
        var mark = snapshots.resolve(name + ".sha256");
        if (!Files.exists(file) || !Files.exists(mark) || !trusting && !Files.readString(mark).equals(hashes.file(file)))
            return null;
        Files.setLastModifiedTime(file, FileTime.fromMillis(System.currentTimeMillis()));
        checked.add(file);
        return file;
    }

    Path snapshotTarget(String name) throws IOException {
        Files.deleteIfExists(snapshots.resolve(name + ".sha256"));
        return snapshots.resolve(name);
    }

    void snapshotDone(String name) throws IOException {
        var temporary = Files.createTempFile(snapshots, "new", ".tmp");
        Files.writeString(temporary, hashes.file(snapshots.resolve(name)));
        Files.move(temporary, snapshots.resolve(name + ".sha256"), StandardCopyOption.ATOMIC_MOVE);
        checked.add(snapshots.resolve(name));
    }

    /** Удаляет давно не нужные снимки библиотек и возвращает, сколько места осталось состояниям. */
    long room() throws IOException {
        var taken = 0L;
        var kept = new HashSet<String>();
        for (var file : list(snapshots)) {
            var name = file.getFileName().toString();
            if (name.endsWith(".sha256"))
                continue;
            try {
                var temporary = name.endsWith(".tmp");
                var age = System.currentTimeMillis() - Files.getLastModifiedTime(file).toMillis();
                if (age > (temporary ? Duration.ofHours(1) : AGE).toMillis()) {
                    checked.remove(file);
                    Files.deleteIfExists(file);
                    Files.deleteIfExists(snapshots.resolve(name + ".sha256"));
                } else {
                    taken += Files.size(file);
                    kept.add(name);
                }
            } catch (NoSuchFileException gone) {
                // Временный файл соседнего воркера уже переименован.
            }
        }
        return Math.max(0, limit - taken);
    }
}
