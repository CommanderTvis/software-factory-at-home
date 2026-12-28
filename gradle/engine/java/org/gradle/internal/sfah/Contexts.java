package org.gradle.internal.sfah;

import com.google.common.collect.ImmutableSortedMap;
import org.gradle.internal.execution.UnitOfWork;
import org.gradle.internal.execution.history.BeforeExecutionState;
import org.gradle.internal.execution.history.OverlappingOutputs;
import org.gradle.internal.execution.history.PreviousExecutionState;
import org.gradle.internal.execution.history.changes.DefaultExecutionStateChangeDetector;
import org.gradle.internal.execution.history.changes.ExecutionStateChanges;
import org.gradle.internal.execution.history.changes.IncrementalInputProperties;
import org.gradle.internal.execution.history.impl.DefaultBeforeExecutionState;
import org.gradle.internal.execution.steps.MutableBeforeExecutionContext;
import org.gradle.internal.execution.steps.MutableCachingContext;
import org.gradle.internal.execution.steps.MutableChangesContext;
import org.gradle.internal.execution.steps.MutableValidationFinishedContext;
import org.gradle.internal.execution.steps.PreviousExecutionContext;
import org.gradle.internal.snapshot.FileSystemSnapshot;
import org.jspecify.annotations.Nullable;

import java.util.Optional;

/** Контексты шагов выполнения. До Gradle 9.4 они назывались и строились иначе: для тех версий есть замена в compat. */
final class Contexts {
    private Contexts() {
    }

    static Optional<BeforeExecutionState> before(PreviousExecutionContext context) {
        return ((MutableCachingContext) context).getBeforeExecutionState();
    }

    static Optional<ExecutionStateChanges> changes(PreviousExecutionContext context) {
        return ((MutableCachingContext) context).getChanges();
    }

    static Optional<OverlappingOutputs> overlaps(PreviousExecutionContext context) {
        return ((MutableCachingContext) context).getDetectedOverlappingOutputs();
    }

    static boolean hasProblems(PreviousExecutionContext context) {
        return !((MutableCachingContext) context).getValidationProblems().isEmpty();
    }

    /** То же состояние с другими выходами. Чужих файлов среди них нет: так проверил вызывающий. */
    static BeforeExecutionState with(BeforeExecutionState state, ImmutableSortedMap<String, FileSystemSnapshot> outputs) {
        return new DefaultBeforeExecutionState(state.getImplementation(), state.getAdditionalImplementations(), state.getInputProperties(), state.getInputFileProperties(), outputs);
    }

    static ExecutionStateChanges compare(UnitOfWork work, PreviousExecutionState previous, BeforeExecutionState before, IncrementalInputProperties properties) {
        return new DefaultExecutionStateChangeDetector().detectChanges(work, previous, before, properties, false);
    }

    /** Тот же контекст, но с другим прошлым запуском. */
    @SuppressWarnings("unchecked")
    static <C extends PreviousExecutionContext> C replace(C context, @Nullable PreviousExecutionState previous, BeforeExecutionState before, ExecutionStateChanges difference) {
        MutableCachingContext own = (MutableCachingContext) context;
        MutableValidationFinishedContext validated = new MutableValidationFinishedContext(
            new MutableBeforeExecutionContext(new PreviousExecutionContext(own, previous), before, null), own.getValidationProblems());
        return (C) new MutableCachingContext(new MutableChangesContext(validated, own.getRebuildReasons(), difference), own.getCachingState());
    }
}
