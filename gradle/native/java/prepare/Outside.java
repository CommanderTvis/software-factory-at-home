import java.io.IOException;
import java.io.OutputStream;
import java.lang.classfile.ClassFile;
import java.lang.classfile.ClassModel;
import java.lang.classfile.ClassTransform;
import java.lang.classfile.CodeBuilder;
import java.lang.classfile.CodeModel;
import java.lang.classfile.MethodModel;
import java.lang.classfile.TypeKind;
import java.lang.classfile.instruction.ConstantInstruction;
import java.lang.classfile.instruction.ExceptionCatch;
import java.lang.classfile.instruction.FieldInstruction;
import java.lang.classfile.instruction.InvokeDynamicInstruction;
import java.lang.classfile.instruction.InvokeInstruction;
import java.lang.classfile.instruction.NewMultiArrayInstruction;
import java.lang.classfile.instruction.NewObjectInstruction;
import java.lang.classfile.instruction.NewReferenceArrayInstruction;
import java.lang.classfile.instruction.TypeCheckInstruction;
import java.lang.constant.ClassDesc;
import java.lang.constant.ConstantDesc;
import java.lang.constant.ConstantDescs;
import java.lang.constant.DirectMethodHandleDesc;
import java.lang.constant.DynamicConstantDesc;
import java.lang.constant.MethodTypeDesc;
import java.lang.reflect.AccessFlag;
import java.net.URI;
import java.nio.file.FileSystem;
import java.nio.file.FileSystems;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Enumeration;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeSet;
import java.util.function.Predicate;
import java.util.jar.JarFile;
import java.util.zip.ZipEntry;
import java.util.zip.ZipOutputStream;

/**
 * Делит class path записанной программы на части: что компилировать в исполняемый файл, а что он прочтёт во время работы.
 * Компилятор Kotlin зовёт библиотеки, версию которых задаёт проект (kotlin-reflect, корутины), из десятков методов среди сотен тысяч.
 * Такие методы компилируются как вызов ClassFileBody: их тело берётся из jar этого запуска. Так же и методы, которым нужны классы,
 * которых нет вовсе: вдруг другой class path их содержит. Поэтому исполняемый файл не знает ничего о том, что в него не вошло.
 * Имён библиотек здесь нет, решает число классов, которые ими пользуются.
 * Запуск: java Outside папка-программ файл-command. Печатает «ready файл», если готовая программа уже годится, «build папка» или «never причина».
 */
public class Outside {
    /** Библиотека вкомпилируется, если она нужна больше чем одному классу из стольких. */
    private static final int SHARE = 400;
    /** ...и не меньше чем стольким: в малой программе доля ничего не значит. */
    private static final int FEW = 40;
    private static final int LIMIT = 1 << 14;

    private static final class Library {
        final Parts.Jar jar;
        /** Классы, которые JVM взяла бы из этого jar. */
        final Map<String, ClassModel> classes = new HashMap<>();
        final List<String> shadowed = new ArrayList<>();

        Library(Parts.Jar jar) {
            this.jar = jar;
        }
    }

    private final List<Library> libraries = new ArrayList<>();
    private final Map<String, Library> homes = new HashMap<>();
    private final Map<String, Set<String>> uses = new HashMap<>();
    private final Map<String, Set<String>> initializers = new HashMap<>();
    /** Классы из подписей методов и типов полей. */
    private final Map<String, Set<String>> signatures = new HashMap<>();
    private final Map<String, Boolean> platform = new HashMap<>();
    private final Map<String, List<Path>> packages = new HashMap<>();
    private final Set<Library> compiled = new HashSet<>();
    private final Set<String> removed = new HashSet<>();

