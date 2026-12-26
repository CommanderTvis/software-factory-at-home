package sfah.kotlin;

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
import java.util.EnumSet;
import java.util.LinkedHashMap;
import java.util.Map;

/**
 * Воркер Kotlin: {@code --pipe сокет --cache папка --script plan.init.gradle [--cores 4] [--fault имя] [--stay да]}.
 * Говорит на том же протоколе, что и воркер Roslyn, и так же заканчивает работу, когда закрывается stdin.
 */
final class Main {
    public static void main(String[] args) throws Exception {
        var options = new LinkedHashMap<String, String>();
        var faults = EnumSet.noneOf(Checks.Fault.class);
        for (var i = 0; i + 1 < args.length; i += 2)
            if (args[i].equals("--fault"))
                faults.add(Checks.Fault.valueOf(args[i + 1].toUpperCase(java.util.Locale.ROOT)));
            else
                options.put(args[i], args[i + 1]);
        var cache = Path.of(options.get("--cache"));
        // Состояния прошлого запуска прототип не подхватывает.
        if (Files.exists(cache.resolve("states")))
            Projects.delete(cache.resolve("states"));
        var cores = Integer.parseInt(options.getOrDefault("--cores", Integer.toString(Runtime.getRuntime().availableProcessors())));
        var checks = new Checks(cache, Path.of(options.get("--script")), cores, faults);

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
            while (System.in.read() >= 0) {
                // Демон держит stdin открытым, пока жив.
            }
        }
        System.exit(0);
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
            try {
                response = dispatch(request, checks);
            } catch (Plan.Unsupported | Compiler.Broken reason) {
                response = Map.of("exitCode", 1, "error", reason.getMessage());
            } catch (Throwable error) {
                var trace = new StringWriter();
                error.printStackTrace(new PrintWriter(trace));
                response = Map.of("exitCode", 1, "error", trace.toString());
            }
            Frame.write(Channels.newOutputStream(connection), response);
            if ("shutdown".equals(request.get("op")))
                System.exit(0);
        } catch (IOException gone) {
            // Клиент отключился, отвечать некому.
        }
    }

    private static Map<String, Object> dispatch(Map<String, Object> request, Checks checks) throws Exception {
        return switch ((String) request.get("op")) {
            case "check" -> checks.check(Path.of((String) request.get("root")), Json.strings(request.get("args")), (String) request.get("javaHome"),
                Boolean.TRUE.equals(request.get("verbose")));
            case "stats" -> Map.of("exitCode", 0, "stats", checks.stats());
            case "collect" -> {
                System.gc();
                yield Map.of("exitCode", 0);
            }
            case "shutdown" -> Map.of("exitCode", 0);
            default -> Map.of("exitCode", 1, "error", "неизвестная операция " + request.get("op"));
        };
    }
}
