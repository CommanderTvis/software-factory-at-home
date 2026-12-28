package graph

import dev.zacsweers.metro.AppScope
import dev.zacsweers.metro.ContributesBinding
import dev.zacsweers.metro.ContributesTo
import dev.zacsweers.metro.Inject
import dev.zacsweers.metro.Provides
import dev.zacsweers.metro.SingleIn

interface Store {
    fun load(): String
}

@SingleIn(AppScope::class)
@ContributesBinding(AppScope::class)
@Inject
class DiskStore(private val path: String) : Store {
    override fun load(): String {
        return path
    }
}

@ContributesTo(AppScope::class)
interface Defaults {
    @Provides
    fun path(): String {
        return "/tmp"
    }
}