    public static void main(String[] args) throws IOException {
        Path programs = Path.of(args[0]);
        List<String> command = Files.readAllLines(Path.of(args[1]));
        String main = command.get(0);
        List<Parts.Jar> jars = Parts.jars(command.get(1));
        Path core = Parts.core(programs, main, new TreeSet<>(command.subList(2, command.size())), jars);
        if (core == null) {
            throw new IOException(main + " is in no jar of the class path");
        }
        Path ready = Parts.find(core, jars);
        if (ready != null) {
            System.out.println("ready " + ready);
            return;
        }
        for (Parts.Jar jar : jars) {
            if (jar.extendsClassPath()) {
                System.out.println("never " + jar.path + " добавляет другие jar через Class-Path");
                return;
            }
        }
        System.out.println("build " + new Outside(jars).write(core, main));
    }

    private Outside(List<Parts.Jar> jars) throws IOException {
        for (Parts.Jar jar : jars) {
            Library library = new Library(jar);
            libraries.add(library);
            try (JarFile file = open(jar)) {
                for (String name : jar.classes()) {
                    ZipEntry entry = file.getEntry(name + ".class");
                    if (entry == null) {
                        // Есть только для Java новее этой.
                        continue;
                    }
                    if (homes.putIfAbsent(name, library) != null) {
                        library.shadowed.add(name);
                        continue;
                    }
                    library.classes.put(name, ClassFile.of().parse(file.getInputStream(entry).readAllBytes()));
                }
            }
        }
        FileSystem runtime = FileSystems.getFileSystem(URI.create("jrt:/"));
        try (var links = Files.walk(runtime.getPath("/packages"), 2)) {
            links.filter(l -> l.getNameCount() == 3).forEach(l ->
                packages.computeIfAbsent(l.getName(1).toString().replace('.', '/'), k -> new ArrayList<>()).add(runtime.getPath("/modules", l.getName(2).toString())));
        }
        for (Library library : libraries) {
            library.classes.forEach((name, model) -> {
                Set<String> types = new HashSet<>();
                for (MethodModel method : model.methods()) {
                    Set<String> own = types(method);
                    types.addAll(own);
                    if (method.methodName().equalsString("<clinit>")) {
                        initializers.put(name, own);
                    }
                }
                uses.put(name, types);
                Set<String> declared = new HashSet<>();
                model.methods().forEach(m -> type(m.methodType().stringValue(), declared));
                model.fields().forEach(f -> type(f.fieldType().stringValue(), declared));
                signatures.put(name, declared);
            });
        }
    }

    private static JarFile open(Parts.Jar jar) throws IOException {
        return new JarFile(new java.io.File(jar.path), false, java.util.zip.ZipFile.OPEN_READ, Runtime.version());
    }


    private boolean inPlatform(String name) {
        return platform.computeIfAbsent(name, n -> {
            int slash = n.lastIndexOf('/');
            return slash > 0 && packages.getOrDefault(n.substring(0, slash), List.of()).stream().anyMatch(m -> Files.exists(m.resolve(n + ".class")));
        });
    }

    /** Есть ли класс в исполняемом файле. */
    private boolean inside(String name) {
        Library home = homes.get(name);
        return home == null ? inPlatform(name) : compiled.contains(home) && !removed.contains(name);
    }

