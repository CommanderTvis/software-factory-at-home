package org.gradle.internal.sfah;

import com.google.common.collect.ImmutableSortedMap;
import com.google.common.io.ByteStreams;
import org.gradle.api.internal.cache.StringInterner;
import org.gradle.caching.internal.packaging.impl.DefaultTarPackerFileSystemSupport;
import org.gradle.internal.file.Deleter;
import org.gradle.internal.file.FileMetadata.AccessType;
import org.gradle.internal.file.FileType;
import org.gradle.internal.file.TreeType;
import org.gradle.internal.file.impl.DefaultFileMetadata;
import org.gradle.internal.hash.HashCode;
import org.gradle.internal.hash.StreamHasher;
import org.gradle.internal.nativeintegration.filesystem.FileSystem;
import org.gradle.internal.snapshot.DirectorySnapshot;
import org.gradle.internal.snapshot.DirectorySnapshotBuilder;
import org.gradle.internal.snapshot.FileSystemLocationSnapshot;
import org.gradle.internal.snapshot.FileSystemSnapshot;
import org.gradle.internal.snapshot.FileSystemSnapshotHierarchyVisitor;
import org.gradle.internal.snapshot.MerkleDirectorySnapshotBuilder;
import org.gradle.internal.snapshot.MissingFileSnapshot;
import org.gradle.internal.snapshot.RegularFileSnapshot;
import org.gradle.internal.snapshot.SnapshotVisitResult;

import java.io.BufferedInputStream;
import java.io.BufferedOutputStream;
import java.io.ByteArrayInputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.io.UncheckedIOException;
import java.nio.ByteBuffer;
import java.nio.channels.Channels;
import java.nio.channels.FileChannel;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardOpenOption;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Deque;
import java.util.List;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Future;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.ThreadPoolExecutor;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;

/**
 * Файлы итога подряд в data и их список в index. Tar из Gradle читается только подряд, а здесь мелкие файлы пишут все ядра.
 * Хеш каждого файла сверяется и при укладке, и при раздаче.
 */
final class Pack {
    static final String DATA = "data";
    static final String INDEX = "index";
    private static final byte END = 0;
    private static final byte FOLDER = 1;
    private static final byte FILE = 2;
    private static final byte MISSING = 3;
    /** Крупнее — через поток, а не целиком в памяти. */
    private static final int LARGE = 4 << 20;
    private static final int THREADS = Runtime.getRuntime().availableProcessors();
    private static final ExecutorService WRITERS = writers();

    private final FileSystem fileSystem;
    private final StreamHasher hasher;
    private final StringInterner strings;
    private final DefaultTarPackerFileSystemSupport places;

    Pack(FileSystem fileSystem, StreamHasher hasher, StringInterner strings, Deleter deleter) {
        this.fileSystem = fileSystem;
        this.hasher = hasher;
        this.strings = strings;
        places = new DefaultTarPackerFileSystemSupport(deleter);
    }

    private static ExecutorService writers() {
        ThreadPoolExecutor pool = new ThreadPoolExecutor(THREADS, THREADS, 10, TimeUnit.SECONDS, new LinkedBlockingQueue<>(), work -> {
            Thread thread = new Thread(work, "sfah outputs writer");
            thread.setDaemon(true);
            return thread;
        });
        pool.allowCoreThreadTimeOut(true);
        return pool;
    }

    /** Места, где лежат выходы: перед раскладкой о них надо забыть. */
    static List<String> roots(List<Tree> trees) {
        return trees.stream().map(tree -> tree.root().getAbsolutePath()).toList();
    }

    record Tree(String name, TreeType type, File root) {
    }

    /** Итог нельзя передать соседу. Это не ошибка. */
    static final class Unfit extends IOException {
        Unfit(String reason) {
            super(reason);
        }
    }

