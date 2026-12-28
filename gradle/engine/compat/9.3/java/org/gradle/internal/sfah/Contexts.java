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
import org.gradle.internal.execution.steps.BeforeExecutionContext;
import org.gradle.internal.execution.steps.IncrementalCachingContext;
import org.gradle.internal.execution.steps.IncrementalChangesContext;
import org.gradle.internal.execution.steps.PreviousExecutionContext;
import org.gradle.internal.execution.steps.ValidationFinishedContext;
import org.gradle.internal.snapshot.FileSystemSnapshot;
import org.jspecify.annotations.Nullable;

import java.util.Optional;

/** Контексты шагов выполнения в Gradle 9.3 и старше. */
final class Contexts {
    private Contexts() {
    }

    static Optional<BeforeExecutionState> before(PreviousExecutionContext context) {
        return ((IncrementalCachingContext) context).getBeforeExecutionState();
    }

    static Optional<ExecutionStateChanges> changes(PreviousExecutionContext context) {
        return ((IncrementalCachingContext) context).getChanges();
    }

    static Optional<OverlappingOutputs> overlaps(PreviousExecutionContext context) {
        return before(context).flatMap(BeforeExecutionState::getDetectedOverlappingOutputs);
    }

    static boolean hasProblems(PreviousExecutionContext context) {
        return !((IncrementalCachingContext) context).getValidationProblems().isEmpty();
    }

    /** То же состояние с другими выходами. Чужих файлов среди них нет: так проверил вызывающий. */
    static BeforeExecutionState with(BeforeExecutionState state, ImmutableSortedMap<String, FileSystemSnapshot> outputs) {
        return new DefaultBeforeExecutionState(state.getImplementation(), state.getAdditionalImplementations(), state.getInputProperties(), state.getInputFileProperties(), outputs, null);
    }

    static ExecutionStateChanges compare(UnitOfWork work, PreviousExecutionState previous, BeforeExecutionState before, IncrementalInputProperties properties) {
        return new DefaultExecutionStateChangeDetector().detectChanges(work, previous, before, properties);
    }

    /** Тот же контекст, но с другим прошлым запуском. */
    @SuppressWarnings("unchecked")
    static <C extends PreviousExecutionContext> C replace(C context, @Nullable PreviousExecutionState previous, BeforeExecutionState before, ExecutionStateChanges difference) {
        IncrementalCachingContext own = (IncrementalCachingContext) context;
        ValidationFinishedContext validated = new ValidationFinishedContext(
            new BeforeExecutionContext(new PreviousExecutionContext(own, previous), before), own.getValidationProblems());
        return (C) new IncrementalCachingContext(new IncrementalChangesContext(validated, own.getRebuildReasons(), difference), own.getCachingState());
    }
}
