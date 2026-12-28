package org.gradle.internal.sfah;

import com.google.common.collect.ImmutableList;
import org.gradle.api.internal.cache.StringInterner;
import org.gradle.internal.Try;
import org.gradle.internal.execution.OutputChangeListener;
import org.gradle.internal.execution.UnitOfWork;
import org.gradle.internal.execution.caching.CachingDisabledReason;
import org.gradle.internal.execution.caching.CachingState;
import org.gradle.internal.execution.history.BeforeExecutionState;
import org.gradle.internal.execution.history.impl.DefaultExecutionOutputState;
import org.gradle.internal.execution.steps.AfterExecutionResult;
import org.gradle.internal.execution.steps.CachingContext;
import org.gradle.internal.execution.steps.PreviousExecutionContext;
import org.gradle.internal.execution.steps.Step;
import org.gradle.internal.file.Deleter;
import org.gradle.internal.hash.HashCode;
import org.gradle.internal.hash.StreamHasher;
import org.gradle.internal.nativeintegration.filesystem.FileSystem;
import org.gradle.internal.snapshot.FileSystemSnapshot;
import org.gradle.internal.snapshot.impl.ImplementationSnapshot;
import org.gradle.internal.vfs.FileSystemAccess;
import org.slf4j.Logger;
import org.slf4j.LoggerFactory;

import java.io.File;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.List;
import java.util.Map;
import java.util.Optional;
import java.util.concurrent.ConcurrentHashMap;
import java.util.function.Predicate;

/**
 * Берёт итог задачи у соседнего worktree, когда кэш сборки стока ответа не дал: либо задача кэш не использует, либо её ключ содержит путь
 * к папке. Имён задач и плагинов здесь нет: решает то, что задача о себе объявила, а где объявлено мало — совпадение всего worktree и тот же
 * итог в другой папке.
 */
public final class NeighbourStep<C extends PreviousExecutionContext & CachingContext> implements Step<C, AfterExecutionResult> {
    private static final Logger LOGGER = LoggerFactory.getLogger(NeighbourStep.class);

    private final Outputs outputs;
    private final Deleter deleter;
    private final FileSystemAccess files;
    private final OutputChangeListener changes;
    private final Predicate<File> made;
    private final Step<? super C, ? extends AfterExecutionResult> delegate;
    private final Map<File, Optional<HashCode>> worlds = new ConcurrentHashMap<>();

    public NeighbourStep(
        String build, FileSystem fileSystem, StreamHasher streamHasher, StringInterner strings,
        Deleter deleter, FileSystemAccess files, OutputChangeListener changes, Predicate<File> made,
        Step<? super C, ? extends AfterExecutionResult> delegate
    ) {
        outputs = new Outputs(new Pack(fileSystem, streamHasher, strings, deleter), build);
        this.deleter = deleter;
        this.files = files;
        this.changes = changes;
        this.made = made;
        this.delegate = delegate;
    }

    @Override
    public AfterExecutionResult execute(UnitOfWork work, C context) {
        if (!Engine.isActive()) {
            return delegate.execute(work, context);
        }
        Outputs.Key key = null;
        List<Pack.Tree> trees = Works.places(work, context.getWorkspace()).trees();
        try {
            key = key(work, context, trees);
        } catch (IOException | RuntimeException e) {
            LOGGER.info("sfah: no key for {}", work.getDisplayName(), e);
        }
        if (key == null) {
            return delegate.execute(work, context);
        }
        String identity = context.getIdentity().getUniqueId();
        if (Outputs.has(key)) {
            try {
                return take(work, context, key, trees);
            } catch (IOException | RuntimeException e) {
                return new AfterExecutionResult(java.time.Duration.ZERO, Try.failure(e), null);
            }
        }
        AfterExecutionResult result = delegate.execute(work, context);
        Outputs.Key place = key;
        result.getExecution().ifSuccessful(execution -> {
            if (execution.canStoreOutputsInCache()) {
                result.getAfterExecutionOutputState().ifPresent(state ->
                    outputs.put(place, identity, trees, state.getOutputFilesProducedByWork(), state.getOriginMetadata().getExecutionTime()));
            }
        });
        return result;
    }

    private AfterExecutionResult take(UnitOfWork work, C context, Outputs.Key key, List<Pack.Tree> trees) throws IOException {
        files.invalidate(Pack.roots(trees));
        Outputs.Taken taken = outputs.take(key, trees);
        for (File localState : Works.places(work, context.getWorkspace()).local()) {
            changes.invalidateCachesFor(ImmutableList.of(localState.getAbsolutePath()));
            deleter.deleteRecursively(localState);
        }
        taken.snapshots().values().stream().flatMap(FileSystemSnapshot::roots).forEach(files::record);
        LOGGER.info("sfah: the outputs of {} come from another worktree", work.getDisplayName());
        return new AfterExecutionResult(taken.origin().getExecutionTime(), Works.fromCache(work),
            new DefaultExecutionOutputState(true, taken.snapshots(), taken.origin(), true));
    }

