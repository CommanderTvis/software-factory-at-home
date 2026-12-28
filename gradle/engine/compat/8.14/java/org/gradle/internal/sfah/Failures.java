package org.gradle.internal.sfah;

import org.gradle.configuration.DefaultBuildClientMetaData;
import org.gradle.configuration.GradleLauncherMetaData;
import org.gradle.internal.buildevents.BuildExceptionReporter;
import org.gradle.internal.logging.DefaultLoggingConfiguration;
import org.gradle.internal.logging.services.DefaultStyledTextOutputFactory;
import org.gradle.internal.logging.sink.OutputEventRenderer;
import org.gradle.internal.time.Time;

/** Печать отказа в Gradle 8, та же, что в клиенте на JVM. */
final class Failures {
    private Failures() {
    }

    static BuildExceptionReporter of(OutputEventRenderer renderer, DefaultLoggingConfiguration logging, String client) {
        return new BuildExceptionReporter(new DefaultStyledTextOutputFactory(renderer, Time.clock()), logging,
            new DefaultBuildClientMetaData(new GradleLauncherMetaData(client)));
    }
}
