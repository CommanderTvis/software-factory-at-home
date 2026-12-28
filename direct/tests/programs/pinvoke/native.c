/* Вызываемая из .NET сторона: структуры всех классов SysV ABI, обратные вызовы, errno. */
#include <errno.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef struct { int8_t a; } S1;
typedef struct { int8_t a, b, c; } S3;
typedef struct { int32_t a; int8_t b; } S8;
typedef struct { int64_t a; int32_t b; } S16;
typedef struct { int64_t a, b, c; } S24;
typedef struct { float a, b; } F2;
typedef struct { float a, b, c; } F3;
typedef struct { double a; float b; } DF;
typedef struct { double a, b, c; } D3;
typedef struct { int32_t a; float b; } IF;
typedef struct { float a; int32_t b; double c; } FID;
typedef struct { double a; int64_t b; } DL;
typedef struct { void *p; double d; } PD;
typedef struct { S3 a; F2 b; } Nested;

int64_t mix_ints(int8_t a, uint8_t b, int16_t c, uint16_t d, int32_t e, uint32_t f, int64_t g, uint64_t h, int32_t i, int8_t j) { return a + b * 2 + c * 3 + d * 4 + e * 5LL + f * 6LL + g * 7 + (int64_t)h * 8 + i * 9LL + j * 10; }
double mix_floats(float a, double b, int c, float d, double e, float f, double g, float h, double i, float j, double k, int l) { return a + b * 2 + c * 3 + d * 4 + e * 5 + f * 6 + g * 7 + h * 8 + i * 9 + j * 10 + k * 11 + l * 12; }
S1 s1(S1 x) { x.a++; return x; }
S3 s3(S3 x, int y) { x.a += y; x.b -= y; x.c ^= y; return x; }
S8 s8(S8 x) { x.a *= 2; x.b = -x.b; return x; }
S16 s16(int a, S16 x, int b) { x.a += a; x.b += b; return x; }
S24 s24(S24 x, S24 *y) { x.a += y->c; x.b += y->b; x.c += y->a; y->a = 100; return x; }
F2 f2(F2 x, float y) { x.a += y; x.b *= y; return x; }
F3 f3(F3 x) { F3 r = { x.c, x.a, x.b }; return r; }
DF df(DF x) { x.a /= 2; x.b /= 2; return x; }
D3 d3(D3 x, double y) { x.a += y; x.b += y; x.c += y; return x; }
IF if_(IF x) { x.a++; x.b += 0.5f; return x; }
FID fid(FID x) { x.a++; x.b++; x.c++; return x; }
DL dl(DL x) { x.a++; x.b++; return x; }
PD pd(PD x) { x.d += *(int *)x.p; return x; }
Nested nested(Nested x) { x.a.c = 9; x.b.b += 1; return x; }
double spill(S16 a, S16 b, S16 c, S16 d, DL e, F2 f, D3 g, IF h, int i) { return a.a + b.a * 2 + c.a * 3 + d.b * 4 + e.a * 5 + e.b * 6 + f.b * 7 + g.c * 8 + h.a * 9 + h.b * 10 + i * 11; }

typedef DL (*callback)(int a, S24 b, FID c, double d, const char *e);
double call_back(callback f, int n) {
    double sum = 0;
    for (int i = 0; i < n; i++) {
        S24 b = { i, i * 2, i * 3 };
        FID c = { i + 0.5f, i, i * 1.5 };
        char text[20];
        sprintf(text, "call%d", i);
        DL r = f(i, b, c, i / 2.0, text);
        sum += r.a * r.b;
    }
    return sum;
}
int fails(int code) { errno = code; return -1; }
int text_length(const char *s) { return s ? (int)strlen(s) : -1; }
int wide_length(const uint16_t *s) { int n = 0; while (s[n]) n++; return n; }
void fill(char *buffer, int size) { snprintf(buffer, size, "filled %d", size); }
char *make_text(void) { return strdup("из C"); }
int sum_array(const int32_t *items, int n) { int s = 0; for (int i = 0; i < n; i++) s += items[i]; return s; }
void bump_array(int32_t *items, int n) { for (int i = 0; i < n; i++) items[i]++; }
int8_t negate(int8_t b) { return !b; }
int variadic(int n, ...) { va_list l; va_start(l, n); int s = 0; for (int i = 0; i < n; i++) s += va_arg(l, int); va_end(l); return s; }
