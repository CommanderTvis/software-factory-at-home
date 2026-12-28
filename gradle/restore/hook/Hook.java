import java.io.ByteArrayOutputStream;
import java.io.EOFException;
import java.io.File;
import java.io.FileInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.lang.reflect.Constructor;
import java.lang.reflect.Field;
import java.lang.reflect.InvocationHandler;
import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;
import java.lang.reflect.Proxy;
import java.net.InetSocketAddress;
import java.net.ProxySelector;
import java.net.StandardProtocolFamily;
import java.net.URI;
import java.net.UnixDomainSocketAddress;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.channels.SocketChannel;
import java.nio.charset.StandardCharsets;
import java.security.KeyStore;
import java.security.MessageDigest;
import java.security.cert.X509Certificate;
import java.time.ZonedDateTime;
import java.time.format.DateTimeFormatter;
import java.util.ArrayList;
import java.util.Base64;
import java.util.Collection;
import java.util.Collections;
import java.util.Date;
import java.util.HashMap;
import java.util.HashSet;
import java.util.HexFormat;
import java.util.IdentityHashMap;
import java.util.List;
import java.util.Map;
import java.util.Queue;
import java.util.Set;
import java.util.UUID;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ConcurrentLinkedQueue;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.TimeUnit;
import java.util.function.Consumer;
import javax.net.ssl.TrustManager;
import javax.net.ssl.TrustManagerFactory;
import javax.net.ssl.X509TrustManager;

/**
 * Отдаёт запросы Gradle к репозиториям демону sfah. Версии, правила, блокировки и проверки остаются в Gradle:
 * подменён только загрузчик под ними. На всё, что демон не берёт, отвечает прежний загрузчик.
 *
 * Классы Gradle достаются отражением: у версий Gradle разные сигнатуры, а сборка этого файла не требует Gradle.
 * Если чего-то не нашлось, подмена не ставится вовсе.
 */
public final class Hook {
    private static final long IDLE = TimeUnit.SECONDS.toNanos(10);
    private static final long STUCK = TimeUnit.MINUTES.toNanos(15);

    private final Gradle types;
    private final String program;
    private final String agent;
    private final Consumer<String> log;
    private final String build = UUID.randomUUID().toString();
    private final List<Line> lines = new ArrayList<>();
    private final Map<String, String[]> proxies = new ConcurrentHashMap<>();
    private String endpoint;
    private Trust trust;
    private boolean closing;
    /** Причина, по которой до конца сборки всё делает прежний загрузчик. */
    private volatile String broken;
    /** null, если заранее назвать имена этой версии Gradle нельзя: тогда демон отвечает только на вопросы. */
    private Plans plans;

    private Hook(Gradle types, String program, String agent, Consumer<String> log) {
        this.types = types;
        this.program = program;
        this.agent = agent;
        this.log = log;
    }

    /** Вызывается из init-скрипта до настроек сборки, поэтому действует и на плагины. */
    @SuppressWarnings("unchecked")
    public static void install(Object transports, Object listeners, String program, String version, Consumer<String> log) throws ReflectiveOperationException {
        Gradle types = new Gradle(transports.getClass().getClassLoader());
        String system = System.getProperty("os.name") + ";" + System.getProperty("os.version") + ";" + System.getProperty("os.arch");
        Hook hook = new Hook(types, program, "Gradle/" + version + " (" + system + ")", log);
        Field field = transports.getClass().getDeclaredField("registeredProtocols");
        field.setAccessible(true);
        List<Object> factories = (List<Object>) field.get(transports);
        // `sfah maven on` и движок подключают одно и то же: второй раз незачем.
        for (Object factory : factories)
            if (Proxy.isProxyClass(factory.getClass()))
                return;
        for (int i = 0; i < factories.size(); i++) {
            Object factory = factories.get(i);
            if (((Collection<?>) types.protocols.invoke(factory)).contains("https"))
                factories.set(i, hook.factory(factory));
        }
        try {
            Plans plans = hook.new Plans(transports.getClass().getClassLoader());
            plans.listen(listeners);
            hook.plans = plans;
        } catch (ReflectiveOperationException | LinkageError other) {
            // Без имён заранее всё работает, только медленнее.
        }
    }

    private Object factory(Object original) {
        return proxy(types.factory, (self, method, args) -> {
            Object result = call(original, method, args);
            return method.getName().equals("createResourceConnector") ? connector(result, args[0]) : result;
        });
    }

    private Object connector(Object original, Object specification) {
        return proxy(types.connector, (self, method, args) -> {
            boolean reads = method.getName().equals("withContent") && args.length == 3 && types.action.isInstance(args[2]);
            if (broken != null || !(reads || method.getName().equals("getMetaData")))
                return call(original, method, args);
            URI uri = (URI) types.uri.invoke(args[0]);
            List<String> answer = ask(reads ? "get" : "head", uri, (Boolean) args[1], specification);
            if (answer == null || answer.get(0).equals("pass"))
                return call(original, method, args);
            if (answer.get(0).equals("missing"))
                return null;
            Object metadata = metadata(uri, answer);
            if (!reads)
                return metadata;
            InputStream file;
            try {
                file = new FileInputStream(answer.get(1));
            } catch (IOException error) {
                return call(original, method, args);
            }
            try (file) {
                return call(args[2], types.execute, new Object[] {file, metadata});
            } catch (IOException error) {
                throw (Throwable) types.failed.invoke(null, uri, error);
            }
        });
    }

    /** Ответ демона или null, если ответить он не смог. */
    private List<String> ask(String operation, URI uri, boolean revalidate, Object specification) {
        if (plans != null) {
            plans.send();
            plans.ensureAnswering();
        }
        String[] access = new String[5];
        String found;
        try {
            found = access(uri, (Collection<?>) types.authentications.invoke(specification), access);
        } catch (ReflectiveOperationException | RuntimeException error) {
            found = "settings of the repository";
        }
        String reason = found;
        List<String> request = reason != null
            ? List.of("note", reason)
            : List.of(operation, uri.toString(), revalidate ? "1" : "0", access[0], access[1], access[2], access[3], access[4]);
        // Демона могли остановить посреди сборки: второй раз запустится новый.
        for (int attempt = 1; ; attempt++) {
            Line line = null;
            try {
                line = take();
                List<String> answer = line.ask(request);
                give(line);
                return reason != null ? null : answer;
            } catch (IOException | RuntimeException error) {
                if (line != null)
                    line.close();
                synchronized (this) {
                    endpoint = null;
                    // Соединения со старым демоном больше ни на что не годны.
                    lines.removeIf(it -> !it.busy && it.close());
                }
                if (attempt == 2) {
                    if (broken == null) {
                        // Текст ошибки может нести адрес, поэтому наружу идёт только её вид.
                        broken = error.getClass().getSimpleName();
                        log.accept("sfah: the daemon does not answer (" + broken + "), Gradle downloads the dependencies itself");
                    }
                    return null;
                }
            }
        }
    }

