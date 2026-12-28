package org.gradle.internal.sfah;

import org.gradle.internal.hash.Hasher;
import org.gradle.internal.hash.HashCode;
import org.gradle.internal.hash.Hashing;

import java.io.File;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.LinkOption;
import java.nio.file.Path;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;
import java.util.function.Predicate;
import java.util.stream.Stream;

/**
 * Всё, что задача могла прочесть, не объявив: файлы worktree, коммит, метки git и переменные среды. Одинаковый мир в двух worktree значит,
 * что необъявленный вход у них тоже один. Не входят только итоги самих сборок.
 */
final class World {
    /** Столько файлов в папке, скрытой от git, читать ещё не жалко. */
    private static final int MOST = 2000;
    /** Эти переменные оболочка меняет сама, и сборке они ничего не говорят. */
    private static final Set<String> SHELL = Set.of("PWD", "OLDPWD", "SHLVL", "_", "COLUMNS", "LINES");

    private World() {
    }

    /** @return null, если мир не описать: тогда необъявленное чтение не исключить. */
    static HashCode of(Repository repository, Paths paths, Predicate<File> made) throws IOException {
        Hasher hasher = Hashing.newHasher();
        String commit = git(repository.folder(), "rev-parse", "HEAD");
        String tags = git(repository.folder(), "for-each-ref", "--format=%(refname) %(objectname)", "refs/tags");
        // Отличия от коммита: изменённое, новое и скрытое от git.
        String changes = git(repository.folder(), "--no-optional-locks", "-c", "core.quotePath=false", "status", "--porcelain=v1", "-z", "--no-renames",
            "--untracked-files=all", "--ignored=matching");
        if (commit == null || tags == null || changes == null) {
            return null;
        }
        hasher.putString(commit);
        hasher.putString(tags);
        for (String change : changes.split("\0")) {
            if (change.length() < 4) {
                continue;
            }
            String name = change.substring(3);
            // История самого Gradle. У buildSrc она своя, и git её может не скрывать.
            if ((change.startsWith("??") || change.startsWith("!!")) && ("/" + name).contains("/.gradle/")) {
                continue;
            }
            Path file = repository.folder().resolve(name);
            if (!Files.isDirectory(file, LinkOption.NOFOLLOW_LINKS)) {
                add(hasher, paths, repository, file);
            } else if (!isMade(file, made)) {
                try (Stream<Path> inside = Files.walk(file)) {
                    Path[] files = inside.filter(f -> !Files.isDirectory(f, LinkOption.NOFOLLOW_LINKS)).limit(MOST + 1).sorted().toArray(Path[]::new);
                    if (files.length > MOST) {
                        return null;
                    }
                    for (Path one : files) {
                        add(hasher, paths, repository, one);
                    }
                }
            }
        }
        for (Map.Entry<String, String> variable : new TreeMap<>(System.getenv()).entrySet()) {
            if (!SHELL.contains(variable.getKey())) {
                hasher.putString(variable.getKey());
                hasher.putString(paths.hide(variable.getValue()));
            }
        }
        return hasher.hash();
    }

    private static void add(Hasher hasher, Paths paths, Repository repository, Path file) throws IOException {
        hasher.putString(repository.folder().relativize(file).toString());
        if (Files.isSymbolicLink(file)) {
            hasher.putString(paths.hide(Files.readSymbolicLink(file).toString()));
        } else if (Files.isRegularFile(file)) {
            hasher.putBoolean(Files.isExecutable(file));
            hasher.putHash(Hashing.hashFile(file.toFile()));
        }
    }

    /** Папку завела сборка: она объявлена выходом или лежит как build рядом со скриптом другой сборки. */
    private static boolean isMade(Path folder, Predicate<File> made) throws IOException {
        String name = folder.getFileName().toString();
        if (name.equals(".gradle") || made.test(folder.toFile())) {
            return true;
        }
        if (!name.equals("build")) {
            return false;
        }
        // У buildSrc скрипта может и не быть.
        if (folder.getParent().getFileName().toString().equals("buildSrc")) {
            return true;
        }
        try (Stream<Path> siblings = Files.list(folder.getParent())) {
            return siblings.anyMatch(f -> f.toString().endsWith(".gradle") && Files.isRegularFile(f) || f.toString().endsWith(".gradle.kts"));
        }
    }

    private static String git(Path folder, String... arguments) throws IOException {
        String[] command = new String[arguments.length + 1];
        command[0] = "git";
        System.arraycopy(arguments, 0, command, 1, arguments.length);
        Process git = new ProcessBuilder(command).directory(folder.toFile()).redirectError(ProcessBuilder.Redirect.DISCARD)
            .redirectInput(ProcessBuilder.Redirect.from(new File("/dev/null"))).start();
        String text = new String(git.getInputStream().readAllBytes(), StandardCharsets.UTF_8);
        try {
            return git.waitFor() == 0 ? text : null;
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
            return null;
        }
    }
}
