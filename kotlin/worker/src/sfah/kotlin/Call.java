package sfah.kotlin;

import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.concurrent.atomic.AtomicInteger;

/** Один запрос на проверку: чего просит клиент и не ушёл ли он. Поток, который на запрос работает, находит его через {@link #current}. */
final class Call {
    /** Клиент ушёл, ответ никому не нужен. */
    static final class Cancelled extends RuntimeException {
        Cancelled() {
            super("the request was cancelled", null, false, false);
        }
    }

    private static final ThreadLocal<Call> CURRENT = ThreadLocal.withInitial(() -> new Call(Map.of(), false, false));

    /** Окружение клиента: у демона оно от того, кто его запустил. Пусто — взять своё. */
    final Map<String, String> environment;
    /** Ничего готового не брать: ни плана, ни состояний, ни ответов. */
    final boolean noCache;
    /** Первые ошибки нужны сразу, даже если список неполный. */
    final boolean hasty;
    /** Сколько модулей этого запроса компилируется сейчас. Меняет {@link Turn}. */
    int running;
    final AtomicInteger incomplete = new AtomicInteger();
    private final List<Runnable> actions = new ArrayList<>();
    private boolean cancelled;

    Call(Map<String, String> environment, boolean noCache, boolean hasty) {
        this.environment = environment;
        this.noCache = noCache;
        this.hasty = hasty;
    }

    static Call current() {
        return CURRENT.get();
    }

    /** Дальше этот поток работает на этот запрос. */
    void enter() {
        CURRENT.set(this);
        check();
    }

    synchronized void check() {
        if (cancelled)
            throw new Cancelled();
    }

    synchronized boolean isCancelled() {
        return cancelled;
    }

    void cancel() {
        List<Runnable> now;
        synchronized (this) {
            cancelled = true;
            now = List.copyOf(actions);
        }
        now.forEach(Runnable::run);
    }

    /** Что сделать при отмене, пока открыто возвращённое. */
    AutoCloseable onCancel(Runnable action) {
        synchronized (this) {
            check();
            actions.add(action);
        }
        return () -> {
            synchronized (this) {
                actions.remove(action);
            }
        };
    }
}