    /** Как ходить к репозиторию: прокси, его пароль, заголовок входа, значение, слать ли сразу. Возвращает причину, если демон так не умеет. */
    private String access(URI uri, Collection<?> authentications, String[] access) throws ReflectiveOperationException {
        if (uri.getRawUserInfo() != null)
            return "password in the address";
        if (System.getProperty("javax.net.ssl.keyStore") != null)
            return "client certificate";
        String[] secret = {"", "", ""};
        String reason = secret(authentications, secret);
        if (reason != null)
            return reason;
        String[] proxy = proxies.computeIfAbsent(uri.getScheme() + "://" + uri.getRawAuthority(), it -> proxy(uri));
        if (proxy.length == 1)
            return proxy[0];
        System.arraycopy(proxy, 0, access, 0, 2);
        System.arraycopy(secret, 0, access, 2, 3);
        return null;
    }

    /** Пароль репозитория: заголовок, значение, слать ли сразу. Возвращает причину, если такой вход демон не умеет. */
    private String secret(Collection<?> authentications, String[] secret) throws ReflectiveOperationException {
        if (authentications.isEmpty())
            return null;
        if (authentications.size() > 1)
            return "several logins";
        Object authentication = authentications.iterator().next();
        String type = ((Class<?>) types.type.invoke(authentication)).getSimpleName();
        Object credentials = types.credentials.invoke(authentication);
        if (types.password.isInstance(credentials) && (type.equals("BasicAuthentication") || type.equals("Authentication"))) {
            String user = (String) types.password.getMethod("getUsername").invoke(credentials);
            String password = (String) types.password.getMethod("getPassword").invoke(credentials);
            // Имя с доменом означает NTLM.
            if (user == null || password == null || user.contains("\\") || user.contains("/"))
                return "login of another kind";
            secret[0] = "Authorization";
            secret[1] = basic(user, password);
            secret[2] = type.equals("BasicAuthentication") ? "1" : "0";
            return null;
        }
        if (types.header != null && types.header.isInstance(credentials) && type.equals("HttpHeaderAuthentication")) {
            secret[0] = (String) types.header.getMethod("getName").invoke(credentials);
            secret[1] = (String) types.header.getMethod("getValue").invoke(credentials);
            secret[2] = "1";
            return secret[0] == null || secret[1] == null ? "login of another kind" : null;
        }
        return "login of another kind";
    }

    private static String basic(String user, String password) {
        return "Basic " + Base64.getEncoder().encodeToString((user + ":" + password).getBytes(StandardCharsets.UTF_8));
    }

    /** Прокси выбирает сама Java: у неё свои исключения и системные настройки. Одна строка в ответе — причина отказа. */
    private static String[] proxy(URI uri) {
        ProxySelector selector = ProxySelector.getDefault();
        java.net.Proxy proxy = selector == null ? java.net.Proxy.NO_PROXY : selector.select(uri).get(0);
        if (proxy.type() == java.net.Proxy.Type.DIRECT)
            return new String[] {"", ""};
        if (proxy.type() != java.net.Proxy.Type.HTTP || !(proxy.address() instanceof InetSocketAddress))
            return new String[] {"proxy of another kind"};
        InetSocketAddress address = (InetSocketAddress) proxy.address();
        String user = System.getProperty(uri.getScheme() + ".proxyUser");
        String password = System.getProperty(uri.getScheme() + ".proxyPassword");
        if (user != null && (user.contains("\\") || user.contains("/")))
            return new String[] {"proxy of another kind"};
        String secret = user == null || user.isEmpty() ? "" : basic(user, password == null ? "" : password);
        return new String[] {"http://" + address.getHostString() + ":" + address.getPort(), secret};
    }

    /** Описание файла такое же, какое Gradle составил бы по заголовкам ответа. */
    private Object metadata(URI uri, List<String> answer) throws Throwable {
        String etag = empty(answer.get(4));
        String sha1 = empty(answer.get(7));
        if (sha1 == null && etag != null && etag.startsWith("{SHA1{"))
            sha1 = etag.substring(6, etag.length() - 2);
        Date modified = new Date(0);
        try {
            if (!answer.get(2).isEmpty())
                modified = Date.from(ZonedDateTime.parse(answer.get(2), DateTimeFormatter.RFC_1123_DATE_TIME).toInstant());
        } catch (RuntimeException ignored) {
            // Как и Gradle: непонятная дата — всё равно что никакой.
        }
        long length;
        try {
            length = Long.parseLong(answer.get(5));
        } catch (NumberFormatException ignored) {
            length = -1;
        }
        String name = answer.get(8);
        String disposition = answer.get(6);
        if (!disposition.isEmpty()) {
            name = null;
            int start = disposition.indexOf("filename=");
            if (start > 0) {
                int end = disposition.indexOf(';', start);
                name = disposition.substring(start + 9, end < 0 ? disposition.length() : end);
                if (name.length() > 1 && name.startsWith("\"") && name.endsWith("\""))
                    name = name.substring(1, name.length() - 1);
            }
        }
        Object hash = sha1 == null ? null : types.hash.invoke(null, sha1);
        List<Object> values = new ArrayList<>(List.of(uri, modified, length));
        values.add(empty(answer.get(3)));
        values.add(etag);
        values.add(hash);
        values.add(name);
        values.add(false);
        return types.metadata.newInstance(values.subList(0, types.metadata.getParameterCount()).toArray());
    }

    private static String empty(String text) {
        return text.isEmpty() ? null : text;
    }

    // Имена заранее

    /** Одна конфигурация, которую Gradle сейчас начнёт разрешать. */
    private record Plan(Object incoming, Object resolver, List<Object> repositories, List<String> dependencies, List<String> constraints) {
    }

