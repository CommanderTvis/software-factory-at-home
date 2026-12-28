package compose

import androidx.compose.runtime.Composable

@Composable
fun Row(item: Item, size: Int = 1, onClick: () -> Unit = {}) {
    println(item.title + size)
    onClick()
}

@Composable
fun rememberTitle(item: Item): String {
    return item.title
}
