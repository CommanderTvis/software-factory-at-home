import com.oracle.svm.core.annotate.Alias;
import com.oracle.svm.core.annotate.Substitute;
import com.oracle.svm.core.annotate.TargetClass;

import java.io.File;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.TreeSet;
import java.util.function.Consumer;

/**
 * Программы на Java, которые запускает сборка: компилятор Kotlin и другие демоны плагинов. Если для этого class path годится уже
 * собранный исполняемый файл (Parts.java), вместо java запускается он. Если нет, первый запуск записывается, и файл можно собрать потом.
 * Имён программ здесь нет: решает содержимое class path, главный класс и те параметры JVM, которые меняют поведение.
 */
final class Programs {
    /** Папка с готовыми программами (Parts.java) и с записями запусков на JVM, из которых они собираются. */
    static String folder;
    /** JDK, из файлов которого программы берут классы JDK. */
    static String classFileHome;
    /** Кто считает программы, оставшиеся на JVM. В самих программах никто. */
    static Consumer<String> onJvm;

    private Programs() {
    }

    /** Команда вместо данной или null, если менять её не нужно. */
    static List<String> replace(List<String> command) {
        if (folder == null || command.isEmpty() || !command.get(0).endsWith("/bin/java")) {
            return null;
        }
        List<String> program = find(command);
        if (onJvm != null && (program == null || program.get(0).equals(command.get(0)))) {
            onJvm.accept(name(command));
        }
        return program;
    }

    /** Главный класс программы или то, что стоит на его месте. */
    private static String name(List<String> command) {
        for (int i = 1; i < command.size(); i++) {
            String word = command.get(i);
            if (word.equals("-cp") || word.equals("-classpath") || word.equals("--class-path")
                || word.equals("--add-opens") || word.equals("--add-exports") || word.equals("--add-modules") || word.equals("--add-reads")) {
                i++;
            } else if (!word.startsWith("-") && !word.startsWith("@")) {
                return word.substring(word.lastIndexOf('/') + 1);
            }
        }
        return "java";
    }

    private static List<String> find(List<String> command) {
        String classPath = null;
        List<String> kept = new ArrayList<>();
        TreeSet<String> meaningful = new TreeSet<>();
        boolean hasMinHeap = false;
        long maxHeapBytes = -1;
        int i = 1;
        for (; i < command.size() && command.get(i).startsWith("-"); i++) {
            String option = command.get(i);
            if (option.equals("-cp") || option.equals("-classpath") || option.equals("--class-path")) {
                if (++i == command.size()) {
                    return null;
                }
                classPath = command.get(i);
            } else if (option.startsWith("-D") || option.startsWith("-Xmx") || option.startsWith("-Xms") || option.startsWith("-Xmn") || option.startsWith("-Xss") || supportedRuntimeOption(option)) {
                kept.add(option);
                if (option.startsWith("-Xms") || option.startsWith("-XX:MinHeapSize=")) {
                    hasMinHeap = true;
                }
                if (option.length() > 4 && option.startsWith("-Xmx")) {
                    maxHeapBytes = parseSize(option.substring(4));
                } else if (option.startsWith("-XX:MaxHeapSize=")) {
                    maxHeapBytes = parseSize(option.substring("-XX:MaxHeapSize=".length()));
                }
            } else if (option.startsWith("--add-") || option.startsWith("--enable-native-access")) {
                if (option.indexOf('=') < 0 && ++i == command.size()) {
                    return null;
                }
                meaningful.add(option.indexOf('=') < 0 ? option + "=" + command.get(i) : option);
            } else if (option.equals("-ea") || option.equals("-enableassertions")) {
                meaningful.add("-ea");
            } else if (!option.startsWith("-XX:") && !option.equals("-server")) {
                // Агенты, отладка, -jar и всё незнакомое: это умеет только JVM.
                return null;
            }
        }
        if (classPath == null || i == command.size() || command.get(i).startsWith("@")) {
            return null;
        }
        String home = command.get(0).substring(0, command.get(0).length() - "/bin/java".length());
        String main = command.get(i);
        try {
            if (!Files.readString(Path.of(home, "release")).contains("JAVA_VERSION=\"" + Runtime.version().feature() + ".")) {
                return null;
            }
            List<Parts.Jar> jars = Parts.jars(classPath);
            Path program = Parts.find(Parts.core(Path.of(folder), main, meaningful, jars), jars);
            if (program == null) {
                return recorded(command, Path.of(folder, key(main, meaningful, jars)), main, meaningful, classPath);
            }
            List<String> result = new ArrayList<>();
            result.add(program.toString());
            result.add("-Dorg.graalvm.nativeimage.classFileHome=" + classFileHome);
            result.add("-Djava.home=" + home);
            result.add("-Djava.class.path=" + classPath);
            if (home.equals(System.getProperty("java.home"))) {
                for (String name : new String[]{"java.version", "java.version.date", "java.runtime.version", "java.vm.version", "java.vendor", "java.vm.vendor", "java.vendor.version", "java.vm.name"}) {
                    if (System.getProperty(name) != null) {
                        result.add("-D" + name + "=" + System.getProperty(name));
                    }
                }
            }
            if (!hasMinHeap && maxHeapBytes > 0) {
                long initial = Math.min(maxHeapBytes / 2, 512L * 1024 * 1024);
                if (initial > 0) {
                    result.add("-Xms" + initial);
                }
            }
            result.addAll(kept);
            result.addAll(command.subList(i + 1, command.size()));
            return result;
        } catch (IOException e) {
            return null;
        }
    }

