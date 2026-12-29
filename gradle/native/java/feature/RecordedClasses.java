import com.oracle.graal.pointsto.meta.AnalysisField;
import com.oracle.graal.pointsto.meta.AnalysisMethod;
import com.oracle.graal.pointsto.meta.AnalysisType;
import com.oracle.svm.hosted.FeatureImpl.BeforeAnalysisAccessImpl;
import org.graalvm.nativeimage.hosted.Feature;
import org.graalvm.nativeimage.hosted.RuntimeReflection;
import org.graalvm.nativeimage.hosted.RuntimeSerialization;

import jdk.vm.ci.meta.ResolvedJavaField;

import java.io.IOException;
import java.io.UncheckedIOException;
import java.lang.reflect.Constructor;
import java.lang.reflect.Method;
import java.lang.reflect.Modifier;
import java.nio.file.Files;
import java.nio.file.Path;

/**
 * Что скомпилировать в образ заранее. Большие программы на Java создают почти всё по имени и через рефлексию, поэтому из main анализ
 * увидел бы малую часть. Корни — классы, которые программа загрузила на JVM (-Dimage.classes=файл). Чего в списке нет, работает
 * тоже: такой класс образ берёт из jar.
 */
public class RecordedClasses implements Feature {
    @Override
    public void beforeAnalysis(BeforeAnalysisAccess access) {
        var analysis = ((BeforeAnalysisAccessImpl) access).getBigBang();
        int classes = 0, methods = 0, skipped = 0;
        for (String name : lines(Path.of(System.getProperty("image.classes")))) {
            Class<?> type = access.findClassByName(name);
            if (type == null) {
                skipped++;
                continue;
            }
            try {
                RuntimeReflection.register(type);
                access.registerAsUsed(type);
                Constructor<?>[] constructors = type.getDeclaredConstructors();
                Method[] declared = type.getDeclaredMethods();
                if (!type.isInterface() && !Modifier.isAbstract(type.getModifiers())) {
                    access.registerAsInHeap(type);
                }
                RuntimeReflection.register(constructors);
                if (capturesSerializableLambdas(declared)) {
                    // Кэш конфигурации и снимки входов задач записывают такие лямбды через writeReplace.
                    RuntimeSerialization.registerLambdaCapturingClass(type);
                }
                for (Constructor<?> constructor : constructors) {
                    analysis.addRootMethod(constructor, true, "image.classes");
                    methods++;
                }
                for (Method method : declared) {
                    if (!Modifier.isAbstract(method.getModifiers()) && !Modifier.isNative(method.getModifiers())) {
                        analysis.addRootMethod(method, true, "image.classes");
                        methods++;
                    }
                }
                classes++;
            } catch (LinkageError error) {
                if (System.getProperty("image.members") != null) {
                    // Рефлексия не читает класс, у которого в подписи есть класс вне файла, а анализ читает.
                    methods += roots((BeforeAnalysisAccessImpl) access, type);
                    classes++;
                    continue;
                }
                // Класс ссылается на необязательную библиотеку, которой у Gradle нет: в JVM он загрузился, но эти методы не вызывались.
                skipped++;
            }
        }
        System.out.println("image.classes: классов " + classes + ", методов " + methods + ", пропущено " + skipped);
        if (System.getProperty("image.members") != null) {
            Signatures.restore((BeforeAnalysisAccessImpl) access, Path.of(System.getProperty("image.signatures")));
            members((BeforeAnalysisAccessImpl) access);
        }
    }

    private static int roots(BeforeAnalysisAccessImpl access, Class<?> holder) {
        AnalysisType type = access.getMetaAccess().lookupJavaType(holder);
        type.registerAsReachable("image.classes");
        if (!type.isInterface() && !type.isAbstract()) {
            type.registerAsInstantiated("image.classes");
        }
        int roots = 0;
        for (AnalysisMethod[] declared : new AnalysisMethod[][]{type.getDeclaredMethods(false), type.getDeclaredConstructors(false)}) {
            for (AnalysisMethod method : declared) {
                if (!method.isAbstract() && !method.isNative()) {
                    access.getBigBang().forcedAddRootMethod(method, true, "image.classes");
                    roots++;
                }
            }
        }
        return roots;
    }

    /**
     * Методы и поля, до которых дотягиваются тела, взятые во время работы из class path (Outside.java). Анализ этих тел не видит:
     * без списка поле, которое пишут только они, он счёл бы пустым, а аргументы метода — такими, какие передаёт остальной код.
     */
    private static void members(BeforeAnalysisAccessImpl access) {
        int found = 0, skipped = 0;
        for (String line : lines(Path.of(System.getProperty("image.members")))) {
            String[] parts = line.split(" ");
            AnalysisType type;
            try {
                type = access.findTypeByName(parts[1]);
            } catch (LinkageError error) {
                type = null;
            }
            if (type != null && (parts[0].equals("field") ? field(access, type, parts[2], parts[3]) : method(access, type, parts[2], parts[3]))) {
                found++;
            } else {
                skipped++;
            }
        }
        System.out.println("image.members: " + found + ", пропущено " + skipped);
    }

    private static boolean field(BeforeAnalysisAccessImpl access, AnalysisType type, String name, String descriptor) {
        for (ResolvedJavaField[] fields : new ResolvedJavaField[][]{type.getInstanceFields(false), type.getStaticFields()}) {
            for (ResolvedJavaField field : fields) {
                AnalysisField candidate = (AnalysisField) field;
                if (candidate.getName().equals(name) && candidate.getWrapped().getType().getName().equals(descriptor)) {
                    type.registerAsReachable("image.members");
                    access.registerAsUnsafeAccessed(candidate, "image.members");
                    return true;
                }
            }
        }
        for (AnalysisType parent : type.getInterfaces()) {
            if (field(access, parent, name, descriptor)) {
                return true;
            }
        }
        return type.getSuperclass() != null && field(access, type.getSuperclass(), name, descriptor);
    }

    private static boolean method(BeforeAnalysisAccessImpl access, AnalysisType type, String name, String descriptor) {
        for (AnalysisMethod candidate : name.equals("<init>") ? type.getDeclaredConstructors(false) : type.getDeclaredMethods(false)) {
            if (candidate.getName().equals(name) && candidate.getWrapped().getSignature().toMethodDescriptor().equals(descriptor)) {
                type.registerAsReachable("image.members");
                if (candidate.isConstructor()) {
                    if (type.isAbstract()) {
                        access.getBigBang().forcedAddRootMethod(candidate, true, "image.members");
                        return true;
                    }
                    type.registerAsInstantiated("image.members");
                }
                // Переопределения тоже получают любые аргументы.
                access.getBigBang().addRootMethod(candidate, candidate.isStatic() || candidate.isConstructor() || candidate.isPrivate(), "image.members");
                return true;
            }
        }
        if (type.getSuperclass() != null && method(access, type.getSuperclass(), name, descriptor)) {
            return true;
        }
        for (AnalysisType parent : type.getInterfaces()) {
            if (method(access, parent, name, descriptor)) {
                return true;
            }
        }
        return false;
    }

    private static boolean capturesSerializableLambdas(Method[] declared) {
        for (Method method : declared) {
            if (method.getName().equals("$deserializeLambda$")) {
                return true;
            }
        }
        return false;
    }

    static Iterable<String> lines(Path file) {
        try {
            return Files.readAllLines(file);
        } catch (IOException error) {
            throw new UncheckedIOException(error);
        }
    }
}
