package org.gradle.internal.sfah;

import org.gradle.launcher.daemon.startup.DaemonServerConfiguration;
import org.gradle.launcher.daemon.startup.DaemonStartupCommunication;
import org.gradle.launcher.daemon.startup.DefaultDaemonServerConfiguration;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;

/** Настройки, которые новый демон читает из stdin. До Gradle 9.8 их пишут другие классы и в другом виде, для тех версий есть замена в compat. */
public final class Startup {
    private Startup() {
    }

    /** Те же настройки с другим номером демона. По номеру DaemonMain узнаёт, кто его запустил. */
    public static byte[] withUid(byte[] payload, String uid) {
        DaemonServerConfiguration base = DaemonStartupCommunication.readDaemonServerConfiguration(new ByteArrayInputStream(payload));
        ByteArrayOutputStream bytes = new ByteArrayOutputStream();
        DaemonStartupCommunication.writeDaemonServerConfiguration(bytes, new DefaultDaemonServerConfiguration(
            base.getGradleUserHomeDir(),
            uid,
            base.getBaseDir(),
            base.getIdleTimeout(),
            base.getPeriodicCheckIntervalMs(),
            base.isSingleUse(),
            base.getPriority(),
            base.getJvmOptions(),
            base.isInstrumentationAgentAllowed(),
            base.getNativeServicesMode()
        ));
        return bytes.toByteArray();
    }
}
