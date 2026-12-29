package org.gradle.internal.sfah;

import org.gradle.api.internal.StartParameterInternal;
import org.gradle.internal.jvm.inspection.JvmVersionDetector;
import org.gradle.internal.service.ServiceRegistry;
import org.gradle.launcher.daemon.configuration.DaemonParameters;
import org.gradle.launcher.daemon.context.DaemonRequestContext;

/** До Gradle 8.11 параметры демона, которые ставит сам Gradle, добавляет клиент, когда уже прочёл свои аргументы. */
final class Criteria {
    private Criteria() {
    }

    static void configured(StartParameterInternal startParameter) {
    }

    /** Какой демон нужен этой команде. */
    static DaemonRequestContext wanted(DaemonParameters parameters, ServiceRegistry services) {
        parameters.applyDefaultsFromJvmCriteria(services.get(JvmVersionDetector.class));
        return parameters.toRequestContext();
    }
}
