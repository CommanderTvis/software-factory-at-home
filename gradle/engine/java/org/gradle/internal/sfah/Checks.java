package org.gradle.internal.sfah;

import org.gradle.api.internal.TaskInternal;
import org.gradle.api.internal.tasks.execution.TaskExecution;
import org.gradle.api.tasks.VerificationTask;
import org.gradle.internal.execution.UnitOfWork;
import org.gradle.process.BaseExecSpec;

import java.lang.reflect.Field;

/**
 * Задачи, которые запускают код проекта, чтобы его проверить: тесты, программы и проверки плагинов. Их итог зависит от часов, сети, базы и
 * файлов, которых никто не объявлял, поэтому у соседнего worktree он не берётся, что бы задача о себе ни обещала. В своём worktree и в кэше
 * сборки, который включил пользователь, всё как в стоке.
 */
final class Checks {
    private static final Field TASK = field();

    private Checks() {
    }

    static boolean isCheck(UnitOfWork work) {
        if (!(work instanceof TaskExecution)) {
            return false;
        }
        TaskInternal task;
        try {
            task = (TaskInternal) TASK.get(work);
        } catch (IllegalAccessException e) {
            throw new IllegalStateException(e);
        }
        // Exec и JavaExec — BaseExecSpec, все задачи тестов — VerificationTask. Сами их классы ядру Gradle не видны.
        return task instanceof BaseExecSpec || task instanceof VerificationTask
            || "verification".equalsIgnoreCase(task.getGroup());
    }

    private static Field field() {
        try {
            Field field = TaskExecution.class.getDeclaredField("task");
            field.setAccessible(true);
            return field;
        } catch (NoSuchFieldException e) {
            throw new ExceptionInInitializerError(e);
        }
    }
}
