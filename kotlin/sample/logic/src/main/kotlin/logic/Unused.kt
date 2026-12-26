package logic

fun nobodyCallsThis(argument: Any): Int {
    return (argument as String).length
}
