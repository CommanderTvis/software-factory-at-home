package org.gradle.internal.sfah;

import org.gradle.api.logging.Logger;
import org.gradle.api.logging.Logging;

import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.List;
import java.util.UUID;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.locks.ReentrantLock;
import java.util.function.UnaryOperator;

/**
 * Доказывает, что запись configuration cache не зависит от папки: в простое настраивает ту же сборку в двух копиях worktree
 * и сверяет состав записей. Пришёл клиент — бросается только идущая настройка, готовые остаются: простои агента коротки, но их много.
 */
final class Prover {
    private static final Logger LOGGER = Logging.getLogger(Prover.class);
    /** Столько очередь должна быть пуста: агент часто запускает команды одну за другой. */
    private static final long IDLE_MILLIS = 1000;
    /** Прерванная клиентом настройка уходит не сразу, и он её ждёт. Поэтому после каждой помехи тишины нужно вдвое больше. */
    private static final long LONGEST_IDLE_MILLIS = 30_000;
    private static final int ATTEMPTS = 50;
    /** Столько раз сборка настраивается в одной копии, пока расхождение не объяснится. */
    private static final int RUNS = 6;

    /** Сборка, как её выполняет вход: провод, правка строк запроса и папка для записи. */
    interface Build {
        void run(Wire wire, UnaryOperator<String> paths, Path probe);
    }

    private final class Job {
        final Engine.Unproven what;
        final Build build;
        int attempts;
        Place one;
        Place two;
        Place main;

        void open() throws IOException {
            if (one == null) {
                // Обе копии сразу: пока идёт проверка, агент правит файлы дальше.
                one = new Place(this, false, false);
                two = new Place(this, true, false);
            }
        }

        void close() {
            for (Place place : new Place[]{one, two, main}) {
                try {
                    if (place != null) {
                        place.close();
                    }
                } catch (IOException e) {
                    LOGGER.info("sfah: a copy is not deleted", e);
                }
            }
            one = null;
            two = null;
            main = null;
        }

        Job(Engine.Unproven what, Build build) {
            this.what = what;
            this.build = build;
        }
    }

    private final ReentrantLock queue;
    private final Path registry;
    private final ArrayDeque<Job> jobs = new ArrayDeque<>();
    private Job current;
    private byte[] sample;
    private boolean trainAttempted;

    Prover(ReentrantLock queue, Path registry) {
        this.queue = queue;
        this.registry = registry;
    }

    synchronized void remember(byte[] request) {
        this.sample = request;
        if (!trainAttempted && Launcher.needsTraining(registry)) {
            notifyAll();
        }
    }

    synchronized void offer(Engine.Unproven what, Build build) {
        // Прежняя запись того же worktree устарела: скрипты с тех пор изменились.
        jobs.removeIf(job -> {
            boolean old = job.what.entry().getParent().equals(what.entry().getParent()) && job.what.root().equals(what.root());
            if (old && !job.what.entry().equals(what.entry())) {
                job.close();
                return true;
            }
            return false;
        });
        if (jobs.stream().anyMatch(job -> job.what.entry().equals(what.entry())) || current != null && current.what.entry().equals(what.entry())) {
            return;
        }
        jobs.add(new Job(what, build));
        notifyAll();
    }

    private synchronized Job takeOrTrain() throws InterruptedException {
        while (jobs.isEmpty()) {
            if (!trainAttempted && sample != null && Launcher.needsTraining(registry)) {
                return null;
            }
            wait();
        }
        current = jobs.remove();
        return current;
    }

    void loop() {
        Twin.sweep();
        while (true) {
            try {
                Job job = takeOrTrain();
                if (job == null) {
                    byte[] request;
                    synchronized (this) {
                        if (!jobs.isEmpty() || trainAttempted || sample == null) {
                            continue;
                        }
                        request = sample;
                    }
                    if (!Files.exists(Launcher.trainingMarker(registry))) {
                        idle(0);
                    }
                    synchronized (this) {
                        if (!jobs.isEmpty() || trainAttempted) {
                            continue;
                        }
                        trainAttempted = true;
                    }
                    Launcher.trainIfNeeded(registry, request);
                    continue;
                }
                boolean again = false;
                try {
                    again = !prove(job) && ++job.attempts < ATTEMPTS;
                } catch (IOException | RuntimeException e) {
                    LOGGER.info("sfah: {} is not checked", job.what.entry(), e);
                } finally {
                    synchronized (this) {
                        current = null;
                        if (again) {
                            jobs.add(job);
                        }
                    }
                    if (!again) {
                        job.close();
                    }
                }
            } catch (InterruptedException e) {
                try {
                    Files.deleteIfExists(Launcher.trainingMarker(registry));
                } catch (IOException ignored) {
                }
                return;
            }
        }
    }

