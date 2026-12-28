package org.gradle.internal.sfah;

import java.io.File;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;

/**
 * Пути, свои у каждого worktree: его корень и служебные папки git. В тексте они заменяются метками и возвращаются обратно. Метка ставится
 * только там, где путь отделён от соседнего текста с обеих сторон, а всё сомнительное называется препятствием.
 */
public class Paths {
    /** Символа U+0001 в путях и в тексте скриптов не бывает. Если он встретился, запись не переносится. */
    private static final char MARK = '\u0001';
    private static final String HOME = System.getProperty("user.home") + "/";
    private static final String JAVA = System.getProperty("java.home") + "/";

    private record Mark(String path, String token, byte[] bytes) {
        Mark(String path, String token) {
            this(path, MARK + token + MARK, path.getBytes(StandardCharsets.UTF_8));
        }
    }

    /** От вложенных к внешним: папка git у главного worktree внутри корня. */
    private final List<Mark> marks = new ArrayList<>();
    private final String parent;
    private final Mark parentMark;
    private final boolean relocateParent;
    private final Set<String> obstacles = ConcurrentHashMap.newKeySet();
    private volatile boolean mentionsParent;
    public Paths(String root) {
        try {
            Repository repository = Repository.of(new File(root).toPath());
            if (repository != null) {
                marks.add(new Mark(repository.own().toString(), "git"));
                // У главного worktree это та же папка: при записи ставится первая метка, а прочесть он может обе.
                marks.add(new Mark(repository.common().toString(), "repository"));
            }
        } catch (IOException e) {
            obstacles.add("the git folder cannot be read");
        }
        marks.add(new Mark(root, "root"));
        for (Mark mark : marks) {
            for (int i = 0; i < mark.path.length(); i++) {
                char c = mark.path.charAt(i);
                // Такой символ в file: URL записан иначе, и поиск строки его не нашёл бы.
                if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || "/._-~+".indexOf(c) >= 0)) {
                    obstacles.add("the path " + mark.path + " has the character '" + c + "'");
                }
            }
        }
        int slash = root.lastIndexOf('/');
        parent = root.substring(0, Math.max(slash, 0)) + "/";
        parentMark = new Mark(parent, "parent");
        // Системные и домашнюю папки не подменяем: в них лежат не только соседи worktree.
        relocateParent = slash > 0 && !parent.equals("/") && !parent.equals(HOME) && !parent.equals("/tmp/") && !parent.equals("/var/tmp/");
        if (slash <= 0) {
            obstacles.add("the worktree is a top-level folder");
        }
    }

    /** Служебная папка git этого worktree или null. */
    protected String git() {
        return marks.size() == 1 ? null : marks.get(0).path;
    }

    public void refuse(String reason) {
        obstacles.add(reason);
    }

    public Set<String> obstacles() {
        return obstacles;
    }

    /**
     * Папка, в которой лежит worktree, если запись говорит о чём-то ещё в ней и это не удалось перенести меткой.
     */
    public String parent() {
        return mentionsParent ? parent : null;
    }

    private static boolean isName(char c) {
        return Character.isLetterOrDigit(c) || c == '_' || c == '-' || c == '.' || c == '~' || c == '+' || c == '%';
    }

    public String hide(String text) {
        if (text.indexOf('/') < 0 && text.indexOf(MARK) < 0) {
            return text;
        }
        if (text.indexOf(MARK) >= 0) {
            obstacles.add("a string holds the character U+0001");
            return text;
        }
        for (Mark mark : marks) {
            text = hide(text, mark);
        }
        if (relocateParent) {
            text = hideParent(text);
        } else if (!mentionsParent && namesNeighbour(text)) {
            mentionsParent = true;
        }
        return text;
    }

    private String hideParent(String text) {
        int at = text.indexOf(parent);
        if (at < 0) {
            return text;
        }
        StringBuilder result = new StringBuilder(text.length());
        int from = 0;
        while (at >= 0) {
            int end = at + parent.length();
            boolean skip = text.startsWith(Engine.userHome(), at) || text.startsWith(JAVA, at)
                || at > 0 && (isName(text.charAt(at - 1)) || text.charAt(at - 1) == '/' && !text.startsWith("file:", Math.max(0, at - 7)));
            if (!skip) {
                result.append(text, from, at).append(parentMark.token);
                from = end;
            }
            at = text.indexOf(parent, end);
        }
        return from == 0 ? text : result.append(text, from, text.length()).toString();
    }

    private boolean namesNeighbour(String text) {
        for (int at = text.indexOf(parent); at >= 0; at = text.indexOf(parent, at + 1)) {
            // Кэши и инструменты пользователя скрипт находит от домашней папки, а не от worktree: ~/.gradle, ~/.m2, ~/.jdks.
            boolean own = parent.equals(HOME) && text.startsWith(".", at + parent.length()) && !text.startsWith("..", at + parent.length());
            if (!own && !text.startsWith(Engine.userHome(), at) && !text.startsWith(JAVA, at)) {
                return true;
            }
        }
        return false;
    }

    private String hide(String text, Mark mark) {
        String path = mark.path;
        int at = text.indexOf(path);
        if (at < 0) {
            return text;
        }
        StringBuilder result = new StringBuilder(text.length());
        int from = 0;
        while (at >= 0) {
            int end = at + path.length();
            if (end < text.length() && isName(text.charAt(end))) {
                // Другая папка с тем же началом. «/w/a.» в конце предложения — всё же наша, но это догадка.
                if (text.charAt(end) == '.' && (end + 1 == text.length() || !isName(text.charAt(end + 1)))) {
                    obstacles.add("a path of the worktree inside a text: " + shorten(text));
                }
            } else if (at > 0 && (isName(text.charAt(at - 1)) || text.charAt(at - 1) == '/' && !text.startsWith("file:", Math.max(0, at - 7)))) {
                obstacles.add("a path of the worktree is glued to other text: " + shorten(text));
            } else {
                result.append(text, from, at).append(mark.token);
                from = end;
            }
            at = text.indexOf(path, end);
        }
        return result.append(text, from, text.length()).toString();
    }

    public String show(String text) {
        if (text == null || text.indexOf(MARK) < 0) {
            return text;
        }
        for (Mark mark : marks) {
            text = text.replace(mark.token, mark.path);
        }
        text = text.replace(parentMark.token, parent);
        return text;
    }

    /** Есть ли среди байт одна из наших меток: для байтового поля ProcessEnvironment$Value. */
    public boolean hasMark(byte[] bytes) {
        for (byte b : bytes) {
            if (b == (byte) MARK) {
                String text = new String(bytes, StandardCharsets.UTF_8);
                for (Mark mark : marks) {
                    if (text.contains(mark.token)) {
                        return true;
                    }
                }
                return text.contains(parentMark.token);
            }
        }
        return false;
    }

    private static String shorten(String text) {
        return text.length() > 200 ? text.substring(0, 200) + "…" : text;
    }

    /**
     * Ищет путь в двоичных данных: там его не заменить. Последний байт пути не сверяется, у Kryo он бывает с пометкой конца строки.
     * Хвост прошлой порции остаётся: сериализация Java режет данные где придётся.
     */
    public final class Binary {
        private byte[] tail = new byte[0];

        public void reset() {
            tail = new byte[0];
        }

        public void look(byte[] data, int offset, int count, String place) {
            if (count == 0) {
                return;
            }
            byte[] all = new byte[tail.length + count];
            System.arraycopy(tail, 0, all, 0, tail.length);
            System.arraycopy(data, offset, all, tail.length, count);
            int longest = 0;
            for (Mark mark : marks) {
                longest = Math.max(longest, mark.bytes.length);
                if (contains(all, mark.bytes)) {
                    obstacles.add("a path of the worktree inside binary data at " + place);
                }
            }
            tail = Arrays.copyOfRange(all, Math.max(0, all.length - longest), all.length);
        }

        private boolean contains(byte[] all, byte[] path) {
            int length = path.length - 1;
            outer:
            for (int i = 0; i + length <= all.length; i++) {
                for (int k = 0; k < length; k++) {
                    if (all[i + k] != path[k]) {
                        continue outer;
                    }
                }
                return true;
            }
            return false;
        }
    }
}
