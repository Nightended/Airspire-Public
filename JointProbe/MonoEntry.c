// The engine still requests the Godot project framework. No runtime lives here.
// All calls happen on the UIKit main thread, before the first scene is created.
#include <stdbool.h>
#include <stdint.h>
typedef uint8_t (*Initialize)(void *, void *, const void **, int32_t);
static Initialize target;
static bool entered;

__attribute__((visibility("default")))
int airspire_install_mono(Initialize fn) {
    if (!fn || target || entered) return 0;
    target = fn;
    return 1;
}

__attribute__((visibility("default")))
bool godotsharp_game_main_init(void *handle, void *managed, const void **native, int32_t size) {
    if (!target || entered || !managed || !native || size <= 0) return false;
    entered = true;
    return target(handle, managed, native, size) == 1;
}
