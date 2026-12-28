package serial

import kotlinx.serialization.Serializable

@Serializable
sealed interface Pet

@Serializable
data class Dog(val name: String) : Pet

@Serializable
data class Cat(val name: String, val lives: Int) : Pet