    /** Складывает файлы и отказывается, если их успели изменить, среди них есть ссылки или внутри записан путь. */
    void write(Path folder, String[] about, List<Tree> trees, ImmutableSortedMap<String, FileSystemSnapshot> snapshots, List<PathScan> scans) throws IOException {
        try (FileChannel data = FileChannel.open(folder.resolve(DATA), StandardOpenOption.CREATE_NEW, StandardOpenOption.WRITE, StandardOpenOption.READ);
             DataOutputStream index = new DataOutputStream(new BufferedOutputStream(Files.newOutputStream(folder.resolve(INDEX))))) {
            index.writeInt(about.length);
            for (String text : about) {
                index.writeUTF(text);
            }
            index.writeInt(trees.size());
            OutputStream out = new BufferedOutputStream(Channels.newOutputStream(data), 1 << 18);
            long[] offset = {0};
            for (Tree tree : trees) {
                index.writeUTF(tree.name);
                FileSystemSnapshot snapshot = snapshots.get(tree.name);
                if (snapshot == null) {
                    throw new Unfit("no snapshot of " + tree.name);
                }
                try {
                    write(snapshot, tree, index, out, offset);
                } catch (UncheckedIOException e) {
                    throw e.getCause();
                }
            }
            out.flush();
        }
        for (PathScan scan : scans) {
            each(folder, (name, content) -> {
                if (scan.isIn(content)) {
                    throw new Unfit("the path of the worktree is inside");
                }
            });
        }
    }

    private void write(FileSystemSnapshot snapshot, Tree tree, DataOutputStream index, OutputStream out, long[] offset) {
        int[] roots = {0};
        snapshot.accept(new FileSystemSnapshotHierarchyVisitor() {
            private int depth;

            @Override
            public void enterDirectory(DirectorySnapshot folder) {
                depth++;
            }

            @Override
            public void leaveDirectory(DirectorySnapshot folder) {
                depth--;
                try {
                    index.writeByte(END);
                } catch (IOException e) {
                    throw new UncheckedIOException(e);
                }
            }

            @Override
            public SnapshotVisitResult visitEntry(FileSystemLocationSnapshot entry) {
                try {
                    // О папке сообщают раньше, чем входят в неё.
                    boolean root = depth == 0;
                    if (root) {
                        roots[0]++;
                        if (entry.getType() != FileType.Missing && (entry.getType() == FileType.Directory) != (tree.type == TreeType.DIRECTORY)) {
                            throw new Unfit(entry.getAbsolutePath() + " is a " + entry.getType());
                        }
                    }
                    File file = new File(entry.getAbsolutePath());
                    if (entry instanceof MissingFileSnapshot) {
                        index.writeByte(MISSING);
                    } else if (entry instanceof DirectorySnapshot folder) {
                        if (folder.getAccessType() == AccessType.VIA_SYMLINK) {
                            throw new Unfit("a link " + file);
                        }
                        index.writeByte(FOLDER);
                        index.writeUTF(entry.getName());
                        index.writeInt(fileSystem.getUnixMode(file));
                    } else if (entry instanceof RegularFileSnapshot regular) {
                        if (regular.getMetadata().getAccessType() == AccessType.VIA_SYMLINK) {
                            throw new Unfit("a link " + file);
                        }
                        index.writeByte(FILE);
                        index.writeUTF(entry.getName());
                        index.writeInt(fileSystem.getUnixMode(file));
                        long[] length = {0};
                        HashCode hash;
                        try (InputStream in = Files.newInputStream(file.toPath())) {
                            hash = hasher.hashCopy(in, new java.io.FilterOutputStream(out) {
                                @Override
                                public void write(byte[] bytes, int off, int len) throws IOException {
                                    out.write(bytes, off, len);
                                    length[0] += len;
                                }
                            });
                        }
                        if (!hash.equals(regular.getHash())) {
                            throw new Unfit(file + " has changed");
                        }
                        index.writeLong(offset[0]);
                        index.writeLong(length[0]);
                        index.writeUTF(hash.toString());
                        offset[0] += length[0];
                    }
                    return SnapshotVisitResult.CONTINUE;
                } catch (IOException e) {
                    throw new UncheckedIOException(e);
                }
            }
        });
        if (roots[0] != 1) {
            throw new UncheckedIOException(new Unfit("the output " + tree.name + " has " + roots[0] + " roots"));
        }
    }

    interface Look {
        void at(String name, InputStream content) throws IOException;
    }

    /** Содержимое каждого файла по очереди. */
    static void each(Path folder, Look look) throws IOException {
        Index index = Index.read(folder);
        try (FileChannel data = FileChannel.open(folder.resolve(DATA))) {
            for (Root root : index.roots) {
                for (Entry entry : root.entries) {
                    if (entry.kind == FILE) {
                        look.at(entry.name, slice(data, entry));
                    }
                }
            }
        }
    }

