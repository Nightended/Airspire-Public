using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

// Restrict the fast negative path to the verified game's original properties.
// A name match (including overrides) still uses the game's own predicate.
// No property ordering, serialization, or save data is supplied by this index.
internal sealed class SavedPropertyFilter : IDisposable
{
    private readonly Assembly _game;
    private readonly HashSet<string> _names;
    private readonly Func<PropertyInfo, bool> _original, _filter;
    private readonly FieldInfo _slot;
    private readonly Action<string> _trace;
    private long _started, _allocated, _lastMs, _lastBytes;
    private int _tested, _candidates;

    internal static HashSet<string> Names(MetadataReader reader, int attributeToken, out int matches)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        matches = 0;
        foreach (var handle in reader.CustomAttributes)
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (attribute.Parent.Kind != HandleKind.PropertyDefinition ||
                attribute.Constructor.Kind != HandleKind.MethodDefinition) continue;
            var constructor = reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor);
            if (MetadataTokens.GetToken(constructor.GetDeclaringType()) != attributeToken) continue;
            var property = reader.GetPropertyDefinition((PropertyDefinitionHandle)attribute.Parent);
            names.Add(reader.GetString(property.Name));
            matches++;
        }
        return names;
    }

    internal static SavedPropertyFilter? Install(Assembly game, MetadataReader reader, Action<string> trace)
    {
        const string core = "MegaCrit.Sts2.Core.";
        var attribute = game.GetType(core + "Saves.Runs.SavedPropertyAttribute");
        if (attribute == null || reader.GetGuid(reader.GetModuleDefinition().Mvid) != game.ManifestModule.ModuleVersionId)
            return null;
        var names = Names(reader, attribute.MetadataToken, out int count);
        // Only v0.115.0 has been audited. Leave unknown caches or preinstalled
        // delegates alone, including any supplied by other extensions.
        if (count != 66 || names.Count != 53) return null;
        var type = game.GetType(core + "Multiplayer.Serialization.ModelIdSerializationCache+<>c", true)!;
        var slot = type.GetField("<>9__40_0");
        var instance = type.GetField("<>9")?.GetValue(null);
        var method = type.GetMethod("<CachePropertiesForType>b__40_0",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (slot?.FieldType != typeof(Func<PropertyInfo, bool>) || slot.GetValue(null) != null ||
            method == null || instance == null) return null;
        return new SavedPropertyFilter(game, names, method.CreateDelegate<Func<PropertyInfo, bool>>(instance), slot, trace);
    }

    private SavedPropertyFilter(Assembly game, HashSet<string> names, Func<PropertyInfo, bool> original,
        FieldInfo slot, Action<string> trace)
    {
        _game = game;
        _names = names;
        _original = original;
        _slot = slot;
        _trace = trace;
        _filter = Include;
        slot.SetValue(null, _filter);
    }

    private bool Include(PropertyInfo property)
    {
        if (_tested++ == 0)
        {
            _trace("saved-scan");
            _started = Environment.TickCount64;
            _allocated = GC.GetAllocatedBytesForCurrentThread();
        }
        // Record a lower bound without invoking a clock for every property.
        if ((_tested & 4095) == 0)
        {
            _lastMs = Environment.TickCount64 - _started;
            _lastBytes = GC.GetAllocatedBytesForCurrentThread() - _allocated;
        }
        if (!_names.Contains(property.Name) && property.DeclaringType?.Assembly == _game) return false;
        _candidates++;
        return _original(property);
    }

    internal bool HasRun => _tested != 0;

    internal void Report(Action<string> log)
    {
        if (_tested == 0) { log("DLL MOD saved filter unused"); return; }
        log($"DLL MOD saved properties tested={_tested} candidates={_candidates} " +
            $"sampledThrough={_tested & ~4095} sampledMs={_lastMs} sampledThreadBytes={_lastBytes}");
    }

    public void Dispose()
    {
        if (ReferenceEquals(_slot.GetValue(null), _filter)) _slot.SetValue(null, _original);
    }
}
