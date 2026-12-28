package org.gradle.internal.sfah;

import org.jspecify.annotations.Nullable;

import java.io.DataInput;
import java.io.DataOutput;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Set;

/**
 * Что в файле Kotlin видно снаружи тел функций. Разбор грубый и ошибается в одну сторону: сомнительное считается видимым.
 *
 * @param visible все слова файла без тел функций
 * @param annotations применённые аннотации с их аргументами
 * @param makesAnnotations объявляет ли файл аннотацию
 * @param names классы JVM, которые файл создаёт на верхнем уровне
 */
record Outline(long visible, long annotations, boolean makesAnnotations, List<String> names) {
    private static final Set<String> DECLARATIONS = Set.of("class", "interface", "object");

    static Outline of(String file, String text) {
        List<String> words = words(text);
        Digest visible = new Digest();
        Digest annotations = new Digest();
        boolean makes = false;
        boolean loose = false;
        boolean inline = false;
        String folder = "";
        String facade = null;
        Set<String> names = new HashSet<>();
        int depth = 0;
        for (int i = 0; i < words.size(); i++) {
            String word = words.get(i);
            String next = next(words, i);
            if (word.equals("\n")) {
                continue;
            }
            visible.add(word);
            switch (word) {
                case "{", "(", "[" -> depth++;
                case "}", ")", "]" -> depth--;
                case "inline" -> inline = true;
                case "annotation" -> makes |= "class".equals(next);
                case "package" -> {
                    if (depth == 0 && folder.isEmpty()) {
                        StringBuilder all = new StringBuilder();
                        for (int k = i + 1; k < words.size() && !words.get(k).equals("\n") && !words.get(k).equals(";"); k++) {
                            all.append(words.get(k));
                        }
                        folder = all + ".";
                    }
                }
                case "@" -> {
                    int end = annotation(words, i);
                    boolean named = false;
                    for (int k = i; k < end; k++) {
                        annotations.add(words.get(k));
                        named |= words.get(k).equals("JvmName");
                        if (named && depth == 0 && words.get(k).startsWith("\"") && words.get(i + 1).equals("file")) {
                            facade = words.get(k).replace("\"", "");
                        }
                    }
                }
                case "val", "var" -> loose |= depth == 0 && !isExpected(words, i);
                case "fun" -> {
                    if ("interface".equals(next)) {
                        break;
                    }
                    loose |= depth == 0 && !isExpected(words, i);
                    int body = body(words, i);
                    if (body > 0) {
                        int end = close(words, body);
                        boolean hidden = !inline && !words.subList(body, end).contains("contract");
                        if (hidden) {
                            // Заголовок до тела остаётся видимым, аннотации параметров тоже.
                            for (int k = i + 1; k < body; k++) {
                                if (words.get(k).equals("@")) {
                                    int last = annotation(words, k);
                                    words.subList(k, last).forEach(annotations::add);
                                }
                                if (!words.get(k).equals("\n")) {
                                    visible.add(words.get(k));
                                }
                            }
                            i = end - 1;
                        }
                    }
                    inline = false;
                }
                default -> {
                    if (depth == 0 && DECLARATIONS.contains(word) && next != null && isWord(next) && !isExpected(words, i) && !(i > 0 && words.get(i - 1).equals(":"))) {
                        names.add(next);
                    }
                }
            }
        }
        if (loose) {
            String own = file.substring(file.lastIndexOf('/') + 1);
            own = own.substring(0, own.lastIndexOf('.') < 0 ? own.length() : own.lastIndexOf('.'));
            // Файлы с @JvmMultifileClass законно делят имя: такое имя сравнивать незачем.
            if (!words.contains("JvmMultifileClass")) {
                own = own.replaceAll("[^\\p{L}\\p{N}_$]", "_");
                names.add(facade != null ? facade : own.isEmpty() ? own : Character.toUpperCase(own.charAt(0)) + own.substring(1) + "Kt");
            }
        }
        List<String> all = new ArrayList<>();
        for (String name : names) {
            all.add(folder + name);
        }
        return new Outline(visible.sum(), annotations.sum(), makes, List.copyOf(all));
    }

    /** «expect» в общей части и «actual» в части платформы — одно объявление. */
    private static boolean isExpected(List<String> words, int at) {
        for (int i = at - 1; i >= 0 && isWord(words.get(i)); i--) {
            if (words.get(i).equals("expect")) {
                return true;
            }
        }
        return false;
    }

    private static @Nullable String next(List<String> words, int from) {
        for (int i = from + 1; i < words.size(); i++) {
            if (!words.get(i).equals("\n")) {
                return words.get(i);
            }
        }
        return null;
    }

    /** Аннотация: имя с точками, цель и список аргументов вплотную. */
    private static int annotation(List<String> words, int at) {
        int i = at + 1;
        if (i < words.size() && words.get(i).equals("[")) {
            return close(words, i);
        }
        while (i < words.size() && (isWord(words.get(i)) || words.get(i).equals(".") || words.get(i).equals(":"))) {
            boolean more = i + 1 < words.size() && (words.get(i + 1).equals(".") || words.get(i + 1).equals(":"));
            if (isWord(words.get(i)) && !more) {
                i++;
                break;
            }
            i++;
        }
        if (i < words.size() && words.get(i).equals("[")) {
            return close(words, i);
        }
        return i < words.size() && words.get(i).equals("(") ? close(words, i) : i;
    }

