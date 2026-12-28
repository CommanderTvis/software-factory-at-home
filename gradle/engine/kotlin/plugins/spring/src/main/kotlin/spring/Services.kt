package spring

import org.springframework.stereotype.Component

@Component
class Greeter {
    fun greet(name: String): String {
        return "hi $name"
    }
}

@Opened
class Extra {
    fun extra(): Int {
        return 1
    }
}

@Custom
class Third {
    open fun third(): Int = 3
}
