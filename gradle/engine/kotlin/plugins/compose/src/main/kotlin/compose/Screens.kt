package compose

import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import shared.Address

@Composable
fun Screen(cart: Cart, bill: Bill, address: Address) {
    var open by remember { mutableStateOf(false) }
    Row(cart.items.first()) { open = !open }
    Total(bill)
    Where(address)
}

@Composable
fun Total(bill: Bill) {
    println(bill.sum)
}

@Composable
fun Where(address: Address) {
    println(address.city)
}
