/*
 * Copyright 2026 the original author or authors.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *      http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

package org.gradle.internal.classloader;

import org.jspecify.annotations.Nullable;

import java.io.File;

/**
 * Режим, в котором все классы Gradle лежат в загрузчике приложения: так их видит образ GraalVM.
 * Плагины и скрипты по-прежнему получают свои загрузчики поверх фильтра Gradle API.
 * Включается свойством с папкой установки: у класса из образа нет jar, по которому Gradle обычно находит себя.
 */
public final class SingleClassLoader {
    public static final String HOME_PROPERTY = "org.gradle.native.home";

    private static @Nullable String home;
    private static @Nullable String imageId;
    private static @Nullable String classPath;
    private static boolean nativeImage;

    private SingleClassLoader() {
    }

    /**
     * Забирает у системных свойств то, что знает о себе образ. Дальше их видят плагины и скрипты: лишние свойства попадали бы
     * в их отчёты, а библиотеки по свойствам образа ведут себя не так, как на JVM.
     */
    public static void adoptImage(String launcherModule) {
        nativeImage = "runtime".equals(System.getProperty("org.graalvm.nativeimage.imagecode"));
        home = System.getProperty(HOME_PROPERTY);
        imageId = System.getProperty("org.gradle.native.id");
        classPath = System.getProperty("java.class.path");
        for (File jar : new File(home, "lib").listFiles()) {
            // Имя с версией: gradle-daemon-main-9.9.4.jar.
            if (jar.getName().startsWith(launcherModule + "-") && jar.getName().endsWith(".jar")) {
                ((LauncherClassLoader) ClassLoader.getSystemClassLoader()).restrictTo(jar);
                System.setProperty("java.class.path", jar.getPath());
            }
        }
        for (String name : System.getProperties().stringPropertyNames()) {
            if (name.equals("java.system.class.loader") || name.startsWith("org.gradle.native.") || name.startsWith("org.graalvm.nativeimage.")) {
                System.clearProperty(name);
            }
        }
    }

    public static boolean isEnabled() {
        return getHome() != null;
    }

    private static @Nullable String getHome() {
        return home != null ? home : System.getProperty(HOME_PROPERTY);
    }

    /** Все jar загрузчика приложения. */
    public static String getClassPath() {
        return classPath != null ? classPath : System.getProperty("java.class.path");
    }

    /** Различает сборки образа одной версии Gradle, на JVM null. */
    public static @Nullable String getImageId() {
        return imageId;
    }

    public static @Nullable File getGradleHome() {
        String home = getHome();
        return home == null ? null : new File(home);
    }

    /** Программа — образ GraalVM, а не JVM: своего java у неё нет, демон и клиент — один и тот же файл. */
    public static boolean isNativeImage() {
        return nativeImage;
    }

    public static ClassLoader get() {
        return SingleClassLoader.class.getClassLoader();
    }
}
