// Linked directly into the Mod Lab executable. Mono caches the result of its
// first metadata-update check, before the launcher can read managed settings.
#include <stdlib.h>
#include <string.h>

__attribute__((constructor(101), used))
static void airspire_modlab_startup(void)
{
    const int rc = setenv("DOTNET_MODIFIABLE_ASSEMBLIES", "debug", 1);
    const char *value = getenv("DOTNET_MODIFIABLE_ASSEMBLIES");
    const int ready = rc == 0 && value && strcmp(value, "debug") == 0;
    setenv("AIRSPIRE_MONO_PREMAIN", ready ? "ready" : "failed", 1);
}
