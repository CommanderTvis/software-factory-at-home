package lib

class Report {
    fun limit() = LIMIT

    fun two() = twice(1)

    fun sides() = Shape().sides

    fun step() = Steps.STEP

    fun isWarm(color: Color) = color == Color.RED
}
