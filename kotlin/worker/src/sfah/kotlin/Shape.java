package sfah.kotlin;

import java.lang.invoke.MethodHandle;
import java.lang.invoke.MethodHandles;
import java.lang.invoke.MethodType;
import java.util.ArrayList;
import java.util.List;
import java.util.Set;

/**
 * Что в файле видно другим файлам. Разбивает текст на слова лексер самого компилятора, дальше нужен только счёт скобок.
 *
 * @param outside всё, кроме содержимого тел обычных функций: если оно не изменилось, другие файлы правку не заметят
 */
record Shape(String outside) {
    private static final Set<String> DECLARATIONS = Set.of("fun", "val", "var", "class", "interface", "object", "typealias");

    /** Лексер из компилятора проекта. Вызывается через отражение: у каждой версии компилятора свой загрузчик классов. */
    static final class Lexer {
        private final MethodHandle create, start, type, from, to, advance;

        Lexer(ClassLoader compiler) throws ReflectiveOperationException {
            var lexer = compiler.loadClass("org.jetbrains.kotlin.lexer.KotlinLexer");
            var element = java.util.Arrays.stream(lexer.getMethods()).filter(m -> m.getName().equals("getTokenType")).findFirst().orElseThrow().getReturnType();
            var lookup = MethodHandles.publicLookup();
            create = lookup.findConstructor(lexer, MethodType.methodType(void.class));
            start = lookup.findVirtual(lexer, "start", MethodType.methodType(void.class, CharSequence.class));
            type = lookup.findVirtual(lexer, "getTokenType", MethodType.methodType(element));
            from = lookup.findVirtual(lexer, "getTokenStart", MethodType.methodType(int.class));
            to = lookup.findVirtual(lexer, "getTokenEnd", MethodType.methodType(int.class));
            advance = lookup.findVirtual(lexer, "advance", MethodType.methodType(void.class));
        }

        List<Token> tokens(String text) {
            try {
                var result = new ArrayList<Token>();
                var lexer = create.invoke();
                var newLine = false;
                start.invoke(lexer, (CharSequence) text);
                while (true) {
                    var kind = (Object) type.invoke(lexer);
                    if (kind == null)
                        return result;
                    var name = kind.toString();
                    var word = text.substring((int) from.invoke(lexer), (int) to.invoke(lexer));
                    if (name.equals("WHITE_SPACE") || name.endsWith("_COMMENT") || name.equals("KDoc")) {
                        newLine |= word.indexOf('\n') >= 0;
                    } else {
                        // Скобка внутри строки — не скобка.
                        if (name.equals("REGULAR_STRING_PART") || name.equals("ESCAPE_SEQUENCE") || name.equals("CHARACTER_LITERAL"))
                            word = '"' + word;
                        result.add(new Token(name, word, newLine));
                        newLine = false;
                    }
                    advance.invoke(lexer);
                }
            } catch (Throwable error) {
                throw new IllegalStateException("лексер компилятора не сработал", error);
            }
        }
    }

    /** @param newLine перед словом есть перевод строки: в Kotlin он меняет смысл */
    record Token(String kind, String text, boolean newLine) {
        String key() {
            return newLine ? "\n" + text : text;
        }
    }

    static Shape of(Lexer lexer, String text) {
        var outside = new StringBuilder();
        for (var token : visible(lexer, text))
            outside.append(token.key()).append(' ');
        return new Shape(Hashes.of(outside.toString()));
    }

    /** Слова файла без содержимого тел обычных функций. */
    static List<Token> visible(Lexer lexer, String text) {
        var tokens = lexer.tokens(text);
        var outside = new ArrayList<Token>();
        for (var i = 0; i < tokens.size(); i++) {
            var token = tokens.get(i);
            // Тело прячем, только если от него ничего не зависит снаружи.
            if (token.text.equals("fun") && body(tokens, i) instanceof int[] body && !isInline(tokens, i) && !hasContract(tokens, body)) {
                outside.addAll(tokens.subList(i, body[0] + 1));
                outside.add(new Token("RBRACE", "}", false));
                i = body[1];
                continue;
            }
            outside.add(token);
        }
        return outside;
    }

    /** Границы блока-тела функции или null, если тела нет, оно задано через «=» или разбор не уверен. */
    private static int[] body(List<Token> tokens, int at) {
        var i = at + 1;
        if (i < tokens.size() && tokens.get(i).text.equals("interface"))
            return null;
        // До параметров могут идти типовые параметры и получатель, в том числе в скобках: берём последнюю скобочную группу перед телом.
        var depth = 0;
        var seenParameters = false;
        for (; i < tokens.size(); i++) {
            var text = tokens.get(i).text;
            if (text.equals("(") || text.equals("[")) {
                depth++;
            } else if (text.equals(")") || text.equals("]")) {
                depth--;
                if (depth < 0)
                    return null;
                seenParameters = true;
            } else if (depth == 0) {
                if (text.equals("{"))
                    break;
                if (text.equals("=") || text.equals("}") || text.equals(";") || seenParameters && DECLARATIONS.contains(text))
                    return null;
            }
        }
        if (!seenParameters || i >= tokens.size())
            return null;
        var open = i;
        var braces = 0;
        for (; i < tokens.size(); i++) {
            var text = tokens.get(i).text;
            // Подстановки в строках лексер отдаёт как «${» и «}» своего вида, их считаем парой отдельно.
            if (text.equals("{") || text.equals("${"))
                braces++;
            else if (text.equals("}") && --braces == 0)
                return new int[] {open, i};
        }
        return null;
    }

    /** Тело inline-функции попадает в другие файлы. Модификаторы стоят перед fun. */
    private static boolean isInline(List<Token> tokens, int at) {
        for (var i = at - 1; i >= 0 && i > at - 40; i--) {
            var text = tokens.get(i).text;
            if (text.equals("inline"))
                return true;
            if (text.equals("}") || text.equals("{") || text.equals(";"))
                return false;
        }
        return false;
    }

    private static boolean hasContract(List<Token> tokens, int[] body) {
        for (var i = body[0]; i < body[1]; i++)
            if (tokens.get(i).text.equals("contract"))
                return true;
        return false;
    }
}
