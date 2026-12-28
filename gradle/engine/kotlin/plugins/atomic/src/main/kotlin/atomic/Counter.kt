package atomic

import kotlinx.atomicfu.atomic
import kotlinx.atomicfu.atomicArrayOfNulls
import kotlinx.atomicfu.update

class Counter {
    private val count = atomic(0)
    internal val last = atomic<String?>(null)
    private val slots = atomicArrayOfNulls<String>(4)

    fun next(): Int {
        last.value = "next"
        return count.incrementAndGet()
    }

    fun put(text: String) {
        slots[0].value = text
        last.update { text }
    }
}