    private static boolean isWord(String word) {
        return Character.isJavaIdentifierStart(word.charAt(0)) || word.charAt(0) == '`';
    }

    /** @return где начинается тело в фигурных скобках, или -1, если тела нет или оно видно снаружи: «= выражение» даёт тип функции. */
    private static int body(List<String> words, int from) {
        int i = from + 1;
        while (true) {
            while (i < words.size() && !words.get(i).equals("(")) {
                if ("{}=;".contains(words.get(i))) {
                    return -1;
                }
                i++;
            }
            if (i >= words.size()) {
                return -1;
            }
            i = close(words, i);
            if (i >= words.size()) {
                return -1;
            }
            String after = words.get(i);
            if (after.equals("{")) {
                return i;
            }
            if (after.equals(":")) {
                break;
            }
            // Получатель в скобках: «fun (A).name()».
            if (!after.equals(".")) {
                return -1;
            }
        }
        for (i++; i < words.size(); i++) {
            switch (words.get(i)) {
                case "{" -> {
                    return i;
                }
                case "(", "[" -> i = close(words, i) - 1;
                case "=", "\n", "}", ")", ";" -> {
                    return -1;
                }
                default -> {
                }
            }
        }
        return -1;
    }

    private static int close(List<String> words, int from) {
        int depth = 0;
        for (int i = from; i < words.size(); i++) {
            switch (words.get(i)) {
                case "{", "(", "[" -> depth++;
                case "}", ")", "]" -> {
                    if (--depth == 0) {
                        return i + 1;
                    }
                }
                default -> {
                }
            }
        }
        return words.size();
    }

    /** Слова, знаки и концы строк. Комментарии выброшены, строка целиком вместе с вложенными выражениями — одно слово. */
    private static List<String> words(String text) {
        List<String> words = new ArrayList<>(text.length() / 4);
        for (int i = 0; i < text.length(); ) {
            char c = text.charAt(i);
            int end;
            if (c == '\n') {
                words.add("\n");
                i++;
                continue;
            } else if (Character.isWhitespace(c)) {
                i++;
                continue;
            } else if (text.startsWith("//", i) || text.startsWith("#!", i)) {
                end = text.indexOf('\n', i);
                i = end < 0 ? text.length() : end;
                continue;
            } else if (text.startsWith("/*", i)) {
                i = comment(text, i);
                continue;
            } else if (c == '"' || c == '\'') {
                end = quoted(text, i);
            } else if (c == '`') {
                end = text.indexOf('`', i + 1) + 1;
                end = end <= 0 ? text.length() : end;
            } else if (Character.isJavaIdentifierPart(c)) {
                end = i + 1;
                while (end < text.length() && Character.isJavaIdentifierPart(text.charAt(end))) {
                    end++;
                }
            } else {
                end = i + 1;
            }
            words.add(text.substring(i, end));
            i = end;
        }
        return words;
    }

    private static int comment(String text, int from) {
        int depth = 0;
        for (int i = from; i < text.length(); i++) {
            if (text.startsWith("/*", i)) {
                depth++;
                i++;
            } else if (text.startsWith("*/", i)) {
                i++;
                if (--depth == 0) {
                    return i + 1;
                }
            }
        }
        return text.length();
    }

    private static int quoted(String text, int from) {
        boolean raw = text.startsWith("\"\"\"", from);
        char quote = text.charAt(from);
        int i = from + (raw ? 3 : 1);
        while (i < text.length()) {
            char c = text.charAt(i);
            if (raw && text.startsWith("\"\"\"", i)) {
                i += 3;
                while (i < text.length() && text.charAt(i) == '"') {
                    i++;
                }
                return i;
            } else if (!raw && c == '\\') {
                i += 2;
            } else if (!raw && (c == quote || c == '\n')) {
                return c == quote ? i + 1 : i;
            } else if (quote == '"' && text.startsWith("${", i)) {
                i = expression(text, i + 2);
            } else {
                i++;
            }
        }
        return text.length();
    }

    private static int expression(String text, int from) {
        int depth = 1;
        for (int i = from; i < text.length(); ) {
            char c = text.charAt(i);
            if (c == '"' || c == '\'') {
                i = quoted(text, i);
            } else if (text.startsWith("/*", i)) {
                i = comment(text, i);
            } else {
                i++;
                if (c == '{') {
                    depth++;
                } else if (c == '}' && --depth == 0) {
                    return i;
                }
            }
        }
        return text.length();
    }

    void write(DataOutput out) throws IOException {
        out.writeLong(visible);
        out.writeLong(annotations);
        out.writeBoolean(makesAnnotations);
        out.writeInt(names.size());
        for (String name : names) {
            out.writeUTF(name);
        }
    }

    static Outline read(DataInput in) throws IOException {
        long visible = in.readLong();
        long annotations = in.readLong();
        boolean makes = in.readBoolean();
        String[] names = new String[in.readInt()];
        for (int i = 0; i < names.length; i++) {
            names[i] = in.readUTF();
        }
        return new Outline(visible, annotations, makes, List.of(names));
    }

    private static final class Digest {
        private final MessageDigest digest;

        Digest() {
            try {
                digest = MessageDigest.getInstance("SHA-256");
            } catch (NoSuchAlgorithmException e) {
                throw new IllegalStateException(e);
            }
        }

        void add(String word) {
            digest.update(word.getBytes(StandardCharsets.UTF_8));
            digest.update((byte) 0);
        }

        long sum() {
            return java.nio.ByteBuffer.wrap(digest.digest()).getLong();
        }
    }
}
