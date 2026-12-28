package graph

import dev.zacsweers.metro.Inject

@Inject
class Reader(private val store: Store) {
    fun read(): String {
        return store.load()
    }
}