    private static long parseSize(String text) {
        if (text.isEmpty()) {
            return -1;
        }
        int unit = "kmgt".indexOf(Character.toLowerCase(text.charAt(text.length() - 1)));
        try {
            return Long.parseLong(unit < 0 ? text : text.substring(0, text.length() - 1)) << 10 * (unit + 1);
        } catch (NumberFormatException e) {
            return -1;
        }
    }

    private static boolean supportedRuntimeOption(String option) {
        return option.startsWith("-XX:ActiveProcessorCount=")
            || option.startsWith("-XX:MaxDirectMemorySize=")
            || option.startsWith("-XX:MaxHeapSize=")
            || option.startsWith("-XX:MinHeapSize=")
            || option.startsWith("-XX:MaxNewSize=")
            || option.startsWith("-XX:MaxHeapFree=")
            || option.startsWith("-XX:StackSize=")
            || option.startsWith("-XX:JITCompilerThreadCount=")
            || option.equals("-XX:+DisableExplicitGC") || option.equals("-XX:-DisableExplicitGC")
            || option.equals("-XX:+ExitOnOutOfMemoryError") || option.equals("-XX:-ExitOnOutOfMemoryError")
            || option.equals("-XX:+PrintGC") || option.equals("-XX:-PrintGC")
            || option.equals("-XX:+VerboseGC") || option.equals("-XX:-VerboseGC")
            || option.equals("-XX:+PrintGCSummary") || option.equals("-XX:+PrintGCTimes")
            || option.equals("-XX:+JITTieredCompilation") || option.equals("-XX:-JITTieredCompilation");
    }

    /** Имя папки записи: точный class path, потому что список загруженных классов снят с него. */
    private static String key(String main, TreeSet<String> options, List<Parts.Jar> jars) {
        MessageDigest digest = Parts.sha();
        digest.update((main + "\n" + String.join("\n", options) + "\n").getBytes(StandardCharsets.UTF_8));
        for (Parts.Jar jar : jars) {
            digest.update(jar.directory);
        }
        return Parts.hex(digest);
    }

    /** Первый запуск на JVM записывает, из чего собрать программу: команду и загруженные классы. */
    private static List<String> recorded(List<String> command, Path folder, String main, TreeSet<String> options, String classPath) {
        Path file = folder.resolve("command");
        if (Files.exists(file)) {
            return null;
        }
        List<String> lines = new ArrayList<>();
        lines.add(main);
        lines.add(classPath);
        lines.addAll(options);
        try {
            Files.createDirectories(folder);
            Path part = Files.createTempFile(folder, "command", null);
            Files.write(part, lines);
            Files.move(part, file, StandardCopyOption.ATOMIC_MOVE);
        } catch (IOException e) {
            // Папка установки закрыта для записи: собрать программу нельзя, сборке это не мешает.
            return null;
        }
        List<String> result = new ArrayList<>(command);
        result.add(1, "-Xlog:class+load:file=" + folder + "/classes-%p.log");
        return result;
    }
}

@TargetClass(ProcessBuilder.class)
final class Target_java_lang_ProcessBuilder {
    @Alias private List<String> command;
    @Alias private File directory;
    @Alias private Map<String, String> environment;
    @Alias private boolean redirectErrorStream;
    @Alias private ProcessBuilder.Redirect[] redirects;

    @Alias
    private native Process start(ProcessBuilder.Redirect[] streams) throws IOException;

    @Substitute
    public Process start() throws IOException {
        List<String> program = Programs.replace(command);
        if (program == null) {
            return start(redirects);
        }
        Target_java_lang_ProcessBuilder copy = (Target_java_lang_ProcessBuilder) (Object) new ProcessBuilder(program);
        copy.directory = directory;
        copy.environment = environment;
        copy.redirectErrorStream = redirectErrorStream;
        return copy.start(redirects);
    }
}
