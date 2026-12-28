package org.gradle.internal.sfah;

import com.google.common.collect.ImmutableMap;
import com.google.common.collect.ImmutableMultimap;
import com.google.common.collect.ImmutableSortedMap;
import org.gradle.api.internal.cache.StringInterner;
import org.gradle.caching.internal.origin.OriginMetadata;
import org.gradle.internal.execution.history.impl.FileCollectionFingerprintSerializer;
import org.gradle.internal.execution.history.impl.SerializableFileCollectionFingerprint;
import org.gradle.internal.fingerprint.CurrentFileCollectionFingerprint;
import org.gradle.internal.fingerprint.FileCollectionFingerprint;
import org.gradle.internal.fingerprint.FileSystemLocationFingerprint;
import org.gradle.internal.file.TreeType;
import org.gradle.internal.hash.HashCode;
import org.gradle.internal.serialize.InputStreamBackedDecoder;
import org.gradle.internal.serialize.OutputStreamBackedEncoder;
import org.gradle.internal.snapshot.FileSystemSnapshot;
import org.jspecify.annotations.Nullable;

import java.io.BufferedInputStream;
import java.io.ByteArrayInputStream;
import java.io.BufferedOutputStream;
import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.charset.Charset;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.NoSuchFileException;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.nio.file.StandardOpenOption;
import java.nio.file.attribute.FileTime;
import java.time.Duration;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collection;
import java.util.Comparator;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.UUID;
import java.util.concurrent.ConcurrentHashMap;
import java.util.function.UnaryOperator;
import java.util.stream.Stream;

/**
 * Состояния инкрементальных задач: итог и отпечатки входов, из которых он вышел. Семейство — всё, что обязано совпасть: задача, её код,
 * параметры и файлы, перемен в которых она не различает. Лежат среди итогов {@link Outputs}, под общим с ними пределом места:
 * outputs/b0..bf/семейство-номер, внутри files с самими файлами, inputs с отпечатками и local с местным состоянием.
 */
final class Bases {
    private static final String INPUTS = "inputs";
    private static final int MOST = 8;
    private static final long MOST_LOG = 4 << 20;
    /** Состав уже прочитанных состояний. На диске они не меняются, только исчезают. */
    private static final Map<Path, Shape> SHAPES = new ConcurrentHashMap<>();

    private final Pack pack;
    private final FileCollectionFingerprintSerializer serializer;
    private final String build;

    Bases(Pack pack, StringInterner strings, String build) {
        this.pack = pack;
        serializer = new FileCollectionFingerprintSerializer(strings);
        this.build = build;
    }

    /** Состав разностных входов без мест: имя файла внутри набора, его содержимое и сколько раз такая пара встретилась. */
    record Shape(Map<String, Map<String, Integer>> sets, Set<String> java, int size) {
        /** Дальше любого состояния, где всё Java на месте. */
        private static final int LOST = 1 << 20;

        static Shape of(Map<String, ? extends FileCollectionFingerprint> inputs) {
            Map<String, Map<String, Integer>> sets = new HashMap<>();
            Set<String> java = new HashSet<>();
            int size = 0;
            for (Map.Entry<String, ? extends FileCollectionFingerprint> input : inputs.entrySet()) {
                Map<String, Integer> set = new HashMap<>();
                Collection<FileSystemLocationFingerprint> files = input.getValue().getFingerprints().values();
                files.forEach(file -> set.merge(file.getNormalizedPath() + '\0' + file.getNormalizedContentHash(), 1, Integer::sum));
                sets.put(input.getKey(), set);
                if (input.getKey().equals("javaSources")) {
                    files.forEach(file -> java.add(file.getNormalizedPath()));
                }
                size += files.size();
            }
            return new Shape(sets, java, size);
        }

