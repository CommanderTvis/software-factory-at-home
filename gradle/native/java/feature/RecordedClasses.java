import com.oracle.svm.hosted.FeatureImpl.BeforeAnalysisAccessImpl;
import org.graalvm.nativeimage.hosted.Feature;
import org.graalvm.nativeimage.hosted.RuntimeReflection;
import org.graalvm.nativeimage.hosted.RuntimeSerialization;

import java.io.IOException;
import java.io.UncheckedIOException;
import java.lang.reflect.Constructor;
import java.lang.reflect.Method;
import java.lang.reflect.Modifier;
import java.nio.file.Files;
import java.nio.file.Path;

/**
 * Что скомпилировать в образ заранее. Большие программы на Java создают почти всё по имени и через рефлексию, поэтому из main анализ
 * увидел бы малую часть. Корни — классы, которые программа загрузила на JVM (-Dimage.classes=файл). Чего в списке нет, работает
 * тоже: такой класс образ берёт из jar.
 */
public class RecordedClasses implements Feature {
    @Override
    public void beforeAnalysis(BeforeAnalysisAccess access) {
        var analysis = ((BeforeAnalysisAccessImpl) access).getBigBang();
        int classes = 0, methods = 0, skipped = 0;
        for (String name : lines(Path.of(System.getProperty("image.classes")))) {
            Class<?> type = access.findClassByName(name);
            if (type == null) {
                skipped++;
                continue;
            }
            try {
                RuntimeReflection.register(type);
                access.registerAsUsed(type);
                Constructor<?>[] constructors = type.getDeclaredConstructors();
                Method[] declared = type.getDeclaredMethods();
                if (!type.isInterface() && !Modifier.isAbstract(type.getModifiers())) {
                    access.registerAsInHeap(type);
                }
                RuntimeReflection.register(constructors);
                if (capturesSerializableLambdas(declared)) {
                    // Кэш конфигурации и снимки входов задач записывают такие лямбды через writeReplace.
                    RuntimeSerialization.registerLambdaCapturingClass(type);
                }
                for (Constructor<?> constructor : constructors) {
                    analysis.addRootMethod(constructor, true, "image.classes");
                    methods++;
                }
                for (Method method : declared) {
                    if (!Modifier.isAbstract(method.getModifiers()) && !Modifier.isNative(method.getModifiers())) {
                        analysis.addRootMethod(method, true, "image.classes");
                        methods++;
                    }
                }
                classes++;
            } catch (LinkageError error) {
                // Класс ссылается на необязательную библиотеку, которой у Gradle нет: в JVM он загрузился, но эти методы не вызывались.
                skipped++;
            }
        }
        System.out.println("image.classes: классов " + classes + ", методов " + methods + ", пропущено " + skipped);
    }

    private static boolean capturesSerializableLambdas(Method[] declared) {
        for (Method method : declared) {
            if (method.getName().equals("$deserializeLambda$")) {
                return true;
            }
        }
        return false;
    }

    private static Iterable<String> lines(Path file) {
        try {
            return Files.readAllLines(file);
        } catch (IOException error) {
            throw new UncheckedIOException(error);
        }
    }
}
