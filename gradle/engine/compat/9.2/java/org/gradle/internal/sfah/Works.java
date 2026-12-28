package org.gradle.internal.sfah;

import org.gradle.internal.Try;
import org.gradle.internal.execution.ExecutionEngine.Execution;
import org.gradle.internal.execution.ExecutionEngine.ExecutionOutcome;
import org.gradle.internal.execution.UnitOfWork;
import org.gradle.internal.execution.UnitOfWork.InputFileValueSupplier;
import org.gradle.internal.execution.UnitOfWork.InputVisitor;
import org.gradle.internal.execution.UnitOfWork.OutputFileValueSupplier;
import org.gradle.internal.execution.UnitOfWork.OutputVisitor;
import org.gradle.internal.file.TreeType;
import org.gradle.internal.properties.InputBehavior;

import java.io.File;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/** Чтение описаний работы в Gradle 9.2 и старше. */
final class Works {
    private Works() {
    }

    /** Что задача пишет: выходы и местное состояние. */
    record Places(List<Pack.Tree> trees, List<File> local) {
    }

    static Places places(UnitOfWork work, File workspace) {
        Places places = new Places(new ArrayList<>(), new ArrayList<>());
        work.visitOutputs(workspace, new OutputVisitor() {
            @Override
            public void visitOutputProperty(String propertyName, TreeType type, OutputFileValueSupplier value) {
                places.trees.add(new Pack.Tree(propertyName, type, value.getValue()));
            }

            @Override
            public void visitLocalState(File localState) {
                places.local.add(localState);
            }
        });
        return places;
    }

    /** Входы, изменения которых задача разбирает по файлам. То же, что ResolveChangesStep собирает для себя. */
    static Map<String, Object> incremental(UnitOfWork work) {
        Map<String, Object> found = new HashMap<>();
        InputVisitor visitor = new InputVisitor() {
            @Override
            public void visitInputFileProperty(String propertyName, InputBehavior behavior, InputFileValueSupplier value) {
                if (behavior.shouldTrackChanges()) {
                    found.put(propertyName, value.getValue());
                }
            }
        };
        work.visitIdentityInputs(visitor);
        work.visitRegularInputs(visitor);
        return found;
    }

    static Try<Execution> fromCache(UnitOfWork work) {
        return Try.successful(Execution.skipped(ExecutionOutcome.FROM_CACHE, work));
    }
}
