plugins {
    kotlin("jvm")
    id("com.google.devtools.ksp")
}

dependencies {
    implementation(project(":lib"))
    implementation("com.squareup.moshi:moshi:1.15.2")
    implementation("com.google.auto.service:auto-service-annotations:1.1.1")
    ksp("com.squareup.moshi:moshi-kotlin-codegen:1.15.2")
}
