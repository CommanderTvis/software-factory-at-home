package org.gradle.internal.sfah.configuration;

import org.gradle.internal.serialize.Decoder;

import java.io.Closeable;
import java.io.IOException;
import java.io.InputStream;

/** Возвращает строкам путь worktree, в котором запись читают. Остальное читает стоковый декодер. */
public final class RelocatingDecoder implements Decoder, Closeable {
    final Decoder target;
    private final Relocation relocation;

    public RelocatingDecoder(Decoder target, Relocation relocation) {
        this.target = target;
        this.relocation = relocation;
    }

    @Override
    public String readString() throws IOException {
        return relocation.show(target.readString());
    }

    @Override
    public String readNullableString() throws IOException {
        return relocation.show(target.readNullableString());
    }

    @Override
    public <T> T decodeChunked(DecodeAction<Decoder, T> decodeAction) throws Exception {
        return target.decodeChunked(nested -> decodeAction.read(new RelocatingDecoder(nested, relocation)));
    }

    @Override
    public InputStream getInputStream() {
        return target.getInputStream();
    }

    @Override
    public long readLong() throws IOException {
        return target.readLong();
    }

    @Override
    public long readSmallLong() throws IOException {
        return target.readSmallLong();
    }

    @Override
    public int readInt() throws IOException {
        return target.readInt();
    }

    @Override
    public int readSmallInt() throws IOException {
        return target.readSmallInt();
    }

    @Override
    public Integer readNullableSmallInt() throws IOException {
        return target.readNullableSmallInt();
    }

    @Override
    public short readShort() throws IOException {
        return target.readShort();
    }

    @Override
    public float readFloat() throws IOException {
        return target.readFloat();
    }

    @Override
    public double readDouble() throws IOException {
        return target.readDouble();
    }

    @Override
    public boolean readBoolean() throws IOException {
        return target.readBoolean();
    }

    @Override
    public byte readByte() throws IOException {
        return target.readByte();
    }

    @Override
    public void readBytes(byte[] buffer) throws IOException {
        target.readBytes(buffer);
    }

    @Override
    public void readBytes(byte[] buffer, int offset, int count) throws IOException {
        target.readBytes(buffer, offset, count);
    }

    @Override
    public byte[] readBinary() throws IOException {
        byte[] bytes = target.readBinary();
        if (relocation.hasMark(bytes)) {
            return relocation.show(new String(bytes, java.nio.charset.StandardCharsets.UTF_8))
                .getBytes(java.nio.charset.StandardCharsets.UTF_8);
        }
        return bytes;
    }

    @Override
    public void skipBytes(long count) throws IOException {
        target.skipBytes(count);
    }

    @Override
    public void skipChunked() throws IOException {
        target.skipChunked();
    }

    @Override
    public void close() throws IOException {
        ((Closeable) target).close();
    }
}