    /**
     * Называет демону зависимости конфигурации раньше, чем Gradle дойдёт до них по одной.
     *
     * Закрытое имя не должно попасть в репозиторий, от которого его закрывает сама сборка. Поэтому имена уходят только тогда,
     * когда фильтры всех репозиториев уже заданы (заперты или сборка перешла к выполнению задач после настройки всех проектов),
     * а куда их можно слать, решают эти же фильтры: демон спрашивает о каждом имени, и отвечает код Gradle.
     */
    private final class Plans {
        private final Class<?> repository, maven, external, projectDep;
        private final Field locked, resolver;
        private final Method descriptor, repositories, filter, asMutableCopy, toContentFilter, execute, url, sources, pom, authentications, module, component;
        private final Method projectDepProject, projectDepPath, projectDepTarget;
        private final Method depGroup, depName, depVersion, modAttrs, modArtifacts, artClassifier, artExtension;
        private final Method conGroup, conName, conVersion;
        private final Method confCanBeResolved, confCanBeConsumed, confName, confAllDeps, confAllConstraints;
        private final Method projRoot, projConfs, projFindProject, confsFindByName;
        private final Method[] conditions;
        private final Class<?> details, listener, buildListener, graphListener, internal;
        private final Object open;
        private final Queue<Plan> waiting = new ConcurrentLinkedQueue<>();
        /** Корневые проекты сборок (основной и включённых): по ним ищутся проектные зависимости. */
        private final Set<Object> roots = Collections.newSetFromMap(new ConcurrentHashMap<>());
        /** Конфигурации, уже отданные демону в graphPopulated: beforeResolve их не обходит повторно. */
        private final Set<Object> plannedConfs = Collections.synchronizedSet(Collections.newSetFromMap(new IdentityHashMap<>()));
        /** Проекты, чьи экспортируемые зависимости уже отданы в этот набор репозиториев. */
        private final Map<Integer, Set<Object>> sentProjects = new HashMap<>();
        /** Номер набора репозиториев: одинаковые наборы у разных проектов — один набор. */
        private final Map<List<Object>, Integer> numbers = new HashMap<>();
        /** Фильтры наборов по номеру. */
        private final List<List<Object>> filters = new CopyOnWriteArrayList<>();
        /** Уже отправленные зависимости и ограничения по номеру набора, чтобы не слать BOM сотни раз. */
        private final Map<Integer, Set<String>> sentDeps = new HashMap<>();
        private final Map<Integer, Set<String>> sentConstraints = new HashMap<>();
        private volatile boolean hasFiltered;
        private boolean answering;

        Plans(ClassLoader loader) throws ReflectiveOperationException {
            String artifacts = "org.gradle.api.internal.artifacts.";
            repository = loader.loadClass(artifacts + "repositories.AbstractArtifactRepository");
            maven = loader.loadClass(artifacts + "repositories.DefaultMavenArtifactRepository");
            external = loader.loadClass("org.gradle.api.artifacts.ExternalModuleDependency");
            projectDep = loader.loadClass("org.gradle.api.artifacts.ProjectDependency");
            descriptor = descriptor();
            Class<?> contentDescriptor = loader.loadClass(artifacts + "repositories.DefaultRepositoryContentDescriptor");
            locked = opened(contentDescriptor.getDeclaredField("locked"));
            asMutableCopy = optionalMethod(contentDescriptor, "asMutableCopy");
            toContentFilter = optionalMethod(contentDescriptor, "toContentFilter");
            resolver = opened(loader.loadClass(artifacts + "configurations.DefaultConfiguration").getDeclaredField("resolver"));
            repositories = loader.loadClass(artifacts + "ConfigurationResolver").getMethod("getAllRepositories");
            Class<?> filtering = loader.loadClass(artifacts + "repositories.ContentFilteringRepository");
            filter = filtering.getMethod("getContentFilter");
            conditions = new Method[] {filtering.getMethod("getIncludedConfigurations"), filtering.getMethod("getExcludedConfigurations"), filtering.getMethod("getRequiredAttributes")};
            execute = loader.loadClass("org.gradle.api.Action").getMethod("execute", Object.class);
            open = loader.loadClass("org.gradle.internal.Actions").getMethod("doNothing").invoke(null);
            Class<?> mavenApi = loader.loadClass("org.gradle.api.artifacts.repositories.MavenArtifactRepository");
            url = mavenApi.getMethod("getUrl");
            sources = mavenApi.getMethod("getMetadataSources");
            pom = sources.getReturnType().getMethod("isMavenPomEnabled");
            authentications = maven.getMethod("getConfiguredAuthentication");
            details = loader.loadClass(artifacts + "repositories.ArtifactResolutionDetails");
            module = loader.loadClass(artifacts + "DefaultModuleIdentifier").getMethod("newId", String.class, String.class);
            component = loader.loadClass("org.gradle.internal.component.external.model.DefaultModuleComponentIdentifier")
                .getMethod("newId", loader.loadClass("org.gradle.api.artifacts.ModuleIdentifier"), String.class);
            projectDepProject = optionalMethod(projectDep, "getDependencyProject");
            projectDepPath = optionalMethod(projectDep, "getPath");
            projectDepTarget = optionalMethod(projectDep, "getTargetConfiguration");
            Class<?> depApi = loader.loadClass("org.gradle.api.artifacts.Dependency");
            depGroup = depApi.getMethod("getGroup");
            depName = depApi.getMethod("getName");
            depVersion = depApi.getMethod("getVersion");
            Class<?> modApi = loader.loadClass("org.gradle.api.artifacts.ModuleDependency");
            modAttrs = modApi.getMethod("getAttributes");
            modArtifacts = modApi.getMethod("getArtifacts");
            Class<?> artApi = loader.loadClass("org.gradle.api.artifacts.DependencyArtifact");
            artClassifier = artApi.getMethod("getClassifier");
            artExtension = artApi.getMethod("getExtension");
            Class<?> conApi = loader.loadClass("org.gradle.api.artifacts.DependencyConstraint");
            conGroup = conApi.getMethod("getGroup");
            conName = conApi.getMethod("getName");
            conVersion = conApi.getMethod("getVersion");
            Class<?> confApi = loader.loadClass("org.gradle.api.artifacts.Configuration");
            confCanBeResolved = confApi.getMethod("isCanBeResolved");
            confCanBeConsumed = confApi.getMethod("isCanBeConsumed");
            confName = confApi.getMethod("getName");
            confAllDeps = confApi.getMethod("getAllDependencies");
            confAllConstraints = confApi.getMethod("getAllDependencyConstraints");
            Class<?> projApi = loader.loadClass("org.gradle.api.Project");
            projRoot = projApi.getMethod("getRootProject");
            projConfs = projApi.getMethod("getConfigurations");
            projFindProject = projApi.getMethod("findProject", String.class);
            confsFindByName = loader.loadClass("org.gradle.api.NamedDomainObjectCollection").getMethod("findByName", String.class);
            listener = loader.loadClass("org.gradle.api.artifacts.DependencyResolutionListener");
            buildListener = loader.loadClass("org.gradle.BuildListener");
            graphListener = loader.loadClass("org.gradle.api.execution.TaskExecutionGraphListener");
            internal = loader.loadClass("org.gradle.internal.InternalListener");
        }

