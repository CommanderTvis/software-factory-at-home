package graph

import org.mapstruct.Mapper

@Mapper
interface SpareMapper {
    fun back(view: FuelView): Fuel
}
