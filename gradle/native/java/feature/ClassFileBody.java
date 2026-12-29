import com.oracle.svm.core.hub.DynamicHubUtils;
import com.oracle.svm.guest.staging.core.hub.DynamicHub;
import com.oracle.svm.interpreter.Interpreter;
import com.oracle.svm.interpreter.SemanticJavaException;
import com.oracle.svm.interpreter.metadata.InterpreterResolvedJavaMethod;
import com.oracle.svm.interpreter.metadata.InterpreterResolvedObjectType;

import java.util.concurrent.atomic.AtomicReferenceArray;

/**
 * Методы программы, которым нужны классы вне исполняемого файла (Outside.java): их скомпилированное тело зовёт run, а настоящее
 * берётся из class path этого запуска и выполняется интерпретатором и JIT. Так один файл верен для разных версий таких библиотек.
 */
public final class ClassFileBody {
    /** Номера раздаёт Outside.java. Больше методов на границе — значит, часть программы выбрана неверно. */
    static final int LIMIT = 1 << 14;
    private static final AtomicReferenceArray<InterpreterResolvedJavaMethod> METHODS = new AtomicReferenceArray<>(LIMIT);

    private ClassFileBody() {
    }

    public static Object run(int number, Class<?> holder, String name, String descriptor, Object[] arguments) throws Throwable {
        InterpreterResolvedJavaMethod method = METHODS.get(number);
        if (method == null) {
            method = find(holder, name, descriptor);
            METHODS.set(number, method);
        }
        try {
            return Interpreter.execute(method, arguments);
        } catch (SemanticJavaException wrapped) {
            throw wrapped.getCause();
        }
    }

    private static InterpreterResolvedJavaMethod find(Class<?> holder, String name, String descriptor) {
        var type = (InterpreterResolvedObjectType) DynamicHubUtils.getInterpreterType(DynamicHub.fromClass(holder));
        for (InterpreterResolvedJavaMethod method : type.getAllDeclaredMethods()) {
            if (method.getSymbolicName().toString().equals(name) && method.getSymbolicSignature().toString().equals(descriptor)) {
                return method;
            }
        }
        throw new NoSuchMethodError(holder.getName() + "." + name + descriptor);
    }
}
