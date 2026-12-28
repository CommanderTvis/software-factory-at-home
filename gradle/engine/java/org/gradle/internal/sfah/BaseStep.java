package org.gradle.internal.sfah;

import com.google.common.collect.ImmutableBiMap;
import com.google.common.collect.ImmutableList;
import com.google.common.collect.ImmutableSortedMap;
import org.gradle.api.internal.cache.StringInterner;
import org.gradle.internal.execution.MutableUnitOfWork;
import org.gradle.internal.execution.OutputChangeListener;
import org.gradle.internal.execution.UnitOfWork;
import org.gradle.internal.execution.caching.CachingDisabledReason;
import org.gradle.internal.execution.caching.CachingDisabledReasonCategory;
import org.gradle.internal.execution.caching.CachingState;
import org.gradle.internal.execution.history.BeforeExecutionState;
import org.gradle.internal.execution.history.PreviousExecutionState;
import org.gradle.internal.execution.history.changes.DefaultIncrementalInputProperties;
import org.gradle.internal.execution.history.changes.ExecutionStateChanges;
import org.gradle.internal.execution.history.changes.IncrementalInputProperties;
import org.gradle.internal.execution.history.impl.DefaultPreviousExecutionState;
import org.gradle.internal.execution.history.impl.SerializableFileCollectionFingerprint;
import org.gradle.internal.execution.steps.AfterExecutionResult;
import org.gradle.internal.execution.steps.CachingContext;
import org.gradle.internal.execution.steps.PreviousExecutionContext;
import org.gradle.internal.execution.steps.Step;
import org.gradle.internal.file.Deleter;
import org.gradle.internal.fingerprint.CurrentFileCollectionFingerprint;
import org.gradle.internal.fingerprint.FileCollectionFingerprint;
import org.gradle.internal.hash.HashCode;
import org.gradle.internal.hash.StreamHasher;
import org.gradle.internal.nativeintegration.filesystem.FileSystem;
import org.gradle.internal.snapshot.FileSystemLocationSnapshot;
import org.gradle.internal.snapshot.FileSystemSnapshot;
import org.gradle.internal.vfs.FileSystemAccess;
import org.jspecify.annotations.Nullable;
import org.slf4j.Logger;
import org.slf4j.LoggerFactory;

import java.io.File;
import java.io.IOException;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Optional;
import java.util.Set;

/**
 * Задача, которая умеет работать инкрементально, начинает с ближайшего готового состояния, чьим бы worktree оно ни было сделано. Для задачи
 * это выглядит так: её итог взяли из кэша сборки, после чего изменились такие-то файлы. Такой порядок событий сток допускает у всякой
 * задачи с кэшем, поэтому имён задач и плагинов здесь нет, а разницу входов считает сам Gradle.
 */
public final class BaseStep<C extends PreviousExecutionContext & CachingContext> implements Step<C, AfterExecutionResult> {
    private static final Logger LOGGER = LoggerFactory.getLogger(BaseStep.class);
    /** Дальше этого число изменённых файлов сравнивается с размером модуля: почти чужое состояние работы не сбережёт. */
    private static final int FEW = 10;
    /** Состояние кладётся рядом с соседним, если от того до него больше стольких файлов... */
    private static final int CLOSE = 3;
    /** ...или если разница, пусть в один файл, компилировалась столько миллисекунд. */
    private static final int LONG = 5000;

    private static final String KSP = "com.google.devtools.ksp.gradle.KspAATask";
    /** Только проверенные задачи. Остальные работают как в стоке, и в журнале видно почему. */
    private static final Set<String> TASKS = Set.of(
        "org.jetbrains.kotlin.gradle.tasks.KotlinCompile",
        "org.jetbrains.kotlin.gradle.internal.KaptGenerateStubsTask",
        KSP,
        "org.gradle.api.tasks.compile.JavaCompile");
    private static final Set<String> KOTLIN = Set.of("org.jetbrains.kotlin.gradle.tasks.KotlinCompile", "org.jetbrains.kotlin.gradle.internal.KaptGenerateStubsTask");
    /**
     * kapt узнаёт типы неизменённых файлов из папки классов, которую напишет следующая задача. В новом worktree она пуста, и kapt сам
     * начинает с нуля, а в прежнем классы относятся к другому состоянию: чужая память kapt рядом с ними дала бы неверный код.
     */
    private static final String KAPT = "org.jetbrains.kotlin.gradle.internal.KaptWithoutKotlincTask";