    private static InputStream slice(FileChannel data, Entry entry) throws IOException {
        if (entry.length <= LARGE) {
            return new ByteArrayInputStream(bytes(data, entry));
        }
        return ByteStreams.limit(new BufferedInputStream(new InputStream() {
            private long at = entry.offset;

            @Override
            public int read() {
                throw new UnsupportedOperationException();
            }

            @Override
            public int read(byte[] target, int off, int len) throws IOException {
                int count = data.read(ByteBuffer.wrap(target, off, len), at);
                at += Math.max(count, 0);
                return count;
            }
        }, 1 << 18), entry.length);
    }

    private static byte[] bytes(FileChannel data, Entry entry) throws IOException {
        ByteBuffer buffer = ByteBuffer.allocate((int) entry.length);
        while (buffer.hasRemaining()) {
            if (data.read(buffer, entry.offset + buffer.position()) < 0) {
                throw new IOException("the data end too early");
            }
        }
        return buffer.array();
    }

    private static final class Entry {
        byte kind;
        String name;
        int mode;
        long offset;
        long length;
        HashCode hash;
        File file;
        long modified;
    }

    private record Root(String name, List<Entry> entries) {
    }

    private record Index(String[] about, List<Root> roots) {
        static Index read(Path folder) throws IOException {
            try (DataInputStream in = new DataInputStream(new BufferedInputStream(Files.newInputStream(folder.resolve(INDEX)), 1 << 16))) {
                String[] about = new String[in.readInt()];
                for (int i = 0; i < about.length; i++) {
                    about[i] = in.readUTF();
                }
                List<Root> roots = new ArrayList<>();
                for (int count = in.readInt(); count > 0; count--) {
                    Root root = new Root(in.readUTF(), new ArrayList<>());
                    int depth = 0;
                    do {
                        Entry entry = new Entry();
                        entry.kind = in.readByte();
                        if (entry.kind == FOLDER || entry.kind == FILE) {
                            entry.name = in.readUTF();
                            entry.mode = in.readInt();
                        }
                        if (entry.kind == FILE) {
                            entry.offset = in.readLong();
                            entry.length = in.readLong();
                            entry.hash = HashCode.fromString(in.readUTF());
                        }
                        depth += entry.kind == FOLDER ? 1 : entry.kind == END ? -1 : 0;
                        root.entries.add(entry);
                    } while (depth > 0);
                    roots.add(root);
                }
                return new Index(about, roots);
            }
        }
    }

    record Unpacked(String[] about, ImmutableSortedMap<String, FileSystemSnapshot> snapshots) {
    }

    Unpacked read(Path folder, List<Tree> trees) throws IOException {
        Index index = Index.read(folder);
        if (index.roots.size() != trees.size()) {
            throw new IOException("the shared outputs in " + folder + " have other properties");
        }
        List<Entry> files = new ArrayList<>();
        for (int i = 0; i < trees.size(); i++) {
            Tree tree = trees.get(i);
            Root root = index.roots.get(i);
            if (!tree.name.equals(root.name)) {
                throw new IOException("the shared outputs in " + folder + " have other properties");
            }
            prepare(tree, root, files);
        }
        write(folder, files);
        ImmutableSortedMap.Builder<String, FileSystemSnapshot> snapshots = ImmutableSortedMap.naturalOrder();
        for (int i = 0; i < trees.size(); i++) {
            snapshots.put(trees.get(i).name, snapshot(trees.get(i), index.roots.get(i)));
        }
        return new Unpacked(index.about, snapshots.build());
    }

    /** Папки заводятся сразу, а файлы собираются в общий список. */
    private void prepare(Tree tree, Root root, List<Entry> files) throws IOException {
        Entry first = root.entries.get(0);
        if (first.kind == MISSING) {
            places.ensureFileIsMissing(tree.root);
            return;
        }
        places.ensureDirectoryForTree(tree.type, tree.root);
        if (tree.type == TreeType.FILE) {
            // Права у нового файла должны быть обычные, а прежний мог быть чьей-то жёсткой ссылкой.
            Files.deleteIfExists(tree.root.toPath());
        }
        Deque<File> parents = new ArrayDeque<>();
        for (Entry entry : root.entries) {
            if (entry.kind == END) {
                parents.pop();
                continue;
            }
            // Имя корня у соседа своё.
            entry.file = parents.isEmpty() ? tree.root : new File(parents.peek(), entry.name);
            if (entry.kind == FOLDER) {
                if (!parents.isEmpty()) {
                    Files.createDirectory(entry.file.toPath());
                    fileSystem.chmod(entry.file, entry.mode & 07777);
                }
                parents.push(entry.file);
            } else {
                files.add(entry);
            }
        }
    }

