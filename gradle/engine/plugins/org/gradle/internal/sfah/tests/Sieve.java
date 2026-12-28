package org.gradle.internal.sfah.tests;

import org.gradle.api.internal.tasks.testing.ClassTestDefinition;
import org.gradle.api.internal.tasks.testing.JvmTestExecutionSpec;
import org.gradle.api.internal.tasks.testing.TestCompleteEvent;
import org.gradle.api.internal.tasks.testing.TestDefinition;
import org.gradle.api.internal.tasks.testing.TestDefinitionProcessor;
import org.gradle.api.internal.tasks.testing.TestDescriptorInternal;
import org.gradle.api.internal.tasks.testing.TestResultProcessor;
import org.gradle.api.internal.tasks.testing.TestStartEvent;
import org.gradle.api.internal.tasks.testing.filter.DefaultTestFilter;
import org.gradle.api.internal.tasks.testing.filter.TestFilterSpec;
import org.gradle.api.internal.tasks.testing.filter.TestSelectionMatcher;
import org.gradle.api.internal.tasks.testing.junitplatform.JUnitPlatformTestFramework;
import org.gradle.api.internal.tasks.testing.processors.PatternMatchTestDefinitionProcessor;
import org.gradle.api.tasks.testing.TestFailure;
import org.gradle.api.tasks.testing.TestMetadataEvent;
import org.gradle.api.tasks.testing.TestOutputEvent;
import org.gradle.api.tasks.testing.junitplatform.JUnitPlatformOptions;
import org.gradle.internal.hash.Hashing;
import org.gradle.internal.sfah.Discovery;
import org.gradle.process.JavaForkOptions;

import java.io.File;
import java.io.IOException;
import java.util.ArrayList;
import java.util.Collection;
import java.util.HashSet;
import java.util.List;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.function.BiPredicate;

/** Стоит между списком классов модуля и процессом тестов и не пропускает к нему классы, в которых выбранного теста заведомо нет. */
public final class Sieve implements TestDefinitionProcessor<TestDefinition> {
    private final TestDefinitionProcessor<TestDefinition> next;
    private final Discovery discovery;
    private final BiPredicate<String, String> matches;
    private final List<TestDefinition> skipped = new ArrayList<>();
    private final List<Discovery.Candidate> sent = new ArrayList<>();
    private int passed;
    private Watch watch;

    private Sieve(TestDefinitionProcessor<TestDefinition> next, Discovery discovery, BiPredicate<String, String> matches) {
        this.next = next;
        this.discovery = discovery;
        this.matches = matches;
    }

    public static TestDefinitionProcessor<TestDefinition> before(TestDefinitionProcessor<TestDefinition> next, JvmTestExecutionSpec spec, DefaultTestFilter filter, Iterable<? extends File> classPath) {
        // При смене процесса после каждых N классов пропуск поменял бы то, какие тесты делят процесс.
        if (filter.getIncludePatterns().isEmpty() && filter.getCommandLineIncludePatterns().isEmpty() || spec.getForkEvery() > 1
            || !(spec.getTestFramework() instanceof JUnitPlatformTestFramework framework) || spec.getModulePath().iterator().hasNext() || !spec.getCandidateTestDefinitionDirs().isEmpty()) {
            return next;
        }
        List<File> files = new ArrayList<>();
        classPath.forEach(files::add);
        Discovery discovery;
        try {
            discovery = Discovery.of(files, settings(spec.getJavaForkOptions(), framework.getOptions()), spec.getJavaForkOptions().getWorkingDir());
        } catch (IOException e) {
            return next;
        }
        if (discovery == null) {
            return next;
        }
        TestFilterSpec chosen = filter.toSpec();
        // Без исключающих образцов: из-за них класс не пропускается. Метода только для включающих до Gradle 9.4 нет.
        TestSelectionMatcher matcher = new TestSelectionMatcher(new TestFilterSpec(chosen.getIncludedTests(), Set.of(), chosen.getIncludedTestsCommandLine()));
        List<String[]> script = pieces(chosen.getIncludedTests());
        List<String[]> commandLine = pieces(chosen.getIncludedTestsCommandLine());
        return new Sieve(next, discovery, (type, method) -> {
            String name = method == null ? type : type + "." + method;
            return mayFit(script, name) && mayFit(commandLine, name) && matcher.matchesTest(type, method);
        });
    }

    /** Отбор по образцам и за ним этот. Так его зовёт Gradle 9.3: в 9.3.0 и 9.3.1 строки после этого места разные, и правка не должна их касаться. */
    public static TestDefinitionProcessor<TestDefinition> matching(JvmTestExecutionSpec spec, DefaultTestFilter filter, Iterable<? extends File> classPath, TestDefinitionProcessor<TestDefinition> next) {
        return new PatternMatchTestDefinitionProcessor<>(filter, before(next, spec, filter, classPath));
    }

