@file:OptIn(org.jetbrains.kotlin.gradle.ExperimentalKotlinGradlePluginApi::class)

plugins {
    kotlin("jvm")
    kotlin("plugin.power-assert")
}

powerAssert {
    functions = listOf("kotlin.require", "assertions.verify")
    includedSourceSets = listOf("main")
}
