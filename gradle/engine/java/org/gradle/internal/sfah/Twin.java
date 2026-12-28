package org.gradle.internal.sfah;

import java.io.File;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.FileVisitResult;
import java.nio.file.Files;
import java.nio.file.LinkOption;
import java.nio.file.Path;
import java.nio.file.SimpleFileVisitor;
import java.nio.file.StandardCopyOption;
import java.nio.file.attribute.BasicFileAttributes;
import java.util.HashSet;
import java.util.Set;
import java.util.UUID;
import java.util.stream.Stream;

/**
 * Копия worktree в папке с другим именем и другой длиной пути. В ней проверяется, что настройка сборки от папки не зависит.
 * Репозиторий не меняется: git worktree add оставил бы в нём запись, а здесь служебная папка git лежит рядом с копией.
 */
final class Twin implements AutoCloseable {
    private final Path folder;
    final Path root;
    private final Set<Path> known = new HashSet<>();

    /** @param other вторая копия: имя ещё одно. */
    Twin(Path original, boolean other) throws IOException {
        this(original, other, false);
    }

    /** @param asMain оформить .git как папку главного worktree, а не как файл связанного. */
    Twin(Path original, boolean other, boolean asMain) throws IOException {
        folder = Engine.home().resolve("twins").resolve(ProcessHandle.current().pid() + "-" + UUID.randomUUID());
        String name = original.getFileName().toString();
        root = folder.resolve(asMain ? "main-copy" : other ? "copy" : name.length() < 20 ? "a-different-folder-name" : "w");
        Files.createDirectories(root);
        try {
            fill(original);
            git(original, asMain);
        } catch (IOException | RuntimeException e) {
            close();
            throw e;
        }
    }

    /** Процесс, который закончили посреди проверки, свои копии не убрал. */
    static void sweep() {
        try (Stream<Path> all = Files.list(Engine.home().resolve("twins"))) {
            for (Path left : (Iterable<Path>) all::iterator) {
                String owner = left.getFileName().toString().replaceAll("-.*", "");
                if (!owner.matches("\\d{1,9}") || ProcessHandle.of(Long.parseLong(owner)).isEmpty()) {
                    Engine.delete(left);
                }
            }
        } catch (IOException | RuntimeException e) {
            // Папки ещё нет, или её убирает другой процесс.
        }
    }

    private void fill(Path original) throws IOException {
        Process git = new ProcessBuilder("git", "-c", "core.quotePath=false", "ls-files", "-z", "-co", "--exclude-standard", "--deduplicate")
            .directory(original.toFile()).redirectError(ProcessBuilder.Redirect.DISCARD).redirectInput(ProcessBuilder.Redirect.from(new File("/dev/null"))).start();
        String names = new String(git.getInputStream().readAllBytes(), StandardCharsets.UTF_8);
        try {
            if (git.waitFor() != 0) {
                throw new IOException("git ls-files failed in " + original);
            }
        } catch (InterruptedException e) {
            throw new IOException(e);
        }
        for (String name : names.split("\0")) {
            Path source = original.resolve(name);
            // Удалённый в worktree файл git ещё помнит, а подмодуль — папка.
            if (name.isEmpty() || Files.isDirectory(source, LinkOption.NOFOLLOW_LINKS) || !Files.exists(source, LinkOption.NOFOLLOW_LINKS)) {
                continue;
            }
            Path target = root.resolve(name);
            Files.createDirectories(target.getParent());
            known.add(target);
            Files.copy(source, target, LinkOption.NOFOLLOW_LINKS, StandardCopyOption.COPY_ATTRIBUTES);
        }
    }

    /**
     * Устроено как у git worktree: своя папка внутри общей и относительный путь между ними. Плагины, которые читают .git сами,
     * складывают из этих путей свои. Общая папка — ссылки на настоящую.
     */
    private void git(Path original, boolean asMain) throws IOException {
        Repository repository = Repository.of(original);
        if (repository == null) {
            throw new IOException(original + " is not in git");
        }
        if (asMain) {
            Path own = Files.createDirectories(root.resolve(".git"));
            try (Stream<Path> files = Files.list(repository.common())) {
                for (Path file : (Iterable<Path>) files::iterator) {
                    String name = file.getFileName().toString();
                    if (!name.equals("worktrees") && !name.equals("index") && !name.equals("HEAD") && !name.endsWith(".lock")) {
                        Files.createSymbolicLink(own.resolve(name), file);
                    }
                }
            }
            for (String name : new String[]{"HEAD", "index"}) {
                if (Files.exists(repository.own().resolve(name))) {
                    Files.copy(repository.own().resolve(name), own.resolve(name));
                }
            }
            return;
        }
        Path common = Files.createDirectories(folder.resolve("repository"));
        try (Stream<Path> files = Files.list(repository.common())) {
            for (Path file : (Iterable<Path>) files::iterator) {
                String name = file.getFileName().toString();
                if (!name.equals("worktrees") && !name.equals("index") && !name.endsWith(".lock")) {
                    Files.createSymbolicLink(common.resolve(name), file);
                }
            }
        }
        Path own = Files.createDirectories(common.resolve("worktrees").resolve(root.getFileName()));
        for (String name : new String[]{"HEAD", "index"}) {
            if (Files.exists(repository.own().resolve(name))) {
                Files.copy(repository.own().resolve(name), own.resolve(name));
            }
        }
        Files.writeString(own.resolve("commondir"), "../..\n");
        Files.writeString(own.resolve("gitdir"), root.resolve(".git") + "\n");
        Files.writeString(root.resolve(".git"), "gitdir: " + own + "\n");
    }