        private static Method optionalMethod(Class<?> type, String name) {
            try {
                Method method = type.getMethod(name);
                method.setAccessible(true);
                return method;
            } catch (NoSuchMethodException missing) {
                return null;
            }
        }

        private static Field opened(Field field) {
            field.setAccessible(true);
            return field;
        }

        /** До Gradle 8 описание фильтра создавалось при первом вопросе. */
        private Method descriptor() {
            try {
                Method method = repository.getDeclaredMethod("getRepositoryDescriptor");
                method.setAccessible(true);
                return method;
            } catch (NoSuchMethodException newer) {
                return null;
            }
        }

        void listen(Object listeners) throws ReflectiveOperationException {
            // Внутренним слушателям configuration cache не мешает.
            Object own = Proxy.newProxyInstance(Hook.class.getClassLoader(), new Class<?>[] {listener, buildListener, graphListener, internal}, (self, method, args) -> {
                switch (method.getName()) {
                    case "beforeResolve": begin(args[0]); return null;
                    case "afterResolve": waiting.removeIf(it -> it.incoming == args[0]); return null;
                    case "projectsLoaded": rememberRoot(args[0]); return null;
                    case "graphPopulated": onGraph(args[0]); return null;
                    case "equals": return self == args[0];
                    case "hashCode": return System.identityHashCode(self);
                    case "toString": return "sfah";
                    default: return null;
                }
            });
            listeners.getClass().getMethod("addListener", Object.class).invoke(listeners, own);
        }

        private void rememberRoot(Object gradleObj) {
            try {
                Object root = publicly(gradleObj, "getRootProject");
                if (root != null)
                    roots.add(root);
            } catch (ReflectiveOperationException | RuntimeException ignored) {
                // Искать будем через task.getProject().
            }
        }

        /** После настройки всех проектов и построения графа задач фильтры репозиториев уже заданы: отдаём зависимости сразу. */
        private void onGraph(Object graph) {
            if (broken != null || asMutableCopy == null || toContentFilter == null)
                return;
            try {
                Set<Object> projects = Collections.newSetFromMap(new IdentityHashMap<>());
                for (Object task : (Iterable<?>) publicly(graph, "getAllTasks")) {
                    Object project = publicly(task, "getProject");
                    if (project != null) {
                        projects.add(project);
                        Object root = projRoot.invoke(project);
                        if (root != null)
                            roots.add(root);
                    }
                }
                if (projects.isEmpty())
                    return;
                Map<Object, List<Object>> keyByResolver = new IdentityHashMap<>();
                Map<List<Object>, List<Object>> reposByKey = new HashMap<>();
                Map<List<Object>, Set<Object>> visitedByKey = new HashMap<>();
                Map<List<Object>, Set<Object>> visitedProjectsByKey = new HashMap<>();
                Map<List<Object>, Set<String>> depsByKey = new HashMap<>();
                Map<List<Object>, Set<String>> constraintsByKey = new HashMap<>();
                for (Object project : projects) {
                    Object root = projRoot.invoke(project);
                    Object configurations = projConfs.invoke(project);
                    for (Object conf : List.copyOf((Collection<?>) configurations)) {
                        if (!Boolean.TRUE.equals(confCanBeResolved.invoke(conf)))
                            continue;
                        Object own = resolver.get(conf);
                        if (own == null)
                            continue;
                        List<Object> key = keyByResolver.get(own);
                        if (key == null) {
                            List<Object> all = List.copyOf((List<?>) repositories.invoke(own));
                            if (all.isEmpty())
                                continue;
                            key = repoKey(all);
                            keyByResolver.put(own, key);
                            reposByKey.putIfAbsent(key, all);
                        }
                        Set<Object> visited = visitedByKey.computeIfAbsent(key, k -> Collections.newSetFromMap(new IdentityHashMap<>()));
                        Set<Object> visitedProjects = visitedProjectsByKey.computeIfAbsent(key, k -> Collections.newSetFromMap(new IdentityHashMap<>()));
                        Set<String> dependencies = depsByKey.computeIfAbsent(key, k -> new HashSet<>());
                        Set<String> constraints = constraintsByKey.computeIfAbsent(key, k -> new HashSet<>());
                        collectFrom(conf, root, false, dependencies, constraints, visited, visitedProjects);
                        plannedConfs.add(conf);
                    }
                }
                for (Map.Entry<List<Object>, List<Object>> entry : reposByKey.entrySet()) {
                    List<Object> key = entry.getKey();
                    int number = sendPlan(entry.getValue(), unpackDeps(depsByKey.get(key)), unpackConstraints(constraintsByKey.get(key)), false);
                    if (number >= 0) {
                        synchronized (this) {
                            sentProjects.computeIfAbsent(number, k -> Collections.newSetFromMap(new IdentityHashMap<>()))
                                .addAll(visitedProjectsByKey.getOrDefault(key, Set.of()));
                        }
                    }
                }
            } catch (ReflectiveOperationException | RuntimeException | IOException ignored) {
                // На попадании в configuration cache проектов нет, либо демон ещё не отвечает: сработает beforeResolve.
            }
        }

