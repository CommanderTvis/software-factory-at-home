package sfah.kotlin;

import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.NoSuchFileException;
import java.nio.file.Path;
import java.nio.file.attribute.FileTime;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.HexFormat;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;

/** Хеши содержимого. Файл не читается заново, пока у него прежние размер, номер и оба времени. */
final class Hashes {
    private record Stamp(Object size, Object inode, Object modified, Object changed) {
    }

    private record Known(Stamp stamp, String hash) {
    }

    private final Map<Path, Known> known = new ConcurrentHashMap<>();

    /** Хеш файла, null — файла нет. */
    String file(Path path) {
        try {
            var before = stamp(path);
            if (known.get(path) instanceof Known(var stamp, var hash) && stamp.equals(before))
                return hash;
            var hash = bytes(Files.readAllBytes(path));
            // Время файла грубое: правка сразу после чтения могла бы получить ту же метку. Свежие файлы не запоминаем.
            if (stamp(path).equals(before) && System.currentTimeMillis() - ((FileTime) before.changed).toMillis() > 100)
                known.put(path, new Known(before, hash));
            return hash;
        } catch (NoSuchFileException missing) {
            return null;
        } catch (IOException error) {
            if (Files.isDirectory(path))
                return null;
            throw new UncheckedIOException(error);
        }
    }

    private static Stamp stamp(Path path) throws IOException {
        var a = Files.readAttributes(path, "unix:size,ino,lastModifiedTime,ctime");
        return new Stamp(a.get("size"), a.get("ino"), a.get("lastModifiedTime"), a.get("ctime"));
    }

    static String bytes(byte[] content) {
        return HexFormat.of().formatHex(sha().digest(content));
    }

    static MessageDigest sha() {
        try {
            return MessageDigest.getInstance("SHA-256");
        } catch (NoSuchAlgorithmException error) {
            throw new IllegalStateException(error);
        }
    }

    /** Хеш последовательности строк: граница между ними тоже учтена. */
    static String of(Iterable<String> parts) {
        var sha = sha();
        for (var part : parts) {
            sha.update(String.valueOf(part).getBytes(StandardCharsets.UTF_8));
            sha.update((byte) 0);
        }
        return HexFormat.of().formatHex(sha.digest());
    }

    static String of(String... parts) {
        return of(java.util.Arrays.asList(parts));
    }
}
