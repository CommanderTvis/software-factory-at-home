package shared

import kotlinx.serialization.Serializable

@Serializable
data class Address(val city: String, val house: Int = 1)

/** Без аннотации: кто её добавит, изменит код зависящих модулей. */
data class Plain(val text: String)

open class Ticket(var number: Int)

fun Address.line(): String {
    return "$city $house"
}