    /** Убирает всё, чего не было в копии сначала. */
    void clean() throws IOException {
        Files.walkFileTree(root, new SimpleFileVisitor<>() {
            @Override
            public FileVisitResult preVisitDirectory(Path folder, BasicFileAttributes attributes) {
                return folder.equals(root.resolve(".git")) ? FileVisitResult.SKIP_SUBTREE : FileVisitResult.CONTINUE;
            }

            @Override
            public FileVisitResult visitFile(Path file, BasicFileAttributes attributes) throws IOException {
                if (!known.contains(file) && !file.equals(root.resolve(".git"))) {
                    Files.delete(file);
                }
                return FileVisitResult.CONTINUE;
            }

            @Override
            public FileVisitResult postVisitDirectory(Path folder, IOException error) throws IOException {
                try (Stream<Path> left = Files.list(folder)) {
                    if (left.findAny().isPresent()) {
                        return FileVisitResult.CONTINUE;
                    }
                }
                Files.delete(folder);
                return FileVisitResult.CONTINUE;
            }
        });
    }

    /** Копирует то, что настройка создала сама. Папки .gradle — дело самого Gradle, он заводит их заново. */
    void copyCreated(Path target, Path relocated) throws IOException {
        PathScan path = new PathScan(folder.toString());
        Files.walkFileTree(root, new SimpleFileVisitor<>() {
            @Override
            public FileVisitResult preVisitDirectory(Path folder, BasicFileAttributes attributes) {
                if (folder.equals(root.resolve(".git"))) {
                    return FileVisitResult.SKIP_SUBTREE;
                }
                if (folder.getFileName().toString().equals(".gradle")
                    && (folder.equals(root.resolve(".gradle"))
                        || Files.isDirectory(folder.resolve("buildOutputCleanup"))
                        || Files.isDirectory(folder.resolve("configuration-cache"))
                        || Files.isDirectory(folder.resolve("noVersion"))
                        || Files.exists(folder.resolve("workspace-id.txt")))) {
                    return FileVisitResult.SKIP_SUBTREE;
                }
                return FileVisitResult.CONTINUE;
            }

            @Override
            public FileVisitResult visitFile(Path file, BasicFileAttributes attributes) throws IOException {
                // Файл с путём копии годится соседу, только если путь в тексте чисто заменяется меткой и оба близнеца дают один шаблон.
                if (known.contains(file) || file.equals(root.resolve(".git")) || attributes.isSymbolicLink()) {
                    return FileVisitResult.CONTINUE;
                }
                if (!path.isIn(file)) {
                    Path copy = target.resolve(root.relativize(file).toString());
                    Files.createDirectories(copy.getParent());
                    Files.copy(file, copy, LinkOption.NOFOLLOW_LINKS, StandardCopyOption.COPY_ATTRIBUTES);
                } else if (attributes.size() <= (1 << 20)) {
                    String hidden = hideText(file);
                    if (hidden != null) {
                        Path copy = relocated.resolve(root.relativize(file).toString());
                        Files.createDirectories(copy.getParent());
                        Files.writeString(copy, hidden, StandardCharsets.UTF_8);
                    }
                }
                return FileVisitResult.CONTINUE;
            }
        });
    }

    private String hideText(Path file) throws IOException {
        byte[] bytes = Files.readAllBytes(file);
        String text = new String(bytes, StandardCharsets.UTF_8);
        if (!java.util.Arrays.equals(text.getBytes(StandardCharsets.UTF_8), bytes)) {
            return null;
        }
        Paths paths = new Paths(root.toString());
        String hidden = paths.hide(text);
        return paths.obstacles().isEmpty() && !hidden.contains(folder.toString()) ? hidden : null;
    }

    @Override
    public void close() throws IOException {
        Engine.delete(folder);
    }
}