    private void idle(int attempts) throws InterruptedException {
        long since = System.nanoTime();
        long quiet = Math.min(LONGEST_IDLE_MILLIS, IDLE_MILLIS << Math.min(attempts, 5));
        while (System.nanoTime() - since < quiet * 1_000_000) {
            Thread.sleep(50);
            if (queue.isLocked()) {
                since = System.nanoTime();
            }
        }
    }

    /** Копия worktree и записи всех настроек, сделанных в ней. */
    private final class Place implements AutoCloseable {
        final Twin twin;
        final Job job;
        final List<Path> entries = new ArrayList<>();
        final List<Composition> runs = new ArrayList<>();

        Place(Job job, boolean other, boolean asMain) throws IOException {
            this.job = job;
            twin = new Twin(job.what.root(), other, asMain);
        }

        void configure() throws IOException, InterruptedException, Stopped {
            idle(job.attempts);
            if (runs.isEmpty()) {
                // Первую настройку мог прервать клиент, а она должна видеть чистую копию.
                twin.clean();
            }
            Engine.delete(twin.root.resolve(".gradle/configuration-cache"));
            CountDownLatch left = new CountDownLatch(1);
            Path folder = job.what.entry().resolveSibling("." + UUID.randomUUID());
            Thread watch = new Thread(() -> watch(left), "sfah prover watch");
            watch.setDaemon(true);
            watch.start();
            try {
                job.build.run(silent(left), text -> move(text, job.what.root().toString(), twin.root.toString()), folder);
            } finally {
                watch.interrupt();
            }
            if (!Files.exists(folder.resolve(Record.VALUES))) {
                Engine.delete(folder);
                throw new Stopped(left.getCount() == 0 ? null : List.of("the build cannot be configured in another folder"));
            }
            entries.add(folder);
            left.countDown();
            if (Files.exists(folder.resolve(Record.REFUSED))) {
                throw new Stopped(Files.readAllLines(folder.resolve(Record.REFUSED)));
            }
            if (runs.isEmpty()) {
                twin.copyCreated(folder.resolve(Record.FILES), folder.resolve(Record.RELOCATED));
            }
            runs.add(Composition.read(folder.resolve(Record.VALUES)));
        }

        @Override
        public void close() throws IOException {
            twin.close();
            for (Path entry : entries) {
                Engine.delete(entry);
            }
        }
    }

    private static final class Stopped extends Exception {
        /** null — помешал клиент. */
        final List<String> reasons;

        Stopped(List<String> reasons) {
            super(null, null, false, false);
            this.reasons = reasons;
        }
    }

    /** @return false, если помешал клиент. */
    private boolean prove(Job job) throws IOException, InterruptedException {
        idle(job.attempts);
        Path entry = job.what.entry();
        Repository repository = Repository.of(job.what.root());
        if (repository == null || !Files.exists(entry.resolve(Record.VALUES))) {
            return true;
        }
        try {
            job.open();
            Place one = job.one;
            Place two = job.two;
            for (Place place : new Place[]{one, two}) {
                while (place.runs.size() < 2) {
                    place.configure();
                }
            }
            List<String> dependent;
            while (true) {
                dependent = Composition.dependent(one.runs, two.runs);
                Place more = one;
                if (dependent.isEmpty()) {
                    dependent = Composition.dependent(two.runs, one.runs);
                    more = two;
                }
                if (dependent.isEmpty() || more.runs.size() == RUNS) {
                    break;
                }
                more.configure();
            }
            if (!dependent.isEmpty()) {
                markTrainingIfNext();
                refuse(entry, dependent);
                return true;
            }
            keepSameRelocated(one.entries.get(0).resolve(Record.RELOCATED), two.entries.get(0).resolve(Record.RELOCATED));
            // Соседям достаётся запись чистой копии: в исходном worktree уже лежат итоги прежних сборок, и настройка могла их увидеть.
            // Копия — не главный worktree. Главному её запись годится, если у него самого вышла такая же, или это доказала чистая копия главного.
            boolean same = repository.isMain() && Composition.dependent(one.runs, List.of(Composition.read(entry.resolve(Record.VALUES)))).isEmpty()
                && Composition.read(entry.resolve(Record.VALUES)).isLike(one.runs);
            if (!same) {
                same = proveMain(job, one);
            }
            // Вторая настройка видела файлы, созданные первой: она годится следующей сборке соседа. Первую кладём свежее: с неё начинают чистые.
            long now = System.currentTimeMillis();
            for (int i = 1; i >= 0; i--) {
                Path made = one.entries.get(i);
                Files.writeString(made.resolve(Record.PROVEN), same ? Record.ANY : Record.LINKED);
                Path published = entry.resolveSibling(UUID.randomUUID().toString());
                Files.move(made, published, StandardCopyOption.ATOMIC_MOVE);
                Files.setLastModifiedTime(published, java.nio.file.attribute.FileTime.fromMillis(now + (1 - i) * 1000L));
            }
            markTrainingIfNext();
            Files.writeString(entry.resolve(Record.CHECKED), "");
            return true;
        } catch (Stopped stopped) {
            if (stopped.reasons != null) {
                markTrainingIfNext();
                refuse(entry, stopped.reasons);
            }
            return stopped.reasons != null;
        }
    }

