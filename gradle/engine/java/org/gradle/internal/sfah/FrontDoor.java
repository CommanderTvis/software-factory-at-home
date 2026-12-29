package org.gradle.internal.sfah;

import org.gradle.api.internal.StartParameterInternal;
import org.gradle.api.internal.file.FileCollectionFactory;
import org.gradle.api.logging.LogLevel;
import org.gradle.api.logging.Logger;
import org.gradle.api.logging.Logging;
import org.gradle.api.logging.configuration.ConsoleOutput;
import org.gradle.cli.CommandLineArgumentException;
import org.gradle.cli.CommandLineParser;
import org.gradle.cli.ParsedCommandLine;
import org.gradle.configuration.GradleLauncherMetaData;
import org.gradle.initialization.layout.BuildLayoutFactory;
import org.gradle.internal.FileUtils;
import org.gradle.internal.classpath.ClassPath;
import org.gradle.internal.daemon.client.clientinput.DaemonClientInputForwarder;
import org.gradle.internal.daemon.clientinput.StdinHandler;
import org.gradle.internal.exceptions.ContextAwareException;
import org.gradle.internal.logging.console.DefaultUserInputReceiver;
import org.gradle.internal.logging.DefaultLoggingConfiguration;
import org.gradle.internal.logging.events.OutputEvent;
import org.gradle.internal.logging.sink.OutputEventRenderer;
import org.gradle.internal.service.ServiceRegistry;
import org.gradle.launcher.cli.BuildEnvironmentConfigurationConverter;
import org.gradle.launcher.cli.Parameters;
import org.gradle.launcher.daemon.configuration.DaemonParameters;
import org.gradle.launcher.daemon.context.DaemonCompatibilitySpec;
import org.gradle.launcher.daemon.context.DaemonContext;
import org.gradle.launcher.daemon.toolchain.DaemonJvmCriteria;
import org.gradle.launcher.daemon.protocol.Build;
import org.gradle.launcher.daemon.protocol.BuildStarted;
import org.gradle.launcher.daemon.protocol.CloseInput;
import org.gradle.launcher.daemon.protocol.DaemonUnavailable;
import org.gradle.launcher.daemon.protocol.Failure;
import org.gradle.launcher.daemon.protocol.ForwardInput;
import org.gradle.launcher.daemon.protocol.InputMessage;
import org.gradle.launcher.daemon.protocol.Result;
import org.gradle.launcher.daemon.protocol.UserResponse;
import org.gradle.launcher.daemon.server.Daemon;
import org.gradle.launcher.daemon.server.api.DaemonConnection;
import org.gradle.launcher.exec.BuildActionResult;
import org.gradle.launcher.exec.DefaultBuildActionParameters;
import org.gradle.tooling.internal.provider.action.ExecuteBuildAction;
import org.gradle.util.GradleVersion;

import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.lang.management.ManagementFactory;
import java.net.StandardProtocolFamily;
import java.net.UnixDomainSocketAddress;
import java.nio.channels.ServerSocketChannel;
import java.nio.channels.SocketChannel;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.Properties;
import java.util.UUID;
import java.util.concurrent.BlockingQueue;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.locks.ReentrantLock;
import java.util.function.UnaryOperator;

/**
 * Вход в демон для клиента без JVM. Клиент присылает папку, аргументы и окружение, а получает готовые байты вывода и код.
 * Разбирает аргументы и печатает вывод код самого Gradle, тот же, что в клиенте на JVM, поэтому сообщения совпадают по построению.
 * Сборки идут по одной в порядке прихода: следующая ждёт здесь и не заводит ещё один демон.
 * <p>
 * P — тот же запрос, но сборка уже прошла мимо входа, через клиента на JVM: её запись надо доказать.
 * Ответы: O и E — вывод, B — сборка началась, S — нужен stdin, X — код, J — это дело клиента на JVM (справка, версия, --stop,
 * ошибка в аргументах), N — этому демону сборка не подходит.
 */
public final class FrontDoor {
    private static final Logger LOGGER = Logging.getLogger(FrontDoor.class);
    /** В папке реестра демонов: начало пути сокета. Пишет клиент. Нет файла — нет и входа. */
    private static final String PLACE = "door";
    /** От этих переменных зависят кодировка и язык JVM, а они у демона постоянные. */
    private static final String[] LOCALE = {"LC_ALL", "LC_CTYPE", "LC_MESSAGES", "LANG"};

