package org.gradle.internal.sfah;

import org.gradle.api.Project;
import org.gradle.api.Task;
import org.gradle.api.internal.GradleInternal;
import org.gradle.api.logging.Logger;
import org.gradle.api.logging.Logging;
import org.gradle.api.provider.Property;
import org.gradle.internal.classloader.SingleClassLoader;

/**
 * С kotlin.compiler.execution.strategy=in-process компилятор Kotlin работает внутри демона Gradle. В образе это тысячи классов плагина
 * через интерпретатор: dgs-framework компилировал один новый класс 90 секунд. Поэтому в образе такие задачи идут в демон Kotlin,
 * отдельную программу. Компилятор и его параметры те же, а свойство места запуска задачи не входит в её входы.
 */
public final class Compilers {
    private static final Logger LOGGER = Logging.getLogger(Compilers.class);
    private static final String PACKAGE = "org.jetbrains.kotlin.gradle.tasks.";

    private Compilers() {
    }

    public static void install(GradleInternal gradle) {
        if (SingleClassLoader.isNativeImage()) {
            // allprojects настраивает чужие проекты, и при изолированных проектах это ошибка.
            gradle.beforeProject(Compilers::project);
        }
    }

    private static void project(Project project) {
        if ("in-process".equalsIgnoreCase(project.getProviders().gradleProperty("kotlin.compiler.execution.strategy").getOrNull())) {
            project.getTasks().configureEach(Compilers::task);
        }
    }

    private static void task(Task task) {
        Class<?> compilation = compilation(task.getClass());
        if (compilation == null) {
            return;
        }
        try {
            Class<?> strategy = Class.forName(PACKAGE + "KotlinCompilerExecutionStrategy", true, compilation.getClassLoader());
            // Не поднялся демон Kotlin — компилируем там, где просил проект.
            set(compilation, task, "getUseDaemonFallbackStrategy", true);
            set(compilation, task, "getCompilerExecutionStrategy", strategy.getField("DAEMON").get(null));
        } catch (ReflectiveOperationException | RuntimeException | LinkageError error) {
            LOGGER.info("sfah: {} compiles in the process of Gradle", task, error);
        }
    }

    @SuppressWarnings("unchecked")
    private static void set(Class<?> type, Task task, String property, Object value) throws ReflectiveOperationException {
        ((Property<Object>) type.getMethod(property).invoke(task)).set(value);
    }

    /** Интерфейс задач Kotlin, которые умеют выбирать место компиляции: он один от Kotlin 1.7 до 2.5. */
    private static Class<?> compilation(Class<?> type) {
        if (type == null || type.getName().equals(PACKAGE + "CompileUsingKotlinDaemon")) {
            return type;
        }
        for (Class<?> parent : type.getInterfaces()) {
            Class<?> found = compilation(parent);
            if (found != null) {
                return found;
            }
        }
        return compilation(type.getSuperclass());
    }
}
