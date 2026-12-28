package org.gradle.internal.sfah;

import com.google.common.collect.ImmutableSortedMap;
import org.gradle.caching.internal.origin.OriginMetadata;
import org.gradle.internal.hash.HashCode;
import org.gradle.internal.hash.Hasher;
import org.gradle.internal.hash.Hashing;
import org.gradle.internal.snapshot.FileSystemSnapshot;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.NoSuchFileException;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.nio.file.attribute.FileTime;
import java.time.Duration;
import java.util.ArrayList;
import java.util.Comparator;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.UUID;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.ThreadPoolExecutor;
import java.util.concurrent.TimeUnit;
import java.util.stream.Stream;

/**
 * Полка с итогами задач, которых нет в кэше сборки стока. Лежит в папке движка, по папке на ключ:
 * files — сами файлы, seen — где задача выполнялась и что вышло, refused — итоги разошлись, why — почему файлов нет.
 */
final class Outputs {
    private static final String FILES = "files";
    private static final String SEEN = "seen";
    private static final String REFUSED = "refused";
    private static final String HEAD = "head";
    private static final long MOST_BYTES = 8L << 30;

    /** Складывает в стороне от сборки на нескольких потоках: она ответа не ждёт, а settle ждёт конца укладки. */
    private static final int WORKERS = Math.max(2, Runtime.getRuntime().availableProcessors());
    private static final java.util.concurrent.atomic.AtomicInteger PENDING = new java.util.concurrent.atomic.AtomicInteger();
    private static final java.util.concurrent.atomic.AtomicBoolean CLEANING = new java.util.concurrent.atomic.AtomicBoolean();
    private static final Object CONFIRM_LOCK = new Object();
    static final ThreadPoolExecutor BACKGROUND = new ThreadPoolExecutor(WORKERS, WORKERS, 10, TimeUnit.SECONDS, new LinkedBlockingQueue<>(16384), work -> {
        Thread thread = new Thread(work, "sfah outputs");
        thread.setDaemon(true);
        thread.setPriority(Thread.MIN_PRIORITY);
        return thread;
    }, (work, pool) -> markPacking(-1));

    static {
        BACKGROUND.allowCoreThreadTimeOut(true);
    }

    private final Pack pack;
    private final String build;

    Outputs(Pack pack, String build) {
        this.pack = pack;
        this.build = build;
    }

    /**
     * @param sure одного выполнения довольно: автор описал входы, и путей worktree среди них нет. Иначе итог годится соседям, только если
     * в другом worktree вышел такой же.
     */
    record Key(HashCode hash, boolean sure, Repository repository) {
        Path folder() {
            String name = hash.toString();
            return Engine.home().resolve("outputs").resolve(name.substring(0, 2)).resolve(name);
        }

        String head() {
            try {
                return Files.readString(repository.own().resolve("HEAD")).trim();
            } catch (IOException e) {
                return "";
            }
        }
    }

    record Taken(OriginMetadata origin, ImmutableSortedMap<String, FileSystemSnapshot> snapshots) {
    }

    static boolean has(Key key) {
        Path folder = key.folder();
        if (!Files.exists(folder.resolve(FILES)) || Files.exists(folder.resolve(REFUSED))) {
            return false;
        }
        try {
            // Все, у кого итог сошёлся, стояли на одной ветке: задача могла прочесть её имя.
            return Files.readString(folder.resolve(HEAD)).equals(key.head());
        } catch (NoSuchFileException any) {
            return true;
        } catch (IOException e) {
            return false;
        }
    }

    Taken take(Key key, List<Pack.Tree> trees) throws IOException {
        Path folder = key.folder().resolve(FILES);
        try {
            Files.setLastModifiedTime(folder.resolve(Pack.INDEX), FileTime.fromMillis(System.currentTimeMillis()));
            Pack.Unpacked unpacked = pack.read(folder, trees);
            return new Taken(new OriginMetadata(unpacked.about()[0], key.hash, Duration.ofMillis(Long.parseLong(unpacked.about()[1]))), unpacked.snapshots());
        } catch (IOException | RuntimeException e) {
            Engine.delete(folder);
            throw new IOException("sfah: the shared outputs cannot be used and are deleted now; run the build again: " + e.getMessage(), e);
        }
    }

    /** Состав без имён корней: у соседа папка может зваться иначе. */
    private static HashCode hash(Map<String, FileSystemSnapshot> trees) {
        Hasher hasher = Hashing.newHasher();
        trees.forEach((name, tree) -> {
            hasher.putString(name);
            tree.roots().forEach(root -> {
                hasher.putString(root.getType().name());
                hasher.putHash(root.getHash());
            });
        });
        return hasher.hash();
    }

    private static void markPacking(int delta) {
        int now = PENDING.addAndGet(delta);
        if (delta > 0 && now == 1 || delta < 0 && now == 0) {
            synchronized (PENDING) {
                Path marker = Engine.home().resolve("outputs").resolve(".packing");
                try {
                    if (PENDING.get() > 0) {
                        Files.createDirectories(marker.getParent());
                        if (!Files.exists(marker)) {
                            Files.writeString(marker, "");
                        }
                    } else {
                        Files.deleteIfExists(marker);
                    }
                } catch (IOException ignored) {
                }
            }
        }
    }

