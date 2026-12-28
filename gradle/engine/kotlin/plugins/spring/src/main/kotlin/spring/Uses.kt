package spring

class Loud : Greeter() {
    override fun greet(name: String): String = super.greet(name).uppercase()
}

class More : Extra()

fun users(): List<User> {
    return listOf(User(1, "a"))
}

fun drafts(): Int = Draft("a").size
