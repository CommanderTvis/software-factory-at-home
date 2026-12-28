package org.gradle.internal.sfah.configuration;

import org.gradle.internal.configuration.problems.PropertyTrace;
import org.gradle.internal.serialize.AbstractEncoder;
import org.gradle.internal.serialize.Encoder;
import org.gradle.internal.serialize.FlushableEncoder;
import org.gradle.internal.serialize.PositionAwareEncoder;

import java.io.Closeable;
import java.io.IOException;
import java.util.function.Supplier;

/** Пишет строки с меткой вместо пути worktree и считает значения. Номера в счёт не идут: Gradle раздаёт их сам
 * и пишет методами writeSmallInt и writeSmallLong, а числа из полей — методами writeInt и writeLong. */
public final class RelocatingEncoder extends AbstractEncoder implements PositionAwareEncoder, FlushableEncoder, Closeable {
    final PositionAwareEncoder target;
    private final Relocation relocation;
    private final Relocation.Binary binary;
    /** Имя файла состояния, null — значения не сверяются. */
    private final String file;
    private Supplier<PropertyTrace> trace;

    public RelocatingEncoder(PositionAwareEncoder target, Relocation relocation, String file) {
        this.target = target;
        this.relocation = relocation;
        binary = relocation.new Binary();
        this.file = file;
        trace = () -> PropertyTrace.Gradle.INSTANCE;
    }

    /** Откуда узнать, чьё поле пишется. */
    public void follow(Supplier<PropertyTrace> trace) {
        this.trace = trace;
    }

    /** Строка, которую другой кодировщик запишет номером. */
    String hide(CharSequence text) {
        binary.reset();
        String hidden = relocation.hide(text.toString());
        if (file != null) {
            relocation.values.add(file, trace.get(), 's', hidden);
        }
        return hidden;
    }

    private void note(char kind, long value) {
        binary.reset();
        if (file != null) {
            relocation.values.add(file, trace.get(), kind, value);
        }
    }

    @Override
    public void writeString(CharSequence value) throws IOException {
        target.writeString(hide(value));
    }

    @Override
    public void writeNullableString(CharSequence value) throws IOException {
        if (value == null) {
            note('n', 0);
        }
        target.writeNullableString(value == null ? null : hide(value));
    }

    @Override
    public void writeBinary(byte[] bytes, int offset, int count) throws IOException {
        if (trace.get().toString().startsWith("field `bytes` of `java.lang.ProcessEnvironment$")) {
            binary.reset();
            String text = new String(bytes, offset, count, java.nio.charset.StandardCharsets.UTF_8);
            String hidden = relocation.hide(text);
            byte[] out = hidden.getBytes(java.nio.charset.StandardCharsets.UTF_8);
            if (file != null) {
                relocation.values.add(file, trace.get(), 's', hidden);
            }
            target.writeBinary(out, 0, out.length);
            return;
        }
        super.writeBinary(bytes, offset, count);
    }

    @Override
    public void writeBytes(byte[] bytes, int offset, int count) throws IOException {
        binary.look(bytes, offset, count, (file == null ? "fingerprint" : file) + " " + trace.get());
        if (file != null) {
            long hash = 7;
            for (int i = offset; i < offset + count; i++) {
                hash = hash * 0x100000001b3L + bytes[i];
            }
            relocation.values.add(file, trace.get(), 'x', hash);
        }
        target.writeBytes(bytes, offset, count);
    }

    @Override
    public void writeByte(byte value) throws IOException {
        // Поток байт по одному: путь может прийти и так.
        binary.look(new byte[]{value}, 0, 1, (file == null ? "fingerprint" : file) + " " + trace.get());
        if (file != null) {
            relocation.values.add(file, trace.get(), 'b', value);
        }
        target.writeByte(value);
    }

    @Override
    public void writeSmallInt(int value) throws IOException {
        binary.reset();
        target.writeSmallInt(value);
    }

    @Override
    public void writeInt(int value) throws IOException {
        note('i', value);
        target.writeInt(value);
    }

    @Override
    public void writeLong(long value) throws IOException {
        note('l', value);
        target.writeLong(value);
    }

    @Override
    public void writeSmallLong(long value) throws IOException {
        binary.reset();
        target.writeSmallLong(value);
    }

    @Override
    public void writeShort(short value) throws IOException {
        note('h', value);
        target.writeShort(value);
    }

    @Override
    public void writeFloat(float value) throws IOException {
        note('f', Float.floatToRawIntBits(value));
        target.writeFloat(value);
    }

    @Override
    public void writeDouble(double value) throws IOException {
        note('d', Double.doubleToRawLongBits(value));
        target.writeDouble(value);
    }

    @Override
    public void writeBoolean(boolean value) throws IOException {
        note('z', value ? 1 : 0);
        target.writeBoolean(value);
    }

    @Override
    public void encodeChunked(EncodeAction<Encoder> writeAction) throws Exception {
        target.encodeChunked(nested -> {
            RelocatingEncoder own = new RelocatingEncoder((PositionAwareEncoder) nested, relocation, file);
            own.follow(trace);
            writeAction.write(own);
        });
    }

    @Override
    public long getWritePosition() {
        return target.getWritePosition();
    }

    @Override
    public void flush() throws IOException {
        ((FlushableEncoder) target).flush();
    }

    @Override
    public void close() throws IOException {
        ((Closeable) target).close();
    }
}
