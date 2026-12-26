package core

sealed interface Shape {
    val name: String
}

data class Circle(val radius: Double) : Shape {
    override val name = "circle"
}

data class Square(val side: Double) : Shape {
    override val name: String = "square"
}

const val LIMIT = 100

typealias Area = Double
