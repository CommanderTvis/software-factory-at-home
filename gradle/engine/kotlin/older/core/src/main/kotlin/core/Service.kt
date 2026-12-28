package core

interface Service {
    fun call(argument: String): String
}

abstract class Base : Service {
    override fun call(argument: String): String {
        val unusedHere = argument.length
        return argument
    }
}

internal fun internalHelper(): Int = 1

@Marker
fun marked(): Int = internalHelper()
