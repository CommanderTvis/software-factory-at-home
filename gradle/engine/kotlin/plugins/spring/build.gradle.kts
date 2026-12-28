plugins {
    kotlin("jvm")
    kotlin("plugin.spring")
    kotlin("plugin.jpa")
    kotlin("plugin.allopen")
    kotlin("plugin.noarg")
}

allOpen {
    annotation("spring.Opened")
}

noArg {
    annotation("spring.Blank")
    invokeInitializers = false
}

dependencies {
    implementation(project(":shared"))
    implementation("org.springframework:spring-context:7.1.1")
    implementation("jakarta.persistence:jakarta.persistence-api:3.2.0")
}
