/*
 * Copyright 2026 the original author or authors.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *      http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

package org.gradle.launcher;

import org.gradle.internal.classloader.SingleClassLoader;
import org.gradle.launcher.daemon.bootstrap.GradleDaemon;

import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.nio.ByteOrder;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.Properties;

/**
 * Вход образа: клиент и демон — одна программа. Демон клиент запускает с именем его класса первым аргументом, как у java.
 * Для клиента здесь же то, что у обычного Gradle делает скрипт bin/gradle: поиск JDK и параметры из JAVA_OPTS и GRADLE_OPTS.
 */
public class NativeMain {
    /**
     * Командная строка целиком. Образ сам разбирает -D и -X и в main их не передаёт, а клиент Gradle должен отправить их демону.
     * Поле заполняет GradleFeature до main.
     */
    public static String[] commandLine;
    /** Заполняет HomeHook при повторном запуске образа с -X/-XX из переменных окружения. */
    public static boolean reexecuted;
    /** Папку реестра sfah передаёт первым параметром образа. Сборка о ней не знает, поэтому в commandLine её нет. */
    public static final String REGISTRY = "org.gradle.daemon.registry.base";

    public static void main(String[] args) throws Exception {
        boolean daemon = args.length > 0 && args[0].equals(GradleDaemon.class.getName());
        SingleClassLoader.adoptImage(daemon ? "gradle-daemon-main" : "gradle-gradle-cli-main");
        // Эти переменные читает любая JVM, поэтому они действуют и на клиент, и на демон, и на демон, запущенный клиентом.
        List<String> toolOptions = split(System.getenv("JAVA_TOOL_OPTIONS"));
        List<String> overrideOptions = split(System.getenv("_JAVA_OPTIONS"));
        applyProperties(toolOptions, false);
        if (daemon) {
            applyProperties(overrideOptions, true);
            adoptJava(new File(System.getProperty("java.home")), String.join(" ", args));
            GradleDaemon.main(Arrays.copyOfRange(args, 1, args.length));
            return;
        }
        File java = findJavaHome();
        List<String> clientOptions = new ArrayList<>();
        clientOptions.addAll(split(System.getenv("JAVA_OPTS")));
        clientOptions.addAll(split(System.getenv("GRADLE_OPTS")));
        List<String> allOptions = new ArrayList<>(toolOptions);
        allOptions.addAll(clientOptions);
        allOptions.addAll(overrideOptions);
        // Сборка зависит от версии JDK, на котором работает Gradle, а образ умеет быть только своей. Агентов и JDWP в образе нет.
        if (!isSameJava(java)) {
            System.exit(runOnJvm("client: Java " + value(release(java), "JAVA_VERSION"), commandLine));
        }
        if (allOptions.stream().anyMatch(NativeMain::needsJvm)) {
            System.exit(runOnJvm("client: agent or debugger", commandLine));
        }
        if (!reexecuted) {
            List<String> vmArgs = collectVmOptions(allOptions);
            if (!vmArgs.isEmpty()) {
                System.exit(reexecWithVmOptions(vmArgs, commandLine));
            }
        }
        for (String variable : new String[]{"JAVA_TOOL_OPTIONS", "_JAVA_OPTIONS"}) {
            if (System.getenv(variable) != null) {
                System.err.println("Picked up " + variable + ": " + System.getenv(variable));
            }
        }
        System.setProperty("java.home", java.getPath());
        adoptJava(java, "org.gradle.launcher.GradleMain " + String.join(" ", commandLine));
        System.setProperty("org.gradle.appname", "gradle");
        // Порядок HotSpot: JAVA_TOOL_OPTIONS < JAVA_OPTS/GRADLE_OPTS < командная строка < _JAVA_OPTIONS.
        applyProperties(clientOptions, true);
        applyProperties(Arrays.asList(commandLine), true);
        applyProperties(overrideOptions, true);
        GradleMain.main(commandLine);
    }

    private static boolean needsJvm(String option) {
        return option.startsWith("-javaagent") || option.startsWith("-agent") || option.startsWith("-Xrunjdwp") || option.equals("-Xdebug");
    }

    private static List<String> collectVmOptions(List<String> options) {
        List<String> result = new ArrayList<>();
        for (String option : options) {
            if (option.startsWith("-Xmx") || option.startsWith("-Xms") || option.startsWith("-Xmn") || option.startsWith("-Xss")
                || option.startsWith("-XX:ActiveProcessorCount=")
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
                || option.equals("-XX:+JITTieredCompilation") || option.equals("-XX:-JITTieredCompilation")) {
                result.add(option);
            }
        }
        return result;
    }

    private static int reexecWithVmOptions(List<String> vmArgs, String[] args) throws IOException, InterruptedException {
        List<String> command = new ArrayList<>();
        command.add(ProcessHandle.current().info().command().orElseThrow());
        command.add("-Dorg.gradle.native.skip=" + (1 + vmArgs.size()));
        command.addAll(vmArgs);
        if (System.getProperty(REGISTRY) != null) {
            command.add("-D" + REGISTRY + "=" + System.getProperty(REGISTRY));
        }
        command.addAll(Arrays.asList(args));
        return new ProcessBuilder(command).inheritIO().start().waitFor();
    }

    private static void applyProperties(List<String> options, boolean replace) {
        for (String option : options) {
            if (option.startsWith("-D")) {
                int equals = option.indexOf('=');
                String name = option.substring(2, equals < 0 ? option.length() : equals);
                if (replace || System.getProperty(name) == null) {
                    System.setProperty(name, equals < 0 ? "" : option.substring(equals + 1));
                }
            }
        }
    }