    private final Daemon daemon;
    private final File userHome;
    private final ServiceRegistry services;
    private final Properties properties = new Properties();
    private final Map<String, String> environment = new HashMap<>(System.getenv());
    private final ReentrantLock queue = new ReentrantLock(true);
    private final Prover prover;

    private FrontDoor(Daemon daemon, File userHome, ServiceRegistry services, Path registry) {
        this.daemon = daemon;
        this.userHome = userHome;
        this.services = services;
        this.prover = new Prover(queue, registry);
        properties.putAll(System.getProperties());
        // Свойства, с которыми запустили демон, принадлежат первой сборке. Каждая следующая пришлёт свои.
        for (String argument : ManagementFactory.getRuntimeMXBean().getInputArguments()) {
            if (argument.startsWith("-D")) {
                String name = argument.substring(2).split("=", 2)[0];
                // Образу его JDK назван параметром, а у JVM это свойство своё.
                if (!name.equals("java.home")) {
                    properties.remove(name);
                }
            }
        }
    }

    public static void open(Daemon daemon, File userHome, ServiceRegistry services) {
        Path registry = daemon.getDaemonContext().getDaemonRegistryDir().toPath();
        Path place = registry.resolve(PLACE);
        try {
            if (!Files.exists(place)) {
                return;
            }
            Path address = Path.of(Files.readString(place).trim() + ProcessHandle.current().pid() + ".sock");
            Files.deleteIfExists(address);
            ServerSocketChannel server = ServerSocketChannel.open(StandardProtocolFamily.UNIX);
            server.bind(UnixDomainSocketAddress.of(address));
            Runtime.getRuntime().addShutdownHook(new Thread(() -> address.toFile().delete()));
            Engine.start(registry.getParent(), userHome.getPath());
            FrontDoor door = new FrontDoor(daemon, userHome, services, registry);
            thread("sfah door", () -> door.accept(server));
            thread("sfah prover", door.prover::loop);
        } catch (IOException e) {
            // Без входа работает обычный клиент.
            LOGGER.warn("sfah: no front door at {}", place, e);
        }
    }

    /** Принимает один запрос прогрева для сборки AOT-кэша, загружает кэш настройки без выполнения задач и выходит. */
    public static void train(Daemon daemon, File userHome, ServiceRegistry services, String socketPath) {
        if ("mixed mode".equals(System.getProperty("java.vm.info"))) {
            System.setProperty("java.vm.info", "mixed mode, sharing");
        }
        endWithParent(socketPath);
        Path registry = daemon.getDaemonContext().getDaemonRegistryDir().toPath();
        Path address = Path.of(socketPath);
        Engine.start(registry.getParent(), userHome.getPath());
        FrontDoor door = new FrontDoor(daemon, userHome, services, registry);
        try {
            Files.deleteIfExists(address);
            try (ServerSocketChannel server = ServerSocketChannel.open(StandardProtocolFamily.UNIX)) {
                server.bind(UnixDomainSocketAddress.of(address));
                try (SocketChannel channel = server.accept(); Wire wire = new Wire(channel)) {
                    Wire.Frame frame = wire.read();
                    if (frame != null && frame.kind() == 'T') {
                        Engine.trainMode(true);
                        try {
                            door.new Visit(wire, frame.body(), UnaryOperator.identity(), null).run();
                        } finally {
                            Engine.trainMode(false);
                        }
                    }
                }
            }
        } catch (IOException | RuntimeException e) {
            LOGGER.info("sfah: training request failed", e);
        } finally {
            try {
                Files.deleteIfExists(address);
            } catch (IOException ignored) {
            }
        }
    }

    /** Прогрев нужен только демону, который его начал: без него эта JVM ждала бы запроса вечно. Номер процесса — в имени сокета. */
    private static void endWithParent(String socketPath) {
        String name = Path.of(socketPath).getFileName().toString();
        long parent = Long.parseLong(name.substring(name.lastIndexOf('t', name.length() - ".train".length() - 1) + 1, name.length() - ".train".length()));
        java.util.Optional<ProcessHandle> process = ProcessHandle.of(parent);
        if (process.isEmpty()) {
            Runtime.getRuntime().halt(1);
        }
        process.get().onExit().thenRun(() -> Runtime.getRuntime().halt(1));
    }

