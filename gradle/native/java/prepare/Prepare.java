import org.gradle.initialization.DefaultLegacyTypesSupport;
import org.gradle.initialization.LegacyTypesSupport;
import org.gradle.initialization.MixInLegacyTypesClassLoader;
import org.gradle.internal.classpath.ClassPath;

import java.io.IOException;
import java.io.InputStream;
import java.nio.file.Files;
import java.nio.file.Path;

/**
 * Классы, которые Gradle меняет или создаёт при загрузке модулей: старые типы Gradle API с методами GroovyObject и пустые
 * интерфейсы удалённых типов. Образу нужны готовые файлы, поэтому тот же код Gradle делает их один раз при сборке.
 * Запуск: java Prepare папка-для-классов, в class path все jar Gradle.
 */
public class Prepare extends MixInLegacyTypesClassLoader {
    private Prepare(LegacyTypesSupport support) {
        super(Prepare.class.getClassLoader(), ClassPath.EMPTY, support);
    }

    public static void main(String[] args) throws IOException {
        Path target = Path.of(args[0]);
        LegacyTypesSupport support = new DefaultLegacyTypesSupport();
        Prepare loader = new Prepare(support);
        int changed = 0;
        for (String name : support.getClassesToMixInGroovyObject()) {
            try (InputStream stream = Prepare.class.getClassLoader().getResourceAsStream(name.replace('.', '/') + ".class")) {
                // Списки Gradle содержат и типы, которых в этой версии уже нет.
                if (stream != null) {
                    write(target, name, loader.transform(name, stream.readAllBytes()));
                    changed++;
                }
            }
        }
        for (String name : support.getSyntheticClasses()) {
            write(target, name, support.generateSyntheticClass(name));
        }
        System.out.println("изменено классов: " + changed + ", создано: " + support.getSyntheticClasses().size());
    }

    private static void write(Path target, String name, byte[] bytes) throws IOException {
        Path file = target.resolve(name.replace('.', '/') + ".class");
        Files.createDirectories(file.getParent());
        Files.write(file, bytes);
    }
}