        /**
         * Сколько файлов отличается у этого состояния и нужного. Изменённый считается один раз, а не дважды.
         * Если файла Java больше нет, компилятор Kotlin собирает модуль целиком. Так бывает с классом, который плагин Android создал из
         * разметки: состояние с лишним классом хуже любого другого.
         */
        int distance(Shape other) {
            if (!sets.keySet().equals(other.sets.keySet())) {
                return Integer.MAX_VALUE;
            }
            int all = 0;
            for (Map.Entry<String, Map<String, Integer>> set : sets.entrySet()) {
                Map<String, Integer> theirs = other.sets.get(set.getKey());
                all += Math.max(extra(set.getValue(), theirs), extra(theirs, set.getValue()));
            }
            return other.java.containsAll(java) ? all : all + LOST;
        }

        private static int extra(Map<String, Integer> one, Map<String, Integer> two) {
            int extra = 0;
            for (Map.Entry<String, Integer> file : one.entrySet()) {
                extra += Math.max(0, file.getValue() - two.getOrDefault(file.getKey(), 0));
            }
            return extra;
        }
    }

    record Found(Path folder, int distance) {
    }

    /** @param changed выходы, файлы которых после раздачи изменены: снимок им нужен новый. */
    record Taken(OriginMetadata origin, ImmutableSortedMap<String, FileSystemSnapshot> snapshots, Set<String> changed, Map<String, FileCollectionFingerprint> inputs) {
    }

    private static Path shelf(HashCode family) {
        return Engine.home().resolve("outputs").resolve("b" + family.toString().charAt(0));
    }

    private static List<Path> states(HashCode family) {
        try (Stream<Path> all = Files.list(shelf(family))) {
            return all.filter(f -> f.getFileName().toString().startsWith(family + "-")).toList();
        } catch (IOException none) {
            return List.of();
        }
    }

    /** @return null, если в семействе ничего нет. */
    Found nearest(HashCode family, Shape wanted) {
        Found best = null;
        for (Path folder : states(family)) {
            Shape shape;
            try {
                shape = SHAPES.get(folder);
                if (shape == null) {
                    shape = Shape.of(readInputs(folder, UnaryOperator.identity()));
                    SHAPES.put(folder, shape);
                }
            } catch (IOException | RuntimeException damaged) {
                continue;
            }
            int distance = shape.distance(wanted);
            if (best == null || distance < best.distance) {
                best = new Found(folder, distance);
            }
        }
        return best;
    }

    /** Отличаются ли классы других модулей. У Kotlin они сведены к видимой части, и правка тела там ничего не меняет. */
    static boolean hasOtherLibraries(Found found, Shape wanted) {
        Shape shape = SHAPES.get(found.folder);
        return shape == null || wanted.sets.entrySet().stream()
            .anyMatch(set -> set.getKey().toLowerCase(java.util.Locale.ROOT).contains("classpath") && !set.getValue().equals(shape.sets.get(set.getKey())));
    }

    Taken take(Found found, Repository repository, List<Pack.Tree> trees, @Nullable File local) throws IOException {
        Path files = found.folder.resolve("files");
        try {
            Files.setLastModifiedTime(files.resolve(Pack.INDEX), FileTime.fromMillis(System.currentTimeMillis()));
            Paths paths = new Paths(repository.folder().toString());
            Map<String, FileCollectionFingerprint> inputs = readInputs(found.folder, paths::show);
            Pack.Unpacked unpacked = pack.read(files, trees);
            Path state = found.folder.resolve(LocalState.FILE);
            if (local != null && Files.exists(state)) {
                LocalState.read(state, repository, local);
            }
            // Метаданные kapt называют файлы Kotlin полными путями.
            UnaryOperator<String> move = KaptMetadata.move(unpacked.about()[4], repository.folder().toString());
            Set<String> changed = new HashSet<>();
            for (Pack.Tree tree : trees) {
                if (tree.type() != TreeType.DIRECTORY || !tree.root().exists()) {
                    continue;
                }
                List<Path> metadata;
                try (Stream<Path> all = Files.walk(tree.root().toPath())) {
                    metadata = all.filter(f -> f.toString().endsWith(KaptMetadata.NAME)).toList();
                }
                for (Path file : metadata) {
                    Files.write(file, KaptMetadata.change(Files.readAllBytes(file), move));
                    changed.add(tree.name());
                }
            }
            return new Taken(new OriginMetadata(unpacked.about()[0], HashCode.fromString(unpacked.about()[2]), Duration.ofMillis(Long.parseLong(unpacked.about()[1]))), unpacked.snapshots(), changed, inputs);
        } catch (IOException | RuntimeException e) {
            SHAPES.remove(found.folder);
            Engine.delete(found.folder);
            throw e;
        }
    }