    /** Начинает с jar главного класса и добавляет те, без которых скомпилированным осталось бы мало. */
    private void choose(String main) throws IOException {
        compiled.add(homes.get(main.replace('.', '/')));
        for (boolean changed = true; changed; ) {
            changed = false;
            int total = compiled.stream().mapToInt(l -> l.classes.size()).sum();
            for (Library candidate : libraries) {
                if (compiled.contains(candidate)) {
                    continue;
                }
                int users = 0;
                boolean needed = false;
                for (Library library : compiled) {
                    int own = (int) library.classes.keySet().stream().filter(c -> uses.get(c).stream().anyMatch(candidate.classes::containsKey)).count();
                    users += own;
                    needed |= own * 10 >= library.classes.size() && own > 0;
                }
                if (needed || users > Math.max(FEW, total / SHARE)) {
                    compiled.add(candidate);
                    changed = true;
                }
            }
        }
        // Класс без своего предка не загрузить, пока программа собирается. А инициализатор класса интерпретатор выполняет только
        // у классов, загруженных во время работы, поэтому класс с инициализатором на границе тоже не входит в файл.
        for (boolean changed = true; changed; ) {
            changed = false;
            for (Library library : compiled) {
                for (var entry : library.classes.entrySet()) {
                    ClassModel model = entry.getValue();
                    boolean whole = model.superclass().stream().allMatch(s -> inside(s.asInternalName())) && model.interfaces().stream().allMatch(i -> inside(i.asInternalName()))
                        && initializers.getOrDefault(entry.getKey(), Set.of()).stream().allMatch(this::inside);
                    changed |= !whole && removed.add(entry.getKey());
                }
            }
        }
    }

    private Path write(Path core, String main) throws IOException {
        choose(main);
        List<Library> chosen = libraries.stream().filter(compiled::contains).toList();
        Set<String> without = new TreeSet<>(removed);
        for (Library library : chosen) {
            library.shadowed.stream().filter(n -> !compiled.contains(homes.get(n))).forEach(without::add);
        }
        List<String> parts = Parts.describe(chosen.stream().map(l -> l.jar).toList(), without);
        var digest = Parts.sha();
        digest.update(String.join("\n", parts).getBytes(java.nio.charset.StandardCharsets.UTF_8));
        Path target = core.resolve(Parts.hex(digest));
        Path jars = target.resolve("jars");
        Files.createDirectories(jars);
        Set<String> members = new TreeSet<>();
        List<String> outside = new ArrayList<>();
        int[] number = {0};
        for (int i = 0; i < chosen.size(); i++) {
            Library library = chosen.get(i);
            // Номер впереди хранит порядок class path.
            write(library, jars.resolve("%02d-%s".formatted(i, Path.of(library.jar.path).getFileName())), members, outside, number);
        }
        Files.write(target.resolve("outside.txt"), outside);
        Files.write(target.resolve("members.txt"), members);
        // Подписи этих классов сборка образа исправляет (Signatures.java).
        Files.write(target.resolve("signatures.txt"), chosen.stream().flatMap(l -> l.classes.keySet().stream())
            .filter(c -> !removed.contains(c) && !signatures.get(c).stream().allMatch(this::inside)).map(c -> c.replace('/', '.')).sorted().toList());
        Files.write(target.resolve(Parts.FILE), parts);
        List<String> rest = libraries.stream().filter(l -> !compiled.contains(l)).map(l -> Path.of(l.jar.path).getFileName().toString()).toList();
        System.out.println("в файле jar: " + chosen.size() + ", во время работы: " + rest + ", методов на границе: " + outside.size() + ", классов не вошло: " + without.size());
        return target;
    }

    private void write(Library library, Path target, Set<String> members, List<String> outside, int[] number) throws IOException {
        try (JarFile file = open(library.jar); OutputStream stream = Files.newOutputStream(target); ZipOutputStream out = new ZipOutputStream(stream)) {
            out.setLevel(1);
            for (Enumeration<? extends ZipEntry> entries = file.entries(); entries.hasMoreElements(); ) {
                ZipEntry entry = entries.nextElement();
                String name = entry.getName();
                // Настройки native-image внутри чужих jar не нужны: список классов уже есть, а в перепакованных jar они ссылаются на файлы, которых там нет.
                if (entry.isDirectory() || name.endsWith(".class") || name.startsWith("META-INF/versions/") || name.startsWith("META-INF/native-image/") || name.matches("META-INF/[^/]*\\.(SF|RSA|DSA|EC)")) {
                    continue;
                }
                out.putNextEntry(new ZipEntry(name));
                file.getInputStream(entry).transferTo(out);
            }
            for (String name : new TreeSet<>(library.classes.keySet())) {
                if (!removed.contains(name)) {
                    out.putNextEntry(new ZipEntry(name + ".class"));
                    out.write(bound(name, library.classes.get(name), members, outside, number));
                }
            }
        }
    }

