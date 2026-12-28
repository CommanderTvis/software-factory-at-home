package org.gradle.internal.sfah;

import java.io.Closeable;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.ByteBuffer;
import java.nio.channels.Channels;
import java.nio.channels.SocketChannel;
import java.nio.charset.Charset;

/** Кадры между программой sfah и демоном: буква, длина (4 байта, старший первым), содержимое. */
final class Wire implements Closeable {
    /** Аргументы и окружение JVM читает в этой кодировке. */
    static final Charset NAMES = Charset.forName(System.getProperty("sun.jnu.encoding", "UTF-8"));

    private final Closeable end;
    private final DataInputStream input;
    private final OutputStream output;

    Wire(SocketChannel channel) {
        this(new java.io.BufferedInputStream(Channels.newInputStream(channel)), Channels.newOutputStream(channel), channel);
    }

    Wire(InputStream input, OutputStream output, Closeable end) {
        this.input = new DataInputStream(input);
        this.output = output;
        this.end = end;
    }

    record Frame(char kind, byte[] body) {
    }

    /** @return null, если клиента больше нет. */
    Frame read() {
        try {
            int kind = input.read();
            if (kind < 0) {
                return null;
            }
            byte[] body = new byte[input.readInt()];
            input.readFully(body);
            return new Frame((char) kind, body);
        } catch (IOException gone) {
            return null;
        }
    }

    synchronized void send(char kind, byte[] body, int offset, int length) throws IOException {
        ByteBuffer frame = ByteBuffer.allocate(5 + length);
        frame.put((byte) kind).putInt(length).put(body, offset, length).flip();
        output.write(frame.array(), 0, frame.limit());
    }

    /** Клиента уже может не быть, тогда ответ никому не нужен. */
    void answer(char kind, String text) {
        byte[] body = text.getBytes(java.nio.charset.StandardCharsets.UTF_8);
        try {
            send(kind, body, 0, body.length);
        } catch (IOException gone) {
            // Сборку остановит чтение.
        }
    }

    /** Поток, каждый сброс которого уходит клиенту одним кадром. */
    OutputStream stream(char kind) {
        return new java.io.BufferedOutputStream(new OutputStream() {
            @Override
            public void write(int b) throws IOException {
                write(new byte[]{(byte) b}, 0, 1);
            }

            @Override
            public void write(byte[] bytes, int offset, int length) throws IOException {
                if (length > 0) {
                    send(kind, bytes, offset, length);
                }
            }
        }, 1 << 14);
    }

    @Override
    public void close() throws IOException {
        end.close();
    }

    /** Строки запроса: длина и байты. */
    static final class Strings {
        private final ByteBuffer data;

        private final java.util.function.UnaryOperator<String> paths;

        Strings(byte[] body, java.util.function.UnaryOperator<String> paths) {
            data = ByteBuffer.wrap(body);
            this.paths = paths;
        }

        int count() {
            return data.getInt();
        }

        String next() {
            byte[] bytes = new byte[data.getInt()];
            data.get(bytes);
            return paths.apply(new String(bytes, NAMES));
        }
    }
}
