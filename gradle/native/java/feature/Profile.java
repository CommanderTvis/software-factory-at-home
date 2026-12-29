import com.oracle.svm.core.code.FrameSourceInfo;
import com.oracle.svm.core.heap.VMOperationInfos;
import com.oracle.svm.core.hub.DynamicHubUtils;
import com.oracle.svm.core.interpreter.InterpreterFrameSourceInfo;
import com.oracle.svm.core.stack.JavaStackFrameVisitor;
import com.oracle.svm.core.stack.JavaStackWalker;
import com.oracle.svm.core.thread.JavaVMOperation;
import com.oracle.svm.core.thread.PlatformThreads;
import com.oracle.svm.core.thread.VMOperation;
import com.oracle.svm.core.thread.VMThreads;
import com.oracle.svm.guest.staging.ArgsSupport;
import com.oracle.svm.guest.staging.core.heap.ObjectVisitor;
import com.oracle.svm.guest.staging.core.hub.DynamicHub;
import com.oracle.svm.guest.staging.core.metaspace.Metaspace;
import com.oracle.svm.guest.staging.core.thread.ThreadCpuTimeSupport;
import com.oracle.svm.guest.staging.jdk.RuntimeSupport;
import com.oracle.svm.guest.staging.log.Log;
import com.oracle.svm.guest.staging.option.RuntimeOptionValues;
import com.oracle.svm.interpreter.metadata.InterpreterResolvedJavaMethod;
import com.oracle.svm.interpreter.metadata.InterpreterResolvedObjectType;
import com.oracle.svm.interpreter.ristretto.RistrettoOptions;
import com.oracle.svm.interpreter.ristretto.meta.RistrettoMethod;
import jdk.internal.access.JavaIOFileDescriptorAccess;
import jdk.internal.access.SharedSecrets;
import org.graalvm.nativeimage.IsolateThread;
import org.graalvm.nativeimage.c.function.CFunction;
import org.graalvm.nativeimage.c.type.CCharPointer;
import org.graalvm.nativeimage.c.type.CTypeConversion;
import org.graalvm.word.Pointer;

import java.io.FileDescriptor;
import java.io.IOException;
import java.io.PrintWriter;
import java.nio.file.Files;
import java.nio.file.Path;
import java.security.CodeSource;
import java.security.ProtectionDomain;
import java.util.HashMap;
import java.util.Map;
import java.util.concurrent.locks.LockSupport;

/**
 * Чей байт-код идёт во время работы (gradle/native/profile.cs). perf видит, сколько времени занял интерпретатор, но не видит, какой метод
 * он выполнял: это знает только VM. Включается переменной SFAH_NATIVE_PROFILE=<папка> и только в демоне.
 *
 * Раз в несколько миллисекунд процессорное время каждого потока с прошлого раза пишется на метод наверху его стека. Адреса кода, который
 * поставил JIT, печатает сама VM в <папка>/code.log, а между ними — отметки времени и работы компилятора.
 * Когда появляется файл <папка>/stop, пишутся samples.tsv и classes.tsv, последним — done.
 */
final class Profile implements RuntimeSupport.Hook {
    private static final long PERIOD = 4_000_000;
    private static final int CLASSES = 1 << 18, DEPTH = 80;

    @CFunction("creat")
    private static native int creat(CCharPointer path, int mode);

    @CFunction("dup")
    private static native int dup(int from);

    @Override
    public void execute(boolean isFirstIsolate) {
        String folder = System.getenv("SFAH_NATIVE_PROFILE");
        if (folder == null || folder.isEmpty() || !String.join(" ", ArgsSupport.singleton().getInitialArgs()).contains("GradleDaemon")) {
            return;
        }
        RistrettoOptions.JITTraceCodeInstallations.update(true, RuntimeOptionValues.Origin.Runtime);
        Thread thread = new Thread(() -> run(Path.of(folder)), "sfah-profile");
        thread.setDaemon(true);
        thread.start();
    }

    private static void run(Path folder) {
        int log;
        try (CTypeConversion.CCharPointerHolder path = CTypeConversion.toCString(folder.resolve("code.log").toString())) {
            log = creat(path.get(), 0644);
        }
        // VM пишет журнал через этот объект, а Gradle закрывает его вместе с потоком ошибок. Каждый раз он получает свою копию файла.
        JavaIOFileDescriptorAccess errors = SharedSecrets.getJavaIOFileDescriptorAccess();
        int copy = -2;
        Samples samples = new Samples();
        Path stop = folder.resolve("stop");
        long next = System.nanoTime();
        for (int tick = 0; tick % 64 != 0 || !Files.exists(stop); tick++) {
            if (errors.get(FileDescriptor.err) != copy) {
                copy = dup(log);
                errors.set(FileDescriptor.err, copy);
            }
            samples.enqueue();
            Log.log().string("T ").signed(System.nanoTime()).string(" ").signed(samples.compiler).newline();
            next = Math.max(next + PERIOD, System.nanoTime());
            LockSupport.parkNanos(next - System.nanoTime());
        }
        try {
            write(folder, samples);
            Files.createFile(folder.resolve("done"));
        } catch (IOException | RuntimeException error) {
            error.printStackTrace();
        }
    }

