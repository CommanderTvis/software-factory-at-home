package sam

fun execute(task: Task): String {
    val target = StringBuilder()
    task.run(target)
    return target.toString()
}

val hello = Task { append("hello") }

val step = Step { it.append("step") }