    private static List<String[]> pieces(Collection<String> patterns) {
        return patterns.stream().map(pattern -> pattern.split("\\*")).toList();
    }

    /**
     * Дешёвая проверка до настоящей: все куски шаблона между звёздочками есть в имени по порядку. Лишнее она пропустить может, нужное отсеять — нет.
     * Настоящая превращает звёздочку в начале в «.*.*» и на каждом неподходящем имени тратит квадрат его длины, а имён в модуле сотни тысяч.
     */
    private static boolean mayFit(List<String[]> patterns, String name) {
        for (String[] pieces : patterns) {
            int from = 0;
            for (String piece : pieces) {
                int at = name.indexOf(piece, from);
                if (at < 0) {
                    from = -1;
                    break;
                }
                from = at + piece.length();
            }
            if (from >= 0) {
                return true;
            }
        }
        return patterns.isEmpty();
    }

    private static List<String> settings(JavaForkOptions java, JUnitPlatformOptions junit) throws IOException {
        List<String> all = new ArrayList<>();
        all.add(String.valueOf(java.getExecutable()));
        for (String argument : java.getAllJvmArgs()) {
            all.add(argument);
            if (argument.startsWith("-javaagent:")) {
                String path = argument.substring("-javaagent:".length()).replaceFirst("=.*", "");
                File agent = new File(path).isAbsolute() ? new File(path) : new File(java.getWorkingDir(), path);
                all.add(agent.isFile() ? Hashing.hashFile(agent).toString() : "no agent");
            }
        }
        for (String variable : List.of("JAVA_TOOL_OPTIONS", "_JAVA_OPTIONS", "JDK_JAVA_OPTIONS")) {
            all.add(variable + java.getEnvironment().get(variable));
        }
        for (Set<String> names : List.of(junit.getIncludeEngines(), junit.getExcludeEngines(), junit.getIncludeTags(), junit.getExcludeTags())) {
            all.add(String.join(",", names));
        }
        return all;
    }

    @Override
    public void startProcessing(TestResultProcessor results) {
        watch = new Watch(results);
        next.startProcessing(watch);
    }

    @Override
    public void processTestDefinition(TestDefinition definition) {
        Discovery.Candidate candidate = definition instanceof ClassTestDefinition one ? discovery.candidate(one.getTestClassName()) : null;
        if (candidate != null) {
            if (candidate.isKnown() && !candidate.mayMatch(matches)) {
                skipped.add(definition);
                return;
            }
            sent.add(candidate);
        }
        passed++;
        next.processTestDefinition(definition);
    }

    @Override
    public void stop() {
        Discovery.journal(skipped.size(), passed);
        if (passed == 0) {
            // Не подошло ничего: пусть об этом скажет сам Gradle тем же путём, что и всегда.
            skipped.forEach(next::processTestDefinition);
        }
        next.stop();
        if (watch.isClean(sent)) {
            Discovery.learn(sent);
        }
    }

    @Override
    public void stopNow() {
        watch.disturbed = true;
        next.stopNow();
    }

    /**
     * Замечания JUnit о классах приходят до первого теста как вывод самого процесса, а отказ — как его ошибка или как упавший тест, который
     * назван по движку, а не по классу.
     */
    private static final class Watch implements TestResultProcessor {
        private final TestResultProcessor next;
        private final Set<Object> processes = ConcurrentHashMap.newKeySet();
        /** Процессы, где разбор позади: он весь идёт до первого теста. */
        private final Set<Object> begun = ConcurrentHashMap.newKeySet();
        private final Set<String> classes = ConcurrentHashMap.newKeySet();
        private volatile boolean disturbed;

        Watch(TestResultProcessor next) {
            this.next = next;
        }

        boolean isClean(List<Discovery.Candidate> sent) {
            Set<String> known = new HashSet<>();
            sent.forEach(one -> known.addAll(one.classes()));
            return !disturbed && !classes.isEmpty() && known.containsAll(classes);
        }

        @Override
        public void started(TestDescriptorInternal test, TestStartEvent event) {
            if (test.getClassName() == null) {
                processes.add(test.getId());
            } else {
                classes.add(test.getClassName());
                if (event.getParentId() != null) {
                    begun.add(event.getParentId());
                }
            }
            next.started(test, event);
        }

        @Override
        public void completed(Object id, TestCompleteEvent event) {
            next.completed(id, event);
        }

        @Override
        public void output(Object id, TestOutputEvent event) {
            disturbed |= processes.contains(id) && !begun.contains(id);
            next.output(id, event);
        }

        @Override
        public void failure(Object id, TestFailure failure) {
            disturbed |= processes.contains(id);
            next.failure(id, failure);
        }

        @Override
        public void published(Object id, TestMetadataEvent event) {
            next.published(id, event);
        }
    }
}
