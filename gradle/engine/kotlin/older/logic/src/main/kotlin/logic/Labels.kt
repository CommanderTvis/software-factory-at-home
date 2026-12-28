package logic

fun label(holder: Holder): Int {
    if (holder.current != null) {
        return holder.current.text.length
    }
    return 0
}

fun title(holder: Holder): Int = if (holder.label != null) holder.label.length else 0

private fun hidden() = 2

fun usesOther(): Int = hidden()

open class Node {
    open fun child(): Node? = null
}

class Leaf : Node() {
    override fun child(): Node? = null
}
