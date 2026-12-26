package logic

import core.OldText
import core.Text
import core.shout
import core.twice

class Word(value: String) : Text(value) {
    override fun size(): Int = super.size() + 1
}

fun old(): String {
    return OldText("x").value
}

fun words(): Pair<String, String> = twice { Word("a").shout() }

fun position(word: Word): Int {
    return word.find("a") ?: 0
}

private fun hidden() = 1

fun usesHidden(): Int = hidden()
