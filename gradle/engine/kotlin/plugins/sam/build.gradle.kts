plugins {
    kotlin("jvm")
    kotlin("plugin.sam.with.receiver")
}

samWithReceiver {
    annotation("sam.Receiver")
}