    void put(Key key, String identity, List<Pack.Tree> trees, ImmutableSortedMap<String, FileSystemSnapshot> snapshots, Duration time) {
        markPacking(1);
        BACKGROUND.execute(() -> {
            try {
                store(key, identity, trees, snapshots, time);
            } catch (IOException | RuntimeException e) {
                why(key, identity + ": " + e);
            } finally {
                markPacking(-1);
            }
        });
    }

    /** Почему итог не лёг на полку. Сборке от этого ничего не будет, но причина должна быть видна. */
    private static void why(Key key, String reason) {
        try {
            Files.writeString(Files.createDirectories(key.folder()).resolve("why"), reason + "\n");
        } catch (IOException ignored) {
            // Полки нет вовсе.
        }
    }

    private void store(Key key, String identity, List<Pack.Tree> trees, ImmutableSortedMap<String, FileSystemSnapshot> snapshots, Duration time) throws IOException {
        Path folder = key.folder();
        if (Files.exists(folder.resolve(REFUSED)) || key.sure && Files.exists(folder.resolve(FILES))) {
            return;
        }
        Files.createDirectories(folder);
        HashCode outputs = hash(snapshots);
        if (!key.sure) {
            synchronized (CONFIRM_LOCK) {
                if (!confirm(key, identity, outputs)) {
                    return;
                }
            }
        }
        if (Files.exists(folder.resolve(FILES))) {
            return;
        }
        List<PathScan> scans = new ArrayList<>();
        scans.add(new PathScan(key.repository.folder().toString()));
        if (!key.repository.isMain()) {
            scans.add(new PathScan(key.repository.own().toString()));
        }
        Path draft = Files.createDirectory(folder.resolve("." + UUID.randomUUID()));
        try {
            pack.write(draft, new String[]{build, Long.toString(time.toMillis()), identity}, trees, snapshots, scans);
            try {
                Files.move(draft, folder.resolve(FILES), StandardCopyOption.ATOMIC_MOVE);
            } catch (java.nio.file.FileSystemException race) {
                if (!Files.exists(folder.resolve(FILES))) {
                    throw race;
                }
                // Соседний поток уже положил этот итог.
            }
        } finally {
            Engine.delete(draft);
        }
        if (PENDING.get() <= 1 && CLEANING.compareAndSet(false, true)) {
            try {
                clean();
            } finally {
                CLEANING.set(false);
            }
        }
    }

    /** @return true, если тот же итог вышел и в другом worktree с другим именем папки. */
    private static boolean confirm(Key key, String identity, HashCode outputs) throws IOException {
        Path folder = key.folder();
        Path seen = Files.createDirectories(folder.resolve(SEEN));
        Path root = key.repository.folder();
        Files.write(seen.resolve(Hashing.hashString(root.toString()).toString()),
            List.of(outputs.toString(), root.getFileName().toString(), key.head()), StandardCharsets.UTF_8);
        Set<String> names = new HashSet<>();
        Set<String> heads = new HashSet<>();
        try (Stream<Path> files = Files.list(seen)) {
            for (Path file : (Iterable<Path>) files::iterator) {
                List<String> lines = Files.readAllLines(file);
                if (lines.size() < 3) {
                    continue;
                }
                if (!lines.get(0).equals(outputs.toString())) {
                    Files.writeString(folder.resolve(REFUSED), identity + "\n");
                    Engine.delete(folder.resolve(FILES));
                    return false;
                }
                names.add(lines.get(1));
                heads.add(lines.get(2));
            }
        }
        if (names.size() < 2) {
            return false;
        }
        if (heads.size() == 1) {
            Files.writeString(folder.resolve(HEAD), heads.iterator().next());
        } else {
            Files.deleteIfExists(folder.resolve(HEAD));
        }
        return true;
    }

    private static long local(Path index) {
        return index.getParent().resolveSibling(LocalState.FILE).toFile().length();
    }

    /** Давно не нужное уходит первым. */
    static void clean() throws IOException {
        record Entry(Path files, long size, long time) {
        }
        List<Entry> entries = new ArrayList<>();
        try (Stream<Path> files = Files.walk(Engine.home().resolve("outputs"), 4)) {
            for (Path file : (Iterable<Path>) files.filter(f -> f.getFileName().toString().equals(Pack.INDEX))::iterator) {
                entries.add(new Entry(file.getParent(), Files.size(file.resolveSibling(Pack.DATA)) + local(file), Files.getLastModifiedTime(file).toMillis()));
            }
        } catch (java.io.UncheckedIOException | NoSuchFileException gone) {
            return;
        }
        long size = entries.stream().mapToLong(Entry::size).sum();
        entries.sort(Comparator.comparingLong(Entry::time));
        for (Entry entry : entries) {
            if (size <= MOST_BYTES) {
                return;
            }
            Engine.delete(entry.files.getParent());
            size -= entry.size;
        }
    }
}
