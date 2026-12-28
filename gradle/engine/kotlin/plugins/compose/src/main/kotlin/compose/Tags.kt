package compose

import androidx.compose.runtime.Composable

@Composable
fun ShowTag(tag: Tag) {
    println(tag.hashCode())
}