    void put(HashCode family, String identity, Repository repository, Shape shape, Map<String, CurrentFileCollectionFingerprint> inputs, List<Pack.Tree> trees,
             ImmutableSortedMap<String, FileSystemSnapshot> snapshots, @Nullable LocalState local, @Nullable Map<String, Outline> outlines, Duration time) {
        Outputs.BACKGROUND.execute(() -> {
            try {
                store(family, identity, repository, shape, inputs, trees, snapshots, local, outlines, time);
            } catch (IOException | RuntimeException e) {
                count(identity, "not stored", e.toString(), 0);
            }
        });
    }

    private void store(HashCode family, String identity, Repository repository, Shape shape, Map<String, CurrentFileCollectionFingerprint> inputs, List<Pack.Tree> trees,
                       ImmutableSortedMap<String, FileSystemSnapshot> snapshots, @Nullable LocalState local, @Nullable Map<String, Outline> outlines, Duration time) throws IOException {
        Path shelf = Files.createDirectories(shelf(family));
        Path draft = Files.createDirectory(shelf.resolve("." + UUID.randomUUID()));
        try {
            Paths paths = new Paths(repository.folder().toString());
            Map<String, FileCollectionFingerprint> hidden = new HashMap<>();
            inputs.forEach((name, files) -> hidden.put(name, files.archive((all, roots, strategy) -> moved(all, roots, strategy, paths::hide))));
            if (!paths.obstacles().isEmpty()) {
                throw new Pack.Unfit(paths.obstacles().toString());
            }
            try (OutputStream out = new BufferedOutputStream(Files.newOutputStream(draft.resolve(INPUTS)), 1 << 16)) {
                OutputStreamBackedEncoder encoder = new OutputStreamBackedEncoder(out);
                encoder.writeSmallInt(hidden.size());
                for (Map.Entry<String, FileCollectionFingerprint> input : hidden.entrySet()) {
                    encoder.writeString(input.getKey());
                    serializer.write(encoder, input.getValue());
                }
                encoder.flush();
            } catch (IOException | RuntimeException e) {
                throw e;
            } catch (Exception e) {
                throw new IOException(e);
            }
            String root = repository.folder().toString();
            Path packed = Files.createDirectory(draft.resolve("files"));
            pack.write(packed, new String[]{build, Long.toString(time.toMillis()), family.toString(), identity, root}, trees, snapshots, List.of());
            List<PathScan> scans = scans(repository);
            Pack.each(packed, (name, content) -> {
                byte[] data = content.readAllBytes();
                if (name.endsWith(KaptMetadata.NAME)) {
                    if (!Arrays.equals(KaptMetadata.change(data, UnaryOperator.identity()), data)) {
                        throw new Pack.Unfit("unknown kapt metadata " + name);
                    }
                    data = KaptMetadata.change(data, KaptMetadata.move(root, ""));
                } else if (name.endsWith(MapValues.PAGES)) {
                    data = MapValues.unpack(data);
                }
                refuse(scans, data, name);
            });
            if (outlines != null) {
                Links.write(draft.resolve(Links.FILE), outlines);
            }
            if (local != null) {
                try {
                    local.write(draft.resolve(LocalState.FILE), repository);
                } catch (IOException | RuntimeException e) {
                    // Без него состояние годится, только задача начнёт с нуля.
                    Files.deleteIfExists(draft.resolve(LocalState.FILE));
                    count(identity, "no local state", e.toString(), 0);
                }
            }
            Path target = shelf.resolve(family + "-" + UUID.randomUUID().toString().substring(0, 8));
            Files.move(draft, target, StandardCopyOption.ATOMIC_MOVE);
            SHAPES.put(target, shape);
        } finally {
            Engine.delete(draft);
        }
        forgetOld(family);
        Outputs.clean();
    }

