package graph

import dev.zacsweers.metro.AppScope
import dev.zacsweers.metro.DependencyGraph
import dev.zacsweers.metro.createGraph

@DependencyGraph(AppScope::class)
interface App {
    val store: Store
    val reader: Reader
}

fun start(): String {
    return createGraph<App>().reader.read()
}
