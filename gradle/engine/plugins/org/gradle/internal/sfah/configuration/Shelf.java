package org.gradle.internal.sfah.configuration;

import org.gradle.internal.sfah.Engine;
import org.gradle.internal.sfah.Record;
import org.gradle.internal.sfah.Repository;
import org.gradle.api.logging.Logger;
import org.gradle.api.logging.Logging;

import java.io.File;
import java.io.IOException;
import java.io.PrintWriter;
import java.nio.file.Files;
import java.nio.file.LinkOption;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.nio.file.attribute.FileTime;
import java.nio.file.attribute.PosixFilePermissions;
import java.util.ArrayList;
import java.util.Collection;
import java.util.Comparator;
import java.util.List;
import java.util.Set;
import java.util.Map;
import java.util.TreeMap;
import java.util.UUID;
import java.util.stream.Stream;

/**
 * Записи configuration cache, общие для worktree одного репозитория. Полка хранит копию записи, а годится ли она другому worktree,
 * решает сам Gradle: он сверяет с ним все входы записи, как сверяет их стоковый Gradle в своей папке.
 */
public final class Shelf {
    private static final Logger LOGGER = Logging.getLogger(Shelf.class);
    /** Больше разных состояний скриптов на одну команду не держится. */
    private static final int KEPT = 8;

    private Shelf() {
    }

    private static Path folder(File root, String key) throws IOException {
        Repository repository = Repository.of(root.toPath());
        return repository == null ? null : Engine.home().resolve("configurations").resolve(Hash.of(repository.common().toString())).resolve(key);
    }

    /** Кладёт только что сохранённую запись. Другим worktree она достанется, когда будет доказано, что от папки она не зависит. */
    public static void publish(File root, String key, File entry) {
        publish(root, key, entry, entry.getName());
    }

    /** То же для Gradle до 8.12: там папка записи зовётся по ключу, и имя записи на полке приходится давать отдельно. */
    static void publish(File root, String key, File entry, String name) {
        Relocation relocation = Relocation.of(root);
        dump(relocation, name);
        Relocation.forget(root);
        try {
            if (Engine.probe() != null) {
                write(relocation, entry.toPath(), Engine.probe());
                return;
            }
            Path folder = Engine.isActive() ? folder(root, key) : null;
            if (folder == null) {
                return;
            }
            createPrivateDirectory(folder);
            Path draft = folder.resolve("." + UUID.randomUUID());
            write(relocation, entry.toPath(), draft);
            Files.move(draft, folder.resolve(name), StandardCopyOption.ATOMIC_MOVE);
            trim(folder);
            if (relocation.obstacles().isEmpty()) {
                Engine.unproven(root.toPath(), folder.resolve(name));
            }
        } catch (IOException e) {
            LOGGER.info("sfah: the configuration is not shared", e);
        }
    }

    private static void write(Relocation relocation, Path entry, Path folder) throws IOException {
        copy(entry, folder);
        if (relocation.parent() != null) {
            Files.writeString(folder.resolve(Record.PARENT), relocation.parent());
        }
        if (!relocation.obstacles().isEmpty()) {
            LOGGER.info("sfah: the configuration cannot be shared with other worktrees: {}", relocation.obstacles());
            Files.write(folder.resolve(Record.REFUSED), relocation.obstacles());
        }
        relocation.values.composition().write(folder.resolve(Record.VALUES));
    }

    /** Worktree взял свою запись. Если доказать её в прошлый раз не успели, самое время. */
    public static void loaded(File root, String key, String name) {
        if (!Engine.isActive()) {
            return;
        }
        try {
            Path folder = folder(root, key);
            Path entry = folder == null ? null : folder.resolve(name);
            if (entry != null && Files.exists(entry.resolve(Record.VALUES)) && !Files.exists(entry.resolve(Record.PROVEN)) && !Files.exists(entry.resolve(Record.CHECKED)) && !Files.exists(entry.resolve(Record.REFUSED))) {
                Engine.unproven(root.toPath(), entry);
            }
        } catch (IOException e) {
            LOGGER.info("sfah: {} is not checked", name, e);
        }
    }

