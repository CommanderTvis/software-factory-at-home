package org.gradle.internal.sfah;

import org.gradle.internal.hash.Hasher;
import org.gradle.internal.hash.HashCode;
import org.gradle.internal.hash.Hashing;
import org.jspecify.annotations.Nullable;
import org.objectweb.asm.ClassReader;
import org.objectweb.asm.ClassWriter;
import org.objectweb.asm.Opcodes;

import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.nio.file.FileVisitResult;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.SimpleFileVisitor;
import java.nio.file.StandardOpenOption;
import java.nio.file.attribute.BasicFileAttributes;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collection;
import java.util.Collections;
import java.util.Enumeration;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeSet;
import java.util.concurrent.ConcurrentHashMap;
import java.util.function.BiPredicate;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;

/**
 * Какие классы тестов незачем отдавать процессу, когда выбраны несколько тестов по образцу вида {@code *FooTest}. Сток отдаёт все классы
 * модуля, и JUnit загружает каждый, чтобы узнать имена его методов. Имена видны и в самом файле класса.
 *
 * <p>Класс пропускается, если выполнены оба условия. Ни одна пара «класс, метод» из него, вложенных в него и его предков образцу не подходит.
 * И JUnit на этой машине его уже разбирал без замечаний, причём с тех пор не изменилось ничего, что при этом читается: сам класс, предки,
 * объявления всех упомянутых классов, библиотеки, настройки JUnit и параметры JVM. Тела методов других классов при разборе не читаются.
 *
 * <p>Знание относится к движкам JUnit, которые судят о классе по его объявлению. При любом другом на class path не пропускается ничего.
 */
public final class Discovery {
    private static final String ENGINES = "META-INF/services/org.junit.platform.engine.TestEngine";
    private static final String SERVICES = "META-INF/services/org.junit.";
    private static final String JUPITER = "org.junit.jupiter.engine.JupiterTestEngine";
    private static final String VINTAGE = "org.junit.vintage.engine.VintageTestEngine";
    /** Эти службы видят и те классы, которые образцу не подошли. */
    private static final Set<String> WATCHERS = Set.of("org.junit.platform.launcher.PostDiscoveryFilter", "org.junit.platform.launcher.LauncherDiscoveryListener",
        "org.junit.platform.launcher.LauncherInterceptor");
    /** В архиве больше этого классы по одному не разбираются: он меняется целиком. */
    private static final int MOST_ENTRIES = 5000;
    private static final int MOST_KNOWN = 200_000;
    private static final long MOST_STORED = 16L << 20;
    private static final int KEY = 16;

    /** Разобранные файлы. Файл с тем же размером и временем считается прежним, как и у самого Gradle. */
    private static final Map<String, Known<ClassFile>> CLASSES = new ConcurrentHashMap<>();
    private static final Map<String, Known<Archive>> ARCHIVES = new ConcurrentHashMap<>();
    /** Состояния классов, которые JUnit разобрал без замечаний. */
    private static @Nullable Set<ByteBuffer> clean;

    private record Known<T>(long size, long time, T value) {
    }

    /**
     * @param hash весь файл
     * @param shape объявления без тел
     * @param shapeRefs классы, названные в объявлениях
     * @param refs все названные классы
     * @param parents предок и интерфейсы
     * @param nested вложенные в него
     */
    private record ClassFile(String name, HashCode hash, HashCode shape, String[] shapeRefs, String[] refs, String[] parents, String[] nested, String[] methods) {
    }

    /** @param classes null: архив входит целиком. */
    private record Archive(HashCode hash, @Nullable List<ClassFile> classes, Map<String, String> junit) {
    }

    /** Классы проекта по имени. Одинаковые имена бывают в разных папках: значение имеют все. */
    private final Map<String, List<ClassFile>> classes = new HashMap<>();
    private final HashCode settings;
    private final boolean vintage;
    private final Map<String, HashCode> shapes = new HashMap<>();

    private Discovery(HashCode settings, boolean vintage) {
        this.settings = settings;
        this.vintage = vintage;
    }