    /** Класс, в котором методы на границе заменены вызовом ClassFileBody. */
    private byte[] bound(String name, ClassModel model, Set<String> members, List<String> outside, int[] number) {
        Predicate<MethodModel> touches = m -> types(m).stream().anyMatch(t -> !inside(t));
        if (uses.get(name).stream().allMatch(this::inside)) {
            return ClassFile.of().transformClass(model, ClassTransform.ACCEPT_ALL);
        }
        ClassDesc holder = model.thisClass().asSymbol();
        return ClassFile.of().transformClass(model, (builder, element) -> {
            if (!(element instanceof MethodModel method) || !touches.test(method)) {
                builder.with(element);
                return;
            }
            outside.add(name + "." + method.methodName().stringValue() + method.methodType().stringValue());
            members(method, members);
            int id = number[0]++;
            if (id >= LIMIT) {
                throw new IllegalStateException("too many methods use classes that are not compiled in");
            }
            builder.transformMethod(method, (methods, part) -> {
                if (part instanceof CodeModel) {
                    methods.withCode(code -> call(code, holder, method, id));
                } else {
                    methods.with(part);
                }
            });
        });
    }

    private void call(CodeBuilder code, ClassDesc holder, MethodModel method, int id) {
        MethodTypeDesc type = method.methodTypeSymbol();
        boolean receiver = !method.flags().has(AccessFlag.STATIC);
        code.loadConstant(id).loadConstant((ConstantDesc) holder).loadConstant(method.methodName().stringValue()).loadConstant(type.descriptorString())
            .loadConstant(type.parameterCount() + (receiver ? 1 : 0)).anewarray(ConstantDescs.CD_Object);
        int index = 0;
        if (receiver) {
            code.dup().loadConstant(index++).aload(0).aastore();
        }
        for (int i = 0; i < type.parameterCount(); i++) {
            ClassDesc parameter = type.parameterType(i);
            code.dup().loadConstant(index++).loadLocal(TypeKind.from(parameter), code.parameterSlot(i));
            if (parameter.isPrimitive()) {
                ClassDesc box = box(parameter);
                code.invokestatic(box, "valueOf", MethodTypeDesc.of(box, parameter));
            }
            code.aastore();
        }
        code.invokestatic(ClassDesc.of("ClassFileBody"), "run", MethodTypeDesc.of(ConstantDescs.CD_Object, ConstantDescs.CD_int, ConstantDescs.CD_Class,
            ConstantDescs.CD_String, ConstantDescs.CD_String, ConstantDescs.CD_Object.arrayType()));
        ClassDesc result = type.returnType();
        if (result.equals(ConstantDescs.CD_void)) {
            code.pop().return_();
        } else if (result.isPrimitive()) {
            code.checkcast(box(result)).invokevirtual(box(result), result.displayName() + "Value", MethodTypeDesc.of(result)).return_(TypeKind.from(result));
        } else {
            Set<String> types = new HashSet<>();
            type(result.descriptorString(), types);
            if (types.stream().allMatch(this::inside)) {
                code.checkcast(result);
            }
            code.areturn();
        }
    }

    private static ClassDesc box(ClassDesc primitive) {
        return switch (primitive.descriptorString().charAt(0)) {
            case 'Z' -> ConstantDescs.CD_Boolean;
            case 'B' -> ConstantDescs.CD_Byte;
            case 'S' -> ConstantDescs.CD_Short;
            case 'C' -> ConstantDescs.CD_Character;
            case 'I' -> ConstantDescs.CD_Integer;
            case 'J' -> ConstantDescs.CD_Long;
            case 'F' -> ConstantDescs.CD_Float;
            case 'D' -> ConstantDescs.CD_Double;
            default -> throw new IllegalArgumentException(primitive.descriptorString());
        };
    }

