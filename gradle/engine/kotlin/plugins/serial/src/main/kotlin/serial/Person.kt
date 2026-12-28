package serial

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.Transient
import shared.Address

@Serializable
data class Person(
    val name: String,
    @SerialName("home") val address: Address,
    val role: Role = Role.GUEST,
    val pet: Pet? = null,
) {
    @Transient
    val note: String = "none"

    fun describe(): String {
        return name + address.city
    }
}
