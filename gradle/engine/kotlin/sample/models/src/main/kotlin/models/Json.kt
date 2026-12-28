package models

import com.squareup.moshi.Moshi
import lib.scale

fun print(user: User): String = Moshi.Builder().build().adapter(User::class.java).toJson(user.copy(age = scale(user.age)))
