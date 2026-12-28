package org.gradle.internal.sfah;

import org.gradle.internal.hash.HashCode;
import org.gradle.internal.hash.Hashable;
import org.gradle.internal.hash.Hasher;
import org.gradle.internal.hash.Hashing;

/** Считает хеш без путей worktree и помнит, встретились ли они. */
final class RelocatingHasher implements Hasher {
    private final Hasher target = Hashing.newHasher();
    private final Paths paths;
    boolean moved;

    RelocatingHasher(Paths paths) {
        this.paths = paths;
    }

    @Override
    public void putString(CharSequence value) {
        String text = value.toString();
        String hidden = paths.hide(text);
        moved |= !hidden.equals(text);
        target.putString(hidden);
    }

    @Override
    public void put(Hashable hashable) {
        hashable.appendToHasher(this);
    }

    @Override
    public void putBytes(byte[] bytes) {
        target.putBytes(bytes);
    }

    @Override
    public void putBytes(byte[] bytes, int off, int len) {
        target.putBytes(bytes, off, len);
    }

    @Override
    public void putByte(byte value) {
        target.putByte(value);
    }

    @Override
    public void putInt(int value) {
        target.putInt(value);
    }

    @Override
    public void putLong(long value) {
        target.putLong(value);
    }

    @Override
    public void putDouble(double value) {
        target.putDouble(value);
    }

    @Override
    public void putBoolean(boolean value) {
        target.putBoolean(value);
    }

    @Override
    public void putHash(HashCode hashCode) {
        target.putHash(hashCode);
    }

    @Override
    public void putNull() {
        target.putNull();
    }

    @Override
    public HashCode hash() {
        return target.hash();
    }
}
