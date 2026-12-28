plugins {
    kotlin("jvm")
    kotlin("kapt")
}

dependencies {
    implementation(project(":lib"))
    implementation("org.mapstruct:mapstruct:1.6.3")
    kapt("org.mapstruct:mapstruct-processor:1.6.3")
}
