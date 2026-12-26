package sfah.kotlin;

import java.util.ArrayList;
import java.util.HashSet;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;
import java.util.TreeSet;
import java.util.stream.Stream;

/**
 * Можно ли верить первым ошибкам частичной компиляции. Она сверяет изменённые файлы со старыми классами остальных, а тип,
 * выведенный в нетронутом файле, от правки мог измениться: тогда ошибка ложная. Поэтому заранее находим все нетронутые файлы,
 * чьи объявления упоминают изменившиеся имена, по цепочке до конца. Если они компилировались вместе с правкой, старого в ответе нет.
 *
 * <p>Имена сравниваются без разбора областей видимости, так что находится лишнее, а не меньше нужного. Чего по именам не увидеть
 * (предки классов, операторы, данные деструктуризации, другие языки), то считается сомнением, и модуль собирается целиком.
 */
final class Reach {
    /**
     * Что объявляет файл. Тела обычных функций сюда не входят: другим файлам они не видны.
     *
     * @param opening пакет и аннотации файла
     * @param imports хеш списка импортов
     * @param headers заголовки классов: модификаторы, вид, предки; у классов данных и параметры
     * @param segments объявление и его слова: имя, пробел, хеш слов; одно имя встречается столько раз, сколько объявлено
     * @param words   слова каждого объявления, в том же порядке
     */
    record File(String opening, String imports, List<String> headers, List<String> segments, List<List<String>> words) {
        /** Без слов: столько нужно от прежней версии файла. */
        File brief() {
            return new File(opening, imports, headers, segments, List.of());
        }

        List<String> names() {
            return segments.stream().map(File::name).toList();
        }

        private static String name(String segment) {
            return segment.substring(0, segment.lastIndexOf(' '));
        }
    }

    private static final Set<String> KEYWORDS = Set.of("fun", "val", "var", "class", "interface", "object", "typealias");
    private static final Set<String> MODIFIERS = Set.of("public", "private", "internal", "protected", "open", "final", "abstract", "sealed", "data", "inner", "enum",
        "annotation", "companion", "inline", "value", "external", "expect", "actual", "const", "lateinit", "override", "operator", "infix", "tailrec", "suspend");
    /** Эти функции вызываются без имени: знаком операции, циклом, деструктуризацией, делегатом. */
    private static final Set<String> SILENT = Set.of("plus", "minus", "times", "div", "rem", "rangeTo", "rangeUntil", "contains", "get", "set", "invoke", "iterator", "next",
        "hasNext", "compareTo", "equals", "getValue", "setValue", "provideDelegate", "inc", "dec", "not", "unaryPlus", "unaryMinus", "plusAssign", "minusAssign",
        "timesAssign", "divAssign", "remAssign");

    static File of(Shape.Lexer lexer, String text) {
        var tokens = Shape.visible(lexer, text);
        var starts = new ArrayList<Integer>();
        for (var i = 0; i < tokens.size(); i++)
            if (KEYWORDS.contains(tokens.get(i).text()) && !(i > 0 && tokens.get(i - 1).text().equals("::"))
                && !(tokens.get(i).text().equals("fun") && i + 1 < tokens.size() && tokens.get(i + 1).text().equals("interface")))
                starts.add(i);
        var first = starts.isEmpty() ? tokens.size() : starts.getFirst();
        var aliases = new TreeMap<String, String>();
        for (var i = 1; i + 1 < first; i++)
            if (tokens.get(i).text().equals("as"))
                aliases.put(tokens.get(i + 1).text(), tokens.get(i - 1).text());
        var headers = new ArrayList<String>();
        var segments = new ArrayList<String>();
        var words = new ArrayList<List<String>>();
        for (var i = 0; i < starts.size(); i++) {
            var at = starts.get(i);
            // Модификаторы стоят перед словом объявления, поэтому промежуток между двумя объявлениями относится к обоим.
            var from = i == 0 ? before(tokens, at) : starts.get(i - 1) + 1;
            var to = i + 1 < starts.size() ? starts.get(i + 1) : tokens.size();
            var own = tokens.subList(from, to);
            var name = name(tokens, at, to);
            segments.add(name + " " + Hashes.of(own.stream().map(Shape.Token::key).toList()));
            // Импорт мог дать имени другое: упомянуто и настоящее.
            words.add(own.stream().map(Shape.Token::text).filter(Reach::isName).flatMap(w -> Stream.of(w, aliases.getOrDefault(w, w))).distinct().toList());
            if (Set.of("class", "interface", "object").contains(tokens.get(at).text())) {
                var header = header(tokens, at, name);
                // Элементы перечисления объявлены без ключевого слова.
                headers.add(header.contains(" enum ") ? header + Hashes.of(tokens.subList(at, to).stream().map(Shape.Token::key).toList()) : header);
            }
        }
        var opening = new ArrayList<String>();
        var imports = new ArrayList<String>();
        var into = opening;
        for (var token : tokens.subList(0, starts.isEmpty() ? first : before(tokens, first))) {
            if (token.text().equals("import"))
                into = imports;
            into.add(token.key());
        }
        return new File(Hashes.of(opening), Hashes.of(imports), headers, segments, words);
    }

    private static boolean isName(String text) {
        return Character.isJavaIdentifierStart(text.charAt(0)) || text.charAt(0) == '`';
    }

