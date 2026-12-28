package assertions

fun verify(condition: Boolean, message: () -> String = { "wrong" }) {
    if (!condition) error(message())
}

fun verifyMore(condition: Boolean, message: () -> String = { "wrong" }) {
    if (!condition) error(message())
}
