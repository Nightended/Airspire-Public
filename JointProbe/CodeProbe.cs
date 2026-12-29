using System;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Security.Cryptography;

// Legacy modes inspect private copies. Unified explicitly shares the engine API.
internal static partial class CodeProbe
{
    const string Deps = "AirspireDeps.zip";
    const string Game = "sts2";
    const string Api = "GodotSharp";
    const string Data = "data_sts2_windows_x86_64";
    internal const string ArchiveHash = "3cbd15185fffae90d464c9c6f1faad564869ac498c56b36978ac211d456b2cd4";
    const string GameHash = "395dc11003ea6abed934d9ce13cec62c151715b30399a0d7805978a4e3bdbbf0";
    const string ApiHash = "0e4897ecdfb31456a97c7d8028dfb8d7dbdc632e2f73fc9b438d7b266a139289";
    static readonly HashSet<int> Attempts = new();

#if AIRSPIRE_HARMONY_PROOF
    // In the pinned Mono CoreLib, 1 queries the component only. 0 also tests
    // its cached environment decision. Neither call applies a metadata delta.
    [System.Diagnostics.CodeAnalysis.DynamicDependency("ApplyUpdateEnabled", typeof(MetadataUpdater))]
    private static void LogUpdateState(Action<string> log)
    {
        var marker = Environment.GetEnvironmentVariable("AIRSPIRE_MONO_PREMAIN");
        string startup = marker == "ready" ? "ready" : marker == "failed" ? "failed" : "missing";
        try
        {
            var check = typeof(MetadataUpdater).GetMethod("ApplyUpdateEnabled",
                BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(int) }, null);
            if (check == null || check.ReturnType != typeof(int))
            {
                log($"HARMONY native premain={startup} query=unavailable");
                return;
            }
            bool ReadFlag(int mode) => (int)check.Invoke(null, new object[] { mode })! != 0;
            bool component = ReadFlag(1);
            bool first = ReadFlag(0);
            bool repeat = ReadFlag(0);
            log($"HARMONY native premain={startup} component={component} enabled={first} repeat={repeat}");
        }
        catch (Exception error)
        {
            log($"HARMONY native premain={startup} query={error.GetType().Name}");
        }
    }

    internal static string ProbeHarmony(string documents, Action<string> log)
    {
        if (!MonoEntry.Ready || !Host.ModLabEnabled ||
            Attempts.Contains(10) || Attempts.Contains(11))
            throw new InvalidDataException("Restart Mod Lab before the Harmony proof.");
        // Only the deterministic output of the pinned NuGet Harmony rewriter.
        byte[] harmony;
        try { harmony = Read(Path.Combine(InputCheck.RuntimeFolder(documents), DllModLaunch.HarmonyName), DllModAudit.HarmonySize, DllModLaunch.HarmonySha); }
        catch (InvalidDataException e) when (e.Message == "HASH " + DllModLaunch.HarmonyName ||
                                             e.Message == "SIZE " + DllModLaunch.HarmonyName)
        {
            log("HARMONY bridge mismatch / " + e.Message);
            return "HARMONY BLOCKED / Replace Airspire-Harmony.bin with this build's version.";
        }
        using var source = typeof(CodeProbe).Assembly.GetManifestResourceStream("AirspireHarmonyFixture.bin")
            ?? throw new InvalidDataException("Missing synthetic Harmony fixture.");
        var fixture = new byte[checked((int)source.Length)];
        source.ReadExactly(fixture);
        DllModLaunch.RecordProof("");
        bool configured = AppContext.TryGetSwitch("System.Reflection.Metadata.MetadataUpdater.IsSupported", out bool enabled);
        bool debug = string.Equals(Environment.GetEnvironmentVariable("DOTNET_MODIFIABLE_ASSEMBLIES"), "debug",
            StringComparison.OrdinalIgnoreCase);
        bool compiled = System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled;
        log($"HARMONY runtime config={(configured ? enabled.ToString() : "unset")} debug={debug} supported={MetadataUpdater.IsSupported} compiled={compiled}");
        LogUpdateState(log);
        // A capability check alone has not modified any assemblies. Leave vanilla boot available.
        if (!MetadataUpdater.IsSupported) return "HARMONY BLOCKED / Mono metadata updates unavailable";
        if (compiled) return "HARMONY BLOCKED / Expected the iOS interpreter";
        Attempts.Add(11);
        string result = Airspire.ModInterop.HarmonyProof.Run(harmony, fixture, log, requireInterpreter: true, genericResult: DllModLaunch.RecordGenericProof);
        DllModLaunch.RecordProof(result);
        // Run has disposed the synthetic hooks. Keep the boot interlock on any exception.
        if (result.StartsWith(DllModLaunch.ProofPassed, StringComparison.Ordinal)) Attempts.Remove(11);
        return result;
    }
