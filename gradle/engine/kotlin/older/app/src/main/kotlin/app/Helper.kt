package app

import core.Text
import core.shout
import logic.Holder
import logic.Leaf
import logic.label

fun helper(text: Text): String {
    val length: Int? = text.find("w")
    return text.shout() + length!!.toString() + label(Holder(null)) + Leaf().child()
}