    /** Чужая запись не подошла: в этом worktree что-то из её входов другое. */
    public static void discard(File entry, List<File> created, String reason) {
        LOGGER.info("sfah: a shared configuration does not fit: {}", reason);
        for (int i = created.size() - 1; i >= 0; i--) {
            created.get(i).delete();
        }
        try {
            Engine.delete(entry.toPath());
        } catch (IOException e) {
            LOGGER.info("sfah: {} is not deleted", entry, e);
        }
    }

    /** Записи, доказанно не зависящие от папки, свежие первыми. */
    public static List<String> candidates(File root, String key) {
        if (!Engine.isActive() || Engine.probe() != null) {
            return List.of();
        }
        try {
            Path folder = folder(root, key);
            if (folder == null || !Files.isDirectory(folder)) {
                return List.of();
            }
            boolean isMain = Repository.of(root.toPath()).isMain();
            List<String> names = new ArrayList<>();
            for (Path entry : entries(folder)) {
                Path parent = entry.resolve(Record.PARENT);
                Path proven = entry.resolve(Record.PROVEN);
                if (Files.exists(proven) && (Files.readString(proven).equals(Record.ANY) || !isMain)
                    && (!Files.exists(parent) || Files.readString(parent).equals(root.getParent() + "/"))) {
                    names.add(entry.getFileName().toString());
                }
            }
            return names;
        } catch (IOException e) {
            return List.of();
        }
    }

    private static volatile Set<File> created = Set.of();

    /**
     * Файл только что принесён вместе с записью. До этого его не было, как не было и в чистой копии, а создала его сама настройка.
     * Значит, она увидела бы то же самое, застав его или нет, и сверять его незачем.
     */
    public static boolean isCreated(File file) {
        return created.contains(file);
    }

    /** Проверка записи кончилась. */
    public static void checked() {
        created = Set.of();
    }

    /**
     * Копирует запись в worktree под тем же именем, а с ней недостающие файлы, которые создала бы настройка.
     *
     * @return созданные файлы и папки или null, если запись взять нельзя.
     */
    public static List<File> take(File root, String key, String name, File target) {
        List<File> made = new ArrayList<>();
        try {
            Path source = folder(root, key).resolve(name);
            if (target.exists()) {
                return null;
            }
            Path rootPath = root.toPath();
            Path files = source.resolve(Record.FILES);
            if (Files.isDirectory(files)) {
                try (Stream<Path> all = Files.walk(files)) {
                    for (Path file : (Iterable<Path>) all.filter(f -> !Files.isDirectory(f, LinkOption.NOFOLLOW_LINKS))::iterator) {
                        Path own = rootPath.resolve(files.relativize(file).toString());
                        if (Files.exists(own, LinkOption.NOFOLLOW_LINKS)) {
                            continue;
                        }
                        createParents(rootPath, own.getParent(), made);
                        Files.copy(file, own, LinkOption.NOFOLLOW_LINKS);
                        made.add(own.toFile());
                    }
                }
            }
            Path relocated = source.resolve(Record.RELOCATED);
            if (Files.isDirectory(relocated)) {
                org.gradle.internal.sfah.Paths paths = new org.gradle.internal.sfah.Paths(root.getPath());
                try (Stream<Path> all = Files.walk(relocated)) {
                    for (Path file : (Iterable<Path>) all.filter(f -> !Files.isDirectory(f, LinkOption.NOFOLLOW_LINKS))::iterator) {
                        Path own = rootPath.resolve(relocated.relativize(file).toString());
                        if (Files.exists(own, LinkOption.NOFOLLOW_LINKS)) {
                            continue;
                        }
                        createParents(rootPath, own.getParent(), made);
                        Files.writeString(own, paths.show(Files.readString(file, java.nio.charset.StandardCharsets.UTF_8)), java.nio.charset.StandardCharsets.UTF_8);
                        made.add(own.toFile());
                    }
                }
            }
            Path draft = target.toPath().resolveSibling("." + UUID.randomUUID());
            copy(source, draft);
            Files.move(draft, target.toPath(), StandardCopyOption.ATOMIC_MOVE);
            Files.setLastModifiedTime(source, FileTime.fromMillis(System.currentTimeMillis()));
            created = Set.copyOf(made);
            return made;
        } catch (IOException e) {
            LOGGER.info("sfah: a shared configuration cannot be taken", e);
            for (int i = made.size() - 1; i >= 0; i--) {
                made.get(i).delete();
            }
            return null;
        }
    }