    /**
     * @param classPath class path тестов по порядку
     * @param settings всё остальное, что задаёт запуск процесса и JUnit, без имён выбранных тестов
     * @param folder папка, в которой он работает
     * @return null, если о разборе судить нельзя
     */
    public static @Nullable Discovery of(Collection<File> classPath, Collection<String> settings, File folder) {
        if (!Engine.isActive()) {
            return null;
        }
        try {
            Repository repository = Repository.of(folder.toPath());
            String root = repository == null ? folder.getCanonicalPath() : repository.folder().toString();
            Hasher hasher = Hashing.newHasher();
            for (String setting : settings) {
                if (setting.startsWith("@") || setting.contains("testclass.order")) {
                    return null;
                }
                hasher.putString(setting.replace(root, "<root>"));
            }
            Set<String> engines = new HashSet<>();
            List<ClassFile> own = new ArrayList<>();
            for (File file : classPath) {
                Archive part = file.isDirectory() ? folder(file.toPath()) : file.isFile() ? archive(file) : null;
                if (part == null) {
                    hasher.putString("nothing");
                    continue;
                }
                hasher.putString(part.classes == null ? part.hash.toString() : "classes");
                for (Map.Entry<String, String> entry : part.junit.entrySet()) {
                    hasher.putString(entry.getKey());
                    hasher.putString(entry.getValue());
                    if (entry.getKey().equals(ENGINES)) {
                        entry.getValue().lines().map(l -> l.replaceFirst("#.*", "").trim()).filter(l -> !l.isEmpty()).forEach(engines::add);
                    } else if (WATCHERS.contains(entry.getKey().replace("META-INF/services/", ""))
                        || entry.getValue().contains("testclass.order")) {
                        return null;
                    }
                }
                if (part.classes != null) {
                    own.addAll(part.classes);
                }
            }
            boolean vintage = engines.remove(VINTAGE);
            if (!engines.equals(Set.of(JUPITER))) {
                return null;
            }
            Discovery discovery = new Discovery(hasher.hash(), vintage);
            for (ClassFile one : own) {
                discovery.classes.computeIfAbsent(one.name, n -> new ArrayList<>(1)).add(one);
            }
            return discovery;
        } catch (IOException | RuntimeException e) {
            return null;
        }
    }

    /** @return null: класс отдаётся процессу и ничего о нём не запоминается. */
    public @Nullable Candidate candidate(String className) {
        String name = className.replace('.', '/');
        // Разбор класса читает и его тело, и предков, и всё вложенное: связывание проверяет байт-код.
        Set<String> deep = new TreeSet<>();
        ArrayDeque<String> queue = new ArrayDeque<>(List.of(name));
        while (!queue.isEmpty()) {
            String next = queue.poll();
            if (!deep.add(next)) {
                continue;
            }
            List<ClassFile> found = classes.get(next);
            if (found == null) {
                return null;
            }
            for (ClassFile one : found) {
                queue.addAll(Arrays.asList(one.nested));
                for (String parent : one.parents) {
                    // Методы библиотечного предка отсюда не видны.
                    if (classes.containsKey(parent) || !isPlain(parent)) {
                        queue.add(parent);
                    }
                }
            }
        }
        Hasher hasher = Hashing.newHasher();
        hasher.putHash(settings);
        hasher.putString(name);
        Set<String> refs = new TreeSet<>();
        Set<String> methods = new HashSet<>();
        for (String one : deep) {
            for (ClassFile file : classes.get(one)) {
                hasher.putHash(file.hash);
                refs.addAll(Arrays.asList(file.refs));
                Collections.addAll(methods, file.methods);
            }
        }
        if (vintage && (methods.contains("suite") || refs.stream().anyMatch(Discovery::isJUnit4))) {
            return null;
        }
        for (String ref : refs) {
            hasher.putHash(shape(ref));
        }
        return new Candidate(ByteBuffer.wrap(hasher.hash().toByteArray(), 0, KEY).slice(), deep.stream().map(n -> n.replace('/', '.')).toList(), methods);
    }

    public record Candidate(ByteBuffer key, List<String> classes, Set<String> methods) {
        public boolean isKnown() {
            return known().contains(key);
        }

