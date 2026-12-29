import com.oracle.svm.guest.staging.ArgsSupport;
import com.oracle.svm.guest.staging.jdk.RuntimeSupport;
import org.gradle.internal.classloader.LauncherClassLoader;
import org.gradle.internal.sfah.Launcher;
import org.gradle.launcher.NativeMain;

import java.io.File;
import java.util.Arrays;

/**
 * Установка находится по пути самой программы: <установка>/bin/gradle-native. Из jar установки образ берёт классы и тела методов,
 * которых в нём нет, из <установка>/jdk — классы JDK. Всё это нужно раньше main.
 */
final class HomeHook implements RuntimeSupport.Hook {
    @Override
    public void execute(boolean isFirstIsolate) {
        if (System.getProperty("org.gradle.native.home") == null) {
            String program = ProcessHandle.current().info().command().orElseThrow();
            System.setProperty("org.gradle.native.home", new File(program).getParentFile().getParent());
        }
        String home = System.getProperty("org.gradle.native.home");
        System.setProperty("org.gradle.native.id", Long.toString(new File(home, "bin/gradle-native").lastModified(), 36));
        System.setProperty("org.graalvm.nativeimage.classFileHome", home + "/jdk");
        if (System.getProperty("java.home") == null) {
            System.setProperty("java.home", home + "/jdk");
        }
        StringBuilder path = new StringBuilder();
        for (String folder : new String[]{"/lib/native", "/lib/sfah", "/lib", "/lib/plugins"}) {
            String[] names = new File(home + folder).list((directory, name) -> name.endsWith(".jar") && !name.equals("patched-workers.jar"));
            if (names == null) {
                continue;
            }
            Arrays.sort(names);
            for (String name : names) {
                path.append(path.isEmpty() ? "" : File.pathSeparator).append(home).append(folder).append('/').append(name);
            }
        }
        System.setProperty("java.class.path", path.toString());
        System.setProperty("java.system.class.loader", LauncherClassLoader.class.getName());
        Programs.folder = home + "/programs";
        Programs.classFileHome = home + "/jdk";
        Programs.onJvm = Launcher::programOnJvm;
        String[] initial = ArgsSupport.singleton().getInitialArgs();
        int skip = Integer.getInteger("org.gradle.native.skip", 0);
        if (skip > 0 && skip <= initial.length) {
            NativeMain.commandLine = Arrays.copyOfRange(initial, skip, initial.length);
            NativeMain.reexecuted = true;
            System.clearProperty("org.gradle.native.skip");
        } else {
            NativeMain.commandLine = initial;
        }
        String[] line = NativeMain.commandLine;
        if (line.length > 0 && line[0].startsWith("-D" + NativeMain.REGISTRY + "=")) {
            NativeMain.commandLine = Arrays.copyOfRange(line, 1, line.length);
        }
    }
}
