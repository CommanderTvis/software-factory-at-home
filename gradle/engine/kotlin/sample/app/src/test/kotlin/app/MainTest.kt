package app

import kotlin.test.Test
import kotlin.test.assertTrue

class MainTest {
    @Test
    fun describes() {
        println(Launcher.start())
        assertTrue(Launcher.start().isNotEmpty())
    }
}
