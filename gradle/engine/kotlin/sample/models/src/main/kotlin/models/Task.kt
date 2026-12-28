package models

import com.google.auto.service.AutoService

@AutoService(Runnable::class)
class Task : Runnable {
    override fun run() = Unit
}
