using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

// Mono can run beforefieldinit static constructors during Activator.CreateInstance.
// The Windows manifest is not a dependency order. Only use it with the pinned,
// verified base manifest. Do not instantiate models twice or alter the source DLL.
internal static class ModelOrder
{
    const string ManifestHash = "CC1B4D7C80F0D34BF3D4DE085BF9CD8068B94A325614949009E0AE75CA8CED1A";
    const int Count = 1868;

    // Zero-based AbstractModelSubtypes.All indices. Each pair postpones a
    // consumer until its LAST direct ModelDb lookup target has been registered.
    static readonly (int Consumer, int Last)[] WaitFor = {
        (26,814),    // BlitzRunModel -> six enchantments including Sharp
        (820,1016),  // BowlbugsNormal
        (830,1029),  // CultistsNormal
        (840,1123),  // FlyconidNormal
        (879,1120),  // RubyRaidersNormal
        (889,1124), (890,1124), // slime encounters
        (923,1850), (927,1718), (931,1644), // Darv, DollRoom, FakeMerchant
        (1038,1131)  // Fabricator
    };

    internal static int[] Plan(string[] names)
    {
        if (names.Length != Count ||
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",names)))) != ManifestHash)
            throw new InvalidDataException("MODEL MANIFEST");
        return Schedule();
    }

    internal static int[] Schedule()
    {
        var deferred = new HashSet<int>();
        foreach (var pair in WaitFor)
            if (pair.Consumer >= pair.Last || pair.Last >= Count || !deferred.Add(pair.Consumer))
                throw new InvalidDataException("MODEL DEPENDENCY");
        var order = new List<int>(Count);
        for (int i=0; i<Count; i++)
        {
            if (deferred.Contains(i)) continue;
            order.Add(i);
            foreach (var pair in WaitFor)
                if (pair.Last == i) order.Add(pair.Consumer);
        }
        if (order.Count != Count) throw new InvalidDataException("MODEL ORDER");
        return order.ToArray();
    }

    internal static Type[] Discover(Type parent, IEnumerable<Type> candidates)
    {
        var types = new List<Type>();
        var seen = new HashSet<Type>();
        foreach (var type in candidates)
        {
            if (type.IsAbstract || !type.IsSubclassOf(parent) || !seen.Add(type)) continue;
            if (type.ContainsGenericParameters || type.GetConstructor(Type.EmptyTypes) == null)
                throw new InvalidDataException("Model needs a public parameterless constructor: " + type.FullName);
            types.Add(type);
        }
        return types.ToArray();
    }

    // Check the instances created by the game. Calling GetId here or earlier
    // would run Mod hooks again and can give incorrect results for prefixed IDs.
    internal static void CheckRegistration(Type[] expected, IDictionary entries, bool allowAdditional = false)
    {
        var registered = new HashSet<Type>(entries.Count);
        foreach (object? model in entries.Values)
            if (model == null || !registered.Add(model.GetType()))
                throw new InvalidDataException("MODEL NULL OR DUPLICATE INSTANCE TYPE");
        foreach (var type in expected)
            if (!registered.Remove(type))
                throw new InvalidDataException("Missing model or duplicate model ID: " + type.FullName);
        if (!allowAdditional && registered.Count != 0)
            throw new InvalidDataException("MODEL COUNT " + entries.Count);
    }

    internal static Registration Prepare(Assembly game, Action<string> log, Type[] extra, bool mods)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        const string prefix = "MegaCrit.Sts2.Core.Models.";
        var manifest = game.GetType(prefix+"AbstractModelSubtypes",true)!;
        var db = game.GetType(prefix+"ModelDb",true)!;
        var cache = db.GetField("_allAbstractModelSubtypes",flags);
        if (cache == null || cache.IsInitOnly || cache.FieldType != typeof(Type[]) ||
            cache.GetValue(null) != null ||
            db.GetField("_contentById",flags)?.GetValue(null) is not IDictionary entries || entries.Count != 0)
            throw new InvalidDataException("MODEL DB NOT EMPTY OR UNKNOWN");
        // The normal getter also queries ModManager, which is not ready at this stage.
        if (manifest.GetProperty("All",flags)?.GetValue(null) is not Type[] original)
            throw new InvalidDataException("MODEL LIST");
        var names = Array.ConvertAll(original,t => t.Assembly == game ? t.FullName! : "");
        var order = Plan(names);
        var scheduled = Array.ConvertAll(order,i => original[i]);
        if (extra is { Length: > 0 })
        {
            Array.Resize(ref scheduled, Count + extra.Length);
            extra.CopyTo(scheduled, Count);
        }
        if (mods && !ReferenceEquals(original, manifest.GetProperty("All",flags)!.GetValue(null)))
            throw new InvalidDataException("MODEL MANIFEST NOT STABLE");
        log($"MODEL PLAN {Count} deferred={WaitFor.Length} Sharp before BlitzRunModel guard={mods} extra={extra.Length}");
        return new Registration(original, scheduled, cache, entries, log, mods);
    }