        /** @param matches подходит ли образцу класс с методом или, если метод null, класс сам по себе. */
        public boolean mayMatch(BiPredicate<String, @Nullable String> matches) {
            for (String name : classes) {
                if (matches.test(name, null)) {
                    return true;
                }
                for (String method : methods) {
                    if (matches.test(name, method)) {
                        return true;
                    }
                }
            }
            return false;
        }
    }

    private static boolean isPlain(String parent) {
        return parent.equals("java/lang/Object") || parent.equals("java/lang/Record") || parent.equals("java/lang/annotation/Annotation") || parent.equals("kotlin/Metadata");
    }

    private static boolean isJUnit4(String name) {
        return name.startsWith("junit/") || name.startsWith("org/junit/") && !name.startsWith("org/junit/jupiter/") && !name.startsWith("org/junit/platform/commons/");
    }

    /** Состояние объявлений класса и всего, до чего можно дойти от них по объявлениям. Взаимные ссылки образуют одну группу с общим состоянием. */
    private HashCode shape(String start) {
        HashCode ready = shapes.get(start);
        if (ready != null) {
            return ready;
        }
        // Алгоритм Тарьяна без рекурсии: цепочки объявлений в больших проектах длиннее стека.
        Map<String, int[]> marks = new HashMap<>();
        ArrayDeque<String> group = new ArrayDeque<>();
        ArrayDeque<Visit> path = new ArrayDeque<>();
        path.push(new Visit(start, targets(start)));
        marks.put(start, new int[]{0, 0});
        group.push(start);
        while (!path.isEmpty()) {
            Visit visit = path.peek();
            int[] mark = marks.get(visit.name);
            if (visit.next < visit.targets.length) {
                String target = visit.targets[visit.next++];
                if (shapes.containsKey(target)) {
                    continue;
                }
                int[] seen = marks.get(target);
                if (seen == null) {
                    int number = marks.size();
                    marks.put(target, new int[]{number, number});
                    group.push(target);
                    path.push(new Visit(target, targets(target)));
                } else {
                    // Всё, что уже отмечено и ещё не посчитано, лежит в текущей цепочке групп.
                    mark[1] = Math.min(mark[1], seen[0]);
                }
                continue;
            }
            path.pop();
            if (!path.isEmpty()) {
                int[] above = marks.get(path.peek().name);
                above[1] = Math.min(above[1], mark[1]);
            }
            if (mark[0] != mark[1]) {
                continue;
            }
            Set<String> members = new TreeSet<>();
            String member;
            do {
                member = group.pop();
                members.add(member);
            } while (!member.equals(visit.name));
            Hasher hasher = Hashing.newHasher();
            Set<String> outside = new TreeSet<>();
            for (String one : members) {
                hasher.putString(one);
                for (ClassFile file : classes.getOrDefault(one, List.of())) {
                    hasher.putHash(file.shape);
                }
                for (String target : targets(one)) {
                    if (!members.contains(target)) {
                        outside.add(target);
                    }
                }
            }
            for (String target : outside) {
                hasher.putHash(shapes.get(target));
            }
            HashCode hash = hasher.hash();
            for (String one : members) {
                shapes.put(one, hash);
            }
        }
        return shapes.get(start);
    }

    private static final class Visit {
        final String name;
        final String[] targets;
        int next;

        Visit(String name, String[] targets) {
            this.name = name;
            this.targets = targets;
        }
    }

    private String[] targets(String name) {
        List<ClassFile> found = classes.get(name);
        if (found == null) {
            return new String[0];
        }
        if (found.size() == 1) {
            return found.get(0).shapeRefs;
        }
        return found.stream().flatMap(f -> Arrays.stream(f.shapeRefs)).distinct().toArray(String[]::new);
    }

    /** Запоминает классы, которые JUnit разобрал без замечаний. */
    public static void learn(Collection<Candidate> candidates) {
        ByteBuffer added = ByteBuffer.allocate(candidates.size() * KEY);
        Set<ByteBuffer> known = known();
        for (Candidate candidate : candidates) {
            if (known.add(candidate.key)) {
                added.put(candidate.key.duplicate());
            }
        }
        if (added.position() == 0) {
            return;
        }
        try {
            Path store = store();
            if (Files.exists(store) && Files.size(store) > MOST_STORED) {
                Files.delete(store);
            }
            Files.write(store, Arrays.copyOf(added.array(), added.position()), StandardOpenOption.CREATE, StandardOpenOption.APPEND);
        } catch (IOException e) {
            // Останется в памяти этого демона.
        }
    }

