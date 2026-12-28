package org.gradle.internal.sfah;

import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.file.Files;
import java.nio.file.NoSuchFileException;
import java.nio.file.Path;
import java.util.Comparator;
import java.util.concurrent.atomic.AtomicReference;
import java.util.stream.Stream;

/**
 * Общее состояние движка в демоне. Без входа для sfah патченый Gradle ведёт себя как стоковый. Класс лежит в ядре: код configuration cache
 * грузит другой загрузчик, и вход его не видит.
 */
public final class Engine {
    private static final String DUMP = System.getenv("SFAH_GRADLE_DUMP");
    private static final AtomicReference<Unproven> UNPROVEN = new AtomicReference<>();
    private static volatile Path home;
    private static volatile String userHome = "/";
    /** Настройка ради доказательства: запись ляжет в эту папку, а задачи выполняться не будут. */
    private static volatile Path probe;
    /** Прогрев для AOT-кэша: загружает кэш настройки и останавливается до выполнения задач. */
    private static volatile boolean train;

    private Engine() {
    }

    /** Запись на полке, про которую ещё не известно, зависит ли она от папки. */
    public record Unproven(Path root, Path entry) {
    }

    /** Настройка ради доказательства дошла до конца. */
    public static final class Probed extends RuntimeException {
        Probed() {
            super("sfah: the configuration is probed", null, false, false);
        }
    }

    static void start(Path home, String userHome) {
        Engine.home = home;
        Engine.userHome = userHome + "/";
    }

    public static boolean isActive() {
        return home != null;
    }

    /** Общая для всех worktree папка этой установки Gradle. */
    public static Path home() {
        return home;
    }

    /** Общая для всех GRADLE_USER_HOME папка: преобразованные классы плагинов зависят только от версии Gradle и содержимого jar. */
    public static java.io.File shared(String... parts) {
        Path path = home.getParent().resolve("instrumented");
        for (String part : parts) {
            path = path.resolve(part);
        }
        return path.toFile();
    }

    /** GRADLE_USER_HOME с чертой на конце. */
    public static String userHome() {
        return userHome;
    }

    /** Папка для разбора расхождений или null. */
    public static Path dump() {
        return DUMP == null ? null : Path.of(DUMP);
    }

    public static boolean keepsValues() {
        return DUMP != null;
    }

    /** Сколько памяти свободно. Не на Linux об этом судит сама система. */
    static long freeMemoryKb() {
        try (Stream<String> lines = Files.lines(Path.of("/proc/meminfo"))) {
            return lines.filter(l -> l.startsWith("MemAvailable:")).mapToLong(l -> Long.parseLong(l.replaceAll("\\D", ""))).findFirst().orElse(Long.MAX_VALUE);
        } catch (IOException e) {
            return Long.MAX_VALUE;
        }
    }

    public static void delete(Path folder) throws IOException {
        try (Stream<Path> files = Files.walk(folder)) {
            for (Path file : (Iterable<Path>) files.sorted(Comparator.reverseOrder())::iterator) {
                Files.deleteIfExists(file);
            }
        } catch (NoSuchFileException | UncheckedIOException gone) {
            // Уже убрал другой демон.
        }
    }

    static void probeInto(Path folder) {
        probe = folder;
    }

    static void trainMode(boolean enabled) {
        train = enabled;
    }

    static boolean isTraining() {
        return train;
    }

    /** @return null, если это обычная сборка. */
    public static Path probe() {
        return probe;
    }

    /** Вызывается, когда запись сохранена, а задачи ещё не начаты. */
    public static void stopProbe() {
        if (probe != null) {
            throw new Probed();
        }
    }

    /** Вызывается после загрузки записи настройки при прогреве AOT-кэша, до выполнения задач. */
    public static void stopTrain() {
        if (train) {
            throw new Probed();
        }
    }

    public static void unproven(Path root, Path entry) {
        UNPROVEN.set(new Unproven(root, entry));
    }

    static Unproven takeUnproven() {
        return UNPROVEN.getAndSet(null);
    }
}