    private static void thread(String name, Runnable body) {
        Thread thread = new Thread(body, name);
        thread.setDaemon(true);
        thread.start();
    }

    private void accept(ServerSocketChannel server) {
        while (true) {
            try {
                SocketChannel channel = server.accept();
                thread("sfah client", () -> serve(channel));
            } catch (IOException e) {
                LOGGER.warn("sfah: the front door is closed", e);
                return;
            }
        }
    }

    private void serve(SocketChannel channel) {
        try (Wire wire = new Wire(channel)) {
            Wire.Frame frame = wire.read();
            if (frame != null && frame.kind() == 'R') {
                Visit visit = new Visit(wire, frame.body(), UnaryOperator.identity(), null);
                visit.run();
                prover.remember(frame.body());
                prove(visit, frame.body());
            } else if (frame != null && frame.kind() == 'P') {
                Visit visit = new Visit(wire, frame.body(), UnaryOperator.identity(), null);
                queue.lock();
                try {
                    visit.unproven = Engine.takeUnproven();
                } finally {
                    queue.unlock();
                }
                prover.remember(frame.body());
                prove(visit, frame.body());
            }
        } catch (IOException gone) {
            // Клиент ушёл.
        } catch (Throwable e) {
            LOGGER.warn("sfah: a request failed", e);
        }
    }

    private void prove(Visit visit, byte[] request) {
        // Запись могла остаться от сборки другого worktree, которая шла мимо входа: её запроса здесь нет.
        if (visit.unproven != null && visit.directory.toPath().startsWith(visit.unproven.root())) {
            prover.offer(visit.unproven, (silent, paths, probe) -> new Visit(silent, request, paths, probe).run());
        }
    }

    private final class Visit {
        private final Wire wire;
        private final String name;
        private final File directory;
        private final String java;
        private final long start;
        private final List<String> arguments = new ArrayList<>();
        private final ClientJvm client;
        private final Path probe;
        private Engine.Unproven unproven;

        /** @param probe папка для записи: сборка нужна только ради неё, задачи не выполняются. У клиента null. */
        Visit(Wire wire, byte[] body, UnaryOperator<String> paths, Path probe) {
            this.wire = wire;
            this.probe = probe;
            Wire.Strings request = new Wire.Strings(body, paths);
            name = request.next();
            directory = new File(request.next());
            java = request.next();
            start = Long.parseLong(request.next());
            for (int i = request.count(); i > 0; i--) {
                arguments.add(request.next());
            }
            Map<String, String> variables = new HashMap<>();
            for (int i = request.count(); i > 0; i--) {
                variables.put(request.next(), request.next());
            }
            Properties own = new Properties();
            own.putAll(properties);
            own.setProperty("user.dir", directory.getPath());
            own.setProperty("org.gradle.appname", name);
            for (int i = request.count(); i > 0; i--) {
                own.setProperty(request.next(), request.next());
            }
            client = new ClientJvm(own, variables);
        }

        void run() {
            for (String variable : LOCALE) {
                if (!Objects.equals(environment.get(variable), client.variable(variable))) {
                    wire.answer('N', "the locale is different");
                    return;
                }
            }
            Parameters parameters;
            Map<String, String> systemProperties;
            ClientJvm.enter(client);
            try {
                BuildEnvironmentConfigurationConverter converter = new BuildEnvironmentConfigurationConverter(
                    services.get(BuildLayoutFactory.class), services.get(FileCollectionFactory.class));
                CommandLineParser parser = new CommandLineParser();
                converter.configure(parser);
                ParsedCommandLine line = parser.parse(arguments);
                parameters = converter.convertParameters(line, FileUtils.canonicalize(directory));
                systemProperties = parameters.getDaemonParameters().getEffectiveSystemProperties();
            } catch (CommandLineArgumentException e) {
                wire.answer('J', "the arguments");
                return;
            } finally {
                ClientJvm.leave();
            }

            String reason = forJvmClient(parameters);
            if (reason != null) {
                wire.answer('J', reason);
                return;
            }
            reason = unsuitable(parameters);
            if (reason != null) {
                wire.answer('N', reason);
                return;
            }
            build(parameters, systemProperties);
        }

