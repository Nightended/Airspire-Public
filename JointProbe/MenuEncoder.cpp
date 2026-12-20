#include <astcenc.h>
#include <cstdint>

// One worker, one tightly packed RGBA surface, no mip levels.
extern "C" __attribute__((visibility("default")))
int airspire_astc(uint8_t *rgba, int w, int h, uint8_t *dst, int capacity) noexcept {
    if (!rgba || !dst || w <= 0 || h <= 0 || w > 3000 || h > 3000 ||
        (w % 4) || (h % 4) || capacity != w * h) return -1;
    astcenc_config config{};
    astcenc_context *ctx = nullptr;
    int result = -2;
    try {
        if (astcenc_config_init(ASTCENC_PRF_LDR, 4, 4, 1, ASTCENC_PRE_FASTEST, 0, &config)
            != ASTCENC_SUCCESS) return -3;
        if (astcenc_context_alloc(&config, 1, &ctx) != ASTCENC_SUCCESS) return -4;
        void *planes[] = {rgba};
        astcenc_image input{unsigned(w), unsigned(h), 1, ASTCENC_TYPE_U8, planes};
        astcenc_swizzle swizzle{ASTCENC_SWZ_R, ASTCENC_SWZ_G, ASTCENC_SWZ_B, ASTCENC_SWZ_A};
        result = int(astcenc_compress_image(ctx, &input, &swizzle, dst, capacity, 0));
    } catch (...) {
        result = -5;
    }
    if (ctx) astcenc_context_free(ctx);
    return result;
}
