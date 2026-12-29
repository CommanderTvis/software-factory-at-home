package org.gradle.internal.sfah;

import org.gradle.api.internal.StartParameterInternal;
import org.gradle.internal.service.ServiceRegistry;
import org.gradle.launcher.daemon.configuration.DaemonParameters;
import org.gradle.launcher.daemon.context.DaemonRequestContext;

/** Gradle 9.1 и старше о выборе Java для демона сборке не сообщает. */
final class Criteria {
    private Criteria() {
    }

    static void configured(StartParameterInternal startParameter) {
    }

    /** Какой демон нужен этой команде. */
    static DaemonRequestContext wanted(DaemonParameters parameters, ServiceRegistry services) {
        return parameters.toRequestContext();
    }
}
