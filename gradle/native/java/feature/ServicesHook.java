import com.oracle.svm.guest.staging.jdk.RuntimeSupport;
import jdk.internal.module.ServicesCatalog;
import org.gradle.internal.classloader.SingleClassLoader;

/**
 * Регистрирует модули JDK из загрузчика приложения (jdk.compiler и др.) в ServicesCatalog системного загрузчика
 * LauncherClassLoader, чтобы ServiceLoader (в том числе ToolProvider.getSystemJavaCompiler) их находил,
 * пока getParent() системного загрузчика остаётся платформенным и не открывает jar Gradle плагинам.
 */
final class ServicesHook implements RuntimeSupport.Hook {
    @Override
    public void execute(boolean isFirstIsolate) {
        ClassLoader sys = ClassLoader.getSystemClassLoader();
        ClassLoader app = SingleClassLoader.class.getClassLoader();
        if (sys != app) {
            ServicesCatalog catalog = ServicesCatalog.getServicesCatalog(sys);
            for (Module module : ModuleLayer.boot().modules()) {
                if (module.getClassLoader() == app) {
                    catalog.register(module);
                }
            }
        }
    }
}
