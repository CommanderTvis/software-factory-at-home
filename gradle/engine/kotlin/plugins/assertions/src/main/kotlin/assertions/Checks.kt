package assertions

fun check(names: List<String>, size: Int): Int {
    verify(names.size == size && names.first().isNotEmpty())
    verifyMore(names.size < size + 10)
    require(size > 0)
    return size
}
