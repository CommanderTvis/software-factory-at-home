import org.jetbrains.kotlin.gradle.dsl.KotlinJvmProjectExtension

dependencies {
    "api"(project(":core"))
}

extensions.configure<KotlinJvmProjectExtension> {
    compilerOptions {
        freeCompilerArgs.add("-Xjsr305=warn")
        freeCompilerArgs.addAll(file("options.txt").readLines())
        // Так же плагины узнают, что проект лежит в git: в каждом worktree это файл с другим содержимым.
        if (rootDir.resolve(".git").run { exists() && isFile && readText().isEmpty() })
            freeCompilerArgs.add("-Xno-such-option")
    }
}
