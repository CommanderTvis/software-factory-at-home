package sfah.kotlin;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/** JSON без зависимостей: объекты — Map, массивы — List, числа — Double. */
final class Json {
    private final String text;
    private int at;

    private Json(String text) {
        this.text = text;
    }

    static Object parse(String text) {
        var json = new Json(text);
        var value = json.value();
        json.space();
        if (json.at < text.length())
            throw json.bad();
        return value;
    }

    @SuppressWarnings("unchecked")
    static Map<String, Object> object(String text) {
        return (Map<String, Object>) parse(text);
    }

    @SuppressWarnings("unchecked")
    static List<String> strings(Object value) {
        return value == null ? List.of() : (List<String>) value;
    }

    private IllegalArgumentException bad() {
        return new IllegalArgumentException("испорченный JSON, позиция " + at);
    }

    private void space() {
        while (at < text.length() && text.charAt(at) <= ' ')
            at++;
    }

    private Object value() {
        space();
        if (at >= text.length())
            throw bad();
        switch (text.charAt(at)) {
            case '{': {
                var map = new LinkedHashMap<String, Object>();
                at++;
                for (space(); peek() != '}'; space()) {
                    if (!map.isEmpty())
                        expect(',');
                    space();
                    var name = string();
                    space();
                    expect(':');
                    map.put(name, value());
                }
                at++;
                return map;
            }
            case '[': {
                var list = new ArrayList<>();
                at++;
                for (space(); peek() != ']'; space()) {
                    if (!list.isEmpty())
                        expect(',');
                    list.add(value());
                }
                at++;
                return list;
            }
            case '"':
                return string();
            case 't':
                return word("true", Boolean.TRUE);
            case 'f':
                return word("false", Boolean.FALSE);
            case 'n':
                return word("null", null);
            default:
                var start = at;
                while (at < text.length() && "+-.eE0123456789".indexOf(text.charAt(at)) >= 0)
                    at++;
                if (start == at)
                    throw bad();
                return Double.valueOf(text.substring(start, at));
        }
    }

    private char peek() {
        if (at >= text.length())
            throw bad();
        return text.charAt(at);
    }

    private void expect(char c) {
        if (peek() != c)
            throw bad();
        at++;
    }

    private Object word(String word, Object value) {
        if (!text.startsWith(word, at))
            throw bad();
        at += word.length();
        return value;
    }

    private String string() {
        expect('"');
        var result = new StringBuilder();
        while (true) {
            var c = peek();
            at++;
            if (c == '"')
                return result.toString();
            if (c != '\\') {
                result.append(c);
                continue;
            }
            c = peek();
            at++;
            switch (c) {
                case 'n' -> result.append('\n');
                case 't' -> result.append('\t');
                case 'r' -> result.append('\r');
                case 'b' -> result.append('\b');
                case 'f' -> result.append('\f');
                case 'u' -> {
                    result.append((char) Integer.parseInt(text.substring(at, at + 4), 16));
                    at += 4;
                }
                default -> result.append(c);
            }
        }
    }

    static String write(Object value) {
        var result = new StringBuilder();
        write(result, value);
        return result.toString();
    }

    private static void write(StringBuilder to, Object value) {
        switch (value) {
            case null -> to.append("null");
            case String text -> quote(to, text);
            case Map<?, ?> map -> {
                var separator = '{';
                for (var entry : map.entrySet()) {
                    to.append(separator);
                    quote(to, (String) entry.getKey());
                    to.append(':');
                    write(to, entry.getValue());
                    separator = ',';
                }
                to.append(map.isEmpty() ? "{}" : "}");
            }
            case Iterable<?> list -> {
                to.append('[');
                var first = true;
                for (var item : list) {
                    if (!first)
                        to.append(',');
                    write(to, item);
                    first = false;
                }
                to.append(']');
            }
            default -> to.append(value);
        }
    }

    private static void quote(StringBuilder to, String text) {
        to.append('"');
        for (var i = 0; i < text.length(); i++) {
            var c = text.charAt(i);
            if (c == '"' || c == '\\')
                to.append('\\').append(c);
            else if (c < ' ')
                to.append(String.format("\\u%04x", (int) c));
            else
                to.append(c);
        }
        to.append('"');
    }
}
