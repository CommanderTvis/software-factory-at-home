package org.gradle.internal.sfah;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.EOFException;
import java.io.IOException;
import java.util.ArrayList;
import java.util.List;
import java.util.function.UnaryOperator;

/**
 * Меняет строки в данных сериализации Java, не загружая их классов. Данные разбираются по грамматике из спецификации, всё, кроме строк,
 * переписывается байт в байт. Чего грамматика не описывает однозначно, то не переносится.
 */
final class JavaStream {
    private static final int HEADER = 0xACED0005;
    private static final int NULL = 0x70;
    private static final int REFERENCE = 0x71;
    private static final int CLASS_DESCRIPTION = 0x72;
    private static final int OBJECT = 0x73;
    private static final int STRING = 0x74;
    private static final int ARRAY = 0x75;
    private static final int CLASS = 0x76;
    private static final int BLOCK = 0x77;
    private static final int END = 0x78;
    private static final int LONG_BLOCK = 0x7A;
    private static final int ENUM = 0x7E;
    private static final int FIRST_HANDLE = 0x7E0000;

    private record Description(String name, int flags, List<Character> fields, Description parent) {
    }

    private final DataInputStream in;
    private final DataOutputStream out;
    private final UnaryOperator<String> change;
    /** Номер достаётся всему, на что поток может сослаться. Нужны из них только описания классов. */
    private final List<Description> handles = new ArrayList<>();

    private JavaStream(byte[] data, ByteArrayOutputStream result, UnaryOperator<String> change) {
        in = new DataInputStream(new ByteArrayInputStream(data));
        out = new DataOutputStream(result);
        this.change = change;
    }

    static boolean is(byte[] data) {
        return data.length > 4 && (data[0] & 0xff) == 0xAC && (data[1] & 0xff) == 0xED && data[2] == 0 && data[3] == 5;
    }

    static byte[] change(byte[] data, UnaryOperator<String> change) throws IOException {
        ByteArrayOutputStream result = new ByteArrayOutputStream(data.length + 1024);
        JavaStream stream = new JavaStream(data, result, change);
        if (stream.in.readInt() != HEADER) {
            throw new IOException("not a Java stream");
        }
        stream.out.writeInt(HEADER);
        while (stream.in.available() > 0) {
            stream.content(stream.tag());
        }
        return result.toByteArray();
    }

    private int tag() throws IOException {
        int tag = in.readUnsignedByte();
        out.writeByte(tag);
        return tag;
    }

    private void copy(long count) throws IOException {
        byte[] bytes = in.readNBytes(Math.toIntExact(count));
        if (bytes.length != count) {
            throw new EOFException();
        }
        out.write(bytes);
    }

    private int copyInt() throws IOException {
        int value = in.readInt();
        out.writeInt(value);
        return value;
    }

    private String copyText() throws IOException {
        String text = in.readUTF();
        out.writeUTF(text);
        return text;
    }

    private void content(int tag) throws IOException {
        switch (tag) {
            case NULL -> {
            }
            case REFERENCE -> copyInt();
            case STRING -> {
                handles.add(null);
                // Слишком длинную строку writeUTF не примет, и состояние не перенесётся.
                out.writeUTF(change.apply(in.readUTF()));
            }
            case BLOCK -> {
                int size = in.readUnsignedByte();
                out.writeByte(size);
                copy(size);
            }
            case LONG_BLOCK -> copy(copyInt());
            case CLASS_DESCRIPTION -> description(tag);
            case CLASS -> {
                description(tag());
                handles.add(null);
            }
            case ENUM -> {
                description(tag());
                handles.add(null);
                content(tag());
            }
            case ARRAY -> {
                Description type = known(description(tag()));
                handles.add(null);
                int size = copyInt();
                for (int i = 0; i < size; i++) {
                    value(type.name.charAt(1));
                }
            }
            case OBJECT -> {
                Description type = known(description(tag()));
                handles.add(null);
                data(type);
            }
            default -> throw new IOException("a Java stream with the tag " + tag);
        }
    }

    private static Description known(Description type) throws IOException {
        if (type == null) {
            throw new IOException("a Java object without a class");
        }
        return type;
    }

    private void data(Description type) throws IOException {
        if (type.parent != null) {
            data(type.parent);
        }
        boolean writes = (type.flags & 1) != 0;
        if ((type.flags & 2) != 0) {
            for (char field : type.fields) {
                value(field);
            }
        } else if ((type.flags & 4) == 0 || (type.flags & 8) == 0) {
            throw new IOException("the Java class " + type.name + " writes itself in its own way");
        } else {
            writes = true;
        }
        if (writes) {
            contents();
        }
    }

    private void contents() throws IOException {
        for (int tag; (tag = tag()) != END; ) {
            content(tag);
        }
    }

    private void value(char type) throws IOException {
        switch (type) {
            case 'B', 'Z' -> copy(1);
            case 'C', 'S' -> copy(2);
            case 'I', 'F' -> copy(4);
            case 'J', 'D' -> copy(8);
            case 'L', '[' -> content(tag());
            default -> throw new IOException("a Java field of the type " + type);
        }
    }

    private Description description(int tag) throws IOException {
        switch (tag) {
            case NULL -> {
                return null;
            }
            case REFERENCE -> {
                int handle = copyInt() - FIRST_HANDLE;
                if (handle < 0 || handle >= handles.size()) {
                    throw new IOException("a Java stream refers to nothing");
                }
                return known(handles.get(handle));
            }
            case CLASS_DESCRIPTION -> {
                String name = copyText();
                if (name.startsWith("java.util.Tree")) {
                    // Порядок ключей записан, а с другим путём он мог бы стать другим.
                    throw new IOException("a sorted collection");
                }
                copy(8);
                int handle = handles.size();
                handles.add(null);
                int flags = in.readUnsignedByte();
                out.writeByte(flags);
                int count = in.readUnsignedShort();
                out.writeShort(count);
                List<Character> fields = new ArrayList<>(count);
                for (int i = 0; i < count; i++) {
                    char type = (char) tag();
                    fields.add(type);
                    copyText();
                    if (type == 'L' || type == '[') {
                        content(tag());
                    }
                }
                contents();
                Description description = new Description(name, flags, fields, description(tag()));
                handles.set(handle, description);
                return description;
            }
            default -> throw new IOException("a Java class with the tag " + tag);
        }
    }
}
