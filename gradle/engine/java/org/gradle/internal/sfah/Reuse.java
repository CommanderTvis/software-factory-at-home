package org.gradle.internal.sfah;

import org.gradle.internal.execution.caching.CachingDisabledReason;
import org.gradle.internal.execution.caching.CachingDisabledReasonCategory;

import java.util.Locale;

/**
 * Сток не хранит итог задачи, но других препятствий, кроме названного, у неё нет: выходы объявлены, принадлежат ей одной, отслеживаются,
 * и условие doNotCacheIf не сработало.
 */
public final class Reuse extends CachingDisabledReason {
    /** Автор задачи возражает только против цены: входы и выходы он описал так же, как для кэша. */
    private final boolean promised;

    private Reuse(CachingDisabledReasonCategory category, String message, boolean promised) {
        super(category, message);
        this.promised = promised;
    }

    /**
     * @param reason причина стока
     * @param own причина названа в самом классе задачи, а не унаследована: за наследника автор предка не отвечает
     */
    public static CachingDisabledReason of(CachingDisabledReason reason, boolean own) {
        String text = reason.getMessage().toLowerCase(Locale.ROOT);
        return new Reuse(reason.getCategory(), reason.getMessage(), own && (text.equals("not worth caching") || text.equals("not worth caching.")));
    }

    boolean isPromised() {
        return promised;
    }
}
