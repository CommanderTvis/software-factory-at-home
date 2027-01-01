/* Обработчики SEH для кадров MSVC с канарейкой /GS и блоками __try/__except (x64 и arm64).
 * Лежат в отдельном объектном файле sfah_crt.lib, чтобы не тянуть __C_specific_handler без нужды. */

extern int __C_specific_handler(void *exc, void *frame, void *ctx, void *disp);

int __GSHandlerCheck_SEH(void *exc, void *frame, void *ctx, void *disp) {
    return __C_specific_handler(exc, frame, ctx, disp);
}

int __GSHandlerCheck_SEH_noexcept(void *exc, void *frame, void *ctx, void *disp) {
    return __C_specific_handler(exc, frame, ctx, disp);
}
