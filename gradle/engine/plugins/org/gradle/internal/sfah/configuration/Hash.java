package org.gradle.internal.sfah.configuration;

import org.gradle.internal.hash.Hashing;

final class Hash {
    private Hash() {
    }

    static String of(String text) {
        return Hashing.hashString(text).toString();
    }
}