    private void write(Path folder, List<Entry> files) throws IOException {
        if (files.isEmpty()) {
            return;
        }
        try (FileChannel data = FileChannel.open(folder.resolve(DATA))) {
            // Права по умолчанию у всех новых файлов одни: менять их надо только там, где они другие.
            write(data, files.get(0), -1);
            int usual = fileSystem.getUnixMode(files.get(0).file) & 07777;
            AtomicInteger next = new AtomicInteger(1);
            List<Future<?>> parts = new ArrayList<>();
            for (int i = 1; i < Math.min(THREADS, files.size()); i++) {
                parts.add(WRITERS.submit(() -> {
                    writeFrom(data, files, next, usual);
                    return null;
                }));
            }
            IOException failure = null;
            try {
                writeFrom(data, files, next, usual);
            } catch (IOException e) {
                failure = e;
            }
            for (Future<?> part : parts) {
                try {
                    part.get();
                } catch (ExecutionException e) {
                    failure = e.getCause() instanceof IOException io ? io : new IOException(e.getCause());
                } catch (InterruptedException e) {
                    // Данные закрывать рано: другие ещё пишут.
                    next.set(files.size());
                    failure = new IOException(e);
                    Thread.currentThread().interrupt();
                    break;
                }
            }
            if (failure != null) {
                throw failure;
            }
            // Первый файл записан раньше, чем стали известны обычные права.
            if ((files.get(0).mode & 07777) != usual) {
                fileSystem.chmod(files.get(0).file, files.get(0).mode & 07777);
            }
        }
    }

    private void writeFrom(FileChannel data, List<Entry> files, AtomicInteger next, int usual) throws IOException {
        for (int from; (from = next.getAndAdd(16)) < files.size(); ) {
            for (Entry entry : files.subList(from, Math.min(from + 16, files.size()))) {
                write(data, entry, usual);
            }
        }
    }

    private void write(FileChannel data, Entry entry, int usual) throws IOException {
        Path file = entry.file.toPath();
        HashCode hash;
        if (entry.length <= LARGE) {
            byte[] bytes = bytes(data, entry);
            hash = hasher.hash(new ByteArrayInputStream(bytes));
            Files.write(file, bytes);
        } else {
            try (OutputStream out = Files.newOutputStream(file)) {
                hash = hasher.hashCopy(slice(data, entry), out);
            }
        }
        if (!hash.equals(entry.hash)) {
            throw new IOException("the shared data of " + file + " are damaged");
        }
        if (usual >= 0 && (entry.mode & 07777) != usual) {
            fileSystem.chmod(entry.file, entry.mode & 07777);
        }
        entry.modified = entry.file.lastModified();
    }

    private FileSystemSnapshot snapshot(Tree tree, Root root) {
        Entry first = root.entries.get(0);
        if (first.kind == MISSING) {
            return new MissingFileSnapshot(strings.intern(tree.root.getAbsolutePath()), AccessType.DIRECT);
        }
        if (first.kind == FILE) {
            return regular(first);
        }
        DirectorySnapshotBuilder builder = MerkleDirectorySnapshotBuilder.noSortingRequired();
        for (Entry entry : root.entries) {
            if (entry.kind == FOLDER) {
                builder.enterDirectory(AccessType.DIRECT, strings.intern(entry.file.getAbsolutePath()), strings.intern(entry.file.getName()),
                    DirectorySnapshotBuilder.EmptyDirectoryHandlingStrategy.INCLUDE_EMPTY_DIRS);
            } else if (entry.kind == END) {
                builder.leaveDirectory();
            } else {
                builder.visitLeafElement(regular(entry));
            }
        }
        return builder.getResult();
    }

    private RegularFileSnapshot regular(Entry entry) {
        return new RegularFileSnapshot(strings.intern(entry.file.getAbsolutePath()), strings.intern(entry.file.getName()), entry.hash,
            DefaultFileMetadata.file(entry.modified, entry.length, AccessType.DIRECT));
    }
}
