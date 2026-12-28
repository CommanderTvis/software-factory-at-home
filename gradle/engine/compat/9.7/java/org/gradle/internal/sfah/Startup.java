package org.gradle.internal.sfah;

import org.gradle.internal.serialize.kryo.KryoBackedDecoder;
import org.gradle.internal.serialize.kryo.KryoBackedEncoder;
import org.gradle.internal.stream.EncodedStream;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.UncheckedIOException;

/** Настройки, которые новый демон читает из stdin. Порядок полей тот же, что в DefaultDaemonStarter и DaemonMain этих версий. */
public final class Startup {
    private Startup() {
    }

    /** Те же настройки с другим номером демона. По номеру DaemonMain узнаёт, кто его запустил. */
    public static byte[] withUid(byte[] payload, String uid) {
        ByteArrayOutputStream bytes = new ByteArrayOutputStream();
        KryoBackedDecoder from = new KryoBackedDecoder(new EncodedStream.EncodedInput(new ByteArrayInputStream(payload)));
        KryoBackedEncoder to = new KryoBackedEncoder(new EncodedStream.EncodedOutput(bytes));
        try {
            // GRADLE_USER_HOME и папка демонов.
            to.writeString(from.readString());
            to.writeString(from.readString());
            // Сколько ждать без работы, как часто проверять, на одну ли сборку, режим встроенного кода.
            to.writeSmallInt(from.readSmallInt());
            to.writeSmallInt(from.readSmallInt());
            to.writeBoolean(from.readBoolean());
            to.writeSmallInt(from.readSmallInt());
            from.readString();
            to.writeString(uid);
            // Приоритет, параметры JVM, а до Gradle 9.4 ещё и список папок.
            to.writeSmallInt(from.readSmallInt());
            while (true) {
                int count;
                try {
                    count = from.readSmallInt();
                } catch (EOFException end) {
                    break;
                }
                to.writeSmallInt(count);
                for (int i = 0; i < count; i++) {
                    to.writeString(from.readString());
                }
            }
            to.flush();
        } catch (IOException e) {
            throw new UncheckedIOException(e);
        }
        return bytes.toByteArray();
    }
}
