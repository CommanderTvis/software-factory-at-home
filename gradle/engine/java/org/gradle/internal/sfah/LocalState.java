package org.gradle.internal.sfah;

import java.io.BufferedInputStream;
import java.io.BufferedOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.File;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.LinkOption;
import java.nio.file.Path;
import java.nio.file.attribute.BasicFileAttributes;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.stream.Stream;

/**
 * Местное состояние KSP (@LocalState): память о том, какой исходник во что превратился. Сток не хранит его в кэше, в нём бывают пути, и
 * после итога из кэша KSP начинает с нуля. Здесь оно переезжает вместе с итогом, а пути в нём заменяются точно.
 */
final class LocalState {
    static final String FILE = "local";
    private static final long MOST_BYTES = 256 << 20;

    private record One(String name, Path file, long size, long time) {
    }

    private final List<One> files;

    private LocalState(List<One> files) {
        this.files = files;
    }

    static boolean isThere(File root) {
        String[] names = root.list();
        return names != null && names.length > 0;
    }

    /** Запоминает, какие файлы оставила задача. Читаются они потом, в стороне от сборки. */
    static LocalState look(File folder) throws IOException {
        Path root = folder.toPath();
        List<One> files = new ArrayList<>();
        try (Stream<Path> all = Files.walk(root)) {
            for (Path file : (Iterable<Path>) all::iterator) {
                BasicFileAttributes about = Files.readAttributes(file, BasicFileAttributes.class, LinkOption.NOFOLLOW_LINKS);
                if (about.isDirectory()) {
                    continue;
                }
                if (!about.isRegularFile()) {
                    throw new Pack.Unfit("the local state has a link");
                }
                files.add(new One(root.relativize(file).toString(), file, about.size(), about.lastModifiedTime().to(java.util.concurrent.TimeUnit.NANOSECONDS)));
            }
        }
        return new LocalState(files);
    }

    void write(Path target, Repository repository) throws IOException {
        if (files.stream().mapToLong(One::size).sum() > MOST_BYTES) {
            throw new Pack.Unfit("the local state is too large");
        }
        Paths paths = new Paths(repository.folder().toString());
        List<PathScan> scans = Bases.scans(repository);
        Map<String, byte[]> contents = new LinkedHashMap<>();
        for (One one : files) {
            byte[] data = Files.readAllBytes(one.file);
            BasicFileAttributes now = Files.readAttributes(one.file, BasicFileAttributes.class, LinkOption.NOFOLLOW_LINKS);
            if (data.length != one.size || now.size() != one.size || now.lastModifiedTime().to(java.util.concurrent.TimeUnit.NANOSECONDS) != one.time) {
                throw new Pack.Unfit("the local state has changed: " + one.name);
            }
            contents.put(one.name, data);
        }
        Lookups.hide(contents, paths);
        try (DataOutputStream out = new DataOutputStream(new BufferedOutputStream(Files.newOutputStream(target), 1 << 16))) {
            out.writeInt(contents.size());
            for (Map.Entry<String, byte[]> one : contents.entrySet()) {
                byte[] data = one.getValue();
                boolean java = JavaStream.is(data);
                if (java) {
                    byte[] hidden = JavaStream.change(data, paths::hide);
                    // Обратная замена обязана дать прежние байты: тогда разбор понял файл верно.
                    if (!Arrays.equals(JavaStream.change(hidden, paths::show), data)) {
                        throw new Pack.Unfit("the local state cannot be moved: " + one.getKey());
                    }
                    data = hidden;
                }
                Bases.refuse(scans, one.getKey().endsWith(MapValues.PAGES) ? MapValues.unpack(data) : data, one.getKey());
                out.writeUTF(one.getKey());
                out.writeBoolean(java);
                out.writeInt(data.length);
                out.write(data);
            }
            // Конец нужен, чтобы обрезанный файл не сошёл за целый.
            out.writeInt(END);
        }
        if (!paths.obstacles().isEmpty()) {
            throw new Pack.Unfit(paths.obstacles().toString());
        }
    }

    private static final int END = 0x5fa4;

    static void read(Path source, Repository repository, File folder) throws IOException {
        Paths paths = new Paths(repository.folder().toString());
        Path root = folder.toPath();
        Map<String, byte[]> contents = new LinkedHashMap<>();
        try (DataInputStream in = new DataInputStream(new BufferedInputStream(Files.newInputStream(source), 1 << 16))) {
            for (int count = in.readInt(); count > 0; count--) {
                String name = in.readUTF();
                if (!root.resolve(name).normalize().startsWith(root)) {
                    throw new IOException("the local state leaves its folder");
                }
                boolean java = in.readBoolean();
                byte[] data = new byte[in.readInt()];
                in.readFully(data);
                contents.put(name, java ? JavaStream.change(data, paths::show) : data);
            }
            if (in.readInt() != END) {
                throw new IOException("the local state is damaged");
            }
        }
        Lookups.show(contents, paths);
        for (Map.Entry<String, byte[]> one : contents.entrySet()) {
            Path file = root.resolve(one.getKey());
            Files.createDirectories(file.getParent());
            Files.write(file, one.getValue());
        }
    }
}
