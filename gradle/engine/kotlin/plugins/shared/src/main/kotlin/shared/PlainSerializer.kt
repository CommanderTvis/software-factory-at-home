package shared

import kotlinx.serialization.KSerializer
import kotlinx.serialization.descriptors.PrimitiveKind
import kotlinx.serialization.descriptors.PrimitiveSerialDescriptor
import kotlinx.serialization.encoding.Decoder
import kotlinx.serialization.encoding.Encoder

object PlainSerializer : KSerializer<Plain> {
    override val descriptor = PrimitiveSerialDescriptor("plain", PrimitiveKind.STRING)

    override fun serialize(encoder: Encoder, value: Plain) {
        encoder.encodeString(value.text)
    }

    override fun deserialize(decoder: Decoder): Plain {
        return Plain(decoder.decodeString())
    }
}
