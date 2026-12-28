package serial

import kotlinx.serialization.json.Json

fun encode(person: Person): String {
    return Json.encodeToString(person)
}

fun decode(text: String): Person {
    return Json.decodeFromString(text)
}

fun pets(): String = Json.encodeToString(listOf<Pet>(Dog("a"), Cat("b", 9)))
