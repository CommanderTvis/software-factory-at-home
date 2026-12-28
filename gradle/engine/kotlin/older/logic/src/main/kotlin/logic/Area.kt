package logic

import core.Area
import core.Circle
import core.LIMIT
import core.Shape
import core.Square

fun area(shape: Shape): Area = when (shape) {
    is Circle -> 3.14 * shape.radius * shape.radius
    is Square -> shape.side * shape.side
}

fun capped(shape: Shape): Boolean {
    return area(shape) < LIMIT
}

fun describe(shape: Shape) = shape.name + area(shape)

class Holder(val current: Text2?) {
    val label: String? = null
}

class Text2(val text: String)
