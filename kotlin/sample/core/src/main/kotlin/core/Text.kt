package core

import org.apache.commons.lang3.StringUtils

@Target(AnnotationTarget.FUNCTION, AnnotationTarget.CLASS)
annotation class Marker

open class Text(val value: String) {
    open fun size(): Int = value.length

    fun find(part: String): Int? {
        return if (part in value) value.indexOf(part) else null
    }

    fun same(other: String): Boolean {
        return StringUtils.equals(value, other)
    }

    protected fun secret() = value
}

@Deprecated("use Text")
class OldText(val value: String)

inline fun <T> twice(action: () -> T): Pair<T, T> {
    return Pair(action(), action())
}

fun Text.shout(): String = value.uppercase()