    private final Bases bases;
    private final Deleter deleter;
    private final FileSystemAccess files;
    private final OutputChangeListener changes;
    private final Step<? super C, ? extends AfterExecutionResult> delegate;

    public BaseStep(
        String build, FileSystem fileSystem, StreamHasher streamHasher, StringInterner strings, Deleter deleter, FileSystemAccess files, OutputChangeListener changes,
        Step<? super C, ? extends AfterExecutionResult> delegate
    ) {
        bases = new Bases(new Pack(fileSystem, streamHasher, strings, deleter), strings, build);
        this.deleter = deleter;
        this.files = files;
        this.changes = changes;
        this.delegate = delegate;
    }

    /** Всё, что у задачи обязано совпасть с чужим состоянием, и то, чему можно отличаться. */
    private record Task(HashCode family, Repository repository, BeforeExecutionState before, Map<String, Object> incremental, List<Pack.Tree> trees, List<File> local, @Nullable File moved) {
        Map<String, CurrentFileCollectionFingerprint> inputs() {
            Map<String, CurrentFileCollectionFingerprint> inputs = new HashMap<>(before.getInputFileProperties());
            inputs.keySet().retainAll(incremental.keySet());
            return inputs;
        }
    }

    @Override
    public AfterExecutionResult execute(UnitOfWork work, C context) {
        if (!Engine.isActive() || !(work instanceof MutableUnitOfWork mutable) || mutable.getExecutionBehavior() != MutableUnitOfWork.ExecutionBehavior.INCREMENTAL) {
            return delegate.execute(work, context);
        }
        String name = context.getIdentity().getUniqueId();
        Task task;
        try {
            task = describe(name, mutable, context);
        } catch (Refused refused) {
            Bases.count(name, "refused", refused.getMessage(), 0);
            LOGGER.info("sfah: {} does not start from another worktree: {}", work.getDisplayName(), refused.getMessage());
            return delegate.execute(work, context);
        } catch (IOException | RuntimeException e) {
            Bases.count(name, "refused", e.toString(), 0);
            LOGGER.info("sfah: {} does not start from another worktree", work.getDisplayName(), e);
            return delegate.execute(work, context);
        }
        C start = context;
        Bases.Shape shape = Bases.Shape.of(task.inputs());
        int own = own(context, task, shape);
        Bases.Found found = bases.nearest(task.family, shape);
        Map<String, Outline> outlines = null;
        String risk = null;
        if (KOTLIN.contains(implementation(context))) {
            try {
                outlines = Links.outlines(task.inputs(), task.repository.folder());
                if (found != null) {
                    risk = Links.risk(Links.read(found.folder().resolve(Links.FILE)), outlines, task.before.getInputFileProperties(), Bases.hasOtherLibraries(found, shape));
                }
            } catch (IOException | java.io.UncheckedIOException e) {
                risk = "its files cannot be compared: " + e;
            }
        }
        if (found != null && risk != null && own == Integer.MAX_VALUE) {
            Bases.count(name, "whole", risk, found.distance());
        } else if (found != null && risk == null && isWorth(found.distance(), own, shape.size())) {
            start = place(work, context, task, found);
            Bases.count(name, Contexts.changes(start).map(c -> c.createInputChanges().isIncremental()).orElse(false) ? "base" : "damaged", "", found.distance());
        } else {
            if (own < Integer.MAX_VALUE) {
                Bases.count(name, "own", "", own);
            } else {
                Bases.count(name, "whole", found == null ? "no state" : "the nearest state is far", found == null ? 0 : found.distance());
            }
        }
        AfterExecutionResult result = delegate.execute(work, start);
        int distance = found == null ? Integer.MAX_VALUE : found.distance();
        Map<String, Outline> kept = outlines;
        result.getExecution().ifSuccessful(execution -> {
            if (execution.canStoreOutputsInCache() && (kept != null || !KOTLIN.contains(implementation(context))) && (distance > CLOSE || result.getDuration().toMillis() > LONG && distance > 0)) {
                LocalState local = local(name, task);
                result.getAfterExecutionOutputState().ifPresent(state ->
                    bases.put(task.family, name, task.repository, shape, task.inputs(), task.trees, state.getOutputFilesProducedByWork(), local, kept, result.getDuration()));
            }
        });
        return result;
    }

