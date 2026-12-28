package org.gradle.internal.sfah;

import org.gradle.api.internal.StartParameterInternal;

/** Java для демона выбрана в проекте. Сборке это говорит клиент; до Gradle 9.2 не говорил, и для тех версий есть замена в compat. */
final class Criteria {
    private Criteria() {
    }

    static void configured(StartParameterInternal startParameter) {
        startParameter.setDaemonJvmCriteriaConfigured(true);
    }
}
