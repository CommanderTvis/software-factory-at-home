package sam

fun calls(): String {
    return execute { append("a").append(length) } + execute(hello)
}