    private static @Nullable LocalState local(String name, Task task) {
        if (task.moved == null) {
            return null;
        }
        try {
            return LocalState.look(task.moved);
        } catch (IOException | java.io.UncheckedIOException e) {
            Bases.count(name, "no local state", e.toString(), 0);
            return null;
        }
    }

    private static boolean isWorth(int distance, int own, int size) {
        if (own < Integer.MAX_VALUE) {
            // Своё состояние уже на месте: чужое должно быть заметно ближе, чтобы окупить раскладку.
            return own > FEW && distance < own / 4;
        }
        return distance <= FEW || distance * 2L <= size;
    }

    /** @return сколько файлов изменилось с прошлого раза в этом worktree, или MAX_VALUE, если оттуда не продолжить. */
    private static <C extends PreviousExecutionContext & CachingContext> int own(C context, Task task, Bases.Shape shape) {
        Optional<PreviousExecutionState> previous = context.getPreviousExecutionState();
        // После итога из кэша у KSP и kapt нет памяти о прошлом запуске: по списку изменений они всё равно начали бы с нуля.
        if (task.moved != null && !LocalState.isThere(task.moved)) {
            return Integer.MAX_VALUE;
        }
        if (previous.isEmpty() || !Contexts.changes(context).map(c -> c.createInputChanges().isIncremental()).orElse(false)) {
            return Integer.MAX_VALUE;
        }
        Map<String, FileCollectionFingerprint> inputs = new HashMap<>(previous.get().getInputFileProperties());
        inputs.keySet().retainAll(task.incremental.keySet());
        return Bases.Shape.of(inputs).distance(shape);
    }

    private static final class Refused extends Exception {
        Refused(String reason) {
            super(reason, null, false, false);
        }
    }

    private static <C extends PreviousExecutionContext & CachingContext> Task describe(String name, MutableUnitOfWork work, C context) throws Refused, IOException {
        String type = implementation(context);
        if (!TASKS.contains(type)) {
            throw new Refused(type.equals(KAPT) ? "kapt needs the compiled classes of its own state" : "not a known kind of task: " + type);
        }
        CachingState state = context.getCachingState();
        BeforeExecutionState before = state.getCacheKeyCalculatedState().map(CachingState.CacheKeyCalculatedState::getBeforeExecutionState).orElse(null);
        if (before == null) {
            throw new Refused("its inputs are not tracked");
        }
        if (context.getNonIncrementalReason().isPresent()) {
            throw new Refused("a rerun was requested");
        }
        if (Contexts.overlaps(context).isPresent()) {
            throw new Refused("its outputs overlap with other tasks");
        }
        if (Contexts.hasProblems(context)) {
            throw new Refused("it has validation problems");
        }
        // Кэш может быть выключен у всей сборки. Важно другое: автор задачи обещал, что её итог годится в другой папке.
        for (CachingDisabledReason reason : state.whenDisabled().map(CachingState.Disabled::getDisabledReasons).orElse(ImmutableList.of())) {
            if (reason.getCategory() != CachingDisabledReasonCategory.BUILD_CACHE_DISABLED && reason.getCategory() != CachingDisabledReasonCategory.OVERLAPPING_OUTPUTS) {
                throw new Refused("not cacheable: " + reason.getMessage());
            }
        }
        Works.Places places = Works.places(work, context.getWorkspace());
        List<Pack.Tree> trees = places.trees();
        List<File> local = places.local();
        Repository repository = NeighbourStep.repository(trees);
        if (repository == null) {
            throw new Refused("its outputs are not in one worktree");
        }
        Map<String, Object> incremental = Works.incremental(work);
        Paths paths = new Paths(repository.folder().toString());
        RelocatingHasher hasher = new RelocatingHasher(paths);
        hasher.putString("sfah base 1");
        hasher.putString(name);
        before.getImplementation().appendToHasher(hasher);
        before.getAdditionalImplementations().forEach(one -> one.appendToHasher(hasher));
        before.getInputProperties().forEach((property, value) -> {
            hasher.putString(property);
            value.appendToHasher(hasher);
        });
        before.getInputFileProperties().forEach((property, files) -> {
            hasher.putString(property);
            if (incremental.containsKey(property)) {
                hasher.putString("incremental");
            } else {
                hasher.putHash(files.getHash());
            }
        });
        trees.forEach(tree -> hasher.putString(tree.name()));
        if (hasher.moved) {
            throw new Refused("an option names a path of the worktree");
        }
        if (!paths.obstacles().isEmpty()) {
            throw new Refused(paths.obstacles().toString());
        }
        return new Task(hasher.hash(), repository, before, incremental, trees, local, type.equals(KSP) && local.size() == 1 ? local.get(0) : null);
    }

