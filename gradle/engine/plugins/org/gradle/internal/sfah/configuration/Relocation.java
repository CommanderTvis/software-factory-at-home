package org.gradle.internal.sfah.configuration;

import org.gradle.internal.fingerprint.CurrentFileCollectionFingerprint;
import org.gradle.internal.hash.HashCode;
import org.gradle.internal.hash.Hasher;
import org.gradle.internal.hash.Hashing;
import org.gradle.internal.sfah.Engine;
import org.gradle.internal.sfah.Paths;

import java.io.File;
import java.io.IOException;
import java.nio.file.Files;
import java.util.concurrent.ConcurrentHashMap;

/**
 * Записи configuration cache не привязаны к папке worktree: путь к ней заменён меткой при записи и возвращается при чтении.
 * Своя метка и у служебной папки git: у каждого worktree она своя, и лежит она вне его. Метка ставится только там, где путь отделён
 * от соседнего текста с обеих сторон, а всё сомнительное делает запись непереносимой и называет причину. В своём worktree запись
 * читается всегда и ничем не отличается от стоковой.
 */
public final class Relocation extends Paths {
    private static final ConcurrentHashMap<String, Relocation> CURRENT = new ConcurrentHashMap<>();

    final Values values = new Values();

    private Relocation(String root) {
        super(root);
    }

    /** Новая запись начинается без прежних причин. */
    public static Relocation start(File root) {
        Relocation relocation = new Relocation(root.getPath());
        CURRENT.put(root.getPath(), relocation);
        return relocation;
    }

    public static Relocation of(File root) {
        return CURRENT.computeIfAbsent(root.getPath(), Relocation::new);
    }

    static void forget(File root) {
        CURRENT.remove(root.getPath());
    }

    /**
     * Служебные файлы git, в которых записано место самого worktree: сравнивать их надо без него. Остальное в них сверяется как есть.
     *
     * @return null, если это обычный файл.
     */
    public static HashCode locationFree(File root, File file) {
        if (!Engine.isActive() || !file.getName().equals(".git") && !file.getName().equals("gitdir") || !file.isFile()) {
            return null;
        }
        Relocation relocation = new Relocation(root.getPath());
        String path = file.getPath();
        boolean own = path.equals(root.getPath() + "/.git") || path.equals(relocation.git() + "/gitdir");
        try {
            return own ? Hashing.hashString(relocation.hide(Files.readString(file.toPath()))) : null;
        } catch (IOException e) {
            return null;
        }
    }

    /** Хеш набора файлов: тот же состав, что у стока, но пути внутри worktree считаются от его корня. */
    public static HashCode hashOf(File root, CurrentFileCollectionFingerprint files) {
        if (!Engine.isActive()) {
            return files.getHash();
        }
        Relocation relocation = of(root);
        String prefix = root.getPath() + "/";
        byte[] rootBytes = root.getPath().getBytes(java.nio.charset.StandardCharsets.UTF_8);
        Hasher hasher = Hashing.newHasher();
        files.getFingerprints().forEach((path, file) -> {
            hasher.putString(relocation.hide(path));
            hasher.putString(file.getType().name());
            hasher.putHash(contentHash(root, prefix, rootBytes, path, file));
        });
        return hasher.hash();
    }

    /** Для текстового файла внутри worktree с его путём (например, plugin-under-test-metadata) сверяется содержимое без привязки к папке. */
    private static HashCode contentHash(File root, String prefix, byte[] rootBytes, String path, org.gradle.internal.fingerprint.FileSystemLocationFingerprint file) {
        if (file.getType() == org.gradle.internal.file.FileType.RegularFile && path.startsWith(prefix)) {
            java.nio.file.Path target = java.nio.file.Path.of(path);
            try {
                if (Files.isRegularFile(target) && Files.size(target) <= (1 << 20)) {
                    byte[] bytes = Files.readAllBytes(target);
                    if (contains(bytes, rootBytes)) {
                        String text = new String(bytes, java.nio.charset.StandardCharsets.UTF_8);
                        if (java.util.Arrays.equals(text.getBytes(java.nio.charset.StandardCharsets.UTF_8), bytes)) {
                            Paths paths = new Paths(root.getPath());
                            String hidden = paths.hide(text);
                            if (paths.obstacles().isEmpty()) {
                                return Hashing.hashString(hidden);
                            }
                        }
                    }
                }
            } catch (IOException ignored) {
                // Файл ушёл или не читается: пусть останется прежний хеш.
            }
        }
        return file.getNormalizedContentHash();
    }

    private static boolean contains(byte[] all, byte[] needle) {
        if (needle.length == 0 || needle.length > all.length) {
            return false;
        }
        byte first = needle[0];
        int limit = all.length - needle.length;
        outer:
        for (int i = 0; i <= limit; i++) {
            if (all[i] != first) {
                continue;
            }
            for (int k = 1; k < needle.length; k++) {
                if (all[i + k] != needle[k]) {
                    continue outer;
                }
            }
            return true;
        }
        return false;
    }
}
