#include "common.h"
#include <stdint.h>

APP_EXPORT uint32_t app_hash(const char *text)
{
    uint32_t hash = 2166136261u;
    while (*text)
        hash = (hash ^ (uint8_t)*text++) * 16777619u;
    return hash;
}