    /** Классы, которые называет код метода. Подписи тоже: анализ образа читает их у каждого вызова. */
    private static Set<String> types(MethodModel method) {
        Set<String> types = new HashSet<>();
        method.code().ifPresent(code -> code.forEach(element -> {
            switch (element) {
                case InvokeInstruction i -> {
                    name(i.owner().asInternalName(), types);
                    type(i.type().stringValue(), types);
                }
                case FieldInstruction i -> {
                    name(i.owner().asInternalName(), types);
                    type(i.type().stringValue(), types);
                }
                case InvokeDynamicInstruction i -> {
                    type(i.type().stringValue(), types);
                    constant(i.bootstrapMethod(), types);
                    i.bootstrapArgs().forEach(a -> constant(a, types));
                }
                case ConstantInstruction i -> constant(i.constantValue(), types);
                case NewObjectInstruction i -> name(i.className().asInternalName(), types);
                case NewReferenceArrayInstruction i -> name(i.componentType().asInternalName(), types);
                case NewMultiArrayInstruction i -> name(i.arrayType().asInternalName(), types);
                case TypeCheckInstruction i -> name(i.type().asInternalName(), types);
                case ExceptionCatch i -> i.catchType().ifPresent(t -> name(t.asInternalName(), types));
                default -> {
                }
            }
        }));
        return types;
    }

    private static void constant(ConstantDesc constant, Set<String> types) {
        switch (constant) {
            case ClassDesc c -> type(c.descriptorString(), types);
            case MethodTypeDesc t -> type(t.descriptorString(), types);
            case DirectMethodHandleDesc h -> {
                type(h.owner().descriptorString(), types);
                type(h.lookupDescriptor(), types);
            }
            case DynamicConstantDesc<?> d -> {
                type(d.constantType().descriptorString(), types);
                constant(d.bootstrapMethod(), types);
                d.bootstrapArgsList().forEach(a -> constant(a, types));
            }
            case null, default -> {
            }
        }
    }

    private static void name(String name, Set<String> types) {
        if (name.startsWith("[")) {
            type(name, types);
        } else {
            types.add(name);
        }
    }

    /** Имена из описания типа или метода. */
    private static void type(String descriptor, Set<String> types) {
        for (int at = descriptor.indexOf('L'); at >= 0; ) {
            int end = descriptor.indexOf(';', at);
            types.add(descriptor.substring(at + 1, end));
            at = descriptor.indexOf('L', end);
        }
    }

    /**
     * Методы и поля исполняемого файла, до которых дотягивается тело на границе. Анализ образа этого тела не видит,
     * поэтому без списка счёл бы поле никогда не записанным, а аргумент метода всегда равным null.
     */
    private void members(MethodModel method, Set<String> members) {
        method.code().orElseThrow().forEach(element -> {
            switch (element) {
                case InvokeInstruction i -> member("method", i.owner().asInternalName(), i.name().stringValue(), i.type().stringValue(), members);
                case FieldInstruction i -> member("field", i.owner().asInternalName(), i.name().stringValue(), i.type().stringValue(), members);
                case InvokeDynamicInstruction i -> i.bootstrapArgs().forEach(a -> {
                    if (a instanceof DirectMethodHandleDesc h && h.owner().isClassOrInterface()) {
                        String owner = h.owner().descriptorString();
                        member(h.lookupDescriptor().startsWith("(") ? "method" : "field", owner.substring(1, owner.length() - 1), h.methodName(), h.lookupDescriptor(), members);
                    }
                });
                default -> {
                }
            }
        });
    }

    private void member(String kind, String owner, String name, String type, Set<String> members) {
        if (homes.containsKey(owner) && inside(owner)) {
            members.add(kind + " " + owner.replace('/', '.') + " " + name + " " + type);
        }
    }
}
