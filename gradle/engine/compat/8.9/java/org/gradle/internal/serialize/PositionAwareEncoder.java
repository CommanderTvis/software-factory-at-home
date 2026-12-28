package org.gradle.internal.serialize;

/** Есть в Gradle с 8.10: кодировщик, который знает, сколько байт записал. */
public interface PositionAwareEncoder extends Encoder {
    long getWritePosition();
}
