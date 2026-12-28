package org.gradle.internal.sfah;

import org.gradle.api.internal.GradleInternal;
import org.gradle.api.internal.artifacts.DependencyManagementServices;
import org.gradle.api.logging.Logger;
import org.gradle.api.logging.Logging;
import org.gradle.internal.event.ListenerManager;
import org.gradle.internal.service.ServiceRegistry;
import org.gradle.util.GradleVersion;

import java.io.IOException;
import java.net.URL;
import java.net.URLClassLoader;
import java.nio.file.Files;
import java.nio.file.NoSuchFileException;
import java.nio.file.Path;
import java.util.List;
import java.util.function.Consumer;

/**
 * Загрузчик зависимостей sfah без `sfah maven on`: тот же hook.jar, подключённый самим движком. Вызывает его init-скрипт из папки init.d установки.
 * Где лежат программа и jar, пишет клиент в папку реестра демонов. Нет файла или нет ответа — зависимости качает сам Gradle.
 */
public final class Loader {
    private static final Logger LOGGER = Logging.getLogger(Loader.class);

    private Loader() {
    }

    public static void install(GradleInternal gradle) {
        // Прогрев и доказательство повторяют настройку и ничего не качают, но разрешают те же конфигурации, поэтому загрузчик нужен и им.
        // Выключен, пока не найдено, почему на Spring PetClinic он даёт конфигурациям checkstyle лишние модули против стока.
        if (!Engine.isActive() || !"on".equals(System.getenv("SFAH_MAVEN"))) {
            return;
        }
        try {
            List<String> places = Files.readAllLines(Engine.home().resolve("daemon").resolve("loader"));
            ServiceRegistry services = gradle.getServices();
            ClassLoader types = services.get(DependencyManagementServices.class).getClass().getClassLoader();
            Object transports = services.get(transports(types));
            ClassLoader hook = new URLClassLoader(new URL[]{Path.of(places.get(1)).toUri().toURL()}, types);
            Consumer<String> log = LOGGER::lifecycle;
            hook.loadClass("Hook").getMethod("install", Object.class, Object.class, String.class, String.class, Consumer.class)
                .invoke(null, transports, services.get(ListenerManager.class), places.get(0), GradleVersion.current().getVersion(), log);
        } catch (NoSuchFileException off) {
            LOGGER.debug("sfah: the loader of dependencies is not installed");
        } catch (IOException | ReflectiveOperationException | RuntimeException | LinkageError error) {
            LOGGER.info("sfah: Gradle downloads the dependencies itself", error);
        }
    }

    private static Class<?> transports(ClassLoader types) throws ClassNotFoundException {
        try {
            return types.loadClass("org.gradle.internal.resource.transport.RepositoryTransportFactory");
        } catch (ClassNotFoundException older) {
            // До Gradle 9.9 класс лежал в другом пакете.
            return types.loadClass("org.gradle.api.internal.artifacts.repositories.transport.RepositoryTransportFactory");
        }
    }
}