    /** Где начинаются модификаторы и аннотации объявления. */
    private static int before(List<Shape.Token> tokens, int at) {
        var i = at;
        while (i > 0) {
            var text = tokens.get(i - 1).text();
            if (MODIFIERS.contains(text)) {
                i--;
                continue;
            }
            // Аннотация: @имя.имя(аргументы). Ищем её начало.
            var j = i - 1;
            if (text.equals(")")) {
                for (var depth = 0; j >= 0; j--) {
                    if (tokens.get(j).text().equals(")"))
                        depth++;
                    else if (tokens.get(j).text().equals("(") && --depth == 0)
                        break;
                }
                j--;
            }
            while (j > 1 && isName(tokens.get(j).text()) && tokens.get(j - 1).text().equals("."))
                j -= 2;
            if (j > 0 && isName(tokens.get(j).text()) && tokens.get(j - 1).text().equals("@")) {
                i = j - 1;
                continue;
            }
            break;
        }
        return i;
    }

    private static String name(List<Shape.Token> tokens, int at, int to) {
        var kind = tokens.get(at).text();
        String last = kind.equals("object") ? "Companion" : "?";
        var angle = 0;
        for (var i = at + 1; i < to; i++) {
            var text = tokens.get(i).text();
            if (text.equals("<")) {
                angle++;
            } else if (text.equals(">")) {
                angle--;
            } else if (angle == 0) {
                if (text.equals("(") && kind.equals("fun")) {
                    // Скобки сразу после fun или типовых параметров — это получатель, а не параметры.
                    if (isName(tokens.get(i - 1).text()) && i - 1 > at)
                        return last;
                    continue;
                }
                if (isName(text)) {
                    last = text;
                    if (Set.of("class", "interface", "object", "typealias").contains(kind))
                        return last;
                } else if (!kind.equals("fun") && !Set.of(".", "?", "(", ")", "*", ",").contains(text)) {
                    return last;
                }
            }
        }
        return last;
    }

    /** Всё от модификаторов до тела; параметры конструктора остаются, только если от них зависит деструктуризация. */
    private static String header(List<Shape.Token> tokens, int at, String name) {
        var from = before(tokens, at);
        var whole = tokens.subList(from, at).stream().anyMatch(t -> Set.of("data", "value", "enum", "annotation").contains(t.text()));
        var result = new StringBuilder(name).append(' ');
        var depth = 0;
        for (var i = from; i < tokens.size(); i++) {
            var token = tokens.get(i);
            var text = token.text();
            if (depth == 0 && i > at && (text.equals("{") || text.equals("}") || text.equals(";") || KEYWORDS.contains(text)
                || token.newLine() && !text.equals(":") && !text.equals("(") && !text.equals("where")
                && !Set.of(",", ":", "<", ".", "by", "&").contains(tokens.get(i - 1).text())))
                break;
            if (text.equals(")"))
                depth--;
            if (depth == 0 || whole)
                result.append(text).append(' ');
            if (text.equals("("))
                depth++;
        }
        return result.toString();
    }

    /**
     * Какие файлы надо компилировать вместе, чтобы первым ошибкам можно было верить. Вместе с самой правкой.
     *
     * @param before прежние версии изменённых и удалённых файлов
     * @param now    новые версии изменённых и новых файлов
     * @param others нетронутые файлы
     * @return null, если по именам не решить
     */
    static Set<String> of(Map<String, File> before, Map<String, File> now, Map<String, File> others) {
        var names = new HashSet<String>();
        var touched = new TreeSet<>(before.keySet());
        touched.addAll(now.keySet());
        for (var file : touched) {
            var old = before.get(file);
            var fresh = now.get(file);
            if (old == null || fresh == null) {
                names.addAll((old == null ? fresh : old).names());
                continue;
            }
            if (!old.opening.equals(fresh.opening) || !counts(old.headers).equals(counts(fresh.headers)))
                return null;
            if (!old.imports.equals(fresh.imports)) {
                names.addAll(old.names());
                names.addAll(fresh.names());
                continue;
            }
            var was = counts(old.segments);
            var is = counts(fresh.segments);
            var both = new HashSet<>(was.keySet());
            both.addAll(is.keySet());
            for (var segment : both)
                if (!was.getOrDefault(segment, 0).equals(is.getOrDefault(segment, 0)))
                    names.add(File.name(segment));
        }
        var result = new LinkedHashSet<>(now.keySet());
        var left = new TreeMap<>(others);
        for (var grown = true; grown; ) {
            grown = false;
            if (names.contains("?") || names.stream().anyMatch(n -> SILENT.contains(n) || n.startsWith("component")))
                return null;
            // Имена добавляются и из уже взятых файлов: объявление могло упомянуть то, что стало сомнительным позже.
            for (var entry : others.entrySet()) {
                var file = entry.getValue();
                for (var i = 0; i < file.words.size(); i++) {
                    if (file.words.get(i).stream().noneMatch(names::contains))
                        continue;
                    if (left.remove(entry.getKey()) != null)
                        result.add(entry.getKey());
                    grown |= names.add(File.name(file.segments.get(i)));
                }
            }
        }
        return result;
    }

    private static Map<String, Integer> counts(List<String> values) {
        var result = new TreeMap<String, Integer>();
        values.forEach(v -> result.merge(v, 1, Integer::sum));
        return result;
    }
}
