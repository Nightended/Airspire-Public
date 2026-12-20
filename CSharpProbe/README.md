# Airspire Managed Probe (original fixture)

Open project.godot with Godot 4.5.1 .NET, not the standard edition. Use .NET 8 SDK (desktop) or .NET 9 SDK and the matching iOS workload on the Mac export runner; use matching .NET export templates. Set iOS export resources to all project resources so the runtime-loaded Fixture.tscn is bundled. Use an independent app identifier. No game files or external assemblies are needed.

1. Launch: C# READY, SIGNAL OK (37), BUNDLED SCENE OK, SAVE OK: 0 -> 1 for a fresh install.
2. Switch to the iPad Home screen, wait a few seconds, then return without killing the app. PAUSE and RESUME must each increase relative to the initial screen. Resume at first launch is not by itself proof.
3. Force quit and relaunch without uninstalling. Expected SAVE OK: 1 -> 2 (or highest previous count -> that count + 1); verify with screenshot.
4. Record export/build outcome separately from install and each on-device check.

The probe checks managed startup, Godot signal marshalling, packaged content, normal close/reopen persistence, and lifecycle callbacks. It does not prove dynamic assembly loading, sudden-power-loss safe saving, or compatibility with any third-party title.
