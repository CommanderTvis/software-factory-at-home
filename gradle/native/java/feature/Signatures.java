import com.oracle.graal.pointsto.meta.AnalysisField;
import com.oracle.graal.pointsto.meta.AnalysisMethod;
import com.oracle.graal.pointsto.meta.AnalysisType;
import com.oracle.svm.hosted.FeatureImpl.BeforeAnalysisAccessImpl;
import com.oracle.svm.interpreter.hosted.BuildTimeInterpreterUniverse;
import com.oracle.svm.interpreter.metadata.CremaTypeAccess;
import com.oracle.svm.interpreter.metadata.InterpreterResolvedJavaField;
import com.oracle.svm.interpreter.metadata.InterpreterResolvedJavaMethod;
import com.oracle.svm.interpreter.metadata.InterpreterUnresolvedSignature;

import jdk.vm.ci.meta.JavaType;
import jdk.vm.ci.meta.ResolvedJavaField;
import jdk.vm.ci.meta.Signature;

import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.nio.file.Path;

/**
 * Подписи методов и типы полей, в которых есть класс вне исполняемого файла (Outside.java). Сборка образа ставит вместо такого
 * класса Object, а тело метода из class path зовёт метод по настоящей подписи и не нашло бы его. Поэтому описания таких методов
 * и полей для интерпретатора создаются здесь первыми, сразу с именами из файла класса: остальная сборка берёт их готовыми.
 */
final class Signatures {
    private Signatures() {
    }

    static void restore(BeforeAnalysisAccessImpl access, Path classes) {
        int methods = 0, fields = 0;
        try {
            Method symbol = InterpreterResolvedJavaMethod.class.getDeclaredMethod("toSymbol", InterpreterUnresolvedSignature.class);
            symbol.setAccessible(true);
            Field signatureField = field(InterpreterResolvedJavaMethod.class, "signature");
            Field signatureSymbol = field(InterpreterResolvedJavaMethod.class, "signatureSymbol");
            Field typeSymbol = field(InterpreterResolvedJavaField.class, "typeSymbol");
            var universe = BuildTimeInterpreterUniverse.singleton();
            for (String name : RecordedClasses.lines(classes)) {
                AnalysisType type = access.findTypeByName(name);
                if (type == null) {
                    throw new IllegalStateException("Нет класса " + name);
                }
                for (AnalysisMethod[] declared : new AnalysisMethod[][]{type.getDeclaredMethods(false), type.getDeclaredConstructors(false)}) {
                    for (AnalysisMethod method : declared) {
                        Signature real = method.getWrapped().getSignature();
                        if (real.toMethodDescriptor().equals(method.getSignature().toMethodDescriptor())) {
                            continue;
                        }
                        InterpreterResolvedJavaMethod description = universe.getOrCreateMethod(method, false);
                        JavaType[] parameters = new JavaType[real.getParameterCount(false)];
                        for (int i = 0; i < parameters.length; i++) {
                            parameters[i] = universe.primitiveOrUnresolvedType(real.getParameterType(i, null));
                        }
                        var signature = InterpreterUnresolvedSignature.create(method.getSignature(), universe.primitiveOrUnresolvedType(real.getReturnType(null)), parameters);
                        signatureField.set(description, signature);
                        signatureSymbol.set(description, symbol.invoke(null, signature));
                        if (!description.getSymbolicSignature().toString().equals(real.toMethodDescriptor())) {
                            throw new IllegalStateException(description + " вместо " + real.toMethodDescriptor());
                        }
                        methods++;
                    }
                }
                for (ResolvedJavaField[] declared : new ResolvedJavaField[][]{type.getInstanceFields(false), type.getStaticFields()}) {
                    for (ResolvedJavaField candidate : declared) {
                        AnalysisField field = (AnalysisField) candidate;
                        String real = field.getWrapped().getType().getName();
                        if (!real.equals(field.getType().getName())) {
                            typeSymbol.set(universe.getOrCreateField(field), CremaTypeAccess.jvmciNameToType(real));
                            fields++;
                        }
                    }
                }
            }
        } catch (ReflectiveOperationException e) {
            throw new IllegalStateException(e);
        }
        System.out.println("image.signatures: методов " + methods + ", полей " + fields);
    }

    private static Field field(Class<?> holder, String name) throws ReflectiveOperationException {
        Field field = holder.getDeclaredField(name);
        field.setAccessible(true);
        return field;
    }
}
