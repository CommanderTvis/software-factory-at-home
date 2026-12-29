package org.gradle.internal.sfah;

import org.gradle.internal.classloader.SingleClassLoader;
import org.gradle.internal.classpath.ClassPath;
import org.gradle.internal.classpath.DefaultClassPath;

import java.io.File;
import java.net.MalformedURLException;
import java.net.URISyntaxException;
import java.net.URL;
import java.util.ArrayList;
import java.util.List;

/**
 * Изменённые классы лежат отдельно, в lib/sfah/patched.jar, и стоят в class path первыми. Сами jar Gradle те же байты, что у стока:
 * по ним считаются ключи компиляции плагинов, и с изменёнными jar общий кэш сборки разошёлся бы со стоковым.
 */
public final class Patched {
    private Patched() {
    }

    public static ClassPath first(ClassPath stock) {
        return DefaultClassPath.of(jar()).plus(stock);
    }

    /** Модули из lib/plugins грузит отдельный загрузчик: он видит классы ядра, а ядро его классов не видит. */
    public static ClassPath plugins(ClassPath stock) {
        return DefaultClassPath.of(new File(jar().getParentFile(), "patched-plugins.jar")).plus(stock);
    }

    /** Свои изменённые классы есть и у рабочих процессов. Java там бывает и восьмая. */
    public static List<URL> workers(List<URL> stock) {
        try {
            List<URL> all = new ArrayList<>(stock.size() + 1);
            all.add(new File(jar().getParentFile(), "patched-workers.jar").toURI().toURL());
            all.addAll(stock);
            return all;
        } catch (MalformedURLException e) {
            throw new IllegalStateException(e);
        }
    }

    public static File jar() {
        // У класса из образа нет jar, и образ знает только папку установки.
        File home = SingleClassLoader.getGradleHome();
        if (home != null) {
            return new File(home, "lib/sfah/patched.jar");
        }
        try {
            return new File(Patched.class.getProtectionDomain().getCodeSource().getLocation().toURI());
        } catch (URISyntaxException e) {
            throw new IllegalStateException(e);
        }
    }
}