        private void begin(Object incoming) {
            if (broken != null)
                return;
            try {
                Object configuration = configuration(incoming);
                if (configuration != null && plannedConfs.contains(configuration))
                    return;
                Object own = configuration == null ? null : resolver.get(configuration);
                if (own == null)
                    return;
                List<Object> all = List.copyOf((List<?>) repositories.invoke(own));
                if (all.isEmpty())
                    return;
                Set<String> depSet = new HashSet<>();
                Set<String> constraintSet = new HashSet<>();
                Set<Object> visited = Collections.newSetFromMap(new IdentityHashMap<>());
                Set<Object> visitedProjects = Collections.newSetFromMap(new IdentityHashMap<>());
                // Если этот набор репозиториев уже получал проектные платформы, не обходим их повторно.
                Integer knownNumber;
                synchronized (this) {
                    knownNumber = numbers.get(repoKey(all));
                    if (knownNumber != null && sentProjects.containsKey(knownNumber))
                        visitedProjects.addAll(sentProjects.get(knownNumber));
                }
                for (Object one : (Iterable<?>) publicly(incoming, "getDependencies"))
                    collectDep(one, null, false, depSet, constraintSet, visited, visitedProjects);
                for (Object one : (Iterable<?>) publicly(incoming, "getDependencyConstraints"))
                    addConstraint(one, constraintSet);
                List<String> dependencies = unpackDeps(depSet);
                List<String> constraints = unpackConstraints(constraintSet);
                if (dependencies.isEmpty() && constraints.isEmpty())
                    return;
                waiting.add(new Plan(incoming, own, all, dependencies, constraints));
            } catch (ReflectiveOperationException | RuntimeException error) {
                // То же самое сейчас прочтёт Gradle, и об ошибке скажет он.
            }
        }

        private void collectFrom(Object conf, Object root, boolean inPlatform, Set<String> dependencies, Set<String> constraints, Set<Object> visited, Set<Object> visitedProjects) throws ReflectiveOperationException {
            if (!visited.add(conf))
                return;
            for (Object one : (Iterable<?>) confAllDeps.invoke(conf))
                collectDep(one, root, inPlatform, dependencies, constraints, visited, visitedProjects);
            for (Object one : (Iterable<?>) confAllConstraints.invoke(conf))
                addConstraint(one, constraints);
        }

        private void collectDep(Object one, Object root, boolean inPlatform, Set<String> dependencies, Set<String> constraints, Set<Object> visited, Set<Object> visitedProjects) throws ReflectiveOperationException {
            if (external.isInstance(one)) {
                addDependency(one, dependencies);
            } else if (projectDep.isInstance(one)) {
                // В чужой подпроект идём только за локальной платформой (BOM): обычные подпроекты и так
                // обходятся со своими собственными репозиториями, а сборщики вроде dokka не должны тащить их в чужие.
                if (!inPlatform && !text(modAttrs.invoke(one)).contains("platform"))
                    return;
                Object target = resolveProject(one, root);
                if (target == null)
                    return;
                String targetConf = projectDepTarget == null ? null : (String) projectDepTarget.invoke(one);
                if (targetConf != null) {
                    Object found = confsFindByName.invoke(projConfs.invoke(target), targetConf);
                    if (found != null)
                        collectFrom(found, projRoot.invoke(target), true, dependencies, constraints, visited, visitedProjects);
                    return;
                }
                if (!visitedProjects.add(target))
                    return;
                Object targetRoot = projRoot.invoke(target);
                Object configurations = projConfs.invoke(target);
                for (Object conf : List.copyOf((Collection<?>) configurations)) {
                    if (!Boolean.TRUE.equals(confCanBeConsumed.invoke(conf)))
                        continue;
                    String name = text(confName.invoke(conf)).toLowerCase(java.util.Locale.ROOT);
                    if (name.contains("sources") || name.contains("javadoc") || name.contains("dokka") || name.contains("coverage") || name.contains("test"))
                        continue;
                    collectFrom(conf, targetRoot, true, dependencies, constraints, visited, visitedProjects);
                }
            }
        }

        private void addConstraint(Object one, Set<String> to) throws ReflectiveOperationException {
            String v = text(conVersion.invoke(one));
            if (v.isEmpty())
                return;
            String g = text(conGroup.invoke(one));
            String n = text(conName.invoke(one));
            to.add(g + '\0' + n + '\0' + v);
        }

        private void addDependency(Object one, Set<String> to) throws ReflectiveOperationException {
            String g = text(depGroup.invoke(one));
            String n = text(depName.invoke(one));
            String v = text(depVersion.invoke(one));
            String platform = text(modAttrs.invoke(one)).contains("platform") ? "1" : "0";
            Collection<?> files = (Collection<?>) modArtifacts.invoke(one);
            if (files.isEmpty()) {
                to.add(g + '\0' + n + '\0' + v + '\0' + platform + '\0');
            }
            for (Object file : files) {
                String classifier = text(artClassifier.invoke(file));
                String suffix = (classifier.isEmpty() ? "." : "-" + classifier + ".") + text(artExtension.invoke(file));
                to.add(g + '\0' + n + '\0' + v + '\0' + platform + '\0' + suffix);
            }
        }

        private static List<String> unpackDeps(Set<String> items) {
            if (items == null || items.isEmpty())
                return List.of();
            List<String> result = new ArrayList<>(items.size() * 5);
            for (String item : items) {
                String[] parts = item.split("\0", -1);
                if (parts.length == 5)
                    for (String part : parts)
                        result.add(part);
            }
            return result;
        }

        private static List<String> unpackConstraints(Set<String> items) {
            if (items == null || items.isEmpty())
                return List.of();
            List<String> result = new ArrayList<>(items.size() * 3);
            for (String item : items) {
                String[] parts = item.split("\0", -1);
                if (parts.length == 3)
                    for (String part : parts)
                        result.add(part);
            }
            return result;
        }

        private Object resolveProject(Object dep, Object root) throws ReflectiveOperationException {
            if (projectDepProject != null) {
                try {
                    Object proj = projectDepProject.invoke(dep);
                    if (proj != null)
                        return proj;
                } catch (ReflectiveOperationException | RuntimeException ignored) {
                    // В новых версиях Gradle getDependencyProject может отсутствовать или отказывать.
                }
            }
            if (projectDepPath == null)
                return null;
            String path = (String) projectDepPath.invoke(dep);
            if (path == null || path.isEmpty())
                return null;
            if (root != null) {
                Object found = projFindProject.invoke(root, path);
                if (found != null)
                    return found;
            }
            for (Object candidate : roots) {
                if (candidate == root)
                    continue;
                Object found = projFindProject.invoke(candidate, path);
                if (found != null)
                    return found;
            }
            return null;
        }

