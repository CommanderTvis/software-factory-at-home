plugins {
    kotlin("jvm")
}

dependencies {
    implementation(project(":lib"))
    implementation(project(":models"))
    implementation(project(":graph"))
    testImplementation(kotlin("test"))
}

tasks.test {
    useJUnitPlatform()
}
