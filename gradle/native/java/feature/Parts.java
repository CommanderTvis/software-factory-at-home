import java.io.File;
import java.io.IOException;
import java.io.RandomAccessFile;
import java.nio.charset.StandardCharsets;
import java.nio.file.DirectoryStream;
import java.nio.file.Files;
import java.nio.file.Path;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.ArrayList;
import java.util.Collection;
import java.util.HashSet;
import java.util.HexFormat;
import java.util.List;
import java.util.Set;
import java.util.TreeSet;
import java.util.jar.Attributes;
import java.util.jar.JarFile;
import java.util.jar.Manifest;

/**
 * Какой исполняемый файл годится для данного class path. Часть jar вкомпилирована: они обязаны быть теми же и в том же порядке.
 * Остальные программа читает во время работы, как JVM, поэтому их версии любые, лишь бы они не заслоняли вкомпилированных классов.
 * Папка программы: core-<главный класс, параметры JVM и jar с главным классом>/<вкомпилированные jar>/{program,parts}.
 */
final class Parts {
    static final String FILE = "parts";
    private static final String JAR = "jar ", WITHOUT = "without ";

    /** Оглавление одного jar: имя, размер и CRC каждого файла, так что читать архивы целиком не нужно. */
    static final class Jar {
        final String path;
        final byte[] directory;
        private Set<String> classes;

        Jar(String path) throws IOException {
            this.path = path;
            this.directory = contents(path);
        }

        String digest() {
            return HexFormat.of().formatHex(sha().digest(directory));
        }

        /** Имена классов через «/», для Multi-Release без папки версии. */
        Set<String> classes() throws IOException {
            if (classes == null) {
                classes = new HashSet<>();
                try {
                    for (int at = 0; at + 46 <= directory.length; ) {
                        if (integer(directory, at) != 0x02014b50) {
                            throw new IOException(path + ": broken directory");
                        }
                        int length = half(directory, at + 28);
                        String name = className(new String(directory, at + 46, length, StandardCharsets.UTF_8));
                        if (name != null) {
                            classes.add(name);
                        }
                        at += 46 + length + half(directory, at + 30) + half(directory, at + 32);
                    }
                } catch (RuntimeException e) {
                    throw new IOException(path, e);
                }
            }
            return classes;
        }

        /** Class-Path в манифесте добавляет jar, которых в команде не видно. */
        boolean extendsClassPath() throws IOException {
            try (JarFile file = new JarFile(new File(path), false)) {
                Manifest manifest = file.getManifest();
                return manifest != null && manifest.getMainAttributes().getValue(Attributes.Name.CLASS_PATH) != null;
            }
        }
    }

    private Parts() {
    }

    static String className(String entry) {
        if (!entry.endsWith(".class") || entry.endsWith("module-info.class")) {
            return null;
        }
        if (entry.startsWith("META-INF/versions/")) {
            entry = entry.substring(entry.indexOf('/', 18) + 1);
        }
        return entry.startsWith("META-INF/") ? null : entry.substring(0, entry.length() - 6);
    }

    static List<Jar> jars(String classPath) throws IOException {
        List<Jar> jars = new ArrayList<>();
        for (String entry : classPath.split(File.pathSeparator)) {
            jars.add(new Jar(entry));
        }
        return jars;
    }

    static MessageDigest sha() {
        try {
            return MessageDigest.getInstance("SHA-256");
        } catch (NoSuchAlgorithmException e) {
            throw new IllegalStateException(e);
        }
    }

    static String hex(MessageDigest digest) {
        return HexFormat.of().formatHex(digest.digest(), 0, 16);
    }

    /** Папка со всеми программами для этого главного класса, параметров и jar, из которого берётся главный класс. */
    static Path core(Path programs, String main, TreeSet<String> options, List<Jar> jars) throws IOException {
        Jar home = home(main, jars);
        if (home == null) {
            return null;
        }
        MessageDigest digest = sha();
        digest.update((main + "\n" + String.join("\n", options) + "\n").getBytes(StandardCharsets.UTF_8));
        digest.update(home.directory);
        return programs.resolve("core-" + hex(digest));
    }

    static Jar home(String main, List<Jar> jars) throws IOException {
        for (Jar jar : jars) {
            if (jar.classes().contains(main.replace('.', '/'))) {
                return jar;
            }
        }
        return null;
    }

    /** Готовая программа, верная для этого class path, или null. */
    static Path find(Path core, List<Jar> jars) throws IOException {
        if (core == null || !Files.isDirectory(core)) {
            return null;
        }
        List<Path> candidates = new ArrayList<>();
        try (DirectoryStream<Path> folders = Files.newDirectoryStream(core)) {
            folders.forEach(candidates::add);
        }
        candidates.sort(null);
        for (Path candidate : candidates) {
            Path program = candidate.resolve("program");
            if (Files.isExecutable(program) && Files.isRegularFile(candidate.resolve(FILE)) && fits(Files.readAllLines(candidate.resolve(FILE)), jars)) {
                return program;
            }
        }
        return null;
    }

    static List<String> describe(List<Jar> compiled, Collection<String> without) {
        List<String> lines = new ArrayList<>();
        for (Jar jar : compiled) {
            lines.add(JAR + jar.digest() + " " + new File(jar.path).getName());
        }
        for (String name : new TreeSet<>(without)) {
            lines.add(WITHOUT + name);
        }
        return lines;
    }

    static boolean fits(List<String> parts, List<Jar> jars) throws IOException {
        List<String> wanted = new ArrayList<>();
        Set<String> without = new HashSet<>();
        for (String line : parts) {
            if (line.startsWith(JAR)) {
                wanted.add(line.substring(JAR.length(), JAR.length() + 64));
            } else if (line.startsWith(WITHOUT)) {
                without.add(line.substring(WITHOUT.length()));
            } else {
                return false;
            }
        }
        // Из двух одинаковых имён JVM берёт класс первого jar, поэтому впереди вкомпилированного не должно быть чужого с тем же классом.
        Set<String> earlier = new HashSet<>();
        int found = 0;
        for (Jar jar : jars) {
            boolean compiled = found < wanted.size() && jar.digest().equals(wanted.get(found));
            if (!compiled) {
                if (jar.extendsClassPath()) {
                    return false;
                }
                earlier.addAll(jar.classes());
                continue;
            }
            found++;
            for (String name : jar.classes()) {
                if (earlier.contains(name) && !without.contains(name)) {
                    return false;
                }
            }
        }
        return !wanted.isEmpty() && found == wanted.size();
    }

    private static byte[] contents(String jar) throws IOException {
        try (RandomAccessFile file = new RandomAccessFile(jar, "r")) {
            int length = (int) Math.min(file.length(), 65557);
            byte[] tail = new byte[length];
            file.seek(file.length() - length);
            file.readFully(tail);
            for (int at = length - 22; at >= 0; at--) {
                if (integer(tail, at) == 0x06054b50) {
                    byte[] directory = new byte[integer(tail, at + 12)];
                    file.seek(Integer.toUnsignedLong(integer(tail, at + 16)));
                    file.readFully(directory);
                    return directory;
                }
            }
        } catch (RuntimeException e) {
            throw new IOException(jar, e);
        }
        throw new IOException(jar + " is not a jar");
    }

    private static int half(byte[] bytes, int at) {
        return bytes[at] & 255 | (bytes[at + 1] & 255) << 8;
    }

    private static int integer(byte[] bytes, int at) {
        return half(bytes, at) | half(bytes, at + 2) << 16;
    }
}
