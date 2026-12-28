package org.gradle.internal.sfah;

import org.gradle.configuration.DefaultBuildClientMetaData;
import org.gradle.configuration.GradleLauncherMetaData;
import org.gradle.internal.buildevents.BuildExceptionReporter;
import org.gradle.internal.logging.DefaultLoggingConfiguration;
import org.gradle.internal.logging.services.DefaultStyledTextOutputFactory;
import org.gradle.internal.logging.sink.OutputEventRenderer;
import org.gradle.internal.problems.failure.DefaultFailureFactory;
import org.gradle.internal.time.Time;

/** Печать отказа, та же, что в клиенте на JVM. В Gradle 8 она создаётся иначе: для тех версий есть замена в compat. */
final class Failures {
    private Failures() {
    }

    static BuildExceptionReporter of(OutputEventRenderer renderer, DefaultLoggingConfiguration logging, String client) {
        return new BuildExceptionReporter(new DefaultStyledTextOutputFactory(renderer, Time.clock()), logging,
            new DefaultBuildClientMetaData(new GradleLauncherMetaData(client)), DefaultFailureFactory.withDefaultClassifier());
    }
}