    /** Корень worktree и его папка git. Кэши Kotlin пишут строки и по байту на букву, и по два. */
    static List<PathScan> scans(Repository repository) {
        List<PathScan> scans = new ArrayList<>();
        for (String path : repository.isMain() ? List.of(repository.folder().toString()) : List.of(repository.folder().toString(), repository.own().toString())) {
            for (Charset charset : List.of(StandardCharsets.UTF_8, StandardCharsets.UTF_16LE, StandardCharsets.UTF_16BE)) {
                scans.add(new PathScan(path.getBytes(charset)));
            }
        }
        return scans;
    }

    static void refuse(List<PathScan> scans, byte[] data, String name) throws IOException {
        for (PathScan scan : scans) {
            if (scan.isIn(new ByteArrayInputStream(data))) {
                throw new Pack.Unfit("the path of the worktree is inside " + name);
            }
        }
    }

    /** В семействе остаются те, что брали недавно. */
    private static void forgetOld(HashCode family) throws IOException {
        record Old(Path folder, long time) {
        }
        List<Old> all = new ArrayList<>();
        for (Path folder : states(family)) {
            try {
                all.add(new Old(folder, Files.getLastModifiedTime(folder.resolve("files").resolve(Pack.INDEX)).toMillis()));
            } catch (NoSuchFileException gone) {
                // Уже убрал другой демон.
            }
        }
        all.sort(Comparator.comparingLong(Old::time));
        for (Old old : all.subList(0, Math.max(0, all.size() - MOST))) {
            SHAPES.remove(old.folder);
            Engine.delete(old.folder);
        }
    }

    private static FileCollectionFingerprint moved(Map<String, FileSystemLocationFingerprint> files, ImmutableMultimap<String, HashCode> roots, HashCode strategy, UnaryOperator<String> place) {
        // Порядок важен: на пути классов он часть смысла.
        ImmutableMap.Builder<String, FileSystemLocationFingerprint> all = ImmutableMap.builderWithExpectedSize(files.size());
        files.forEach((path, file) -> all.put(place.apply(path), file));
        ImmutableMultimap.Builder<String, HashCode> places = ImmutableMultimap.builder();
        roots.entries().forEach(root -> places.put(place.apply(root.getKey()), root.getValue()));
        return new SerializableFileCollectionFingerprint(all.build(), places.build(), strategy);
    }

    private Map<String, FileCollectionFingerprint> readInputs(Path folder, UnaryOperator<String> place) throws IOException {
        try (InputStream in = new BufferedInputStream(Files.newInputStream(folder.resolve(INPUTS)), 1 << 16)) {
            InputStreamBackedDecoder decoder = new InputStreamBackedDecoder(in);
            Map<String, FileCollectionFingerprint> inputs = new HashMap<>();
            for (int count = decoder.readSmallInt(); count > 0; count--) {
                String name = decoder.readString();
                FileCollectionFingerprint files = serializer.read(decoder);
                inputs.put(name, files instanceof SerializableFileCollectionFingerprint known ? moved(known.getFingerprints(), known.getRootHashes(), known.getStrategyConfigurationHash(), place) : files);
            }
            return inputs;
        }
    }

    /** Откуда начала каждая инкрементальная задача и почему: по этим строкам видно, сколько раз модуль всё-таки собран целиком. */
    static synchronized void count(String task, String start, String why, int distance) {
        Path file = Engine.home().resolve("incremental.tsv");
        try {
            if (Files.exists(file) && Files.size(file) > MOST_LOG) {
                Files.move(file, file.resolveSibling("incremental.old.tsv"), StandardCopyOption.REPLACE_EXISTING);
            }
            Files.writeString(file, String.join("\t", Long.toString(System.currentTimeMillis()), task, start, Integer.toString(distance), why.replaceAll("\\s+", " ")) + "\n",
                StandardCharsets.UTF_8, StandardOpenOption.CREATE, StandardOpenOption.APPEND);
        } catch (IOException ignored) {
            // Без журнала сборка идёт так же.
        }
    }
}