    /** Строка на запуск тестов с образцом: сколько классов процессу не отдано и сколько отдано. По ней проверки видят, что пропуск работает. */
    public static void journal(int skipped, int sent) {
        try {
            Files.writeString(Engine.home().resolve("discovery.tsv"), skipped + "\t" + sent + "\n", StandardOpenOption.CREATE, StandardOpenOption.APPEND);
        } catch (IOException e) {
            // Журнал никому не нужен для работы.
        }
    }

    private static Path store() {
        return Engine.home().resolve("discovery.bin");
    }

    private static synchronized Set<ByteBuffer> known() {
        if (clean == null) {
            Set<ByteBuffer> read = ConcurrentHashMap.newKeySet();
            try {
                byte[] all = Files.readAllBytes(store());
                for (int at = 0; at + KEY <= all.length; at += KEY) {
                    read.add(ByteBuffer.wrap(all, at, KEY).slice());
                }
            } catch (IOException e) {
                // Ещё ничего не записано.
            }
            clean = read;
        }
        return clean;
    }

    private static Archive folder(Path folder) throws IOException {
        List<ClassFile> found = new ArrayList<>();
        Map<String, String> junit = new java.util.TreeMap<>();
        Files.walkFileTree(folder, new SimpleFileVisitor<>() {
            @Override
            public FileVisitResult visitFile(Path file, BasicFileAttributes attributes) throws IOException {
                String name = file.toString();
                if (name.endsWith(".class")) {
                    Known<ClassFile> known = CLASSES.get(name);
                    if (known == null || known.size != attributes.size() || known.time != nanos(attributes)) {
                        if (CLASSES.size() > MOST_KNOWN) {
                            CLASSES.clear();
                        }
                        known = new Known<>(attributes.size(), nanos(attributes), parse(Files.readAllBytes(file)));
                        CLASSES.put(name, known);
                    }
                    found.add(known.value);
                } else {
                    String relative = folder.relativize(file).toString();
                    if (isJUnitFile(relative)) {
                        junit.put(relative, Files.readString(file));
                    }
                }
                return FileVisitResult.CONTINUE;
            }
        });
        return new Archive(Hashing.hashString(""), found, junit);
    }

    private static long nanos(BasicFileAttributes attributes) {
        java.time.Instant time = attributes.lastModifiedTime().toInstant();
        return time.getEpochSecond() * 1_000_000_000L + time.getNano();
    }

    private static boolean isJUnitFile(String name) {
        return name.equals("junit-platform.properties") || name.startsWith(SERVICES);
    }

    private static Archive archive(File file) throws IOException {
        BasicFileAttributes attributes = Files.readAttributes(file.toPath(), BasicFileAttributes.class);
        String path = file.getPath();
        Known<Archive> known = ARCHIVES.get(path);
        if (known != null && known.size == attributes.size() && known.time == nanos(attributes)) {
            return known.value;
        }
        // Архивы из кэша Gradle не меняются, а архивы самих проектов меняются с каждой правкой.
        boolean whole = path.startsWith(Engine.userHome());
        List<ClassFile> found = new ArrayList<>();
        Map<String, String> junit = new java.util.TreeMap<>();
        try (ZipFile zip = new ZipFile(file)) {
            whole |= zip.size() > MOST_ENTRIES;
            for (Enumeration<? extends ZipEntry> entries = zip.entries(); entries.hasMoreElements(); ) {
                ZipEntry entry = entries.nextElement();
                String name = entry.getName();
                boolean isManifest = name.equals("META-INF/MANIFEST.MF");
                whole |= name.startsWith("META-INF/versions/");
                if (isJUnitFile(name) || isManifest) {
                    junit.put(name, new String(read(zip, entry), StandardCharsets.UTF_8));
                } else if (!whole && name.endsWith(".class")) {
                    found.add(parse(read(zip, entry)));
                }
            }
        }
        Archive archive = new Archive(whole ? Hashing.hashFile(file) : Hashing.hashString(""), whole ? null : found, junit);
        if (ARCHIVES.size() > MOST_ENTRIES) {
            ARCHIVES.clear();
        }
        ARCHIVES.put(path, new Known<>(attributes.size(), nanos(attributes), archive));
        return archive;
    }