        /** Что умеет только клиент на JVM. */
        private String forJvmClient(Parameters parameters) {
            StartParameterInternal start = parameters.getStartParameter();
            DaemonParameters daemon = parameters.getDaemonParameters();
            if (daemon.isStop() || daemon.isStatus() || daemon.isForeground() || !daemon.isEnabled()) {
                return "not a build in a daemon";
            }
            if (start.isContinuous()) {
                return "a continuous build";
            }
            if (start.getLogLevel() == LogLevel.DEBUG) {
                return "the debug log";
            }
            if (start.getConsoleOutput() != ConsoleOutput.Plain && start.getConsoleOutput() != ConsoleOutput.Auto) {
                return "a rich console";
            }
            // Приветствие печатается один раз на версию, и печатает его клиент.
            Map<String, String> options = parameters.getProperties().getProperties();
            boolean welcome = !"never".equals(options.get("org.gradle.welcome"))
                && !"false".equals(client.value("org.gradle.internal.launcher.welcomeMessageEnabled"))
                && start.getLogLevel().compareTo(LogLevel.LIFECYCLE) <= 0;
            File greeted = new File(daemon.getGradleUserHomeDir(), "notifications/" + GradleVersion.current().getVersion() + "/release-features.rendered");
            return welcome && !greeted.exists() ? "the welcome message" : null;
        }

        /** Подошёл бы этот демон стоковому клиенту. */
        private String unsuitable(Parameters parameters) {
            DaemonParameters wanted = parameters.getDaemonParameters();
            DaemonContext context = daemon.getDaemonContext();
            if (!userHome.equals(wanted.getGradleUserHomeDir())) {
                return "the Gradle user home is different";
            }
            // Без явного выбора демону нужна Java клиента, а разбирал аргументы демон.
            if (wanted.getRequestedJvmCriteria() instanceof DaemonJvmCriteria.LauncherJvm && !new File(java).equals(context.getJavaHome())) {
                return "Java is different";
            }
            return new DaemonCompatibilitySpec(Criteria.wanted(wanted, services)).whyUnsatisfied(context);
        }

        private void build(Parameters parameters, Map<String, String> systemProperties) {
            StartParameterInternal startParameter = parameters.getStartParameter();
            if (Engine.isTraining() && !Boolean.TRUE.equals(startParameter.getConfigurationCache().get())) {
                wire.answer('X', "0");
                return;
            }
            DaemonParameters daemonParameters = parameters.getDaemonParameters();
            if (daemonParameters.getRequestedJvmCriteria() instanceof DaemonJvmCriteria.Spec) {
                Criteria.configured(startParameter);
            }
            DefaultUserInputReceiver input = new DefaultUserInputReceiver();
            OutputEventRenderer renderer = Printer.of(input, userHome);
            input.attachConsole(renderer);
            renderer.configure(startParameter.getLogLevel());
            renderer.attachConsole(wire.stream('O'), wire.stream('E'), ConsoleOutput.Plain);

            Connection connection = new Connection(wire, renderer, input);
            thread("sfah input", connection::listen);
            Build build = new Build(UUID.randomUUID(), new byte[0], new ExecuteBuildAction(startParameter), new GradleLauncherMetaData(name), start, false,
                new DefaultBuildActionParameters(systemProperties, daemonParameters.getEnvironmentVariables(), directory, startParameter.getLogLevel(), true, ClassPath.EMPTY));
            queue.lock();
            Engine.probeInto(probe);
            try {
                while (true) {
                    if (connection.gone) {
                        return;
                    }
                    connection.unavailable = null;
                    try {
                        daemon.getCommandExecuter().executeCommand(connection, build, daemon.getDaemonContext(), daemon.getStateCoordinator());
                    } catch (Throwable e) {
                        connection.completed(new Failure(e));
                    }
                    String reason = connection.unavailable;
                    if (reason == null) {
                        break;
                    }
                    // Демон занят сборкой, которая пришла не через этот вход. Если он уходит, сборке нужен другой.
                    if (!reason.contains("currently executing")) {
                        wire.answer('N', reason);
                        return;
                    }
                    Thread.sleep(20);
                }
            } catch (InterruptedException e) {
                wire.answer('N', "interrupted");
                return;
            } finally {
                Engine.probeInto(null);
                unproven = Engine.takeUnproven();
                queue.unlock();
                Spares.finished(queue);
            }
            connection.finishInput();

            boolean failed = true;
            Result<?> result = connection.result;
            if (result instanceof Failure failure) {
                DefaultLoggingConfiguration logging = new DefaultLoggingConfiguration();
                logging.setLogLevel(startParameter.getLogLevel());
                logging.setShowStacktrace(startParameter.getShowStacktrace());
                Throwable error = failure.getValue();
                Failures.of(renderer, logging, name)
                    .execute(error instanceof org.gradle.api.GradleException ? new ContextAwareException(error) : error);
            } else if (result != null) {
                failed = ((BuildActionResult) result.getValue()).hasFailure();
            }
            renderer.flush();
            renderer.restore(Printer.of(input, userHome).snapshot());
            wire.answer('X', failed ? "1" : "0");
        }
    }

