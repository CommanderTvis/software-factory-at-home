package org.gradle.internal.sfah.configuration;

import org.gradle.api.logging.Logger;
import org.gradle.api.logging.Logging;
import org.gradle.internal.sfah.Engine;

import java.io.File;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.util.UUID;

/**
 * Место записи configuration cache в Gradle до 8.12: у каждого ключа в worktree одна папка, и новая запись ложится поверх старой.
 * Какой записи на полке она равна, помнит файл рядом. Всё здесь делается под замком папки configuration cache.
 */
public final class Slot {
    private static final Logger LOGGER = Logging.getLogger(Slot.class);
    private static final String ORIGIN = "sfah-origin";

    private final Path folder;
    private Path aside;

    public Slot(File folder) {
        this.folder = folder.toPath();
    }

    /** Кладёт на полку только что сохранённую запись. */
    public void publish(File root, String key) {
        String name = UUID.randomUUID().toString();
        remember(name);
        Shelf.publish(root, key, folder.toFile(), name);
    }

    /** Новая запись ложится поверх старой, и старое имя к ней уже не относится. */
    public void started() {
        try {
            Files.deleteIfExists(folder.resolve(ORIGIN));
        } catch (IOException e) {
            LOGGER.info("sfah: {} is not deleted", folder.resolve(ORIGIN), e);
        }
    }

    public void loaded(File root, String key) {
        try {
            if (Engine.isActive() && Files.exists(folder.resolve(ORIGIN))) {
                Shelf.loaded(root, key, Files.readString(folder.resolve(ORIGIN)));
            }
        } catch (IOException e) {
            LOGGER.info("sfah: {} is not read", folder.resolve(ORIGIN), e);
        }
    }

    /** Убирает свою запись в сторону, чтобы на её место легла запись с полки. */
    public boolean vacate() {
        try {
            if (Files.exists(folder)) {
                Path target = folder.resolveSibling(".sfah-" + UUID.randomUUID());
                Files.move(folder, target, StandardCopyOption.ATOMIC_MOVE);
                aside = target;
            }
            return true;
        } catch (IOException e) {
            LOGGER.info("sfah: {} is not moved", folder, e);
            return false;
        }
    }

    /** Запись с полки подошла, своя больше не нужна. */
    public void keep(String name) {
        remember(name);
        try {
            if (aside != null) {
                Engine.delete(aside);
            }
        } catch (IOException e) {
            LOGGER.info("sfah: {} is not deleted", aside, e);
        }
    }

    /** Ни одна запись с полки не подошла: возвращает свою. */
    public void restore() {
        try {
            if (aside != null && !Files.exists(folder)) {
                Files.move(aside, folder, StandardCopyOption.ATOMIC_MOVE);
            }
        } catch (IOException e) {
            LOGGER.info("sfah: {} is not moved back", folder, e);
        }
    }

    private void remember(String name) {
        try {
            Files.writeString(folder.resolve(ORIGIN), name);
        } catch (IOException e) {
            LOGGER.info("sfah: {} is not written", folder.resolve(ORIGIN), e);
        }
    }
}
