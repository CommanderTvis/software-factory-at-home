package org.gradle.internal.sfah;

import org.gradle.internal.logging.console.DefaultUserInputReceiver;
import org.gradle.internal.logging.sink.OutputEventRenderer;
import org.gradle.internal.time.Time;

import java.io.File;

/** Печать вывода, та же, что в клиенте на JVM. */
final class Printer {
    private Printer() {
    }

    static OutputEventRenderer of(DefaultUserInputReceiver input, File userHome) {
        return new OutputEventRenderer(Time.clock(), input);
    }
}
