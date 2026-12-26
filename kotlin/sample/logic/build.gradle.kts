import org.jetbrains.kotlin.gradle.dsl.KotlinJvmProjectExtension

dependencies {
    "api"(project(":core"))
}

extensions.configure<KotlinJvmProjectExtension> {
    compilerOptions {
        freeCompilerArgs.add("-Xjsr305=warn")
        freeCompilerArgs.addAll(file("options.txt").readLines())
    }
}