    /** JDK пользователя по правилам скрипта bin/gradle, с его же сообщениями. */
    private static File findJavaHome() throws IOException {
        String home = System.getenv("JAVA_HOME");
        if (home != null && !home.isEmpty()) {
            if (!Files.isExecutable(Path.of(home, "bin", "java"))) {
                throw die("ERROR: JAVA_HOME is set to an invalid directory: " + home);
            }
            return new File(home);
        }
        String path = System.getenv("PATH");
        for (String folder : path == null ? new String[0] : path.split(File.pathSeparator)) {
            Path java = Path.of(folder, "java");
            if (Files.isRegularFile(java) && Files.isExecutable(java)) {
                return java.toRealPath().getParent().getParent().toFile();
            }
        }
        throw die("ERROR: JAVA_HOME is not set and no 'java' command could be found in your PATH.");
    }

    private static RuntimeException die(String message) {
        System.err.println("\n" + message + "\n\nPlease set the JAVA_HOME variable in your environment to match the\nlocation of your Java installation.\n");
        System.exit(1);
        return new IllegalStateException();
    }

    /**
     * Сборка видит JDK пользователя, как у обычного Gradle: по этим свойствам Gradle выбирает toolchain, а скрипты сборки ветвятся.
     * Им же запускаются тесты и воркеры.
     */
    private static void adoptJava(File home, String command) {
        Properties release = release(home);
        String version = value(release, "JAVA_VERSION");
        String runtime = value(release, "JAVA_RUNTIME_VERSION");
        String vendor = value(release, "IMPLEMENTOR");
        set("java.version", version);
        set("java.version.date", value(release, "JAVA_VERSION_DATE"));
        set("java.runtime.version", runtime);
        set("java.vm.version", runtime);
        set("java.vendor", vendor);
        set("java.vm.vendor", vendor);
        set("java.vendor.version", value(release, "IMPLEMENTOR_VERSION"));
        set("java.vm.name", "OpenJDK 64-Bit Server VM");
        // Этих свойств у образа нет или они о нём самом, а на JVM они такие у любого демона Gradle.
        set("java.runtime.name", "OpenJDK Runtime Environment");
        set("java.vm.info", "mixed mode, sharing");
        set("jdk.debug", "release");
        set("sun.boot.library.path", new File(home, "lib").getPath());
        set("sun.cpu.endian", ByteOrder.nativeOrder() == ByteOrder.LITTLE_ENDIAN ? "little" : "big");
        set("sun.java.command", command);
        set("sun.java.launcher", "SUN_STANDARD");
        set("sun.management.compiler", "HotSpot 64-Bit Tiered Compilers");
        try {
            // Способ запуска процессов образ задаёт себе свойством. Класс читает его один раз.
            Class.forName("java.lang.ProcessImpl", true, null);
            System.clearProperty("jdk.lang.Process.launchMechanism");
        } catch (ClassNotFoundException e) {
            throw new IllegalStateException(e);
        }
    }

    private static void set(String property, String value) {
        if (!value.isEmpty()) {
            System.setProperty(property, value);
        }
    }

    private static String value(Properties release, String name) {
        return release.getProperty(name, "").replace("\"", "");
    }

    private static Properties release(File home) {
        Properties release = new Properties();
        try (InputStream stream = Files.newInputStream(home.toPath().resolve("release"))) {
            release.load(stream);
        } catch (IOException | IllegalArgumentException e) {
            // Без этого файла версия неизвестна, и сборку выполнит обычный Gradle.
            release.clear();
        }
        return release;
    }

    private static boolean isSameJava(File home) {
        return value(release(home), "JAVA_VERSION").split("[.+-]")[0].equals(String.valueOf(Runtime.version().feature()));
    }

    /** Та же установка на JVM. */
    private static int runOnJvm(String reason, String[] args) throws IOException, InterruptedException {
        String registry = System.getProperty(REGISTRY);
        if (registry != null) {
            org.gradle.internal.sfah.Launcher.onJvm(new File(registry), reason);
        }
        List<String> command = new ArrayList<>();
        command.add(SingleClassLoader.getGradleHome() + "/bin/gradle");
        command.addAll(Arrays.asList(args));
        ProcessBuilder builder = new ProcessBuilder(command).inheritIO();
        // Без sfah образ запускают только проверки.
        builder.environment().put("SFAH_GRADLE_REGISTRY", registry != null ? registry : System.getProperty("java.io.tmpdir") + "/sfah-gradle-registry");
        return builder.start().waitFor();
    }

    /** Слова с кавычками и обратной чертой, как их делит xargs в скрипте bin/gradle. */
    static List<String> split(String text) {
        List<String> words = new ArrayList<>();
        if (text == null) {
            return words;
        }
        StringBuilder word = null;
        char quote = 0;
        for (int i = 0; i < text.length(); i++) {
            char c = text.charAt(i);
            if (quote != 0) {
                if (c == quote) {
                    quote = 0;
                } else {
                    word.append(c);
                }
            } else if (Character.isWhitespace(c)) {
                if (word != null) {
                    words.add(word.toString());
                    word = null;
                }
            } else {
                word = word == null ? new StringBuilder() : word;
                if (c == '"' || c == '\'') {
                    quote = c;
                } else if (c == '\\' && i + 1 < text.length()) {
                    word.append(text.charAt(++i));
                } else {
                    word.append(c);
                }
            }
        }
        if (word != null) {
            words.add(word.toString());
        }
        return words;
    }
}
