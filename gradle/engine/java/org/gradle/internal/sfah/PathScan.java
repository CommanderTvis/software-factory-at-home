package org.gradle.internal.sfah;

import java.io.BufferedInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.zip.GZIPInputStream;
import java.util.zip.ZipInputStream;

/** Есть ли в файле путь. Архивы просматриваются изнутри: в сжатых данных пути не видно. */
public final class PathScan {
    private static final int DEPTH = 4;

    private final byte[] path;
    private final int[] shift;

    /** Последний символ не сверяется: Kryo помечает им конец строки. */
    public PathScan(String path) {
        this(path.getBytes(StandardCharsets.UTF_8));
    }

    PathScan(byte[] whole) {
        this.path = java.util.Arrays.copyOf(whole, whole.length - 1);
        shift = new int[256];
        java.util.Arrays.fill(shift, this.path.length);
        for (int i = 0; i < this.path.length - 1; i++) {
            shift[this.path[i] & 0xff] = this.path.length - 1 - i;
        }
    }

    public boolean isIn(Path file) throws IOException {
        try (InputStream in = Files.newInputStream(file)) {
            return isIn(in, 0);
        }
    }

    boolean isIn(InputStream content) throws IOException {
        return isIn(content, 0);
    }

    private boolean isIn(InputStream raw, int depth) throws IOException {
        BufferedInputStream in = new BufferedInputStream(raw, 1 << 16);
        in.mark(4);
        byte[] head = in.readNBytes(4);
        in.reset();
        if (depth < DEPTH && head.length == 4 && head[0] == 'P' && head[1] == 'K' && head[2] == 3 && head[3] == 4) {
            ZipInputStream zip = new ZipInputStream(in);
            for (java.util.zip.ZipEntry entry; (entry = zip.getNextEntry()) != null; ) {
                byte[] name = entry.getName().getBytes(StandardCharsets.UTF_8);
                if (find(name, name.length) || !entry.isDirectory() && isIn(zip, depth + 1)) {
                    return true;
                }
            }
            return false;
        }
        if (depth < DEPTH && head.length == 4 && (head[0] & 0xff) == 0x1f && (head[1] & 0xff) == 0x8b) {
            return isIn(new GZIPInputStream(in), depth + 1);
        }
        byte[] buffer = new byte[Math.max(1 << 16, path.length * 4)];
        int kept = 0;
        for (int count; (count = in.read(buffer, kept, buffer.length - kept)) > 0; ) {
            int size = kept + count;
            if (find(buffer, size)) {
                return true;
            }
            kept = Math.min(size, path.length - 1);
            System.arraycopy(buffer, size - kept, buffer, 0, kept);
        }
        return false;
    }

    private boolean find(byte[] data, int size) {
        int last = path.length - 1;
        for (int at = 0; at + last < size; at += shift[data[at + last] & 0xff]) {
            int i = last;
            while (i >= 0 && data[at + i] == path[i]) {
                i--;
            }
            if (i < 0) {
                return true;
            }
        }
        return false;
    }
}
