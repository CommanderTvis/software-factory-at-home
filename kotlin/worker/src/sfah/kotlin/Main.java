package sfah.kotlin;

import java.io.File;
import java.io.IOException;
import java.io.PrintWriter;
import java.io.StringWriter;
import java.net.StandardProtocolFamily;
import java.net.UnixDomainSocketAddress;
import java.nio.channels.Channels;
import java.nio.channels.ServerSocketChannel;
import java.nio.channels.SocketChannel;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.EnumSet;
import java.util.LinkedHashMap;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;

/**
 * Воркер Kotlin: {@code --pipe сокет --cache папка --script файл... [--cores 4] [--parallel 0] [--disk байты] [--fault имя] [--stay да]}.
 * Говорит на том же протоколе, что и воркер Roslyn, и так же заканчивает работу, когда закрывается stdin.
 * Незнакомые параметры пропускает: их передаёт демон всем воркерам.
 */
final class Main {
    private static final Map<String, Call> CALLS = new ConcurrentHashMap<>();

    public static void main(String[] args) throws Exception {
        var options = new LinkedHashMap<String, String>();
        var scripts = new ArrayList<Path>();
        var faults = EnumSet.noneOf(Checks.Fault.class);
        // Свойством ошибку можно внести и в воркер, который запускает демон.
        if (System.getProperty("sfah.fault") instanceof String fault)
            faults.add(Checks.Fault.valueOf(fault.toUpperCase(Locale.ROOT)));
        for (var i = 0; i + 1 < args.length; i += 2)
            switch (args[i]) {
                case "--fault" -> faults.add(Checks.Fault.valueOf(args[i + 1].toUpperCase(Locale.ROOT)));
                case "--script" -> scripts.add(Path.of(args[i + 1]));
                default -> options.put(args[i], args[i + 1]);
            }
        var cache = Files.createDirectories(Path.of(options.get("--cache")).resolve("kotlin"));
        var cores = Integer.parseInt(options.getOrDefault("--cores", Integer.toString(Runtime.getRuntime().availableProcessors())));
        var parallel = Integer.parseInt(options.getOrDefault("--parallel", "0"));
        Turn.places(parallel > 0 ? parallel : cores, parallel > 0);
        var checks = new Checks(cache, format(), scripts, Long.parseLong(options.getOrDefault("--disk", Long.toString(8L << 30))), cores, faults);

        var pipe = Path.of(options.get("--pipe"));
        Files.deleteIfExists(pipe);
        try (var server = ServerSocketChannel.open(StandardProtocolFamily.UNIX)) {
            server.bind(UnixDomainSocketAddress.of(pipe));
            Files.setPosixFilePermissions(pipe, java.nio.file.attribute.PosixFilePermissions.fromString("rw-------"));
            Thread.ofPlatform().daemon().name("accept").start(() -> accept(server, checks));
            if (options.containsKey("--stay")) {
                // Для ручной проверки: воркер переживает запустившую его команду и не держит её вывод.
                System.out.close();
                System.err.close();
                Thread.currentThread().join();
            }
            // Демон держит stdin открытым, пока жив, и присылает сюда долю ядер.
            for (int share; (share = System.in.read()) >= 0; )
                Turn.places(share, false);
        }
        System.exit(0);
    }

    /** Хеш самой программы: сохранённое другой версией не читается. */
    private static String format() throws IOException {
        var parts = new ArrayList<String>();
        for (var entry : System.getProperty("java.class.path").split(File.pathSeparator))
            try (var files = Files.walk(Path.of(entry))) {
                for (var file : files.filter(Files::isRegularFile).sorted().toList())
                    parts.add(Hashes.bytes(Files.readAllBytes(file)));
            }
        return Hashes.of(parts);
    }

    private static void accept(ServerSocketChannel server, Checks checks) {
        try {
            while (true) {
                var connection = server.accept();
                Thread.ofPlatform().daemon().name("request").start(() -> handle(connection, checks));
            }
        } catch (IOException closed) {
            // Воркер останавливается.
        }
    }

    private static void handle(SocketChannel connection, Checks checks) {
        try (connection) {
            var request = Frame.read(Channels.newInputStream(connection));
            if (request == null)
                return;
            Map<String, Object> response;
            var call = new Call(environment(request), Boolean.TRUE.equals(request.get("noCache")), Boolean.TRUE.equals(request.get("hasty")));
            var id = request.get("id") instanceof String given && !given.isEmpty() && !"cancel".equals(request.get("op")) ? given : null;
            if (id != null)
                CALLS.put(id, call);
            try {
                call.enter();
                response = dispatch(request, checks);
            } catch (Call.Cancelled | Plan.Unsupported | Compiler.Broken | Projects.Failed reason) {
                response = Map.of("exitCode", 1, "error", reason.getMessage());
            } catch (Throwable error) {
                var trace = new StringWriter();
                error.printStackTrace(new PrintWriter(trace));
                response = Map.of("exitCode", 1, "error", trace.toString());
            } finally {
                if (id != null)
                    CALLS.remove(id);
            }
            Frame.write(Channels.newOutputStream(connection), response);
            if ("shutdown".equals(request.get("op")))
                System.exit(0);
        } catch (IOException gone) {
            // Клиент отключился, отвечать некому.
        }
    }

    /** Окружение клиента, а если он его не прислал — своё. */
    private static Map<String, String> environment(Map<String, Object> request) {
        var result = new LinkedHashMap<String, String>();
        if (request.get("env") instanceof Map<?, ?> given && !given.isEmpty())
            given.forEach((name, value) -> result.put((String) name, (String) value));
        else
            result.putAll(System.getenv());
        if (request.get("javaHome") instanceof String home && !home.isEmpty())
            result.put("JAVA_HOME", home);
        return result;
    }

    private static Map<String, Object> dispatch(Map<String, Object> request, Checks checks) throws Exception {
        return switch ((String) request.get("op")) {
            // root у демона — worktree, а сборка Gradle может занимать только его часть.
            case "check" -> checks.check(Path.of((String) (request.get("target") instanceof String target && !target.isEmpty() ? target : request.get("root"))),
                Json.strings(request.get("args")), Boolean.TRUE.equals(request.get("verbose")));
            case "cancel" -> {
                // Запрос с таким номером мог уже закончиться.
                if (CALLS.get(String.valueOf(request.get("id"))) instanceof Call call)
                    call.cancel();
                yield Map.of("exitCode", 0);
            }
            case "stats" -> Map.of("exitCode", 0, "stats", checks.stats());
            case "trim", "collect" -> {
                System.gc();
                yield Map.of("exitCode", 0, "stats", checks.stats());
            }
            case "shed" -> {
                checks.shed();
                yield Map.of("exitCode", 0, "stats", checks.stats());
            }
            case "shutdown" -> Map.of("exitCode", 0);
            default -> Map.of("exitCode", 1, "error", "unknown operation " + request.get("op"));
        };
    }
}
