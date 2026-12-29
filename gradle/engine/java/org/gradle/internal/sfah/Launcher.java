package org.gradle.internal.sfah;

import org.gradle.api.logging.Logger;
import org.gradle.api.logging.Logging;
import org.gradle.internal.classloader.SingleClassLoader;

import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.File;
import java.io.IOException;
import java.io.OutputStream;
import java.net.StandardProtocolFamily;
import java.net.UnixDomainSocketAddress;
import java.nio.channels.SocketChannel;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.nio.file.StandardOpenOption;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.UUID;
import java.util.concurrent.TimeUnit;

/**
 * Запоминает команду запуска демона, чтобы клиент без JVM мог поднимать новый демон напрямую, минуя промежуточную JVM,
 * и на Java 25+ в простое один раз собирает AOT-кэш классов демона (JEP 483/514).
 */
public final class Launcher {
    private static final Logger LOGGER = Logging.getLogger(Launcher.class);
    private static final byte[] MAGIC = "SFAHDAEMON1".getBytes(StandardCharsets.US_ASCII);
    private static final String[] LOCALE = {"LC_ALL", "LC_CTYPE", "LC_MESSAGES", "LANG"};
    private static final long MIN_FREE_MEMORY_KB = 4L << 20;

    private Launcher() {
    }

    /** Сохраняет точные аргументы, папку и входные байты конфигурации демона для прямого перезапуска. */
    public static void remember(File registry, File workingDir, int javaIndex, boolean launcherJvm, List<String> daemonArgs, byte[] payload) {
        Path base = registry.toPath();
        if (!Files.exists(base.resolve("door"))) {
            return;
        }
        Path draft = base.resolve("launch." + UUID.randomUUID() + ".tmp");
        try {
            try (DataOutputStream out = new DataOutputStream(Files.newOutputStream(draft))) {
                out.write(MAGIC);
                writeString(out, workingDir.getAbsolutePath());
                for (String name : LOCALE) {
                    String value = System.getenv(name);
                    out.writeByte(value == null ? 0 : 1);
                    if (value != null) {
                        writeString(out, value);
                    }
                }
                out.writeByte(launcherJvm ? 1 : 0);
                out.writeInt(javaIndex);
                out.writeInt(daemonArgs.size());
                for (String arg : daemonArgs) {
                    writeString(out, arg);
                }
                out.writeInt(payload.length);
                out.write(payload);
            }
            Files.move(draft, base.resolve("launch.bin"), StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING);
        } catch (IOException e) {
            LOGGER.info("sfah: launch recipe not saved", e);
            try {
                Files.deleteIfExists(draft);
            } catch (IOException ignored) {
            }
        }
    }

    /** Записывает, почему вместо образа запущена JVM: каждый такой случай — недоделка образа, и их считают. */
    public static void onJvm(File registry, String reason) {
        try {
            Files.writeString(registry.toPath().resolve("jvm.log"), reason + "\n", StandardOpenOption.CREATE, StandardOpenOption.APPEND);
        } catch (IOException e) {
            LOGGER.info("sfah: reason for the JVM not saved", e);
        }
    }

    /** Записывает программу сборки (компилятор, тесты), которую образ запустил на JVM: готового исполняемого файла для неё нет. */
    public static void programOnJvm(String name) {
        if (Engine.isActive()) {
            try {
                Files.writeString(Engine.home().resolve("daemon").resolve("programs.log"), name + "\n", StandardOpenOption.CREATE, StandardOpenOption.APPEND);
            } catch (IOException e) {
                LOGGER.info("sfah: program on the JVM not saved", e);
            }
        }
    }

    /** Нужно ли собрать AOT-кэш для сохранённой команды демона. */
    static boolean needsTraining(Path registry) {
        if (SingleClassLoader.isNativeImage() || Runtime.version().feature() < 25 || Engine.freeMemoryKb() < MIN_FREE_MEMORY_KB) {
            return false;
        }
        Recipe recipe = readQuietly(registry.resolve("launch.bin"));
        return recipe != null && !recipe.args.isEmpty() && !Files.isRegularFile(aotPath(registry, recipe));
    }

    static Path trainingMarker(Path registry) {
        return registry.resolve(".training");
    }

