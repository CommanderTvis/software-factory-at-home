package atomic

fun Counter.lastName(): String {
    return last.value ?: "none"
}

fun swap(counter: Counter): Boolean = counter.last.compareAndSet(null, "x")
