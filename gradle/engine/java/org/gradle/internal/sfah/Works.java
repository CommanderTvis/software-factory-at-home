package org.gradle.internal.sfah;

import org.gradle.internal.Try;
import org.gradle.internal.execution.Execution;
import org.gradle.internal.execution.InputVisitor;
import org.gradle.internal.execution.OutputVisitor;
import org.gradle.internal.execution.UnitOfWork;
import org.gradle.internal.file.TreeType;
import org.gradle.internal.properties.InputBehavior;

import java.io.File;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/** Чтение описаний работы. До Gradle 9.3 эти типы назывались иначе: для тех версий есть замена в compat. */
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
        work.visitImmutableInputs(visitor);
        work.visitMutableInputs(visitor);
        return found;
    }

    static Try<Execution> fromCache(UnitOfWork work) {
        return Try.successful(Execution.skipped(Execution.ExecutionOutcome.FROM_CACHE, work));
    }
}