        private Object configuration(Object incoming) throws ReflectiveOperationException {
            for (Class<?> type = incoming.getClass(); type != null; type = type.getSuperclass())
                for (Field field : type.getDeclaredFields())
                    if (resolver.getDeclaringClass().isAssignableFrom(field.getType()))
                        return opened(field).get(incoming);
            return null;
        }

        /** Класс объекта бывает закрытым, а метод у него — из открытого интерфейса. */
        private static Object publicly(Object target, String name) throws ReflectiveOperationException {
            Method method = target.getClass().getMethod(name);
            method.setAccessible(true);
            return method.invoke(target);
        }

        private static String text(Object value) {
            return value == null ? "" : value.toString();
        }

        /** Репозиторий плагинов обёрнут: адрес у него внутри, а фильтр действует свой. */
        private static boolean isPlugins(Object one) {
            return one.getClass().getName().equals("org.gradle.plugin.use.internal.PluginArtifactRepository");
        }

        /** Описание фильтра, который применяет Gradle, или null, если такого репозитория подмена не знает. */
        private Object rule(Object one) throws ReflectiveOperationException {
            if (isPlugins(one))
                return opened(one.getClass().getDeclaredField("repositoryContentDescriptor")).get(one);
            if (!repository.isInstance(one))
                return null;
            return descriptor != null ? descriptor.invoke(one) : opened(repository.getDeclaredField("repositoryContentDescriptor")).get(one);
        }

        private boolean isLocked(Object one) throws ReflectiveOperationException {
            Object rule = rule(one);
            return rule == null || locked.getBoolean(rule);
        }

        /** Достаёт фильтр репозитория, не запирая незапертое описание. */
        private Object contentFilter(Object one, boolean mustBeLocked) throws ReflectiveOperationException {
            if (mustBeLocked || isLocked(one))
                return filter.invoke(one);
            Object desc = rule(one);
            if (desc == null)
                return open;
            Object copy = asMutableCopy.invoke(desc);
            return toContentFilter.invoke(copy);
        }

        private List<Object> repoKey(List<Object> repos) throws ReflectiveOperationException {
            List<Object> key = new ArrayList<>();
            for (Object one : repos) {
                List<String> fields = describe(one);
                key.add(fields);
                key.add(fields.get(0).equals("wall") ? "" : rules(one));
            }
            return key;
        }

        /** Отправляет то, чьи фильтры уже заперты. */
        void send() {
            if (waiting.isEmpty() || broken != null)
                return;
            for (Plan plan : waiting)
                try {
                    boolean isReady = true;
                    for (Object one : plan.repositories)
                        isReady &= isLocked(one);
                    // Кто убрал, тот и отправляет.
                    if (isReady && waiting.remove(plan) && plan.repositories.equals(repositories.invoke(plan.resolver)))
                        sendPlan(plan.repositories, plan.dependencies, plan.constraints, true);
                } catch (ReflectiveOperationException | RuntimeException error) {
                    waiting.remove(plan);
                } catch (IOException error) {
                    // Демон ушёл: об этом скажет следующий вопрос Gradle.
                    waiting.remove(plan);
                }
        }

        void ensureAnswering() {
            if (hasFiltered && !answering)
                answer();
        }

        private int sendPlan(List<Object> repos, List<String> rawDependencies, List<String> rawConstraints, boolean mustBeLocked) throws ReflectiveOperationException, IOException {
            List<Object> key = new ArrayList<>();
            List<Object> own = new ArrayList<>();
            List<String> request = new ArrayList<>(List.of("plan", "", Integer.toString(repos.size())));
            boolean isFiltered = false;
            for (Object one : repos) {
                Object rule = null;
                List<String> fields = describe(one);
                if (!fields.get(0).equals("wall")) {
                    Object found = contentFilter(one, mustBeLocked);
                    if (found != open) {
                        rule = found;
                        isFiltered = true;
                    }
                }
                own.add(rule);
                key.add(fields);
                key.add(rule == null ? "" : rules(one));
                request.addAll(fields);
                request.add(rule == null ? "0" : "1");
            }
            List<String> dependencies = new ArrayList<>();
            List<String> constraints = new ArrayList<>();
            int number;
            synchronized (this) {
                Integer known = numbers.get(key);
                if (known == null) {
                    known = filters.size();
                    filters.add(own);
                    numbers.put(key, known);
                }
                number = known;
                Set<String> seenDeps = sentDeps.computeIfAbsent(number, k -> new HashSet<>());
                for (int i = 0; i + 4 < rawDependencies.size(); i += 5) {
                    String g = rawDependencies.get(i), n = rawDependencies.get(i + 1), v = rawDependencies.get(i + 2), p = rawDependencies.get(i + 3), f = rawDependencies.get(i + 4);
                    if (seenDeps.add(g + '\0' + n + '\0' + v + '\0' + p + '\0' + f)) {
                        dependencies.add(g);
                        dependencies.add(n);
                        dependencies.add(v);
                        dependencies.add(p);
                        dependencies.add(f);
                    }
                }
                Set<String> seenConstraints = sentConstraints.computeIfAbsent(number, k -> new HashSet<>());
                for (int i = 0; i + 2 < rawConstraints.size(); i += 3) {
                    String g = rawConstraints.get(i), n = rawConstraints.get(i + 1), v = rawConstraints.get(i + 2);
                    if (!v.isEmpty() && seenConstraints.add(g + '\0' + n + '\0' + v)) {
                        constraints.add(g);
                        constraints.add(n);
                        constraints.add(v);
                    }
                }
            }
            if (dependencies.isEmpty() && constraints.isEmpty())
                return number;
            request.set(1, Integer.toString(number));
            request.add(Integer.toString(dependencies.size() / 5));
            request.addAll(dependencies);
            request.addAll(constraints);
            if (isFiltered) {
                hasFiltered = true;
                answer();
            }
            Line line = take();
            try {
                line.ask(request);
            } catch (IOException error) {
                line.close();
                throw error;
            }
            give(line);
            return number;
        }

