// Build as a standalone executable. No engine or runtime needed.
#include <assert.h>
#include "MonoEntry.c"

static int calls;
static int32_t expectedSize;
static void *out;
static const void *table[2];

static uint8_t init(void *handle, void *managed, const void **native, int32_t bytes) {
    assert(handle == &calls && managed == &out && native == table && bytes == expectedSize);
    assert(!godotsharp_game_main_init(handle, managed, native, bytes));
    ++calls;
    return 1;
}

int main(void) {
    expectedSize = (int32_t)sizeof(table);
    assert(!godotsharp_game_main_init(&calls, &out, table, expectedSize));
    assert(!airspire_install_mono(0));
    assert(airspire_install_mono(init));
    assert(!airspire_install_mono(init));
    assert(!godotsharp_game_main_init(&calls, 0, table, expectedSize));
    assert(!godotsharp_game_main_init(&calls, &out, 0, expectedSize));
    assert(!godotsharp_game_main_init(&calls, &out, table, 0));
    assert(godotsharp_game_main_init(&calls, &out, table, expectedSize));
    assert(!godotsharp_game_main_init(&calls, &out, table, expectedSize));
    assert(calls == 1);
    return 0;
}