    private static <C extends PreviousExecutionContext & CachingContext> String implementation(C context) {
        return Contexts.before(context).map(state -> state.getImplementation().getClassIdentifier()).orElse("").replaceFirst("_Decorated$", "");
    }

    /** Раскладывает чужое состояние и описывает его задаче как прошлый запуск здесь. */
    private C place(UnitOfWork work, C context, Task task, Bases.Found found) {
        IncrementalInputProperties properties = new DefaultIncrementalInputProperties(ImmutableBiMap.copyOf(task.incremental));
        PreviousExecutionState previous = null;
        BeforeExecutionState before = task.before;
        ExecutionStateChanges difference;
        try {
            files.invalidate(Pack.roots(task.trees));
            // Местное состояние прошлого запуска к чужому итогу не относится. Сток поступает так же, когда берёт итог из кэша.
            forget(task.local);
            Bases.Taken taken = bases.take(found, task.repository, task.trees, task.moved);
            ImmutableSortedMap.Builder<String, FileSystemSnapshot> placed = ImmutableSortedMap.naturalOrder();
            taken.snapshots().forEach((name, snapshot) -> placed.put(name, taken.changed().contains(name)
                ? files.read(((FileSystemLocationSnapshot) snapshot).getAbsolutePath()) : snapshot));
            ImmutableSortedMap<String, FileSystemSnapshot> snapshots = placed.build();
            snapshots.values().stream().flatMap(FileSystemSnapshot::roots).forEach(files::record);
            ImmutableSortedMap.Builder<String, FileCollectionFingerprint> inputs = ImmutableSortedMap.naturalOrder();
            task.before.getInputFileProperties().forEach((name, now) ->
                inputs.put(name, task.incremental.containsKey(name) ? taken.inputs().get(name) : now.archive(SerializableFileCollectionFingerprint::new)));
            // Всё, кроме разностных входов, совпало по ключу, поэтому берётся своё.
            previous = new DefaultPreviousExecutionState(taken.origin(), taken.origin().getBuildCacheKey(), before.getImplementation(), before.getAdditionalImplementations(),
                before.getInputProperties(), inputs.build(), snapshots, true);
            before = Contexts.with(before, snapshots);
            difference = Contexts.compare(work, previous, before, properties);
            LOGGER.info("sfah: {} starts from the state of another worktree, {} changed files", work.getDisplayName(), found.distance());
        } catch (IOException | RuntimeException e) {
            // Выходы, возможно, разложены наполовину: задача начнёт с пустого места.
            LOGGER.info("sfah: the shared state for {} cannot be used, it starts from the beginning: {}", work.getDisplayName(), e.toString());
            files.invalidate(Pack.roots(task.trees));
            previous = null;
            try {
                forget(task.local);
            } catch (IOException left) {
                throw new java.io.UncheckedIOException(left);
            }
            difference = ExecutionStateChanges.nonIncremental(ImmutableList.of("The shared state is damaged."), task.before, properties);
        }
        return Contexts.replace(context, previous, before, difference);
    }

    private void forget(List<File> local) throws IOException {
        for (File one : local) {
            changes.invalidateCachesFor(ImmutableList.of(one.getAbsolutePath()));
            deleter.deleteRecursively(one);
        }
    }
}
