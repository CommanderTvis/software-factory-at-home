package compose

import java.math.BigDecimal

data class Item(val title: String, val price: Int)

class Cart(val items: List<Item>, val owner: String)

class Bill(val sum: BigDecimal)