    /** Соединение для кода демона: события печатаются здесь же, без сериализации и сети. */
    private static final class Connection implements DaemonConnection {
        private final Wire wire;
        private final OutputEventRenderer renderer;
        private final DaemonClientInputForwarder forwarder;
        private final BlockingQueue<byte[]> stdin = new LinkedBlockingQueue<>();
        private StdinHandler handler;
        private Runnable onDisconnect;
        private volatile boolean gone;
        private volatile String unavailable;
        private volatile Result<?> result;

        Connection(Wire wire, OutputEventRenderer renderer, DefaultUserInputReceiver input) {
            this.wire = wire;
            this.renderer = renderer;
            forwarder = new DaemonClientInputForwarder(new Stdin(), this::input, input);
        }

        /** Читает клиента до конца. Конец связи посреди сборки отменяет её, как у стокового демона. */
        void listen() {
            Wire.Frame frame;
            while ((frame = wire.read()) != null) {
                if (frame.kind() == 'I') {
                    stdin.add(frame.body());
                }
            }
            stdin.add(new byte[0]);
            Runnable disconnect;
            synchronized (this) {
                gone = true;
                disconnect = onDisconnect;
            }
            if (disconnect != null) {
                disconnect.run();
            }
        }

        private synchronized void input(InputMessage message) {
            if (handler == null) {
                return;
            }
            if (message instanceof ForwardInput text) {
                handler.onInput(text);
            } else if (message instanceof UserResponse response) {
                handler.onUserResponse(response);
            } else if (message instanceof CloseInput) {
                handler.onEndOfInput();
            }
        }

        void finishInput() {
            forwarder.stop();
        }

        @Override
        public synchronized void onStdin(StdinHandler handler) {
            this.handler = handler;
        }

        @Override
        public void onDisconnect(Runnable handler) {
            boolean now;
            synchronized (this) {
                onDisconnect = handler;
                now = gone;
            }
            if (now && handler != null) {
                handler.run();
            }
        }

        @Override
        public void onCancel(Runnable handler) {
            // Отдельной просьбы отменить нет: клиент просто уходит.
        }

        @Override
        public void daemonUnavailable(DaemonUnavailable unavailable) {
            this.unavailable = unavailable.getReason();
        }

        @Override
        public void buildStarted(BuildStarted buildStarted) {
            wire.answer('B', "");
        }

        @Override
        public void logEvent(OutputEvent event) {
            renderer.onOutput(event);
        }

        @Override
        public void event(Object event) {
            // Их слушает только Tooling API.
        }

        @Override
        public void completed(Result result) {
            this.result = result;
        }

        @Override
        public Object receive(long timeout, TimeUnit units) {
            return null;
        }

        @Override
        public void stop() {
        }

        /** stdin клиента. Читается, только когда сборка его просит: иначе клиент съел бы чужой ввод. */
        private final class Stdin extends InputStream {
            private byte[] chunk = new byte[0];
            private int position;
            private boolean ended;

            @Override
            public int read() {
                byte[] one = new byte[1];
                return read(one, 0, 1) < 0 ? -1 : one[0] & 0xff;
            }

            @Override
            public int read(byte[] target, int offset, int length) {
                if (position == chunk.length && !ended) {
                    wire.answer('S', "");
                    try {
                        chunk = stdin.take();
                    } catch (InterruptedException e) {
                        chunk = new byte[0];
                    }
                    position = 0;
                    ended = chunk.length == 0;
                }
                if (ended) {
                    return -1;
                }
                int count = Math.min(length, chunk.length - position);
                System.arraycopy(chunk, position, target, offset, count);
                position += count;
                return count;
            }

            @Override
            public int available() {
                return chunk.length - position;
            }
        }
    }
}
