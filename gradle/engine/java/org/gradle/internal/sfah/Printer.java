package org.gradle.internal.sfah;

import org.gradle.api.internal.file.temp.GradleUserHomeTemporaryFileProvider;
import org.gradle.internal.logging.console.DefaultUserInputReceiver;
import org.gradle.internal.logging.sink.OutputEventRenderer;
import org.gradle.internal.time.Time;

import java.io.File;

/** Печать вывода, та же, что в клиенте на JVM. Вынесена сюда, потому что до Gradle 9.6 она создаётся иначе: для тех версий есть замена в compat. */
final class Printer {
    private Printer() {
    }

    static OutputEventRenderer of(DefaultUserInputReceiver input, File userHome) {
        return new OutputEventRenderer(Time.clock(), input, new GradleUserHomeTemporaryFileProvider(() -> userHome));
    }
}
