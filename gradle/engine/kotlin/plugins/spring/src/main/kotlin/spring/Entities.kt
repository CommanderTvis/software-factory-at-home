package spring

import jakarta.persistence.Entity
import jakarta.persistence.Id

@Entity
class User(@Id val id: Long, var name: String)

@Blank
class Draft(val title: String) {
    val size = title.length
}