        /** Вид репозитория, адрес и вход. За репозиторий, который демон не умеет спросить, имена не идут дальше: вдруг они нашлись бы в нём. */
        private List<String> describe(Object one) throws ReflectiveOperationException {
            List<String> wall = List.of("wall", "", "", "", "", "", "");
            for (Method condition : conditions)
                if (!condition.getDeclaringClass().isInstance(one) || condition.invoke(one) != null)
                    return wall;
            if (isPlugins(one))
                one = opened(one.getClass().getDeclaredField("delegate")).get(one);
            if (!maven.isInstance(one))
                return wall;
            URI uri = (URI) url.invoke(one);
            if (uri == null || uri.getScheme() == null || !(Boolean) pom.invoke(sources.invoke(one)))
                return wall;
            String base = uri.toString();
            if (!base.endsWith("/"))
                base += "/";
            if (uri.getScheme().equals("file"))
                return List.of("local", new File(uri).getPath(), "", "", "", "", "");
            String[] access = new String[5];
            if (!uri.getScheme().startsWith("http") || access(uri, (Collection<?>) authentications.invoke(one), access) != null)
                return wall;
            return List.of("web", base, access[0], access[1], access[2], access[3], access[4]);
        }

        /** Содержимое запертого фильтра: у равных фильтров оно равно. */
        private Object rules(Object one) throws ReflectiveOperationException {
            Object found = rule(one);
            List<Object> rules = new ArrayList<>(List.of(found.getClass()));
            for (Class<?> type = found.getClass(); type != Object.class; type = type.getSuperclass())
                for (Field field : type.getDeclaredFields())
                    if (List.of("includeSpecs", "excludeSpecs", "snapshots", "releases").contains(field.getName()))
                        rules.add(java.util.Optional.ofNullable(opened(field).get(found)));
            return rules;
        }

        /** Поток, который отвечает демону, пускают ли фильтры имя. Живёт, пока демон спрашивает. */
        private synchronized void answer() {
            if (answering)
                return;
            answering = true;
            Thread thread = new Thread(() -> {
                Line line = null;
                try {
                    line = take();
                    List<String> request = List.of("filter");
                    while (true) {
                        List<String> questions = line.ask(request);
                        if (questions.get(0).equals("idle"))
                            break;
                        List<String> verdicts = new ArrayList<>(List.of("filter"));
                        for (int i = 1; i + 3 < questions.size(); i += 4)
                            verdicts.add(verdict(Integer.parseInt(questions.get(i)), questions.get(i + 1), questions.get(i + 2), questions.get(i + 3)));
                        request = verdicts;
                    }
                    give(line);
                } catch (IOException | RuntimeException error) {
                    // Без ответа демон имя никуда не пошлёт.
                    if (line != null)
                        line.close();
                } finally {
                    synchronized (this) {
                        answering = false;
                    }
                }
            }, "sfah filters");
            thread.setDaemon(true);
            thread.start();
        }

        private String verdict(int number, String group, String name, String version) {
            StringBuilder text = new StringBuilder();
            for (Object rule : filters.get(number))
                text.append(rule == null || accepts(rule, group, name, version) ? '1' : '0');
            return text.toString();
        }

        /** Спрашивает сам фильтр Gradle. Любая неясность — отказ. */
        private boolean accepts(Object rule, String group, String name, String version) {
            boolean[] refused = {false};
            try {
                Object id = module.invoke(null, group, name);
                // Без версии — вопрос о списке версий.
                Object full = version.isEmpty() ? null : component.invoke(null, id, version);
                execute.invoke(rule, proxy(details, (self, method, args) -> {
                    switch (method.getName()) {
                        case "getModuleId": return id;
                        case "getComponentId": return full;
                        case "isVersionListing": return version.isEmpty();
                        case "notFound": refused[0] = true; return null;
                        default: throw new UnsupportedOperationException(method.getName());
                    }
                }));
            } catch (ReflectiveOperationException | RuntimeException error) {
                return false;
            }
            return !refused[0];
        }
    }

    // Соединения

    private Line take() throws IOException {
        synchronized (this) {
            for (int i = lines.size() - 1; i >= 0; i--) {
                Line line = lines.get(i);
                if (!line.busy) {
                    line.use(true);
                    return line;
                }
            }
        }
        Line line = new Line(find());
        List<String> hello = line.ask(List.of("hello", build, trust().name, agent));
        if (hello.get(0).equals("trust"))
            line.send(trust().certificates);
        synchronized (this) {
            lines.add(line);
            if (!closing) {
                closing = true;
                Thread thread = new Thread(this::close, "sfah maven");
                thread.setDaemon(true);
                thread.start();
            }
        }
        return line;
    }

    private synchronized void give(Line line) {
        line.use(false);
    }

    /** Демон Gradle живёт часами, и открытые соединения не давали бы завершиться демону sfah. */
    private void close() {
        while (true) {
            try {
                Thread.sleep(1000);
            } catch (InterruptedException ignored) {
                // Поток никто не прерывает, а лишний круг безвреден.
            }
            synchronized (this) {
                long now = System.nanoTime();
                lines.removeIf(it -> now - it.since > (it.busy ? STUCK : IDLE) && it.close());
                if (lines.isEmpty()) {
                    closing = false;
                    return;
                }
            }
        }
    }

    private synchronized String find() throws IOException {
        if (endpoint == null) {
            Process process = new ProcessBuilder(program, "maven", "endpoint").redirectError(ProcessBuilder.Redirect.DISCARD).start();
            process.getOutputStream().close();
            String answer = new String(process.getInputStream().readAllBytes(), StandardCharsets.UTF_8).strip();
            try {
                if (!process.waitFor(20, TimeUnit.SECONDS) || process.exitValue() != 0 || answer.isEmpty())
                    throw new IOException("no endpoint");
            } catch (InterruptedException error) {
                Thread.currentThread().interrupt();
                throw new IOException(error);
            }
            endpoint = answer;
        }
        return endpoint;
    }

    private synchronized Trust trust() throws IOException {
        if (trust == null)
            trust = new Trust();
        return trust;
    }

    /** Корни, которым доверяет эта JVM: демон обязан верить тем же и никому больше. */
    private static final class Trust {
        final List<byte[]> certificates = new ArrayList<>();
        final String name;