    private static byte[] read(ZipFile zip, ZipEntry entry) throws IOException {
        try (InputStream input = zip.getInputStream(entry)) {
            return input.readAllBytes();
        }
    }

    private static ClassFile parse(byte[] bytes) {
        ClassReader reader = new ClassReader(bytes);
        ClassWriter shape = new ClassWriter(0);
        List<String> nested = new ArrayList<>();
        Set<String> methods = new HashSet<>();
        String name = reader.getClassName();
        reader.accept(new org.objectweb.asm.ClassVisitor(Opcodes.ASM9, shape) {
            @Override
            public void visitInnerClass(String inner, String outer, String innerName, int access) {
                if (name.equals(outer) && !inner.equals(name)) {
                    nested.add(inner);
                }
                super.visitInnerClass(inner, outer, innerName, access);
            }

            @Override
            public org.objectweb.asm.MethodVisitor visitMethod(int access, String method, String descriptor, String signature, String[] exceptions) {
                methods.add(method);
                return super.visitMethod(access, method, descriptor, signature, exceptions);
            }
        }, ClassReader.SKIP_CODE | ClassReader.SKIP_DEBUG | ClassReader.SKIP_FRAMES);
        byte[] outline = shape.toByteArray();
        List<String> parents = new ArrayList<>(List.of(reader.getInterfaces()));
        if (reader.getSuperName() != null) {
            parents.add(reader.getSuperName());
        }
        return new ClassFile(name.intern(), Hashing.hashBytes(bytes), Hashing.hashBytes(outline), refs(new ClassReader(outline)), refs(reader),
            intern(parents), intern(nested), methods.toArray(String[]::new));
    }

    /** Все имена классов из таблицы констант: названные прямо и внутри описаний типов. Лишнее имя безвредно, пропущенное — нет. */
    private static String[] refs(ClassReader reader) {
        Set<String> found = new TreeSet<>();
        char[] buffer = new char[reader.getMaxStringLength()];
        for (int i = 1; i < reader.getItemCount(); i++) {
            int offset = reader.getItem(i);
            if (offset == 0) {
                continue;
            }
            int tag = reader.readByte(offset - 1);
            if (tag == 7) {
                String name = reader.readUTF8(offset, buffer);
                if (name.startsWith("[")) {
                    add(found, name);
                } else {
                    found.add(name);
                }
            } else if (tag == 1) {
                add(found, utf8(reader, offset));
            }
        }
        return intern(found);
    }

    private static String utf8(ClassReader reader, int offset) {
        int length = reader.readUnsignedShort(offset);
        // Имена не из ASCII встречаются редко; неточный их разбор дал бы пропуск, поэтому читается честный UTF-8 без суррогатов.
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++) {
            bytes[i] = (byte) reader.readByte(offset + 2 + i);
        }
        return new String(bytes, StandardCharsets.UTF_8);
    }

    private static void add(Set<String> found, @Nullable String text) {
        if (text == null || text.isEmpty() || text.length() > 1 << 16) {
            return;
        }
        if (text.indexOf(';') < 0) {
            if (text.indexOf('/') > 0 && text.indexOf(' ') < 0) {
                found.add(text);
            }
            return;
        }
        // Описание типа или обобщённая подпись: L, имя, затем «;», «<» или «.».
        for (int at = text.indexOf('L'); at >= 0; at = text.indexOf('L', at + 1)) {
            int end = at + 1;
            while (end < text.length() && ";<.:".indexOf(text.charAt(end)) < 0) {
                end++;
            }
            if (end > at + 1 && end < text.length()) {
                found.add(text.substring(at + 1, end));
            }
        }
    }

    private static String[] intern(Collection<String> names) {
        return names.stream().map(String::intern).toArray(String[]::new);
    }
}
