plugins {
    kotlin("jvm")
}

dependencies {
    compileOnly("com.google.auto.service:auto-service-annotations:1.1.1")
}

// Чужой файл в папке, куда пишет compileJava: такую папку нельзя заменить готовой целиком.
if (providers.gradleProperty("shared").isPresent) {
    val stamp = tasks.register("stamp") {
        val file = layout.buildDirectory.file("classes/java/main/stamp.txt")
        outputs.file(file)
        doLast { file.get().asFile.writeText("stamp") }
    }
    tasks.compileJava { dependsOn(stamp) }
}
