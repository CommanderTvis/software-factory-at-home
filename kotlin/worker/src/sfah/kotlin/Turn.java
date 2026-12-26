package sfah.kotlin;

import java.lang.management.ManagementFactory;
import java.lang.management.MemoryPoolMXBean;
import java.lang.management.MemoryType;
import java.util.ArrayList;
import java.util.Comparator;
import java.util.List;

/**
 * Место для одной компиляции. Сколько их, решает демон: он делит ядра машины между воркерами и присылает долю.
 * Ждущий ничего не держит, поэтому очередь не может встать. Первым идёт запрос, у которого сейчас компилируется меньше модулей.
 */
final class Turn implements AutoCloseable {
    private record Waiting(Call call, long number) {
    }

    /** Грубая оценка кучи: столько на компиляцию и столько на каждый файл модуля. */
    private static final long BASE = 100L << 20, PER_FILE = 1L << 20;

    private static final List<Waiting> QUEUE = new ArrayList<>();
    private static final List<MemoryPoolMXBean> OLD = ManagementFactory.getMemoryPoolMXBeans().stream()
        .filter(p -> p.getType() == MemoryType.HEAP && p.isCollectionUsageThresholdSupported() && p.getName().contains("Old")).toList();
    private static int places = Runtime.getRuntime().availableProcessors(), running;
    private static boolean fixed;
    private static long expected, numbers;

    private final Call call;
    private final long estimate;
    private final AutoCloseable cancelling;

    private Turn(Call call, long estimate, AutoCloseable cancelling) {
        this.call = call;
        this.estimate = estimate;
        this.cancelling = cancelling;
    }

    /** @param stay число задал пользователь, доля от демона его не меняет */
    static void places(int count, boolean stay) {
        synchronized (QUEUE) {
            if (fixed && !stay)
                return;
            fixed = stay;
            places = Math.max(1, count);
            QUEUE.notifyAll();
        }
    }

    static int waiting() {
        synchronized (QUEUE) {
            return QUEUE.size();
        }
    }

    static int running() {
        synchronized (QUEUE) {
            return running;
        }
    }

    /** Ждёт места для компиляции стольких файлов. {@code cancel} прервёт её, если клиент уйдёт. */
    static Turn take(int files, Runnable cancel) {
        var call = Call.current();
        var estimate = BASE + files * PER_FILE;
        synchronized (QUEUE) {
            var own = new Waiting(call, numbers++);
            QUEUE.add(own);
            try {
                while (!(running < places && first() == own && fits(estimate))) {
                    call.check();
                    // Отмена и сборка мусора сюда не сообщают, поэтому ожидание с пределом.
                    QUEUE.wait(100);
                }
                running++;
                call.running++;
                expected += estimate;
            } catch (InterruptedException stopped) {
                throw new Call.Cancelled();
            } finally {
                QUEUE.remove(own);
                QUEUE.notifyAll();
            }
        }
        try {
            return new Turn(call, estimate, call.onCancel(cancel));
        } catch (Call.Cancelled gone) {
            leave(call, estimate);
            throw gone;
        }
    }

    private static Waiting first() {
        return QUEUE.stream().min(Comparator.comparingInt((Waiting w) -> w.call.running).thenComparingLong(Waiting::number)).orElseThrow();
    }

    /** Когда ничего не идёт, следующая компиляция начинается всегда. */
    private static boolean fits(long estimate) {
        var live = OLD.stream().map(MemoryPoolMXBean::getCollectionUsage).filter(u -> u != null).mapToLong(u -> u.getUsed()).sum();
        return running == 0 || live + expected + estimate < Runtime.getRuntime().maxMemory() / 3 * 2;
    }

    private static void leave(Call call, long estimate) {
        synchronized (QUEUE) {
            running--;
            call.running--;
            expected -= estimate;
            QUEUE.notifyAll();
        }
    }

    @Override
    public void close() {
        try {
            cancelling.close();
        } catch (Exception impossible) {
            throw new IllegalStateException(impossible);
        } finally {
            leave(call, estimate);
        }
    }
}
