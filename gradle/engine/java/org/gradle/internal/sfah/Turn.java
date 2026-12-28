package org.gradle.internal.sfah;

import java.io.IOException;
import java.nio.channels.FileChannel;
import java.nio.channels.FileLock;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardOpenOption;

/**
 * Очередь между демонами. Внутри одного демона сборки и так идут по одной, но проектам с разными настройками JVM нужны разные демоны.
 * Вместе они работают, пока памяти хватает, иначе следующая сборка ждёт конца чужой.
 */
public final class Turn implements AutoCloseable {
    private static final int MOST = 16;
    private static final long ENOUGH_MEMORY_KB = 4L << 20;
    /** Сборка может ждать ту, что сама её и запустила. Поэтому ожидание не вечно. */
    private static final long LONGEST_NANOS = 60_000_000_000L;

    private final FileChannel channel;

    private Turn(FileChannel channel) {
        this.channel = channel;
    }

    /** Замок держит процесс, и с гибелью демона он пропадает сам. */
    public static Turn take() {
        if (!Engine.isActive()) {
            return new Turn(null);
        }
        long start = System.nanoTime();
        try {
            Path folder = Files.createDirectories(Engine.home().resolveSibling("turns"));
            while (true) {
                FileChannel own = null;
                int others = 0;
                for (int i = 0; i < MOST; i++) {
                    FileChannel channel = FileChannel.open(folder.resolve(String.valueOf(i)), StandardOpenOption.CREATE, StandardOpenOption.WRITE);
                    FileLock lock = channel.tryLock();
                    if (lock == null) {
                        others++;
                        channel.close();
                    } else if (own == null) {
                        own = channel;
                    } else {
                        channel.close();
                        break;
                    }
                }
                if (own == null || others == 0 || Engine.freeMemoryKb() >= ENOUGH_MEMORY_KB || System.nanoTime() - start > LONGEST_NANOS) {
                    return new Turn(own);
                }
                own.close();
                Thread.sleep(50);
            }
        } catch (IOException | RuntimeException e) {
            // Без очереди сборка идёт как у стока.
            return new Turn(null);
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
            return new Turn(null);
        }
    }

    @Override
    public void close() {
        try {
            if (channel != null) {
                channel.close();
            }
        } catch (IOException ignored) {
            // Замок уже снят.
        }
    }
}
