package graph

import lib.scale
import org.mapstruct.Mapper
import org.mapstruct.factory.Mappers

@Mapper
interface FuelMapper {
    fun view(fuel: Fuel): FuelView
}

class Engine {
    fun power() = Mappers.getMapper(FuelMapper::class.java).view(Fuel()).amount + scale(1)
}
