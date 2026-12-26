package sfah.kotlin;

import java.io.DataInputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.util.Map;

/** Кадр тот же, что у воркера Roslyn: длина (4 байта, little-endian) и JSON в UTF-8. */
final class Frame {
    private static final int MAX_LENGTH = 256 * 1024 * 1024;

    static Map<String, Object> read(InputStream stream) throws IOException {
        var input = new DataInputStream(stream);
        int length;
        try {
            length = Integer.reverseBytes(input.readInt());
        } catch (EOFException closed) {
            return null;
        }
        if (length < 0 || length > MAX_LENGTH)
            throw new IOException("frame length " + length);
        var body = new byte[length];
        input.readFully(body);
        return Json.object(new String(body, StandardCharsets.UTF_8));
    }

    static void write(OutputStream stream, Map<String, Object> response) throws IOException {
        var body = Json.write(response).getBytes(StandardCharsets.UTF_8);
        var frame = java.nio.ByteBuffer.allocate(4 + body.length).order(java.nio.ByteOrder.LITTLE_ENDIAN);
        frame.putInt(body.length).put(body);
        stream.write(frame.array());
        stream.flush();
    }
}
