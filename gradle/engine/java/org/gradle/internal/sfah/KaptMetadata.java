package org.gradle.internal.sfah;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.ObjectInputStream;
import java.io.ObjectOutputStream;
import java.util.function.UnaryOperator;

/**
 * Файлы .kapt_metadata рядом с заготовками Java: в каком файле Kotlin и где объявлен класс, для сообщений обработчика. Путь записан полный.
 * Формат, версия 1: KaptStubLineInformation в kapt. Объектов в нём нет, только числа и строки.
 */
final class KaptMetadata {
    static final String NAME = ".kapt_metadata";

    private KaptMetadata() {
    }

    static byte[] change(byte[] data, UnaryOperator<String> path) throws IOException {
        ByteArrayOutputStream result = new ByteArrayOutputStream(data.length + 1024);
        try (ObjectInputStream in = new ObjectInputStream(new ByteArrayInputStream(data)); ObjectOutputStream out = new ObjectOutputStream(result)) {
            int version = in.readInt();
            if (version != 1) {
                throw new Pack.Unfit("kapt metadata of the version " + version);
            }
            out.writeInt(version);
            int lines = in.readInt();
            out.writeInt(lines);
            for (int i = 0; i < lines; i++) {
                out.writeUTF(in.readUTF());
                out.writeUTF(path.apply(in.readUTF()));
                out.writeBoolean(in.readBoolean());
                out.writeInt(in.readInt());
            }
            int signatures = in.readInt();
            out.writeInt(signatures);
            for (int i = 0; i < signatures * 2; i++) {
                out.writeUTF(in.readUTF());
            }
            if (in.read() >= 0) {
                throw new Pack.Unfit("kapt metadata with a tail");
            }
        }
        return result.toByteArray();
    }

    /** Путь внутри папки from становится путём внутри папки to. */
    static UnaryOperator<String> move(String from, String to) {
        return path -> path.startsWith(from + "/") ? to + path.substring(from.length()) : path;
    }
}
