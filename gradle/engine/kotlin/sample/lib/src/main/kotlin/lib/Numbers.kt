package lib

const val LIMIT = 10

inline fun twice(value: Int): Int = value + value

fun scale(value: Int): Int = value * 3

open class Shape {
    open val sides get() = 4
}

enum class Color { RED, BLUE }