    private static void write(Path folder, Samples samples) throws IOException {
        Classes loaded = new Classes();
        loaded.enqueue();
        try (PrintWriter out = new PrintWriter(Files.newBufferedWriter(folder.resolve("samples.tsv")))) {
            out.println("kind\tsource\tclass\tmethod\tfor\tns\tsamples");
            for (Map.Entry<Leaf, long[]> sample : samples.found.entrySet()) {
                Leaf leaf = sample.getKey();
                out.println(leaf.kind + "\t" + (leaf.kind == 'A' || leaf.type == null ? "" : source(leaf.type)) + "\t" + (leaf.type == null ? "" : leaf.type.getName()) + "\t"
                                + leaf.method + "\t" + (leaf.owner == null ? "" : source(leaf.owner)) + "\t" + sample.getValue()[0] + "\t" + sample.getValue()[1]);
            }
        }
        try (PrintWriter out = new PrintWriter(Files.newBufferedWriter(folder.resolve("classes.tsv")))) {
            out.println("source\tclass\tmethods\tbytes\trun_methods\trun_bytes\tcompiled_methods");
            for (int i = 0; i < loaded.count; i++) {
                Class<?> type = loaded.types[i];
                if (!(DynamicHubUtils.getInterpreterType(DynamicHub.fromClass(type)) instanceof InterpreterResolvedObjectType resolved)) {
                    continue;
                }
                long methods = 0, bytes = 0, runMethods = 0, runBytes = 0, compiled = 0;
                for (InterpreterResolvedJavaMethod method : resolved.getAllDeclaredMethods()) {
                    if (!method.hasBytecodes()) {
                        continue;
                    }
                    int size = method.getCodeSize();
                    methods++;
                    bytes += size;
                    // Счётчик вызовов заводится при первом входе в метод. Метод, который JIT только встроил в другой, его не имеет.
                    if (method.getRistrettoMethod() instanceof RistrettoMethod run && (run.getInvocationCount() > 0 || run.getCompilationAttempts() > 0)) {
                        runMethods++;
                        runBytes += size;
                        compiled += run.getCompilationAttempts() > 0 ? 1 : 0;
                    }
                }
                out.println(source(type) + "\t" + type.getName() + "\t" + methods + "\t" + bytes + "\t" + runMethods + "\t" + runBytes + "\t" + compiled);
            }
        }
    }

    /** Файл, из которого взят класс. У классов, собранных во время работы (обёртки Gradle, лямбды), файла нет. */
    private static String source(Class<?> type) {
        if (type.isHidden()) {
            return "hidden";
        }
        ProtectionDomain domain = type.getProtectionDomain();
        CodeSource source = domain == null ? null : domain.getCodeSource();
        return source == null || source.getLocation() == null ? "generated" : source.getLocation().getPath();
    }

    /** Вид: I — интерпретатор, C — код JIT, A — код из образа, K — поток JIT. owner — ближайший вызвавший класс не из образа. */
    private record Leaf(char kind, Class<?> type, String method, Class<?> owner) {
    }

    private static final class Samples extends JavaVMOperation {
        final Map<Leaf, long[]> found = new HashMap<>();
        private final Map<Long, long[]> clocks = new HashMap<>();
        long compiler;

        Samples() {
            super(VMOperationInfos.get(Samples.class, "sfah profile", VMOperation.SystemEffect.SAFEPOINT));
        }

        @Override
        protected void operate() {
            for (IsolateThread thread = VMThreads.firstThread(); thread.isNonNull(); thread = VMThreads.nextThread(thread)) {
                Thread java = PlatformThreads.fromVMThread(thread);
                if (java == null) {
                    continue;
                }
                long now = ThreadCpuTimeSupport.getInstance().getThreadCpuTime(thread, true);
                long[] clock = clocks.computeIfAbsent(java.threadId(), id -> new long[1]);
                long spent = now - clock[0];
                clock[0] = now;
                String name = java.getName();
                if (spent < 20_000 || name.equals("sfah-profile")) {
                    continue;
                }
                Leaf leaf;
                if (name.startsWith("Ristretto")) {
                    compiler += spent;
                    leaf = new Leaf('K', null, "", null);
                } else {
                    // Обход помнит, на чём остановился, поэтому на каждый стек свой посетитель.
                    Top top = new Top();
                    JavaStackWalker.walkThread(thread, top);
                    leaf = new Leaf(top.kind, top.type, top.method, top.owner);
                }
                long[] sum = found.computeIfAbsent(leaf, l -> new long[2]);
                sum[0] += spent;
                sum[1]++;
            }
        }
    }

    private static final class Top extends JavaStackFrameVisitor {
        char kind = 'A';
        Class<?> type, owner;
        String method = "";
        private int depth;

        @Override
        public boolean visitFrame(FrameSourceInfo frame, Pointer sp) {
            Class<?> holder = frame.getSourceClass();
            if (frame instanceof InterpreterFrameSourceInfo own) {
                if (type == null) {
                    kind = own.getInterpreterFrame() != null ? 'I' : 'C';
                    type = holder;
                    method = frame.getSourceMethodName();
                }
                owner = holder;
                return false;
            }
            // Кадры самой VM над методом не считаются: это интерпретатор, остановка для этого же отсчёта или ожидание.
            if (type == null && holder != null && !holder.getName().startsWith("com.oracle.svm.")) {
                type = holder;
                method = frame.getSourceMethodName();
            }
            return ++depth < DEPTH;
        }
    }

    /** Классы, загруженные во время работы. */
    private static final class Classes extends JavaVMOperation implements ObjectVisitor {
        final Class<?>[] types = new Class<?>[CLASSES];
        int count;

        Classes() {
            super(VMOperationInfos.get(Classes.class, "sfah classes", VMOperation.SystemEffect.SAFEPOINT));
        }

        @Override
        protected void operate() {
            Metaspace.singleton().walkObjects(this);
        }

        @Override
        public void visitObject(Object object) {
            if (object instanceof Class<?> type && count < CLASSES && DynamicHub.fromClass(type).isRuntimeLoaded()) {
                types[count++] = type;
            }
        }
    }
}
