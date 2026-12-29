import com.oracle.svm.core.jdk.buildtimeinit.FileSystemProviderBuildTimeInitSupport;
import com.oracle.svm.guest.staging.jdk.RuntimeSupport;

import org.gradle.internal.classloader.LauncherClassLoader;
import org.graalvm.nativeimage.hosted.RuntimeReflection;

import java.lang.reflect.Field;
import java.nio.file.spi.FileSystemProvider;
import java.security.Provider;
import java.security.Security;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

/** Образ самого Gradle: он находит свою установку и видит те же файловые системы, что обычный Gradle. */
public final class GradleFeature extends RecordedClasses {
    @Override
    public void afterRegistration(AfterRegistrationAccess access) {
        // Раньше, чем VM поставит свой хук, который читает java.class.path: они идут в порядке записи.
        RuntimeSupport.getRuntimeSupport().addStartupHook(new HomeHook());
        leaveOutSecurityProviders(access.getApplicationClassLoader());
    }

    /**
     * Когда сборщик перечисляет файловые системы, создаётся клиент sshd из jar Gradle и регистрирует BouncyCastle во всём процессе.
     * В образе такого поставщика быть не должно: Gradle добавляет его сам, когда проверяет подписи.
     */
    private static void leaveOutSecurityProviders(ClassLoader application) {
        for (Provider provider : Security.getProviders()) {
            if (provider.getClass().getClassLoader() == application) {
                Security.removeProvider(provider.getName());
            }
        }
    }

    @Override
    public void beforeAnalysis(BeforeAnalysisAccess access) {
        leaveOutFileSystems(access.getApplicationClassLoader());
        // После AppClassPathStartupHook системный загрузчик уже создан: регистрируем в его ServicesCatalog модули JDK (jdk.compiler и др.).
        RuntimeSupport.getRuntimeSupport().addStartupHook(new ServicesHook());
        RuntimeSupport.getRuntimeSupport().addStartupHook(new Profile());
        // Этот загрузчик JVM создаёт по имени.
        RuntimeReflection.register(LauncherClassLoader.class);
        RuntimeReflection.register(LauncherClassLoader.class.getDeclaredConstructors());
        super.beforeAnalysis(access);
    }

    /**
     * Файловые системы из jar Gradle (sshd) в списке JVM: у обычного Gradle их там нет, потому что они лежат не в загрузчике приложения.
     * В образ список попадает готовым, вместе с состоянием сборщика.
     */
    private static void leaveOutFileSystems(ClassLoader application) {
        List<FileSystemProvider> kept = new ArrayList<>();
        for (FileSystemProvider provider : FileSystemProvider.installedProviders()) {
            if (provider.getClass().getClassLoader() == application) {
                FileSystemProviderBuildTimeInitSupport.remove(provider.getScheme());
            } else {
                kept.add(provider);
            }
        }
        try {
            Field installed = FileSystemProvider.class.getDeclaredField("installedProviders");
            installed.setAccessible(true);
            installed.set(null, Collections.unmodifiableList(kept));
        } catch (ReflectiveOperationException error) {
            throw new IllegalStateException(error);
        }
    }
}
