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
import java.io.IOException;
import java.net.MalformedURLException;
import java.net.URL;
import java.net.URLClassLoader;
import java.util.Enumeration;
import java.util.HashSet;
import java.util.Set;

/**
 * Системный загрузчик образа. В образе все классы Gradle лежат в загрузчике приложения, а у обычного Gradle в системном загрузчике
 * только его пусковой jar. Плагин, который отгораживает свои библиотеки загрузчиком поверх системного или поверх getParent(),
 * получил бы вместо них библиотеки Gradle, например другую версию компилятора Kotlin. Поэтому родитель остаётся платформенным
 * загрузчиком, а модули JDK из загрузчика приложения (например, jdk.compiler) пробрасываются в findClass и ServicesCatalog.
 * JVM создаёт этот загрузчик по свойству java.system.class.loader.
 */
public final class LauncherClassLoader extends ClassLoader {
    static {
        registerAsParallelCapable();
    }

    private final ClassLoader application;
    private final Set<String> jdkPackages;
    private volatile @Nullable URLClassLoader launcher;

    public LauncherClassLoader(ClassLoader application) {
        super("app", application.getParent());
        this.application = application;
        Set<String> packages = new HashSet<>();
        for (Module module : ModuleLayer.boot().modules()) {
            if (module.getClassLoader() == application) {
                packages.addAll(module.getPackages());
            }
        }
        this.jdkPackages = packages;
    }

    /** До этого вызова виден весь загрузчик приложения: программа ещё не знает, клиент она или демон. */
    void restrictTo(File jar) {
        try {
            // Остальные jar перечислены в его манифесте, как и для JVM.
            launcher = new URLClassLoader(new URL[]{jar.toURI().toURL()}, null);
        } catch (MalformedURLException e) {
            throw new IllegalArgumentException(e);
        }
    }

    private boolean isJdkModuleClass(String name) {
        int dot = name.lastIndexOf('.');
        return dot > 0 && jdkPackages.contains(name.substring(0, dot));
    }

    @Override
    protected Class<?> findClass(String name) throws ClassNotFoundException {
        URLClassLoader visible = launcher;
        if (visible != null && !isJdkModuleClass(name) && visible.findResource(name.replace('.', '/') + ".class") == null) {
            throw new ClassNotFoundException(name);
        }
        return application.loadClass(name);
    }

    @Override
    protected @Nullable URL findResource(String name) {
        URLClassLoader visible = launcher;
        return visible != null ? visible.findResource(name) : application.getResource(name);
    }

    @Override
    protected Enumeration<URL> findResources(String name) throws IOException {
        URLClassLoader visible = launcher;
        return visible != null ? visible.findResources(name) : application.getResources(name);
    }
}
