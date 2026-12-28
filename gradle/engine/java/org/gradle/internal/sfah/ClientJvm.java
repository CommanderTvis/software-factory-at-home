package org.gradle.internal.sfah;

import java.util.HashMap;
import java.util.Map;
import java.util.Properties;

/**
 * Свойства и окружение JVM клиента. В стоковом Gradle параметры командной строки разбирает сам клиент и смотрит в свою JVM.
 * Здесь их разбирает демон от имени клиента, поэтому место, где Gradle спрашивает «эту JVM», спрашивает этот класс.
 * Вне разбора ответ тот же, что у стока.
 */
public final class ClientJvm {
    private static final ThreadLocal<ClientJvm> CURRENT = new ThreadLocal<>();

    private final Properties properties;
    private final Map<String, String> environment;

    ClientJvm(Properties properties, Map<String, String> environment) {
        this.properties = properties;
        this.environment = environment;
    }

    static void enter(ClientJvm client) {
        CURRENT.set(client);
    }

    static void leave() {
        CURRENT.remove();
    }

    public static Properties properties() {
        ClientJvm client = CURRENT.get();
        return client == null ? System.getProperties() : client.properties;
    }

    public static String property(String name) {
        return properties().getProperty(name);
    }

    public static Map<String, String> environment() {
        ClientJvm client = CURRENT.get();
        return client == null ? System.getenv() : new HashMap<>(client.environment);
    }

    String variable(String name) {
        return environment.get(name);
    }

    String value(String name) {
        return properties.getProperty(name);
    }
}
