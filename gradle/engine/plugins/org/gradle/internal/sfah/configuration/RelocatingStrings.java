package org.gradle.internal.sfah.configuration;

import org.gradle.internal.serialize.Decoder;
import org.gradle.internal.serialize.Encoder;
import org.gradle.internal.serialize.graph.StringDecoder;
import org.gradle.internal.serialize.graph.StringEncoder;

/** Общие строки графа задач: Gradle пишет их отдельным файлом, а в остальных ставит номера. */
public final class RelocatingStrings {
    private RelocatingStrings() {
    }

    public static StringEncoder encoder(StringEncoder strings) {
        return new StringEncoder() {
            @Override
            public void writeString(Encoder encoder, CharSequence string) {
                RelocatingEncoder own = (RelocatingEncoder) encoder;
                strings.writeString(own.target, own.hide(string));
            }

            @Override
            public void writeNullableString(Encoder encoder, CharSequence string) {
                RelocatingEncoder own = (RelocatingEncoder) encoder;
                strings.writeNullableString(own.target, string == null ? null : own.hide(string));
            }

            @Override
            public void close() throws Exception {
                strings.close();
            }
        };
    }

    public static StringDecoder decoder(StringDecoder strings, Relocation relocation) {
        return new StringDecoder() {
            @Override
            public String readString(Decoder decoder) {
                return relocation.show(strings.readString(decoder));
            }

            @Override
            public String readNullableString(Decoder decoder) {
                return relocation.show(strings.readNullableString(decoder));
            }

            @Override
            public void close() throws Exception {
                strings.close();
            }
        };
    }
}
