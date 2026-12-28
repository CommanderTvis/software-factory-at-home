rootProject.name = "sample"

dependencyResolutionManagement {
    repositories { mavenCentral() }
}

include("lib", "models", "graph", "app")
