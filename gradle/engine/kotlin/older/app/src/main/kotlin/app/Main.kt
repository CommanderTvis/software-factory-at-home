package app

import core.Base
import core.Circle
import core.Text
import core.marked
import logic.Word
import logic.area
import logic.capped
import logic.describe
import logic.words

class Client : Base()

fun main() {
    println(area(Circle(1.0)))
    println(capped(Circle(2.0)))
    println(describe(Circle(radius = 3.0)))
    println(words())
    println(Client().call("x"))
    println(marked())
    println(Text("a").same("b"))
    println(helper(Word("w")))
}
