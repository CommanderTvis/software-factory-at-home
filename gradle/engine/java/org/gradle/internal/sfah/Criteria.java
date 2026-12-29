package org.gradle.internal.sfah;

import org.gradle.api.internal.StartParameterInternal;
import org.gradle.internal.service.ServiceRegistry;
import org.gradle.launcher.daemon.configuration.DaemonParameters;
import org.gradle.launcher.daemon.context.DaemonRequestContext;

/** Java для демона выбрана в проекте. Сборке это говорит клиент; до Gradle 9.2 не говорил, и для тех версий есть замена в compat. */
final class Criteria {
    private Criteria() {
    }

    static void configured(StartParameterInternal startParameter) {
        startParameter.setDaemonJvmCriteriaConfigured(true);
    }

    /** Какой демон нужен этой команде. */
    static DaemonRequestContext wanted(DaemonParameters parameters, ServiceRegistry services) {
        return parameters.toRequestContext();
    }
}
