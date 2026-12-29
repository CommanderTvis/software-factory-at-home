package tool;

import base.Shared;
import lib.Words;

import java.util.List;
import java.util.ServiceLoader;
import java.util.function.Function;

/**
 * Проверка границы исполняемого файла: base вкомпилирован, а lib каждый запуск свой. Каждая строка вывода проходит через метод, тело
 * которого берётся из class path: статический, конструктор, лямбда, приватный, с примитивами, с исключением, с классом lib в подписи. Constants не входит
 * в файл целиком: класс lib называет её инициализатор.
 */
public class Main {
    public static void main(String[] args) {
        System.out.println("static " + version());
        System.out.println("primitives " + mix(true, (byte) 1, 'c', (short) 2, 3, 4L, 5f, 6d));
        Holder holder = new Holder("x");
        // Поле пишет только тело из class path, а читает его скомпилированный код.
        System.out.println("constructor " + holder.words + " " + holder.shared.text() + " " + holder.count);
        System.out.println("initializer " + Constants.NAME + " " + Constants.shared.text());
        System.out.println("private " + new Main().outer());
        System.out.println("lambda " + List.of("b", "a").stream().map(joined()).toList());
        System.out.println("subclass " + describe(words()));
        try {
            fail();
        } catch (IllegalStateException e) {
            System.out.println("exception " + e.getMessage());
        }
        System.out.println("service " + ServiceLoader.load(Runnable.class).stream().map(p -> p.type().getName()).toList());
        System.out.println("resource " + (Main.class.getResource("/lib/words.txt") != null));
        System.out.println("optional " + optional());
        System.out.println("signature " + new Loud().signatures());
        System.out.println("fillers " + Fillers.sum());
    }

    static String version() {
        return Words.VERSION_OF.get();
    }

    static double mix(boolean a, byte b, char c, short d, int e, long f, float g, double h) {
        return Words.weight() + (a ? 1 : 0) + b + c + d + e + f + g + h;
    }

    String outer() {
        return inner(null) + inner(new Shared("p"));
    }

    // Скомпилированный код передаёт сюда только null.
    private String inner(Shared shared) {
        return shared == null ? Words.join(own(shared), "null") : Words.join(own(shared), shared.text());
    }

    private static String own(Shared shared) {
        return shared == null ? "-" : shared.text() + "!";
    }

    static Function<String, String> joined() {
        return s -> Words.join(s, "l");
    }

    // Сам main ни одного класса lib не называет, поэтому он скомпилирован.
    static Object words() {
        return new Words("s");
    }

    static String describe(Object words) {
        // Класс Words во время сборки файла неизвестен, а его предок — да.
        return words instanceof Shared shared ? shared.text() : "no";
    }

    static void fail() {
        throw new IllegalStateException(Words.join("a", "b"));
    }

    /** Библиотеки нет ни в одном class path записи, но в другом она может быть. */
    static String optional() {
        try {
            return extra.Optional.name();
        } catch (NoClassDefFoundError e) {
            return "none";
        }
    }

    /** Классы lib названы в подписях и в типе поля: сборка их не знает, а тела из class path зовут методы по этим подписям. */
    static class Quiet {
        Words field;

        Quiet(Words first) {
            field = first;
        }

        String signatures() {
            Words words = make("s");
            Quiet other = new Quiet(words);
            return say(words) + " " + say((Object) "o") + " " + say(null, 7) + " " + other.say(words) + " " + (other.field == words) + " " + field.text() + " " + compiled(3);
        }

        static Words make(String text) {
            return new Words(text);
        }

        String say(Words words) {
            return "quiet " + words.text();
        }

        String say(Object other) {
            return "object " + other;
        }

        long say(Words words, long number) {
            return words == null ? number : -1;
        }

        // Не на границе: скомпилирован, хотя рефлексия этот класс при сборке не читает.
        static int compiled(int number) {
            return number * 2;
        }
    }

    static final class Loud extends Quiet {
        Loud() {
            super(make("l"));
        }

        @Override
        String say(Words words) {
            return "loud " + super.say(words);
        }
    }

    static final class Constants {
        static final String NAME = Words.join("c", "d");
        static Shared shared = new Words("i");
    }

    static final class Holder {
        final String words;
        final int count;
        Shared shared;

        Holder(String name) {
            words = Words.join(name, "h");
            count = words.length();
            shared = new Words(name);
        }
    }
}
