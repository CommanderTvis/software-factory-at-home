#include "common.h"

APP_EXPORT double app_wave(int step)
{
    double x = step * 0.1, term = x, sum = x;
    for (int i = 1; i < 12; i++) {
        term *= -x * x / ((2 * i) * (2 * i + 1));
        sum += term;
    }
    return sum;
}