    /** Проверяет в чистой копии с папкой .git главного worktree, совпадает ли его настройка с обычными worktree. */
    private boolean proveMain(Job job, Place one) throws IOException, InterruptedException, Stopped {
        if (job.main == null) {
            job.main = new Place(job, false, true);
        }
        Place main = job.main;
        try {
            while (main.runs.size() < 2) {
                main.configure();
            }
            while (true) {
                List<String> dependent = Composition.dependent(one.runs, main.runs);
                Place more = one;
                if (dependent.isEmpty()) {
                    dependent = Composition.dependent(main.runs, one.runs);
                    more = main;
                }
                if (dependent.isEmpty()) {
                    keepSameRelocated(one.entries.get(0).resolve(Record.RELOCATED), main.entries.get(0).resolve(Record.RELOCATED));
                    return true;
                }
                if (more.runs.size() == RUNS) {
                    return false;
                }
                more.configure();
            }
        } catch (Stopped stopped) {
            if (stopped.reasons == null) {
                throw stopped;
            }
            return false;
        }
    }

    private void markTrainingIfNext() throws IOException {
        boolean trainNext;
        synchronized (this) {
            trainNext = jobs.isEmpty() && !trainAttempted && sample != null && Launcher.needsTraining(registry);
        }
        if (trainNext) {
            Files.writeString(Launcher.trainingMarker(registry), "");
        }
    }

    /** Оставляет только шаблоны, совпавшие в обоих близнецах байт в байт. */
    private static void keepSameRelocated(Path one, Path two) throws IOException {
        if (!Files.isDirectory(one)) {
            return;
        }
        try (java.util.stream.Stream<Path> all = Files.walk(one)) {
            for (Path file : (Iterable<Path>) all.filter(Files::isRegularFile)::iterator) {
                Path other = two.resolve(one.relativize(file).toString());
                if (!Files.isRegularFile(other) || Files.mismatch(file, other) != -1L) {
                    Files.deleteIfExists(file);
                }
            }
        }
    }

    /** Уходим сами, как только встал в очередь настоящий клиент. */
    private void watch(CountDownLatch left) {
        try {
            while (!queue.hasQueuedThreads()) {
                Thread.sleep(10);
            }
            left.countDown();
        } catch (InterruptedException finished) {
            // Настройка кончилась раньше.
        }
    }

    private static void refuse(Path entry, List<String> reasons) throws IOException {
        LOGGER.info("sfah: the configuration depends on the folder: {}", reasons);
        Files.write(entry.resolve(Record.REFUSED), reasons);
    }

    /** Путь меняется, только если он отделён от соседнего текста. */
    private static String move(String text, String from, String to) {
        return text.replaceAll(java.util.regex.Pattern.quote(from) + "(?![\\w.~+%-])", java.util.regex.Matcher.quoteReplacement(to));
    }

    /** Клиент, который ничего не показывает и уходит по знаку. */
    private static Wire silent(CountDownLatch left) {
        return new Wire(new InputStream() {
            @Override
            public int read() throws IOException {
                try {
                    left.await();
                } catch (InterruptedException e) {
                    throw new IOException(e);
                }
                return -1;
            }
        }, OutputStream.nullOutputStream(), left::countDown);
    }
}