    /** Создаёт недостающие родительские папки и запоминает их, чтобы сверка входов знала, что их принесла сама настройка. */
    private static void createParents(Path root, Path folder, List<File> made) throws IOException {
        if (folder == null || folder.equals(root) || Files.exists(folder, LinkOption.NOFOLLOW_LINKS)) {
            return;
        }
        createParents(root, folder.getParent(), made);
        Files.createDirectory(folder);
        made.add(folder.toFile());
    }

    private static List<Path> entries(Path folder) throws IOException {
        Map<Path, FileTime> times = new TreeMap<>();
        try (Stream<Path> all = Files.list(folder)) {
            for (Path entry : (Iterable<Path>) all::iterator) {
                if (!entry.getFileName().toString().startsWith(".")) {
                    times.put(entry, Files.getLastModifiedTime(entry));
                }
            }
        }
        List<Path> sorted = new ArrayList<>(times.keySet());
        sorted.sort(Comparator.comparing(times::get).reversed());
        return sorted;
    }

    private static void trim(Path folder) throws IOException {
        try (Stream<Path> all = Files.list(folder)) {
            for (Path draft : (Iterable<Path>) all::iterator) {
                // Черновик процесса, который закончили посреди записи.
                if (draft.getFileName().toString().startsWith(".") && Files.getLastModifiedTime(draft).toMillis() < System.currentTimeMillis() - 86_400_000) {
                    Engine.delete(draft);
                }
            }
        }
        List<Path> all = entries(folder);
        for (Path old : all.subList(Math.min(KEPT, all.size()), all.size())) {
            Engine.delete(old);
        }
    }

    private static void copy(Path from, Path to) throws IOException {
        createPrivateDirectory(to);
        try (Stream<Path> files = Files.list(from)) {
            for (Path file : (Iterable<Path>) files::iterator) {
                String name = file.getFileName().toString();
                if (Files.isRegularFile(file) && name.endsWith(".bin")) {
                    Files.copy(file, to.resolve(name));
                }
            }
        }
    }

    /** Создаёт папку с правами 0700 (без Gradle-класса OwnerOnlyFiles, появившегося после 9.9.0). */
    private static void createPrivateDirectory(Path folder) throws IOException {
        Files.createDirectories(folder);
        try {
            Files.setPosixFilePermissions(folder, PosixFilePermissions.fromString("rwx------"));
        } catch (UnsupportedOperationException ignored) {
            // Не POSIX.
        }
    }

    private static void dump(Relocation relocation, String name) {
        Path folder = Engine.dump();
        if (folder == null) {
            return;
        }
        try {
            Files.createDirectories(folder);
            try (PrintWriter out = new PrintWriter(Files.newBufferedWriter(folder.resolve(name)))) {
                Collection<String> obstacles = relocation.obstacles();
                obstacles.forEach(o -> out.println("obstacle " + o));
                relocation.values.all().forEach((place, values) -> values.forEach((value, count) ->
                    out.println(place + "\t" + count + "\t" + value.replace('\n', ' '))));
            }
        } catch (IOException e) {
            LOGGER.warn("sfah: no dump", e);
        }
    }
}
