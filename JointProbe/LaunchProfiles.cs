using System;
using System.Collections.Generic;
using System.IO;
using Godot;

internal enum GameLayout { Adaptive, Tablet4By3, Wide16By9 }

internal readonly record struct LaunchOptions(bool PauseBeforeMenu, bool MenuParticlesOff,
    bool AnimatedBackdropOff, bool WarmEffects, bool StagedPreload, int RequestLimit, bool PerfHud,
    GameLayout Layout = GameLayout.Adaptive, bool NativeGraphics = false, bool TouchAssist = false, int ReaderScale = 120,
    bool Snapshots = false, bool ConfirmCards = true, bool ConfirmRelics = true, bool CardGestures = false,
    bool PowerSaving = false, bool HighFps = false, bool BuiltinRestart = true, bool RecordFrames = false, bool FastModStartup = true, bool ExtraAstc = true, bool SparkPool = false, bool RoomMemory = true,
    bool TwoFingerReader = false, int HoldMs = 500)
{
    internal static LaunchOptions Default => new(true, true, false, true, true, 2, false);
}

internal sealed record LaunchProfile(string Id, string Name, LaunchOptions Options, bool BuiltIn = false);

internal sealed class LaunchProfiles
{
    private const string Selection = "launcher";
    private readonly string _path;
    private List<LaunchProfile> _entries = new() {
        new("default", "Default", LaunchOptions.Default, true),
        new("diagnostics", "Diagnostics", LaunchOptions.Default with { WarmEffects = false, PerfHud = true, RecordFrames = true }, true)
    };

    internal LaunchProfiles(string path)
    {
        _path = path;
        Active = _entries[0];
    }
    internal IReadOnlyList<LaunchProfile> Entries => _entries;
    internal LaunchProfile Active { get; private set; }

    internal void Load()
    {
        Active = _entries[0];
        if (!File.Exists(_path)) return;
        var config = new ConfigFile();
        if (config.Load(_path) != Error.Ok) throw new InvalidDataException("Could not read saved launch configurations");

        foreach (string id in config.GetSections())
        {
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            var name = config.GetValue(id, "name", "").AsString();
            if (!ValidName(name) || _entries.Exists(item => SameName(item.Name, name))) continue;
            int limit = config.GetValue(id, "requests", 2).AsInt32();
            int readerScale = config.GetValue(id, "reader_scale", 120).AsInt32();
            var layout = (GameLayout)config.GetValue(id, "layout", 0).AsInt32();
            _entries.Add(new LaunchProfile(id, name, new LaunchOptions(
                config.GetValue(id, "pause", true).AsBool(),
                config.GetValue(id, "particles_off", true).AsBool(),
                config.GetValue(id, "backdrop_off", false).AsBool(),
                config.GetValue(id, "warm_effects", true).AsBool(),
                config.GetValue(id, "staged_preload", true).AsBool(),
                limit == 1 ? 1 : 2,
                config.GetValue(id, "perf_hud", false).AsBool(),
                Enum.IsDefined(layout) ? layout : GameLayout.Adaptive,
                config.GetValue(id, "native_graphics", false).AsBool(),
                config.GetValue(id, "touch_assist", false).AsBool(),
                readerScale is 100 or 140 ? readerScale : 120,
                config.GetValue(id, "snapshots", false).AsBool(),
                config.GetValue(id, "confirm_cards", true).AsBool(),
                config.GetValue(id, "confirm_relics", true).AsBool(),
                config.GetValue(id, "card_gestures", false).AsBool(),
                config.GetValue(id, "power_saving", false).AsBool(),
                config.GetValue(id, "high_fps", false).AsBool(),
                config.GetValue(id, "builtin_restart", true).AsBool(),
                config.GetValue(id, "record_frames", false).AsBool(),
                config.GetValue(id, "fast_mod_startup", config.GetValue(id, "fast_baselib", true)).AsBool(),
                config.GetValue(id, "extra_astc", true).AsBool(),
                config.GetValue(id, "spark_pool", false).AsBool(),
                config.GetValue(id, "room_memory", true).AsBool(),
                config.GetValue(id, "two_finger_reader", false).AsBool(),
                config.GetValue(id, "hold_ms", 500).AsInt32() switch { 350 => 350, 750 => 750, _ => 500 })));
        }

        string active = config.GetValue(Selection, "active", "default").AsString();
        Active = _entries.Find(item => item.Id == active) ?? _entries[0];
    }