        Trust() throws IOException {
            certificates.add("trust".getBytes(StandardCharsets.UTF_8));
            try {
                TrustManagerFactory factory = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm());
                factory.init((KeyStore) null);
                MessageDigest digest = MessageDigest.getInstance("SHA-256");
                for (TrustManager manager : factory.getTrustManagers())
                    if (manager instanceof X509TrustManager)
                        for (X509Certificate certificate : ((X509TrustManager) manager).getAcceptedIssuers()) {
                            byte[] bytes = certificate.getEncoded();
                            certificates.add(bytes);
                            digest.update(ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN).putLong(0, bytes.length));
                            digest.update(bytes);
                        }
                name = HexFormat.of().formatHex(digest.digest());
            } catch (java.security.GeneralSecurityException error) {
                throw new IOException(error);
            }
        }
    }

    /** Одно соединение: вопрос, ответ. */
    private static final class Line {
        private static final byte[] OPEN = "{\"op\":\"maven\"}".getBytes(StandardCharsets.UTF_8);
        private final SocketChannel channel;
        private final ByteBuffer word = ByteBuffer.allocate(4).order(ByteOrder.LITTLE_ENDIAN);
        volatile boolean busy;
        volatile long since;

        Line(String endpoint) throws IOException {
            channel = SocketChannel.open(StandardProtocolFamily.UNIX);
            try {
                channel.connect(UnixDomainSocketAddress.of(endpoint));
                use(true);
                write(ByteBuffer.allocate(4 + OPEN.length).order(ByteOrder.LITTLE_ENDIAN).putInt(OPEN.length).put(OPEN).flip());
                bytes(number());
            } catch (IOException error) {
                close();
                throw error;
            }
        }

        void use(boolean busy) {
            this.busy = busy;
            since = System.nanoTime();
        }

        List<String> ask(List<String> fields) throws IOException {
            List<byte[]> request = new ArrayList<>();
            for (String field : fields)
                request.add(field.getBytes(StandardCharsets.UTF_8));
            return send(request);
        }

        List<String> send(List<byte[]> fields) throws IOException {
            ByteArrayOutputStream frame = new ByteArrayOutputStream();
            frame.write(word.clear().putInt(0, fields.size()).array());
            for (byte[] field : fields) {
                frame.write(word.putInt(0, field.length).array());
                frame.write(field);
            }
            write(ByteBuffer.wrap(frame.toByteArray()));
            int count = number();
            if (count < 1 || count > 1 << 16)
                throw new IOException("bad answer");
            List<String> answer = new ArrayList<>();
            for (int i = 0; i < count; i++)
                answer.add(new String(bytes(number()), StandardCharsets.UTF_8));
            return answer;
        }

        private void write(ByteBuffer buffer) throws IOException {
            while (buffer.hasRemaining())
                channel.write(buffer);
        }

        private int number() throws IOException {
            read(word.clear());
            return word.getInt(0);
        }

        private byte[] bytes(int length) throws IOException {
            if (length < 0 || length > 1 << 24)
                throw new IOException("bad answer");
            ByteBuffer buffer = ByteBuffer.allocate(length);
            read(buffer);
            return buffer.array();
        }

        private void read(ByteBuffer buffer) throws IOException {
            while (buffer.hasRemaining())
                if (channel.read(buffer) < 0)
                    throw new EOFException();
        }

        boolean close() {
            try {
                channel.close();
            } catch (IOException ignored) {
                // Соединение всё равно больше не нужно.
            }
            return true;
        }
    }

    // Gradle

    private static Object proxy(Class<?> type, InvocationHandler handler) {
        return Proxy.newProxyInstance(type.getClassLoader(), new Class<?>[] {type}, (self, method, args) -> {
            // Методы Object у прокси свои, иначе он не был бы равен сам себе.
            if (method.getDeclaringClass() == Object.class)
                switch (method.getName()) {
                    case "equals": return self == args[0];
                    case "hashCode": return System.identityHashCode(self);
                    default: return "sfah";
                }
            return handler.invoke(self, method, args);
        });
    }

    private static Object call(Object target, Method method, Object[] args) throws Throwable {
        try {
            return method.invoke(target, args);
        } catch (InvocationTargetException error) {
            throw error.getCause();
        }
    }

    private static final class Gradle {
        final Class<?> factory, connector, action, password, header;
        final Method protocols, uri, authentications, type, credentials, execute, failed, hash;
        final Constructor<?> metadata;

        Gradle(ClassLoader loader) throws ReflectiveOperationException {
            factory = loader.loadClass("org.gradle.internal.resource.connector.ResourceConnectorFactory");
            protocols = factory.getMethod("getSupportedProtocols");
            connector = loader.loadClass("org.gradle.internal.resource.transfer.ExternalResourceConnector");
            action = loader.loadClass("org.gradle.internal.resource.ExternalResource$ContentAndMetadataAction");
            Class<?> description = loader.loadClass("org.gradle.internal.resource.metadata.ExternalResourceMetaData");
            execute = action.getMethod("execute", InputStream.class, description);
            uri = loader.loadClass("org.gradle.internal.resource.ExternalResourceName").getMethod("getUri");
            authentications = loader.loadClass("org.gradle.internal.resource.connector.ResourceConnectorSpecification").getMethod("getAuthentications");
            Class<?> authentication = loader.loadClass("org.gradle.internal.authentication.AuthenticationInternal");
            type = authentication.getMethod("getType");
            credentials = authentication.getMethod("getCredentials");
            password = loader.loadClass("org.gradle.api.credentials.PasswordCredentials");
            header = loader.loadClass("org.gradle.api.credentials.HttpHeaderCredentials");
            failed = loader.loadClass("org.gradle.internal.resource.ResourceExceptions").getMethod("getFailed", URI.class, Throwable.class);
            Class<?> code = loader.loadClass("org.gradle.internal.hash.HashCode");
            hash = code.getMethod("fromString", String.class);
            Class<?> data = loader.loadClass("org.gradle.internal.resource.metadata.DefaultExternalResourceMetaData");
            Class<?>[] parameters = {URI.class, Date.class, long.class, String.class, String.class, code, String.class, boolean.class};
            // У старых версий Gradle последних параметров нет.
            Constructor<?> found = null;
            for (int count = parameters.length; found == null; count--)
                try {
                    found = data.getConstructor(java.util.Arrays.copyOf(parameters, count));
                } catch (NoSuchMethodException older) {
                    if (count == 6)
                        throw older;
                }
            metadata = found;
        }
    }
}