#endif

    static void Inspect(string path, bool folder)
    {
        var name = Path.GetFileName(path);
        if (!(folder ? Directory.Exists(path) : File.Exists(path)))
            throw new InvalidDataException("MISSING " + name);
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException("LINK " + name);
    }

    internal static byte[] Read(string path, int size, string expected)
    {
        Inspect(path, false);
        using var stream = File.OpenRead(path);
        string name = Path.GetFileName(path);
        if (stream.Length != size) throw new InvalidDataException("SIZE " + name);
        byte[] bytes = new byte[size];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || !CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(bytes), Convert.FromHexString(expected)))
            throw new InvalidDataException("HASH " + name);
        return bytes;
    }

    // Windows 0.115.0, OneTimeInitialization.ExecuteDeferred IL_0060.
    // This static void call has no arguments or result. Leave the atlas,
    // model and formatter initialization on either side of it intact.
    internal static void SkipDesktopJitWarmup(byte[] image)
    {
        const int offset = 0x123e88;
        const string patched = "6a982b7b27f0a7199d9ff5924e1c588e71cf7e88a158f9790d1f779faa43e3b3";
        if (image.Length != 10914816 ||
            !SHA256.HashData(image).AsSpan().SequenceEqual(Convert.FromHexString(GameHash)) ||
            !image.AsSpan(offset,5).SequenceEqual(Convert.FromHexString("283D550006")))
            throw new InvalidDataException("JIT WARMUP SOURCE");
        image.AsSpan(offset,5).Clear(); // five IL nops, preserving all offsets
        if (!SHA256.HashData(image).AsSpan().SequenceEqual(Convert.FromHexString(patched)))
            throw new InvalidDataException("JIT WARMUP RESULT");
    }

    // ProcessLoadingQueue compares _loading.Count with ldc.i4 128. Preserve
    // instruction width and branch offsets. Input is the verified in-memory copy.
    private static string QueueHash(int limit) => limit switch
    {
        1 => "480365e2e3b5d08eac04585e8376c62af6ab34fbaa824930fdf5468b5c9982e1",
        2 => "9e7084de94745a574b648c63b9b9d382038d0a5be044b197b36720a714eeea2d",
        _ => throw new ArgumentOutOfRangeException(nameof(limit))
    };

    internal static void LimitRequests(byte[] image, int limit)
    {
        string expected = QueueHash(limit);
        const int operand=0x167974;
        if (!SHA256.HashData(image).AsSpan().SequenceEqual(Convert.FromHexString(
            "6a982b7b27f0a7199d9ff5924e1c588e71cf7e88a158f9790d1f779faa43e3b3")) ||
            !image.AsSpan(operand-1,7).SequenceEqual(Convert.FromHexString("20800000002F4E")))
            throw new InvalidDataException("QUEUE SOURCE");
        image[operand]=(byte)limit;
        if (!SHA256.HashData(image).AsSpan().SequenceEqual(Convert.FromHexString(expected)))
            throw new InvalidDataException("QUEUE RESULT");
    }

    // The original NGame.Quit saves settings and profile data and clears its
    // caches before the final SceneTree.Quit(0), which does not exit on iOS.
    // Signal the local host at that exact point using GD.Print and an existing
    // user string. The host checks for reported save failures before exiting.
    private static string QuitHash(int limit) => limit switch
    {
        1 => "b60be40860e9ba6d05f9e302417b96df55ead49dcf6e0b5cbcb42ade8d9381eb",
        2 => "a2be2e2acb338e25145ff5c374f6e1699c6e76b386389fa139eacad8666f80b4",
        _ => throw new ArgumentOutOfRangeException(nameof(limit))
    };

    internal static void RouteTestQuit(byte[] image, int limit)
    {
        const int offset = 0x16d2f0;
        string expected = QuitHash(limit);
        if (!SHA256.HashData(image).AsSpan().SequenceEqual(Convert.FromHexString(QueueHash(limit))) ||
            !image.AsSpan(offset,13).SequenceEqual(Convert.FromHexString("0228611d000a166ff41c000a2a")))
            throw new InvalidDataException("QUIT SOURCE");
        Convert.FromHexString("72a5d80470289b19000a00002a").CopyTo(image,offset);
        if (!SHA256.HashData(image).AsSpan().SequenceEqual(Convert.FromHexString(expected)))
            throw new InvalidDataException("QUIT RESULT");
    }

    // LoadRunAssets builds [CommonAssets, RunSet] before the original union,
    // cache eviction and completion await. Swap only the two array indices so
    // the current run's assets are enumerated first; retain both full sets.
    internal static void PreferRunResources(byte[] image, int limit)
    {
        const int offset = 0x4808a8;
        string expected = RunHash(limit);
        if (!SHA256.HashData(image).AsSpan().SequenceEqual(Convert.FromHexString(QuitHash(limit))) ||
            !image.AsSpan(offset,15).SequenceEqual(Convert.FromHexString("1628b9640006a2251728bb640006a2")))
            throw new InvalidDataException("RUN PRIORITY SOURCE");
        image[offset]=0x17;
        image[offset+8]=0x16;
        if (!SHA256.HashData(image).AsSpan().SequenceEqual(Convert.FromHexString(expected)))
            throw new InvalidDataException("RUN PRIORITY RESULT");
    }

    private static string RunHash(int limit) => limit switch
    {
        1 => "70702bc3563db87311dc32dced8eb40d27d0a6cd053d9c986297059df00d5126",
        2 => "5297848d8e730cae95fcdaaecc70f77e9991bd54563a95bfb6f68a148a2b54ac",
        _ => throw new ArgumentOutOfRangeException(nameof(limit))
    };

    // v0.115.0 AssetCache.DisposeAtEndOfFrame. Like the Android lifecycle
    // guard, leave cache removal intact. Only ShaderMaterial wrappers held
    // by transitions and pooled UI defer to Godot/GC lifetime on iOS.
    internal static void PreserveShaderOwners(byte[] image)
    {
        const int offset = 0x16711c;
        var expected = Convert.FromHexString(
            "1b30020078000000b413001173ccca00060a06027dbf88000406037dc0880004" +
            "067bc08800042c0d067bc0880004287714000a2d012a");
        if (image.Length < offset + expected.Length ||
            !image.AsSpan(offset, expected.Length).SequenceEqual(expected))
            throw new InvalidDataException("SHADER OWNER SOURCE");
        // IL_0014: null or ShaderMaterial -> existing ret at IL_0029.
        // Otherwise keep IsInstanceValid and the original disposal path.
        Convert.FromHexString("032c120375470000012d0a03287714000a2d030000")
            .CopyTo(image, offset + 12 + 0x14);
    }

    // v0.115.0 OsDebugInfo.LogSystemInfo: return Task.CompletedTask before
    // the desktop async state machine probes DXGI. Preserve header and RVAs.
    internal static void SkipDesktopSystemInfo(byte[] image)
    {
        const int offset = 0x148084;
        var expected = Convert.FromHexString(
            "133002002f000000b6110011120028ff00000a7d647e00041200157d637e0004" +
            "12007c647e00041200285d1a002b12007c647e0004280101000a2a");
        if (image.Length < offset + expected.Length || !image.AsSpan(offset, expected.Length).SequenceEqual(expected))
            throw new InvalidDataException("SYSTEM INFO SOURCE");
        var body = image.AsSpan(offset + 12, expected.Length - 12);
        body.Clear();
        Convert.FromHexString("28fd0d000a2a").CopyTo(body[^6..]);
    }

    // NCard.Reload tests four memoized materials for CLR null. A pooled card
    // may outlive AssetCache.UnloadMissedCacheAssets and keep a disposed wrapper.
    // Remove just ldarg.0/ldfld/brtrue.s so the existing per-branch cache lookup
    // always runs. No extra resource owner, changes to draw logic or IL offsets.
    internal static void RefreshCardMaterials(byte[] image, int limit)
    {
        if (!SHA256.HashData(image).AsSpan().SequenceEqual(Convert.FromHexString(RunHash(limit))))
            throw new InvalidDataException("CARD MATERIAL SOURCE");
        int[] guards = { 0x335077, 0x335097, 0x3350c7, 0x33511c };
        for (int i = 0; i < guards.Length; i++)
        {
            byte[] guard = { 0x02, 0x7b, (byte)(0x64+i), 0x36, 0, 4, 0x2d, 0x15 };
            if (!image.AsSpan(guards[i], 8).SequenceEqual(guard))
                throw new InvalidDataException("CARD MATERIAL GUARD");
        }
        foreach (int offset in guards) image.AsSpan(offset, 8).Clear();
        string expected = limit == 1
            ? "f1cbf9fd8b1b66bee890ddbf1e46006a5cdcb4e138e9fedb8e2b1f37f908f1ce"
            : "d622e31698e313e3539baaf4fb2f7a47aa60655121e8d6fb092c7656cb56a0c3";
        if (!SHA256.HashData(image).AsSpan().SequenceEqual(Convert.FromHexString(expected)))
            throw new InvalidDataException("CARD MATERIAL RESULT");
    }

    internal static void CheckGuard()
    {
        var folder = Directory.CreateTempSubdirectory("airspire-pin-");
        string path = Path.Combine(folder.FullName, "fixture.bin");
        try
        {
            byte[] fixture = { 2, 7, 1 };
            string digest = Convert.ToHexString(SHA256.HashData(fixture));
            void Reject(string reason)
            {
                try { Read(path, fixture.Length, digest); }
                catch (InvalidDataException ex) when (ex.Message.StartsWith(reason,StringComparison.Ordinal)) { return; }
                throw new Exception("Expected "+reason);
            }
            Reject("MISSING");
            File.WriteAllBytes(path, new byte[1]);
            Reject("SIZE");
            File.WriteAllBytes(path, new byte[fixture.Length]);
            Reject("HASH");
            File.WriteAllBytes(path,fixture);
            Read(path,fixture.Length,digest);
        }
        finally { folder.Delete(true); }
    }

    static Dictionary<string,byte[]> Inputs(string docs, string sdk)
    {
        string folder = Path.Combine(docs, "Game");
        Inspect(folder, true);
        folder = Path.Combine(folder, Data);
        Inspect(folder, true);
        var inputs = new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase);
        inputs.Add(Api, Read(sdk, 5613568, ApiHash));
        var archive = Read(Path.Combine(Environment.GetEnvironmentVariable("AIRSPIRE_RUNTIME") ?? docs, Deps), 4813952, ArchiveHash);
        using var zip = new ZipArchive(new MemoryStream(archive,false),ZipArchiveMode.Read);
        if (zip.Entries.Count != 12) throw new InvalidDataException("DEPENDENCY COUNT");
        foreach (var entry in zip.Entries)
        {
            byte[] bytes = new byte[checked((int)entry.Length)];
            using var file = entry.Open();
            file.ReadExactly(bytes);
            inputs.Add(Path.GetFileNameWithoutExtension(entry.Name),bytes);
        }
        inputs.Add(Game, Read(Path.Combine(folder,"sts2.dll"),10914816,GameHash));
        return inputs;
    }

    static string Scan(Dictionary<string,byte[]> inputs, Action<string> log, HashSet<string> blocked)
    {
        int paths = 0, dispatch = 0, ready = 0, gameTypes = 0;
        foreach (var pair in inputs)
        {
            using var pe = new PEReader(new MemoryStream(pair.Value,false));
            var md = pe.GetMetadataReader();
            var def = md.GetAssemblyDefinition();
            if (md.GetString(def.Name) != pair.Key) throw new InvalidDataException("IDENTITY "+pair.Key);
            var refs = new List<string>();
            foreach (var h in md.AssemblyReferences)
            {
                var reference = md.GetAssemblyReference(h);
                string name = md.GetString(reference.Name);
                if (inputs.ContainsKey(name)) refs.Add(name+"@"+reference.Version);
                if (name == Api && reference.Version != new Version(4,5,1,0))
                    log($"REVIEW {pair.Key} requests {name} {reference.Version}, supplied 4.5.1.0");
            }
            var native = new HashSet<string>();
            foreach (var h in md.MethodDefinitions)
            {
                var m = md.GetMethodDefinition(h);
                if ((m.Attributes & MethodAttributes.PinvokeImpl) != 0)
                    native.Add(md.GetString(md.GetModuleReference(m.GetImport().Module).Name));
                string method = md.GetString(m.Name);
                if (method == ".cctor" && md.GetString(md.GetTypeDefinition(m.GetDeclaringType()).Name) == "<Module>")
                {
                    var il = pe.GetMethodBody(m.RelativeVirtualAddress).GetILBytes()!;
                    blocked.Add(pair.Key);
                    log("MODULE INITIALIZER "+pair.Key);
                    for (int i = 0; i + 4 < il.Length && il[i] == 0x28; i += 5)
                    {
                        var token = System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(BitConverter.ToInt32(il,i+1));
                        if (token.Kind != HandleKind.MethodDefinition) continue;
                        var target = md.GetMethodDefinition((MethodDefinitionHandle)token);
                        log("  calls "+md.GetString(md.GetTypeDefinition(target.GetDeclaringType()).Name)+"."+md.GetString(target.Name));
                    }
                }
                if (pair.Key != Game) continue;
                if (method == "InvokeGodotClassMethod") dispatch++;
                if (method == "_Ready") ready++;
            }
            log($"{pair.Key} {def.Version} types={md.TypeDefinitions.Count-1} refs={string.Join(",",refs)} native={string.Join(",",native)}");
            if (pair.Key != Game) continue;
            gameTypes = md.TypeDefinitions.Count-1;
            int layoutRefs = 0;
            foreach (var h in md.TypeReferences)
            {
                string name = md.GetString(md.GetTypeReference(h).Name);
                if (name == "OptionValue" || name == "SteamDatagramRelayAuthTicket")
                {
                    var owner = md.GetTypeReference(h).ResolutionScope;
                    while (owner.Kind == HandleKind.TypeReference)
                    {
                        var parent = md.GetTypeReference((TypeReferenceHandle)owner);
                        name = md.GetString(parent.Name)+"+"+name;
                        owner = parent.ResolutionScope;
                    }
                    if (owner.Kind == HandleKind.AssemblyReference)
                        name = md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)owner).Name)+":"+name;
                    log("Review type ref "+name);
                    layoutRefs++;
                }
            }
            log("OptionValue or relay ticket TypeRefs="+layoutRefs);
            foreach (var h in md.CustomAttributes)
            {
                var attr = md.GetCustomAttribute(h);
                if (attr.Constructor.Kind != HandleKind.MemberReference) continue;
                var owner = md.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent;
                if (owner.Kind != HandleKind.TypeReference) continue;
                var type = md.GetTypeReference((TypeReferenceHandle)owner);
                if (md.GetString(type.Name) == "ScriptPathAttribute") paths++;
            }
        }
        log($"Script paths={paths} dispatch={dispatch} ready={ready}");
        if (paths != 745 || dispatch != 737 || ready != 646) throw new InvalidDataException("SCRIPT PROFILE");
        return $"PE {inputs.Count}/14   types {gameTypes}\nPaths {paths}   dispatch {dispatch}   Ready {ready}";
    }

    sealed class Scope : AssemblyLoadContext
    {
        readonly Dictionary<string,byte[]> images;
        readonly Assembly? shared;
        internal Scope(Dictionary<string,byte[]> files, Assembly? sharedApi = null)
            : base(sharedApi == null ? "AirspireInspection" : "AirspireLive",false)
        {
            images = files;
            shared = sharedApi;
        }
        protected override Assembly? Load(AssemblyName name)
        {
            var key = name.Name ?? "";
            if (key == Api && shared != null)
            {
                if (name.Version != null && name.Version > shared.GetName().Version)
                    throw new FileLoadException("Newer GodotSharp requested");
                return shared;
            }
            byte[]? bytes;
            lock (images) images.TryGetValue(key, out bytes);
            if (bytes != null)
            {
                using var stream = new MemoryStream(bytes,false);
                var loaded = LoadFromStream(stream);
                // The live context retains the loaded assembly for this process.
                // Keep pending dependencies and the inspection inventory intact.
                if (shared != null) lock (images) images.Remove(key);
                return loaded;
            }
            if (key == "netstandard" || key == "mscorlib" || key == "System" ||
                key.StartsWith("System.",StringComparison.Ordinal) || key.StartsWith("Microsoft.",StringComparison.Ordinal))
                return null;
            throw new FileNotFoundException("Unlisted assembly",key);
        }
        protected override IntPtr LoadUnmanagedDll(string name) => throw new DllNotFoundException(name);
    }

    sealed class MetadataResolver : MetadataAssemblyResolver
    {
        readonly Dictionary<string,byte[]> files;
        readonly string runtime;
        internal MetadataResolver(Dictionary<string,byte[]> inputs, string runtimeFolder)
        {
            files = inputs;
            runtime = runtimeFolder;
        }

        public override Assembly? Resolve(MetadataLoadContext context, AssemblyName request)
        {
            string name = request.Name ?? "";
            if (files.TryGetValue(name,out var bytes)) return context.LoadFromByteArray(bytes);
            if (!(name == "mscorlib" || name == "System" || name == "netstandard" ||
                  name.StartsWith("System.",StringComparison.Ordinal) || name.StartsWith("Microsoft.",StringComparison.Ordinal))
                || name != Path.GetFileName(name)) return null;
            string path = Path.Combine(runtime,name+".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        }
    }

    static string Graph(Dictionary<string,byte[]> files, string runtime, Action<string> log)
    {
        log("METADATA ONLY / no module initialization");
        using var context = new MetadataLoadContext(new MetadataResolver(files,runtime),"System.Private.CoreLib");
        var modules = new Dictionary<string,Assembly>();
        foreach (var file in files)
            modules.Add(file.Key,context.LoadFromByteArray(file.Value));
        var node = modules[Api].GetType("Godot.Node",true)!;
        var types = modules[Game].GetTypes();
        int nodes = 0, resolved = 0, scriptNodes = 0;
        foreach (var type in modules["Steamworks.NET"].GetTypes())
            if (type.Name == "OptionValue")
            {
                log("Steamworks layout "+type.FullName+" explicit="+type.IsExplicitLayout);
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    log("  "+field.Name+" "+field.FieldType.FullName);
            }
        var errors = new HashSet<string>();
        foreach (var t in types)
        {
            try
            {
                bool isNode = false;
                for (Type? parent = t.BaseType; parent != null; parent = parent.BaseType)
                    if (parent == node) { isNode = true; break; }
                if (isNode)
                {
                    nodes++;
                    foreach (var attribute in t.CustomAttributes)
                        if (attribute.AttributeType.Name == "ScriptPathAttribute") { scriptNodes++; break; }
                }
                resolved++;
            }
            catch (Exception e)
            {
                if (errors.Count < 12 && errors.Add(e.Message)) log($"{t.FullName}: {e.GetType().Name} {e.Message}");
            }
        }
        log($"Metadata bases {resolved}/{types.Length}, Node {nodes}, script nodes {scriptNodes}");
        return $"Bases {resolved}/{types.Length}  Nodes {nodes}  Scripts {scriptNodes}";
    }

    internal static string Run(string docs, string sdk, string runtime, int mode, Action<string> log)
    {
        if (Attempts.Contains(mode)) return "Already attempted. Restart app.";
        log("Verifying pinned inputs");
        var files = Inputs(docs,sdk);
        var blocked = new HashSet<string>();
        var summary = Scan(files,log,blocked);
        if (mode == 6) return SceneMap(docs,files[Game],log);
        if (mode == 7 || mode == 8)
        {
            if (!blocked.Contains(Game) || blocked.Count!=6) throw new InvalidDataException("INITIALIZER PROFILE");
            Attempts.Add(mode);
            return mode == 8 ? BindScripts(docs,files,log) : InspectGame(files,log);
        }
        if (mode == 2) return summary+"\nMetadata only   /   Steamworks API version differs";
        if (mode == 3) return summary+"\n"+Graph(files,runtime,log)+"\nMetadata only   /   no script registration";
        if ((mode != 4 && mode != 5) || !blocked.Contains(Game) || blocked.Count != 6)
            throw new InvalidDataException("INITIALIZER PROFILE");
        foreach (var key in blocked) files.Remove(key);
        const string steam = "Steamworks.NET";
        if (mode == 4) files.Remove(steam);
        else
        {
            foreach (var key in new List<string>(files.Keys))
                if (key != Api && key != steam) files.Remove(key);
        }
        int total = files.Count;
        if (total != (mode == 4 ? 7 : 2)) throw new InvalidDataException("LOAD SET");
        Attempts.Add(mode);
        string failure = "", target = "", hint = "";
        var scope = new Scope(files);
        int loaded = 0, inspected = 0, errors = 0;
        foreach (string key in files.Keys)
        {
            log("MONO "+key);
            try
            {
                var assembly = scope.LoadFromAssemblyName(new AssemblyName(key));
                if (AssemblyLoadContext.GetLoadContext(assembly) != scope || assembly.GetName().Name != key)
                    throw new InvalidDataException("SCOPE "+key);
                loaded++;
                if (key == steam)
                {
                    log("Checking directly referenced SteamNetworkingConfigValue_t+OptionValue");
                    var valueType = assembly.GetType("Steamworks.SteamNetworkingConfigValue_t+OptionValue",true)!;
                    if (!valueType.IsValueType) throw new InvalidDataException("STEAM VALUE TYPE");
                    target = "Target OK   ";
                    log(target+valueType.FullName);
                    log("Full Steamworks enumeration");
                }
                var all = assembly.GetTypes();
                log($"{key} types={all.Length}");
                inspected++;
            }
            catch (Exception ex)
            {
                failure = key+" "+ex.GetType().Name;
                var cause = ex is ReflectionTypeLoadException types && types.LoaderExceptions.Length > 0
                    ? types.LoaderExceptions[0] ?? ex : ex;
                hint = cause is TypeLoadException load && !string.IsNullOrEmpty(load.TypeName)
                    ? load.TypeName : cause.Message.Split('\n')[0];
                if (hint.Length > 65) hint = hint.Substring(0,62)+"...";
                if (key == steam && target == "") target = "Target FAIL   ";
                log(failure+" "+ex.Message);
                if (ex is ReflectionTypeLoadException problem)
                    foreach (var error in problem.LoaderExceptions)
                        if (error != null && ++errors <= 8) log(error.Message);
            }
        }
        files.Clear();
        return summary+$"\n{target}LOAD {loaded}/{total}   ENUM {inspected}/{total}\n"+
            (failure == "" ? "No game code invoked" : failure+"\n"+hint);
    }
}
