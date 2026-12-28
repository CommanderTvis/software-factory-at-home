rootProject.name = "sample-plugins"

dependencyResolutionManagement {
    repositories {
        mavenCentral()
        google()
    }
}

include("shared", "serial", "spring", "sam", "assertions", "atomic", "compose", "graph")