    /** Собирает AOT-кэш для текущей команды запуска демона, если Java >= 25 и кэша ещё нет. */
    static void trainIfNeeded(Path registry, byte[] sampleRequest) {
        Path marker = trainingMarker(registry);
        if (sampleRequest == null || SingleClassLoader.isNativeImage() || Runtime.version().feature() < 25 || Engine.freeMemoryKb() < MIN_FREE_MEMORY_KB) {
            deleteQuietly(marker);
            return;
        }
        Recipe recipe = readQuietly(registry.resolve("launch.bin"));
        if (recipe == null || recipe.args.isEmpty()) {
            deleteQuietly(marker);
            return;
        }
        Path aot = aotPath(registry, recipe);
        if (Files.isRegularFile(aot)) {
            deleteQuietly(marker);
            return;
        }
        Path tmpAot = registry.resolve("aot-" + UUID.randomUUID() + ".aot");
        Path trainSock;
        try {
            String prefix = Files.readString(registry.resolve("door")).trim();
            trainSock = Path.of(prefix + "t" + ProcessHandle.current().pid() + ".train");
        } catch (IOException e) {
            deleteQuietly(marker);
            return;
        }
        try {
            Files.writeString(marker, "");
            byte[] trainBytes = Startup.withUid(recipe.payload, "sfah-train:" + trainSock);
            int javaAt = Math.max(0, Math.min(recipe.javaIndex, recipe.args.size() - 1));
            List<String> command = new ArrayList<>(recipe.args.size() + 2);
            command.addAll(recipe.args.subList(0, javaAt + 1));
            command.add("-XX:AOTCacheOutput=" + tmpAot);
            command.addAll(recipe.args.subList(javaAt + 1, recipe.args.size()));
            ProcessBuilder builder = new ProcessBuilder(command)
                .directory(new File(recipe.workingDir))
                .redirectOutput(ProcessBuilder.Redirect.DISCARD)
                .redirectError(ProcessBuilder.Redirect.DISCARD);
            Process process = builder.start();
            try (OutputStream stdin = process.getOutputStream()) {
                stdin.write(trainBytes);
            }
            long deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(30);
            while (!Files.exists(trainSock)) {
                if (!process.isAlive() || System.nanoTime() > deadline) {
                    process.destroyForcibly();
                    return;
                }
                Thread.sleep(20);
            }
            try (SocketChannel channel = SocketChannel.open(StandardProtocolFamily.UNIX)) {
                channel.connect(UnixDomainSocketAddress.of(trainSock));
                Wire wire = new Wire(channel);
                wire.send('T', sampleRequest, 0, sampleRequest.length);
                while (wire.read() != null) {
                    // Ждём конца прогрева.
                }
            }
            if (!process.waitFor(90, TimeUnit.SECONDS)) {
                process.destroyForcibly();
                return;
            }
            if (Files.isRegularFile(tmpAot) && Files.size(tmpAot) > 0) {
                Files.move(tmpAot, aot, StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING);
            }
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
        } catch (IOException | RuntimeException e) {
            LOGGER.info("sfah: AOT cache training skipped", e);
        } finally {
            deleteQuietly(tmpAot);
            deleteQuietly(Path.of(tmpAot + ".config"));
            deleteQuietly(trainSock);
            deleteQuietly(marker);
        }
    }

    private static Path aotPath(Path registry, Recipe recipe) {
        return registry.resolve("aot-" + digest(recipe.args) + ".aot");
    }

    private static void deleteQuietly(Path file) {
        try {
            Files.deleteIfExists(file);
        } catch (IOException ignored) {
        }
    }

    private static Recipe readQuietly(Path file) {
        if (!Files.isRegularFile(file)) {
            return null;
        }
        try {
            return read(file);
        } catch (IOException e) {
            return null;
        }
    }

    private record Recipe(String workingDir, int javaIndex, List<String> args, byte[] payload) {
    }

    private static Recipe read(Path file) throws IOException {
        try (DataInputStream in = new DataInputStream(Files.newInputStream(file))) {
            byte[] magic = in.readNBytes(MAGIC.length);
            if (!Arrays.equals(magic, MAGIC)) {
                return null;
            }
            String workingDir = readString(in);
            for (int i = 0; i < LOCALE.length; i++) {
                if (in.readByte() != 0) {
                    readString(in);
                }
            }
            in.readByte();
            int javaIndex = in.readInt();
            int count = in.readInt();
            List<String> args = new ArrayList<>(count);
            for (int i = 0; i < count; i++) {
                args.add(readString(in));
            }
            int len = in.readInt();
            byte[] payload = in.readNBytes(len);
            return new Recipe(workingDir, javaIndex, args, payload);
        }
    }

    private static void writeString(DataOutputStream out, String text) throws IOException {
        byte[] bytes = text.getBytes(StandardCharsets.UTF_8);
        out.writeInt(bytes.length);
        out.write(bytes);
    }

    private static String readString(DataInputStream in) throws IOException {
        int len = in.readInt();
        return new String(in.readNBytes(len), StandardCharsets.UTF_8);
    }

    /** Тот же 16-символьный hex-хеш списка аргументов, что в Rust (длина u64 LE + байты каждого аргумента). */
    static String digest(List<String> args) {
        try {
            MessageDigest sha = MessageDigest.getInstance("SHA-256");
            for (String arg : args) {
                byte[] bytes = arg.getBytes(StandardCharsets.UTF_8);
                long len = bytes.length;
                for (int i = 0; i < 8; i++) {
                    sha.update((byte) (len >>> (i * 8)));
                }
                sha.update(bytes);
            }
            byte[] hash = sha.digest();
            StringBuilder hex = new StringBuilder(16);
            for (int i = 0; i < 8; i++) {
                hex.append(String.format("%02x", hash[i] & 0xff));
            }
            return hex.toString();
        } catch (NoSuchAlgorithmException e) {
            throw new AssertionError(e);
        }
    }
}
