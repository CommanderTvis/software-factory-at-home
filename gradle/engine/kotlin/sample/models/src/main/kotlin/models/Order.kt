package models

import com.squareup.moshi.JsonClass

@JsonClass(generateAdapter = true)
data class Order(val user: User, val total: Long) : Base()
