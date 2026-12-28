package org.gradle.internal.sfah.dependencies;

import org.gradle.internal.hash.HashCode;
import org.gradle.internal.hash.Hashing;
import org.gradle.internal.resource.metadata.DefaultExternalResourceMetaData;
import org.gradle.internal.resource.metadata.ExternalResourceMetaData;
import org.gradle.internal.resource.metadata.ExternalResourceMetaDataCompare;
import org.jspecify.annotations.Nullable;

import java.io.File;
import java.io.IOException;
import java.net.URI;
import java.util.ArrayList;
import java.util.Date;
import java.util.HashSet;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Set;
import java.util.concurrent.Callable;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;

/**
 * Что ответили репозитории, когда настройка спрашивала о версиях, которые могут измениться: снимках и диапазонах.
 * Запись настройки со сроком стареет по часам, даже если ничего не вышло. По этим ответам видно, вышло ли: те же адреса спрашиваются снова.
 */
public final class Answers {
    /** Вопрос к репозиторию, пока он длится: какие адреса прочитаны. */
    public static final class Question implements AutoCloseable {
        private final long build;
        private final @Nullable Question outer;
        private final Set<String> answers = new LinkedHashSet<>();
        private boolean known = true;

        private Question(long build, @Nullable Question outer) {
            this.build = build;
            this.outer = outer;
        }

        /** Ответ касался того, что может измениться. */
        public void keep(Object what) {
            synchronized (Answers.class) {
                begin(build);
                ASKED.add(what);
                KEPT.addAll(answers);
                complete &= known;
            }
        }

        @Override
        public void close() {
            if (outer == null) {
                CURRENT.remove();
            } else {
                outer.answers.addAll(answers);
                outer.known &= known;
                CURRENT.set(outer);
            }
        }
    }

    private static final ThreadLocal<Question> CURRENT = new ThreadLocal<>();
    private static final Set<Object> ASKED = new HashSet<>();
    private static final Set<String> KEPT = new LinkedHashSet<>();
    private static long time;
    private static boolean complete;

    private Answers() {
    }

    private static void begin(long build) {
        if (time != build) {
            time = build;
            ASKED.clear();
            KEPT.clear();
            complete = true;
        }
    }

    /** @param build время начала сборки: ответы прошлых сборок не в счёт. */
    public static Question ask(long build) {
        Question question = new Question(build, CURRENT.get());
        CURRENT.set(question);
        return question;
    }

    /** Прочитан адрес. Нет файла — тоже ответ. */
    public static void heard(URI location, @Nullable ExternalResourceMetaData about, @Nullable File file) {
        Question question = CURRENT.get();
        if (question == null) {
            return;
        }
        if (file == null || about == null) {
            question.answers.add(location + "\n");
            return;
        }
        try {
            Date modified = about.getLastModified();
            question.answers.add(String.join("\n", location.toString(), Hashing.sha1().hashFile(file).toString(), about.getEtag() == null ? "" : about.getEtag(),
                Long.toString(modified == null ? 0 : modified.getTime()), Long.toString(about.getContentLength())));
        } catch (IOException e) {
            question.known = false;
        }
    }

    /** Спрошено так, что повторить нельзя: список папки, проверка без чтения. */
    public static void unknown() {
        Question question = CURRENT.get();
        if (question != null) {
            question.known = false;
        }
    }

    /** В этой сборке репозиторий уже спрошен, и ответ записан. */
    public static synchronized boolean isAsked(long build, Object what) {
        return time == build && ASKED.contains(what);
    }

    /** @return пусто, если повторить вопросы нельзя. */
    public static synchronized List<String> all(long build) {
        return time == build && complete ? new ArrayList<>(KEPT) : List.of();
    }

    /** Доступ к адресу, каким его получает и сам Gradle. */
    public interface Remote {
        @Nullable ExternalResourceMetaData about(URI location) throws Exception;

        /** @return sha1 содержимого или null, если файла нет. */
        @Nullable HashCode content(URI location) throws Exception;
    }

    /** @return true, если на каждый вопрос ответ прежний. Любая ошибка — нет: тогда настройка идёт заново и скажет о ней сама. */
    public static boolean areSame(List<String> answers, Remote remote) {
        if (answers.isEmpty()) {
            return false;
        }
        ExecutorService threads = Executors.newFixedThreadPool(Math.min(16, answers.size()));
        try {
            List<Callable<Boolean>> questions = new ArrayList<>();
            answers.forEach(answer -> questions.add(() -> isSame(answer, remote)));
            for (Future<Boolean> same : threads.invokeAll(questions)) {
                if (!same.get()) {
                    return false;
                }
            }
            return true;
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
            return false;
        } catch (ExecutionException e) {
            return false;
        } finally {
            threads.shutdownNow();
        }
    }

    private static boolean isSame(String answer, Remote remote) throws Exception {
        String[] parts = answer.split("\n", -1);
        URI location = new URI(parts[0]);
        ExternalResourceMetaData now = remote.about(location);
        if (parts.length < 5 || now == null) {
            return parts.length < 5 && now == null;
        }
        ExternalResourceMetaData then = new DefaultExternalResourceMetaData(location, Long.parseLong(parts[3]), Long.parseLong(parts[4]), null, parts[2].isEmpty() ? null : parts[2], null);
        if (ExternalResourceMetaDataCompare.isDefinitelyUnchanged(then, () -> now)) {
            return true;
        }
        // Сервер мог сменить метку, а файл оставить.
        HashCode content = remote.content(location);
        return content != null && content.toString().equals(parts[1]);
    }
}