    // RitsuLib invalidates both reflection caches before Init. Keep the input
    // to the game's own getter ordered across any number of rebuilds. Never
    // put mod types in the base array or resolve their IDs before PatchAll.
    internal sealed class Registration : IDisposable
    {
        readonly Type[] manifest;
        readonly FieldInfo cache;
        readonly IDictionary entries;
        readonly Action<string> log;
        Type[]? saved, plan, published;
        int last = -1;

        internal Registration(Type[] manifest, Type[] scheduled, FieldInfo cache,
            IDictionary entries, Action<string> log, bool guard)
        {
            this.manifest = manifest;
            this.cache = cache;
            this.entries = entries;
            this.log = log;
            plan = scheduled;
            if (guard) saved = (Type[])manifest.Clone();
            try
            {
                if (guard) Array.Copy(scheduled, manifest, manifest.Length);
                // A mod can also mutate the returned array in place.
                published = guard ? (Type[])scheduled.Clone() : scheduled;
                cache.SetValue(null, published);
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            if (plan == null) return;
            if (saved != null) saved.CopyTo(manifest, 0);
            saved = published = null;
            plan = null;
            // The next read rebuilds the canonical order for serialization.
            cache.SetValue(null, null);
        }

        internal void Check(bool final)
        {
            if (plan == null) return;
            int count = entries.Count;
            var current = (Type[]?)cache.GetValue(null);
            int expected = Math.Max(plan.Length, current?.Length ?? 0);
            if (last != count)
                log($"MODEL REGISTERED {count}/{expected} cache=" +
                    (current == null ? "cleared" : ReferenceEquals(current, published) ? "planned" : "rebuilt"));
            last = count;
            if (!final && count < expected) return;
            try
            {
                // A later refresh can leave a null cache even after Init.
                // The game's actual instances are authoritative in that case.
                if (current != null && !ReferenceEquals(current, plan))
                {
                    if (current.Length < manifest.Length)
                        throw new InvalidDataException("MODEL CACHE SHORT");
                    for (int i = 0; i < manifest.Length; i++)
                        if (current[i] != plan[i])
                            throw new InvalidDataException("MODEL CACHE ORDER " + i);
                    // Mod discovery order may differ. Require the original
                    // selection AND any additional types the getter discovered.
                    var discovered = new HashSet<Type>(current);
                    if (discovered.Count != current.Length || !discovered.IsSupersetOf(plan))
                        throw new InvalidDataException("MODEL CACHE MISSING OR DUPLICATE TYPES");
                }
                CheckRegistration(current ?? plan, entries, allowAdditional: saved != null && current == null);
                if (count > plan.Length) log($"MODEL additional={count - plan.Length} verified={count}");
            }
            finally { Dispose(); }
            log("MODEL PLAN released");
        }
    }
}

// Stage only the game's own atlas list, on the main thread. LoadAllAtlases
// remains intact and will check the cache or finish any outstanding work.
internal sealed class AtlasStage
{
    readonly string[] names;
    readonly Func<string,bool> loaded;
    readonly Action<string> load;
    int index;

    internal AtlasStage(string[] names, Func<string,bool> loaded, Action<string> load)
    {
        this.names = names;
        this.loaded = loaded;
        this.load = load;
    }

    internal static AtlasStage Bind(Assembly game)
    {
        var type = game.GetType("MegaCrit.Sts2.Core.Assets.AtlasManager",true)!;
        var names = type.GetField("_knownAtlases", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as string[];
        if (names == null || names.Length != 13) throw new InvalidDataException("ATLAS LIST");
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        return new AtlasStage(names,
            type.GetMethod("IsAtlasLoaded",flags)!.CreateDelegate<Func<string,bool>>(),
            type.GetMethod("LoadAtlas",flags)!.CreateDelegate<Action<string>>());
    }

    internal string? Step()
    {
        while (index < names.Length)
        {
            string name = names[index++];
            if (loaded(name)) continue;
            load(name);
            if (!loaded(name)) throw new InvalidDataException("ATLAS NOT CACHED");
            return name;
        }
        return null;
    }
}