    /** @return null, если итог принадлежит только этой папке. */
    private Outputs.Key key(UnitOfWork work, C context, List<Pack.Tree> trees) throws IOException {
        CachingState state = context.getCachingState();
        Optional<BeforeExecutionState> before = state.getCacheKeyCalculatedState().map(CachingState.CacheKeyCalculatedState::getBeforeExecutionState);
        // Просили выполнить заново или чужие файлы в выходах: итог зависит не только от входов.
        if (before.isEmpty() || context.getNonIncrementalReason().isPresent() || Contexts.overlaps(context).isPresent()) {
            return null;
        }
        boolean cacheable = state.whenEnabled().isPresent();
        Reuse reuse = null;
        if (!cacheable) {
            ImmutableList<CachingDisabledReason> reasons = state.whenDisabled().get().getDisabledReasons();
            if (reasons.size() != 1 || !(reasons.get(0) instanceof Reuse one)) {
                LOGGER.info("sfah: the outputs of {} stay in this worktree", work.getDisplayName());
                return null;
            }
            reuse = one;
        }
        Repository repository = repository(trees);
        if (repository == null) {
            return null;
        }
        Paths paths = new Paths(repository.folder().toString());
        RelocatingHasher hasher = new RelocatingHasher(paths);
        hash(hasher, before.get(), paths);
        boolean promised = cacheable || reuse.isPromised() && !hasForeignActions(before.get());
        if (!paths.obstacles().isEmpty()) {
            LOGGER.info("sfah: the outputs of {} stay in this worktree: {}", work.getDisplayName(), paths.obstacles());
            return null;
        }
        if (cacheable && !hasher.moved) {
            return null;
        }
        if (!promised) {
            Optional<HashCode> world = worlds.computeIfAbsent(repository.folder().toFile(), folder -> world(repository, paths));
            if (world.isEmpty()) {
                return null;
            }
            hasher.putHash(world.get());
        }
        return new Outputs.Key(hasher.hash(), promised && !hasher.moved, repository);
    }

    /** @return null, если итоги ложатся не в worktree. */
    static Repository repository(List<Pack.Tree> trees) throws IOException {
        Repository repository = null;
        for (Pack.Tree tree : trees) {
            Path root = tree.root().toPath();
            if (repository == null) {
                Path folder = root.getParent();
                while (folder != null && !Files.isDirectory(folder)) {
                    folder = folder.getParent();
                }
                repository = folder == null ? null : Repository.of(folder);
            }
            if (repository == null || !root.startsWith(repository.folder())) {
                return null;
            }
        }
        return repository;
    }

    private Optional<HashCode> world(Repository repository, Paths paths) {
        try {
            return Optional.ofNullable(World.of(repository, paths, made));
        } catch (IOException e) {
            return Optional.empty();
        }
    }

    /** Тот же состав, что у ключа кэша в стоке, но без путей worktree. */
    private static void hash(RelocatingHasher hasher, BeforeExecutionState state, Paths paths) {
        hasher.putString("sfah outputs 1");
        state.getImplementation().appendToHasher(hasher);
        state.getAdditionalImplementations().forEach(one -> one.appendToHasher(hasher));
        state.getInputProperties().forEach((name, value) -> {
            hasher.putString(name);
            value.appendToHasher(hasher);
        });
        state.getInputFileProperties().forEach((name, files) -> {
            hasher.putString(name);
            RelocatingHasher own = new RelocatingHasher(paths);
            files.getFingerprints().values().forEach(file -> file.appendToHasher(own));
            hasher.moved |= own.moved;
            hasher.putHash(own.moved ? own.hash() : files.getHash());
        });
        state.getOutputFileLocationSnapshots().keySet().forEach(hasher::putString);
    }

    /** Есть ли действия, которых автор задачи не писал: doFirst и doLast из скрипта или другого плагина. */
    private static boolean hasForeignActions(BeforeExecutionState state) {
        String type = plain(state.getImplementation());
        return state.getAdditionalImplementations().stream().anyMatch(action -> !plain(action).equals(type));
    }

    private static String plain(ImplementationSnapshot implementation) {
        String name = implementation.getClassIdentifier();
        return name.endsWith("_Decorated") ? name.substring(0, name.length() - "_Decorated".length()) : name;
    }
}