    internal void Use(LaunchProfile profile) => Publish(_entries, profile);

    internal void SaveCopy(string name, LaunchOptions options)
    {
        name = name.Trim();
        if (!ValidName(name)) throw new InvalidDataException("Enter a name of 1–28 characters.");
        if (_entries.Exists(item => SameName(item.Name, name)))
            throw new InvalidDataException("A configuration already uses that name.");
        var profile = new LaunchProfile(Guid.NewGuid().ToString("N"), name, options);
        var updated = new List<LaunchProfile>(_entries) { profile };
        Publish(updated, profile);
    }

    internal void Update(LaunchOptions options)
    {
        if (Active.BuiltIn) throw new InvalidDataException("Save a copy to customize this configuration.");
        int index = _entries.IndexOf(Active);
        var updated = new List<LaunchProfile>(_entries);
        var profile = Active with { Options = options };
        updated[index] = profile;
        Publish(updated, profile);
    }

    private void Publish(List<LaunchProfile> entries, LaunchProfile active)
    {
        var config = new ConfigFile();
        config.SetValue(Selection, "active", active.Id);
        foreach (var item in entries)
        {
            if (item.BuiltIn) continue;
            var options = item.Options;
            config.SetValue(item.Id, "name", item.Name);
            config.SetValue(item.Id, "pause", options.PauseBeforeMenu);
            config.SetValue(item.Id, "particles_off", options.MenuParticlesOff);
            config.SetValue(item.Id, "backdrop_off", options.AnimatedBackdropOff);
            config.SetValue(item.Id, "warm_effects", options.WarmEffects);
            config.SetValue(item.Id, "staged_preload", options.StagedPreload);
            config.SetValue(item.Id, "requests", options.RequestLimit);
            config.SetValue(item.Id, "perf_hud", options.PerfHud);
            config.SetValue(item.Id, "layout", (int)options.Layout);
            config.SetValue(item.Id, "native_graphics", options.NativeGraphics);
            config.SetValue(item.Id, "touch_assist", options.TouchAssist);
            config.SetValue(item.Id, "reader_scale", options.ReaderScale);
            config.SetValue(item.Id, "snapshots", options.Snapshots);
            config.SetValue(item.Id, "confirm_cards", options.ConfirmCards);
            config.SetValue(item.Id, "confirm_relics", options.ConfirmRelics);
            config.SetValue(item.Id, "card_gestures", options.CardGestures);
            config.SetValue(item.Id, "power_saving", options.PowerSaving);
            config.SetValue(item.Id, "high_fps", options.HighFps);
            config.SetValue(item.Id, "builtin_restart", options.BuiltinRestart);
            config.SetValue(item.Id, "record_frames", options.RecordFrames);
            config.SetValue(item.Id, "fast_mod_startup", options.FastModStartup);
            config.SetValue(item.Id, "extra_astc", options.ExtraAstc);
            config.SetValue(item.Id, "spark_pool", options.SparkPool);
            config.SetValue(item.Id, "room_memory", options.RoomMemory);
            config.SetValue(item.Id, "two_finger_reader", options.TwoFingerReader);
            config.SetValue(item.Id, "hold_ms", options.HoldMs);
        }

        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, config.EncodeToText());
            File.Move(temporary, _path, overwrite: true);
        }
        finally { File.Delete(temporary); }
        _entries = entries;
        Active = active;
    }

    private static bool ValidName(string name) => name.Length is > 0 and <= 28 &&
        name == name.Trim() && !Array.Exists(name.ToCharArray(), char.IsControl);

    private static bool SameName(string first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}
