#if AIRSPIRE_HARMONY_PROOF
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Buffers.Binary;
using System.Runtime.Loader;
using Airspire.ModInterop;
using Godot;
using File = System.IO.File;

internal sealed class DllModLaunch
{
    internal const string HarmonyName = "Airspire-Harmony.bin";
    internal const string HarmonySha = DllModAudit.HarmonySha;
    internal const string ProofPassed = "HARMONY PROOF PASSED";
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private sealed record StagedModule(string Id, byte[] Image, string Rule);
    private readonly StagedModule[] _modules;
    private readonly DllModAudit.WorkingTree[] _trees;
    private HarmonyUpdates? _updates;
    private Dictionary<(Guid, string), string>? _sceneRuns;
    private readonly Dictionary<string, (string Owner, string Path, byte[] Digest)> _libraries = new(StringComparer.OrdinalIgnoreCase);
    private SavedPropertyFilter? _savedFilter;
    private bool _delayValidation, _expectSettings, _expectClone, _settingsPatched, _clonePatched;
    internal void ValidateTargets()
    {
        if (_delayValidation) _updates!.ValidateTargets();
    }
    private Assembly? _harmony;
    private Type? _ritsuFramework;
    private FieldInfo? _startupSignal;
    private int ExpectedQuick => _modules.Any(m => m.Id == "QuickRestart") ? 4 : 0;
    private bool HasBase => _modules[0].Id == "BaseLib";
    private int ExpectedBase => HasBase ? 315 : 0;
    internal void Trace(string phase) => _updates!.Trace(phase);

    private DllModLaunch(StagedModule[] modules, DllModAudit.WorkingTree[] trees)
    {
        _modules = modules;
        _trees = trees;
    }

    private static string ProofFile => Path.Combine(ProjectSettings.GlobalizePath("user://"), ".airspire-dll-proof");
    private static string ProofIdentity => Lab.Label + "\n" + HarmonySha + "\n" + OS.GetVersion();

    private static string GenericProof => ProofFile + ".generic";
    internal static void RecordGenericProof(bool passed)
    {
        if (passed) File.WriteAllText(GenericProof, ProofIdentity);
        else File.Delete(GenericProof);
    }

    internal static void RecordProof(string result)
    {
        if (result.StartsWith(ProofPassed, StringComparison.Ordinal)) File.WriteAllText(ProofFile, ProofIdentity);
        else { File.Delete(ProofFile); RecordGenericProof(false); }
    }

    internal static DllModLaunch Prepare(string docs, Dictionary<string, byte[]> images, Action<string> log, bool includeQuickRestart, bool baseLib, string[] extra, bool fastStartup = true)
    {
        if (!Host.ModLabEnabled || !MetadataUpdater.IsSupported || System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled ||
            !File.Exists(ProofFile) || File.ReadAllText(ProofFile) != ProofIdentity)
            throw new InvalidDataException("Harmony verification failed. Check Airspire-Code.txt.");
        images["0Harmony"] = CodeProbe.Read(Path.Combine(docs, HarmonyName), DllModAudit.HarmonySize, HarmonySha);
        string root = ProjectSettings.GlobalizePath("user://");
        if (includeQuickRestart && !baseLib) throw new InvalidDataException("QuickRestart requires BaseLib.");
        var pair = baseLib ? DllModAudit.ReadPair(DllModAudit.PairPath(root), includeQuickRestart)
            : Array.Empty<DllModAudit.RuntimeModule>();
        var modules = pair.Concat(DllModAudit.ResolvePortable(root, extra, baseLib, includeQuickRestart,
            OS.HasFeature("ios"), images)).ToArray();
        if (modules.Length == 0) throw new InvalidDataException("Empty DLL selection.");
        DllModAudit.CheckRuntime(modules, DllModAudit.ImageInventory(images),
            Path.GetDirectoryName(OS.GetExecutablePath())!, log);
        // Exercise the implementation (not just the forwarding assembly) before
        // any imported initializer can leave a partially constructed overlay.
        var xml = System.Xml.Linq.XDocument.Parse("<svg><g><path/></g></svg>");
        if (System.Xml.Linq.Extensions.Elements(xml.Root!.Elements(), "path").Count() != 1)
            throw new InvalidDataException("Mod Lab XML runtime check failed.");
        log("DLL MOD XML runtime verified");
        DllModAudit.ProbeNotifications();
        log("DLL MOD ObjectModel collection and property notifications verified");
        // These references are otherwise visible only to dynamically imported DLLs.
        log($"DLL MOD network runtime {typeof(System.Net.WebSockets.ClientWebSocket).Assembly.GetName().Name} " +
            $"{typeof(System.Net.WebSockets.WebSocket).Assembly.GetName().Name} / Steam inactive");
        foreach (var module in modules)
        {
            if (module.Id == "JmcModLib" && DllModAudit.IsJmcRuntime(module.Image))
                log("DLL MOD JmcModLib 1.10.0 direct runtime / no desktop bootstrap");
            if (module.Id == "QuickSL") log("DLL MOD QuickSL selected / built-in restart disabled");
        }
        log($"DLL MOD dependencies verified modules={modules.Length}");
        var runs = new Dictionary<(Guid, string), string>();

        log("DLL MOD prepared " + string.Join(",", modules.Select(m => m.Id)));
        // Only the working copy is substituted. Preserve original package
        // validation, library identity and save directories. Scan the actual staged IL.
        string companion = Path.Combine(docs, "Airspire-Ritsu.bin");
        int ri = Array.FindIndex(modules, m => m.Id == "STS2-RitsuLib");
        if (ri >= 0 && fastStartup && modules.All(m => m.Rule == "auto"))
        {
            if (File.Exists(companion))
            {
                try
                {
                    byte[] image = CodeProbe.Read(companion, 7605760,
                        "013A28A087DAF455D8BA6C1FBFBA2A06C397D3086F83ED2BA2EB52BB5ED2548F");
                    modules[ri] = modules[ri] with { Image = image };
                    log("DLL MOD RitsuLib woven startup inline=655 excluded=48 profile=ios-v2");
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    log("DLL MOD RitsuLib invalid companion, using original runtime " + ex.GetType().Name);
                }
            }
            else log("DLL MOD RitsuLib original runtime, no local startup companion");
        }
        IEnumerable<(string, byte[])> Inputs()
        {
            yield return ("game", images["sts2"]);
            yield return ("harmony", images["0Harmony"]);
            foreach (var mod in modules)
            {
                yield return ("manifest:" + mod.Id, mod.Manifest);
                yield return ("module:" + mod.Rule, mod.Image);
                if (mod.Libraries != null)
                    foreach (var lib in mod.Libraries.OrderBy(p => p.Key, StringComparer.Ordinal))
                        yield return ("lib:" + lib.Key, lib.Value);
            }
        }
        var cache = fastStartup ? new PatchPlanCache(Path.Combine(root, "cache"), Lab.Label, Inputs()) : null;
        var access = PatchGame(images["sts2"], includeQuickRestart, baseLib, extra.Length != 0, modules, log, runs, cache);
        var launch = Stage(modules, root);
        launch._sceneRuns = runs;
        launch._access = access;
        return launch;
    }

    internal static DllModLaunch Stage(DllModAudit.RuntimeModule[] modules, string? root = null)
    {
        root ??= ProjectSettings.GlobalizePath("user://");
        var resources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var trees = new List<DllModAudit.WorkingTree>();
        foreach (var mod in modules)
        {
            foreach (string path in mod.Resources)
                if (!resources.Add(path) || Godot.FileAccess.FileExists("res://" + path) || ResourceLoader.HasCached("res://" + path))
                    throw new InvalidDataException(mod.Id + ": DLL Mod resource conflicts with a loaded path: " + path);
            var tree = new DllModAudit.WorkingTree(root, mod);
            trees.Add(tree);
            string folder = tree.Folder;
            if (mod.Id == "BaseLib")
            {
                MarkDebug(mod.Image, 0x10d154);
                DeferScrollSetup(mod.Image);
            }
            File.WriteAllBytes(Path.Combine(folder, mod.Id + ".json"), mod.Manifest);
            File.WriteAllBytes(Path.Combine(folder, mod.Id + ".dll"), mod.Image);
            if (mod.Pack.Length != 0) File.WriteAllBytes(Path.Combine(folder, mod.Id + ".pck"), mod.Pack);
        }
        var launch = new DllModLaunch(modules.Select(mod => new StagedModule(mod.Id, mod.Image, mod.Rule)).ToArray(), trees.ToArray());
        for (int i = 0; i < modules.Length; i++)
        {
            var module = modules[i];
            if (module.Libraries == null) continue;
            foreach (var (name, image) in module.Libraries)
            {
                var digest = System.Security.Cryptography.SHA256.HashData(image);
                if (launch._libraries.TryGetValue(name, out var existing) && !existing.Digest.AsSpan().SequenceEqual(digest))
                    throw new InvalidDataException($"Conflicting dependency {name}: {existing.Owner} / {module.Id}");
                string path = trees[i].StageLibrary(module, name);
                // Identical copies retain both layouts but have one identity in the game context.
                launch._libraries.TryAdd(name, (module.Id, path, digest));
            }
        }
        return launch;
    }

    // The caller holds the verified v0.115.0 image after Airspire's normal iOS edits.
    internal static (int Members, int Overrides) PatchGame(byte[] image, bool includeQuickRestart = true, bool baseLib = true, bool portable = false,
        DllModAudit.RuntimeModule[]? selected = null, Action<string>? log = null,
        Dictionary<(Guid, string), string>? runs = null, PatchPlanCache? cache = null)
    {
        if (includeQuickRestart && !baseLib) throw new InvalidDataException("QuickRestart requires BaseLib.");
        using (var pe = new PEReader(new MemoryStream(image, false)))
        {
            var md = pe.GetMetadataReader();
            if (md.GetGuid(md.GetModuleDefinition().Mvid) != new Guid("6672e056-6803-48b0-bd60-8036a84e7fbd"))
                throw new InvalidDataException("Unexpected Mod Lab game module.");
        }
        MarkDebug(image, 0xa19e5b);
        // Opt-in only: keep --nomods in the process arguments; this one loader may proceed.
        Replace(image, 0x43023a, "28e4540006", "2616000000");
        // The host pre-populates this loader with the explicit pair. Skip its bundle folder scan.
        Replace(image, 0x4302bb, "6f63500006", "2626160000");
        // The host's explicit launch choice is consent for this one run, without rewriting its saved setting.
        Replace(image, 0x10ad64, "7eed160004252d0326162a28e15000062a", "172a00000000000000000000000000002a");
        // Mod loading is local; replace the optional Workshop query with Task.CompletedTask.
        Replace(image, 0x430355, "28b5500006", "28fd0d000a");
        return AllowGeneratedCalls(image, baseLib, includeQuickRestart, portable || !baseLib, selected, log, runs, cache);
    }

    private static int Row(PEReader pe, MetadataReader md, TableIndex table, int id)
    {
        if (id <= 0 || id > md.GetTableRowCount(table)) throw new InvalidDataException("Invalid Mod Lab metadata row.");
        return pe.PEHeaders.MetadataStartOffset + md.GetTableMetadataOffset(table) + (id - 1) * md.GetTableRowSize(table);
    }

    // Mono 9 checks Family even for Cecil wrappers with IgnoresAccessChecksTo.
    // Include the pinned pair's direct fields, generated wrappers and overrides.
    private static (int Members, int Overrides) AllowGeneratedCalls(byte[] image, bool baseLib, bool includeQuickRestart, bool portable,
        DllModAudit.RuntimeModule[]? selected, Action<string>? log, Dictionary<(Guid, string), string>? runs, PatchPlanCache? cache)
    {
        using var pe = new PEReader(new MemoryStream(image, false));
        var md = pe.GetMetadataReader();
        var slots = new HashSet<(TypeDefinitionHandle, StringHandle, BlobHandle)>();
        void Grant(TableIndex table, params int[] ids)
        {
            foreach (int id in ids)
            {
                // MethodDef flags follow RVA and ImplFlags. Field flags are first.
                int pos = Row(pe, md, table, id) + (table == TableIndex.MethodDef ? 6 : 0);
                if ((image[pos] & 7) != (int)MethodAttributes.Family)
                    throw new InvalidDataException($"Unexpected Mod Lab access flags {table} {id:X}.");
                image[pos] = (byte)((image[pos] & ~7) | (int)MethodAttributes.FamORAssem);
                if (table == TableIndex.MethodDef)
                {
                    var method = md.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(id));
                    if (method.Attributes.HasFlag(MethodAttributes.Virtual))
                        slots.Add((method.GetDeclaringType(), method.Name, method.Signature));
                }
            }
        }
        // Common Harmony wrappers on v0.115.0. Keep the same virtual slots
        // for portable-only and mixed launches, independently of startup speed.
        if (selected != null) portable = selected.Any(m => PortableStartup.Audited(m.Id, m.Image));
        if (!baseLib && selected != null && selected.Any(m => m.Id == "JmcModLib" && DllModAudit.IsJmcRuntime(m.Image)))
        {
            if (!portable) Grant(TableIndex.MethodDef, 0x8200);
            Grant(TableIndex.Field, 0x2beb);
        }
        if (baseLib || portable)
        {
            Grant(TableIndex.Field, 0x0932); // ActModel._rooms
            Grant(TableIndex.MethodDef, 0x184d, 0x184e, 0x1a5c, 0x1a7f, 0x1a95, 0x8200);
        }
        if (portable)
        {
            // Reward, NCardsViewScreen, EventModel and NMapScreen.
            Grant(TableIndex.Field, 0x05e9, 0x26d5, 0x26d6, 0x26d9, 0x26db);
            Grant(TableIndex.MethodDef, 0x10c6, 0x73e7, 0x1bc2, 0x7f94);
        }
        if (baseLib)
        {
            Grant(TableIndex.Field, 0x32b0, 0x3683, 0x3689, 0x368a, 0x36b0);
            // Direct references in BaseLib, including NSubmenu._stack and NClickableControl._isEnabled.
            Grant(TableIndex.Field, 0x16a6, 0x16a8, 0x180b, 0x2beb, 0x2e24, 0x2e26,
                0x2e27, 0x31ce, 0x31db, 0x31dd, 0x33d4);
        }
        // The portable QuickRestart DLL directly uses these two private fields
        // from another assembly when it creates and enables the pause button.
        if (includeQuickRestart)
        {
            var pauseFields = new[] { (0x2a01, "NPauseMenu", "_runState"), (0x2a07, "NPauseMenuButton", "_hsv") };
            foreach (var (id, owner, name) in pauseFields)
            {
                var field = md.GetFieldDefinition(MetadataTokens.FieldDefinitionHandle(id));
                if (md.GetString(field.Name) != name || md.GetString(md.GetTypeDefinition(field.GetDeclaringType()).Name) != owner)
                    throw new InvalidDataException("Unexpected QuickRestart field " + name);
                Replace(image, Row(pe, md, TableIndex.Field, id), "0100", "0600");
            }
        }
        if (baseLib) Grant(TableIndex.MethodDef,
            0x10be, 0x10ca, 0x1916, 0x1928, 0x1982, 0x19d7, 0x19eb, 0x1a51,
            0x1a73, 0x1ada, 0x1b07, 0x1b08, 0x1b37, 0x1b5f, 0x1c48,
            0x1c9d, 0x1d36, 0x1d53, 0x1d89, 0x5344, 0x5bbb, 0x5bbc, 0x8206, 0x8f90, 0x8fa7, 0x8fb3,
            0x91ec, 0x96bf, 0x96c0, 0x96cb, 0x96cc, 0x96cd, 0x96ce, 0x96cf, 0x96d3, 0x9b6c,
            0x9b6e, 0x9b70, 0x9ba1, 0x9ba4, 0x9c1e, 0x9c22);

        // A same-assembly override cannot reduce family-or-assembly to family.
        // The pinned module interns identical names and signatures in its heaps.
        List<int> Overrides()
        {
            var overrides = new List<int>();
            if (slots.Count == 0) return overrides;
            // A new virtual slot hides an older method of the same
            // signature. Never propagate access across that boundary.
            var signatures = slots.Select(s => (s.Item2, s.Item3)).ToHashSet();
            var barriers = new HashSet<(TypeDefinitionHandle, StringHandle, BlobHandle)>();
            foreach (var handle in md.MethodDefinitions)
            {
                var method = md.GetMethodDefinition(handle);
                if ((method.Attributes & MethodAttributes.NewSlot) != 0 &&
                    signatures.Contains((method.Name, method.Signature)))
                    barriers.Add((method.GetDeclaringType(), method.Name, method.Signature));
            }
            foreach (var handle in md.MethodDefinitions)
            {
                var method = md.GetMethodDefinition(handle);
                const MethodAttributes mask = MethodAttributes.MemberAccessMask | MethodAttributes.Virtual | MethodAttributes.NewSlot;
                if ((method.Attributes & mask) != (MethodAttributes.Virtual | MethodAttributes.Family) ||
                    !signatures.Contains((method.Name, method.Signature))) continue;
                var parent = md.GetTypeDefinition(method.GetDeclaringType()).BaseType;
                while (!parent.IsNil && parent.Kind == HandleKind.TypeDefinition)
                {
                    var type = (TypeDefinitionHandle)parent;
                    if (slots.Contains((type, method.Name, method.Signature)))
                    {
                        overrides.Add(MetadataTokens.GetRowNumber(handle));
                        break;
                    }
                    if (barriers.Contains((type, method.Name, method.Signature))) break;
                    parent = md.GetTypeDefinition(type).BaseType;
                }
            }
            return overrides;
        }
        var overrides = Overrides();
        int expected = baseLib ? (portable ? 1604 : 1602) : (portable ? 692 : 0);
        if (overrides.Count != expected) throw new InvalidDataException($"Unexpected Mod Lab override count {overrides.Count}.");
        Grant(TableIndex.MethodDef, overrides.ToArray());
        if (selected == null) return default;
        slots.Clear();
        int added = 0;
        foreach (var member in WrapperReferences(pe, md, selected, runs, cache, log))
        {
            var table = member.Kind == HandleKind.FieldDefinition ? TableIndex.Field : TableIndex.MethodDef;
            int id = MetadataTokens.GetRowNumber(member);
            int pos = Row(pe, md, table, id) + (table == TableIndex.MethodDef ? 6 : 0);
            if ((image[pos] & 7) != (int)MethodAttributes.Family) continue;
            Grant(table, id);
            added++;
        }
        var extra = slots.Count == 0 ? new List<int>() : Overrides();
        Grant(TableIndex.MethodDef, extra.ToArray());
        log?.Invoke($"DLL MOD wrapper access members={added} overrides={extra.Count}");
        return (added, extra.Count);
    }

    // Recognize straight-line AccessTools lookups without running mod code.
    // A helper can forward its first Type parameter to a constant lookup.
    // Computed target names remain subject to runtime diagnostics.
    private static void ProgrammaticTargets(PEReader source, MetadataReader md, string identity,
        HashSet<(string Owner, string Name)> targets, Dictionary<(Guid, string), string>? runs)
    {
        bool External(EntityHandle handle, string assembly, string ns, string type, string name)
        {
            if (handle.Kind != HandleKind.MemberReference) return false;
            var member = md.GetMemberReference((MemberReferenceHandle)handle);
            if (!md.StringComparer.Equals(member.Name, name) || member.Parent.Kind != HandleKind.TypeReference) return false;
            var owner = md.GetTypeReference((TypeReferenceHandle)member.Parent);
            return owner.ResolutionScope.Kind == HandleKind.AssemblyReference &&
                md.StringComparer.Equals(owner.Namespace, ns) && md.StringComparer.Equals(owner.Name, type) &&
                md.StringComparer.Equals(md.GetAssemblyReference((AssemblyReferenceHandle)owner.ResolutionScope).Name, assembly);
        }
        var gameRefs = md.AssemblyReferences.Where(h =>
            md.GetAssemblyReference(h).GetAssemblyName().FullName == identity).ToHashSet();
        string? GameOwner(EntityHandle token)
        {
            if (token.Kind != HandleKind.TypeReference) return null;
            var type = md.GetTypeReference((TypeReferenceHandle)token);
            if (type.ResolutionScope.Kind != HandleKind.AssemblyReference ||
                !gameRefs.Contains((AssemblyReferenceHandle)type.ResolutionScope)) return null;
            return md.GetString(type.Namespace) + "." + md.GetString(type.Name);
        }
        // PatchTarget.AsyncMethod<T>("Name", ...) carries the owner in
        // MethodSpec, not ldtoken. Only accept a single concrete game type.
        void GenericTarget(int operand, string name)
        {
            var handle = MetadataTokens.EntityHandle(operand);
            if (handle.Kind != HandleKind.MethodSpecification) return;
            var spec = md.GetMethodSpecification((MethodSpecificationHandle)handle);
            var sig = md.GetBlobReader(spec.Signature);
            if (sig.ReadByte() != 0x0a || sig.ReadCompressedInteger() != 1 || sig.ReadByte() != 0x12 ||
                GameOwner(sig.ReadTypeHandle()) is not string owner || sig.RemainingBytes != 0) return;
            var methodName = spec.Method.Kind == HandleKind.MethodDefinition
                ? md.GetMethodDefinition((MethodDefinitionHandle)spec.Method).Name
                : md.GetMemberReference((MemberReferenceHandle)spec.Method).Name;
            string helper = md.GetString(methodName);
            if (helper.StartsWith("Optional", StringComparison.Ordinal)) helper = helper[8..];
            if (helper is "Method" or "AsyncMethod" or "EnumeratorMethod") targets.Add((owner, name));
            if (helper == "Getter") targets.Add((owner, "get_" + name));
            if (helper == "Setter") targets.Add((owner, "set_" + name));
        }
        bool manual = md.MemberReferences.Any(h => External(h, "0Harmony", "HarmonyLib", "Harmony", "Patch"));
        var helpers = new Dictionary<int, (string Name, int Parameters)>();
        var calls = new List<(string Owner, int Helper, int Parameters, string? Previous)>();
        var module = md.GetGuid(md.GetModuleDefinition().Mvid);
        foreach (var handle in md.MethodDefinitions)
        {
            var method = md.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0 ||
                (method.ImplAttributes & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL) continue;
            bool factory = md.StringComparer.Equals(method.Name, "GetTargets") ||
                (md.StringComparer.Equals(method.Name, "Create") &&
                 md.GetString(md.GetTypeDefinition(method.GetDeclaringType()).Name).EndsWith("PatchTarget", StringComparison.Ordinal)) ||
                md.StringComparer.Equals(method.Name, "TargetMethods") || md.StringComparer.Equals(method.Name, "TargetMethod");
            if (!manual && !factory) continue;
            var body = source.GetMethodBody(method.RelativeVirtualAddress);
            var reader = body.GetILReader();
            // A manual target needs typeof(T) or an ldarg.0/ldstr helper.
            // Filter before materializing the decoded instruction array.
            if (!factory && !(reader.Length > 1 && reader.ReadByte() == 0x02 && reader.ReadByte() == 0x72))
            {
                bool candidate = false;
                reader.Reset();
                while (reader.RemainingBytes > 10)
                {
                    if (reader.ReadByte() != 0xd0) continue;
                    int resume = reader.Offset;
                    reader.Offset = resume + 3;
                    if (reader.ReadByte() == 1 && reader.ReadByte() == 0x28)
                    {
                        reader.Offset = resume + 9;
                        if (reader.ReadByte() is 0x72 or 0x28) { candidate = true; break; }
                    }
                    reader.Offset = resume;
                }
                if (!candidate) continue;
            }
            var il = HarmonyUpdates.Instructions(body.GetILBytes()!).ToArray();
            bool Lookup(int i) => i + 3 < il.Length && il[i].Op == 0x72 &&
                il[i+1].Op == 0x14 && il[i+2].Op == 0x14 && il[i+3].Op == 0x28 &&
                (External(MetadataTokens.EntityHandle(il[i+3].Operand), "0Harmony", "HarmonyLib", "AccessTools", "Method") ||
                 External(MetadataTokens.EntityHandle(il[i+3].Operand), "0Harmony", "HarmonyLib", "AccessTools", "DeclaredMethod"));
            string Literal(int i) => md.GetUserString(MetadataTokens.UserStringHandle(il[i].Operand & 0xffffff));
            if (factory)
            {
                string? literal = null;
                foreach (var item in il)
                {
                    if (item.Op == 0x72) literal = md.GetUserString(MetadataTokens.UserStringHandle(item.Operand & 0xffffff));
                    else if (literal != null && item.Op == 0x28 && (item.Operand >> 24) == 0x2b)
                    {
                        GenericTarget(item.Operand, literal);
                        literal = null;
                    }
                    else if (item.Op is 0x73 or 0x2a or >= 0x2b and <= 0x45) literal = null;
                }
            }
            bool patches = manual && il.Any(x => x.Op is 0x28 or 0x6f &&
                External(MetadataTokens.EntityHandle(x.Operand), "0Harmony", "HarmonyLib", "Harmony", "Patch"));
            if (patches && method.Attributes.HasFlag(MethodAttributes.Static) && il[0].Op == 0x02 && Lookup(1))
            {
                var signature = md.GetBlobReader(method.Signature);
                if (signature.ReadByte() != 0) continue;
                int count = signature.ReadCompressedInteger();
                // Only static bool/void helpers with (Type, string...) arguments.
                if (count is < 1 or > 5 || signature.ReadByte() is not (1 or 2) || signature.ReadByte() != 0x12) continue;
                var arg = signature.ReadTypeHandle();
                if (arg.Kind != HandleKind.TypeReference) continue;
                var first = md.GetTypeReference((TypeReferenceHandle)arg);
                if (!md.StringComparer.Equals(first.Namespace, "System") || !md.StringComparer.Equals(first.Name, "Type") ||
                    signature.RemainingBytes != count - 1 || signature.ReadBytes(count - 1).Any(b => b != 0x0e)) continue;
                helpers[MetadataTokens.GetToken(handle)] = (Literal(1), count);
            }
            (int Index, int Helper, string? Owner) previous = (-1, 0, null);
            for (int i = 0; i + 2 < il.Length; i++)
            {
                if (il[i].Op != 0xd0 || il[i+1].Op != 0x28 ||
                    !External(MetadataTokens.EntityHandle(il[i+1].Operand), "System.Runtime", "System", "Type", "GetTypeFromHandle")) continue;
                if (GameOwner(MetadataTokens.EntityHandle(il[i].Operand)) is not string owner) continue;
                // Declarative factories (including ModPatchTarget) pass
                // typeof(T), "member" before optional signature / getter flags.
                // Only inspect candidate bodies. Never invoke a target factory.
                if (factory && il[i+2].Op == 0x72)
                {
                    string name = Literal(i+2);
                    targets.Add((owner, name));
                    // Optional signatures may precede MethodType. Resolve
                    // accessors by their actual metadata names in the game.
                    targets.Add((owner, "get_" + name));
                    targets.Add((owner, "set_" + name));
                }
                if (patches && Lookup(i+2)) targets.Add((owner, Literal(i+2)));
                int next = i + 2;
                while (next < il.Length && next < i + 6 && il[next].Op == 0x72) next++;
                if (next >= il.Length || il[next].Op != 0x28 || MetadataTokens.EntityHandle(il[next].Operand).Kind != HandleKind.MethodDefinition) continue;
                int helper = il[next].Operand;
                // pop followed immediately by another typeof(T) and the same
                // helper. Branches and arbitrary intervening work end the run.
                bool adjacent = previous.Owner != null && previous.Index == i - 2 && previous.Helper == helper && il[i-1].Op == 0x26;
                calls.Add((owner, helper, next - i - 1, adjacent ? previous.Owner : null));
                previous = (next, helper, owner);
            }
        }
        foreach (var call in calls)
        {
            if (!helpers.TryGetValue(call.Helper, out var helper) || call.Parameters != helper.Parameters) continue;
            string name = helper.Name;
            targets.Add((call.Owner, name));
            if (runs != null && name == "_Ready" && call.Previous is string prior && prior != call.Owner &&
                prior.StartsWith("MegaCrit.Sts2.Core.Nodes.", StringComparison.Ordinal) &&
                call.Owner.StartsWith("MegaCrit.Sts2.Core.Nodes.", StringComparison.Ordinal))
            {
                if (!runs.TryAdd((module, prior), call.Owner)) runs[(module, prior)] = "";
            }
        }
    }

    // Inspect candidate IL without invoking constructors, mod factories or
    // game methods. Overloads are a union for access analysis only. Harmony
    // still selects the actual patch target and its signature.
    private static IEnumerable<EntityHandle> WrapperReferences(PEReader pe, MetadataReader game,
        DllModAudit.RuntimeModule[] selected, Dictionary<(Guid, string), string>? runs, PatchPlanCache? cache, Action<string>? log)
    {
        var targets = new HashSet<(string Owner, string Name)>();
        var members = new HashSet<int>();
        long start = System.Environment.TickCount64;
        bool hit = runs != null && cache?.Load(members, runs,
            game.GetTableRowCount(TableIndex.Field), game.GetTableRowCount(TableIndex.MethodDef)) == true;
        if (!hit)
        {
            string identity = game.GetAssemblyDefinition().GetAssemblyName().FullName;
            foreach (var mod in selected)
            {
                if (mod.Id is "BaseLib" or "QuickRestart" || PortableStartup.Audited(mod.Id, mod.Image)) continue;
                using var source = new PEReader(new MemoryStream(mod.Image, false));
                var md = source.GetMetadataReader();
                if (!md.AssemblyReferences.Any(r => md.GetAssemblyReference(r).GetAssemblyName().FullName == identity))
                    continue;
                ProgrammaticTargets(source, md, identity, targets, mod.Rule == "auto" ? runs : null);
                foreach (var handle in md.CustomAttributes)
                {
                    var attr = md.GetCustomAttribute(handle);
                    if (attr.Parent.Kind is not (HandleKind.TypeDefinition or HandleKind.MethodDefinition) ||
                        attr.Constructor.Kind != HandleKind.MemberReference) continue;
                    var ctor = md.GetMemberReference((MemberReferenceHandle)attr.Constructor);
                    if (ctor.Parent.Kind != HandleKind.TypeReference) continue;
                    var type = md.GetTypeReference((TypeReferenceHandle)ctor.Parent);
                    if (!md.StringComparer.Equals(type.Name, "HarmonyPatch") ||
                        !md.StringComparer.Equals(type.Namespace, "HarmonyLib") ||
                        type.ResolutionScope.Kind != HandleKind.AssemblyReference ||
                        md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name) != "0Harmony") continue;
                    var sig = md.GetBlobReader(ctor.Signature);
                    if (sig.ReadByte() != 0x20 || sig.ReadCompressedInteger() != 2 || sig.ReadByte() != 1 ||
                        sig.ReadByte() != 0x12) continue;
                    var arg = sig.ReadTypeHandle();
                    if (arg.Kind != HandleKind.TypeReference || sig.ReadByte() != 0x0e || sig.RemainingBytes != 0) continue;
                    var first = md.GetTypeReference((TypeReferenceHandle)arg);
                    if (md.GetString(first.Namespace) != "System" || md.GetString(first.Name) != "Type") continue;
                    var data = md.GetBlobReader(attr.Value);
                    if (data.ReadUInt16() != 1 || data.ReadSerializedString() is not string owner ||
                        data.ReadSerializedString() is not string name || !owner.EndsWith(", " + identity, StringComparison.Ordinal)) continue;
                    targets.Add((owner[..^(identity.Length + 2)], name));
                }
            }
            ResolveAccess(pe, game, targets, members);
            if (runs != null) cache?.Store(members, runs);
        }
        log?.Invoke($"DLL MOD discovery cache={(cache == null ? "off" : hit ? "hit" : "miss")} inferred={members.Count} scenes={runs?.Count} ms={System.Environment.TickCount64-start}");
        foreach (int token in members) yield return MetadataTokens.EntityHandle(token);
    }

    private static void ResolveAccess(PEReader pe, MetadataReader game,
        HashSet<(string Owner, string Name)> targets, HashSet<int> members)
    {
        if (targets.Count == 0) return;
        var owners = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (owner, name) in targets)
        {
            if (!owners.TryGetValue(owner, out var names)) owners.Add(owner, names = new(StringComparer.Ordinal));
            names.Add(name);
        }
        var scanned = new HashSet<MethodDefinitionHandle>();
        void Inspect(MethodDefinitionHandle handle)
        {
            if (!scanned.Add(handle)) return;
            var method = game.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0) return;
            foreach (int token in HarmonyUpdates.MemberTokens(pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!))
            {
                var member = MetadataTokens.EntityHandle(token);
                if (member.Kind == HandleKind.MethodSpecification)
                    member = game.GetMethodSpecification((MethodSpecificationHandle)member).Method;
                if (member.Kind == HandleKind.MethodDefinition)
                {
                    var def = game.GetMethodDefinition((MethodDefinitionHandle)member);
                    if ((def.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Family) continue;
                }
                else if (member.Kind == HandleKind.FieldDefinition)
                {
                    var field = game.GetFieldDefinition((FieldDefinitionHandle)member);
                    if ((field.Attributes & FieldAttributes.FieldAccessMask) != FieldAttributes.Family) continue;
                }
                else continue;
                members.Add(MetadataTokens.GetToken(member));
            }
        }
        foreach (var handle in game.TypeDefinitions)
        {
            var type = game.GetTypeDefinition(handle);
            if (type.IsNested || !owners.TryGetValue(game.GetString(type.Namespace) + "." + game.GetString(type.Name), out var names)) continue;
            var current = handle;
            while (!current.IsNil)
            {
                var owner = game.GetTypeDefinition(current);
                foreach (var candidate in owner.GetMethods())
                    if (names.Contains(game.GetString(game.GetMethodDefinition(candidate).Name))) Inspect(candidate);
                // Roslyn async and iterator wrappers execute the nested MoveNext.
                foreach (var nested in owner.GetNestedTypes())
                {
                    var state = game.GetTypeDefinition(nested);
                    string name = game.GetString(state.Name);
                    int end = name.IndexOf(">d__", StringComparison.Ordinal);
                    if (end <= 1 || name[0] != '<' || !names.Contains(name[1..end])) continue;
                    foreach (var move in state.GetMethods())
                        if (game.StringComparer.Equals(game.GetMethodDefinition(move).Name, "MoveNext")) Inspect(move);
                }
                current = owner.BaseType.Kind == HandleKind.TypeDefinition ? (TypeDefinitionHandle)owner.BaseType : default;
            }
        }
    }

    // TargetMethods needs no models, but Mono eagerly runs the type initializer.
    // Keep its original calculation as a private method, invoked after ModelDb.Init.
    private static void DeferScrollSetup(byte[] image)
    {
        using var pe = new PEReader(new MemoryStream(image, false));
        var md = pe.GetMetadataReader();
        const int id = 0x378;
        var init = md.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(id));
        int name = MetadataTokens.GetHeapOffset(init.Name);
        if (md.GetGuid(md.GetModuleDefinition().Mvid) != new Guid("76a40ac8-824b-4a60-bd09-5fb47f655b27") ||
            md.GetString(init.Name) != ".cctor" || md.GetString(md.GetTypeDefinition(init.GetDeclaringType()).Name) != "ScrollCharSelectPatch" ||
            md.GetHeapSize(HeapIndex.String) <= ushort.MaxValue)
            throw new InvalidDataException("Unexpected BaseLib scroll initializer.");
        int flags = Row(pe, md, TableIndex.MethodDef, id) + 6;
        Replace(image, flags, "9118", "9100");
        // Point at the suffix "cctor" without changing the shared string heap.
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(flags + 2), name + 1);
        foreach (int field in new[] { 0x1cd, 0x1ce })
            Replace(image, Row(pe, md, TableIndex.Field, field), "3100", "1100");
    }

    // Roslyn interns attribute blobs. DebuggableAttribute shares its value
    // with SavedProperty(SaveIfNotTypeDefault). Change only its own row.
    private static void MarkDebug(byte[] image, int offset)
    {
        using var pe = new PEReader(new MemoryStream(image, false));
        var md = pe.GetMetadataReader();
        var headers = pe.PEHeaders;
        int metadata = headers.MetadataStartOffset;
        int heap = metadata + md.GetHeapMetadataOffset(HeapIndex.Blob);
        int size = md.GetHeapSize(HeapIndex.Blob);
        int end = heap + size;
        var handle = md.GetAssemblyDefinition().GetCustomAttributes().Single(h =>
        {
            var ctor = md.GetCustomAttribute(h).Constructor;
            if (ctor.Kind != HandleKind.MemberReference) return false;
            var parent = md.GetMemberReference((MemberReferenceHandle)ctor).Parent;
            if (parent.Kind != HandleKind.TypeReference) return false;
            var type = md.GetTypeReference((TypeReferenceHandle)parent);
            return md.StringComparer.Equals(type.Namespace, "System.Diagnostics") &&
                   md.StringComparer.Equals(type.Name, "DebuggableAttribute");
        });
        int old = MetadataTokens.GetHeapOffset(md.GetCustomAttribute(handle).Value);
        int index = Row(pe, md, TableIndex.CustomAttribute, MetadataTokens.GetRowNumber(handle))
                    + md.GetTableRowSize(TableIndex.CustomAttribute) - 4;
        int Read(int pos) => BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(pos, 4));
        void Write(int pos, int value) => BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(pos, 4), value);
        // Both pinned PEs end their metadata with #Blob, followed by CodeView,
        // PDB checksum and an empty reproducible-build marker. Retire only the
        // marker on the modified copy; the two data pointers and all RVAs stay put.
        const int entry = 28;
        int blobHeader = metadata + 0x5c;
        int directory = headers.PEHeaderStartOffset +
            (headers.PEHeader!.Magic == PEMagic.PE32Plus ? 112 : 96) + 6 * 8;
        int metadataSize = headers.CorHeaderStartOffset + 12;
        var debug = pe.ReadDebugDirectory();
        if (size <= ushort.MaxValue || Read(index) != old || heap + old != offset ||
            !image.AsSpan(offset, 9).SequenceEqual(Convert.FromHexString("080100020000000000")) ||
            Read(blobHeader) != heap - metadata || Read(blobHeader + 4) != size ||
            !image.AsSpan(blobHeader + 8, 6).SequenceEqual("#Blob\0"u8) ||
            metadata + Read(metadataSize) != end || Read(directory + 4) != 3 * entry ||
            !headers.TryGetDirectoryOffset(headers.PEHeader.DebugTableDirectory, out int start) || start != end ||
            debug.Length != 3 || debug[0].Type != DebugDirectoryEntryType.CodeView ||
            debug[1].Type != DebugDirectoryEntryType.PdbChecksum ||
            debug[2].Type != DebugDirectoryEntryType.Reproducible || debug[2].DataSize != 0)
            throw new InvalidDataException("Unexpected Mod Lab debug metadata layout.");
        Array.Copy(image, end, image, end + entry, 2 * entry);
        Write(directory, Read(directory) + entry);
        Write(directory + 4, 2 * entry);
        image.AsSpan(end, entry).Clear();
        Convert.FromHexString("080100070100000000").CopyTo(image, end);
        Write(blobHeader + 4, size + 12);
        Write(metadataSize, Read(metadataSize) + 12);
        Write(index, size);
    }

    private static void Replace(byte[] image, int offset, string before, string after)
    {
        var expected = Convert.FromHexString(before);
        var changed = Convert.FromHexString(after);
        if (expected.Length != changed.Length || !image.AsSpan(offset, expected.Length).SequenceEqual(expected))
            throw new InvalidDataException("Unexpected DLL Mod input assembly layout.");
        changed.CopyTo(image, offset);
    }

    // The portable DLL registers these scripts, but its PCK contains assets only.
    internal void AddScriptPaths(HashSet<string> paths)
    {
        if (ExpectedQuick == 0) return;
        foreach (string path in new[] { "res://HoldProgressIndicator.cs", "res://MainFile.cs", "res://NConfigKeybind.cs" })
            if (Godot.FileAccess.FileExists(path) || !paths.Add(path))
                throw new InvalidDataException("QuickRestart script conflict " + path);
    }

    private static void VerifySaveConditions(Assembly game, Action<string> log)
    {
        var attribute = game.GetType("MegaCrit.Sts2.Core.Saves.Runs.SavedPropertyAttribute", true)!;
        var field = attribute.GetField("defaultBehaviour", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        void Check(string model, string property)
        {
            var type = game.GetType("MegaCrit.Sts2.Core.Models." + model, true)!;
            var member = type.GetProperty(property, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            var value = member.GetCustomAttribute(attribute, inherit: false);
            if (value == null || Convert.ToInt32(field.GetValue(value)) != 2)
                throw new InvalidDataException("Invalid save condition for " + model + "." + property);
        }
        Check("RelicModel", "IsWax");
        Check("RelicModel", "IsMelted");
        Check("Relics.JossPaper", "CardsExhausted");
        Check("Cards.MadScience", "TinkerTimeRider");
        log("DLL MOD save conditions verified 4/4");
    }

    internal Type[] StartupModels { get; private set; } = Array.Empty<Type>();

    internal void Install(AssemblyLoadContext scope, Assembly game, byte[] gameImage, Action<string> log, bool fastStartup = true)
    {
        using var reflection = scope.EnterContextualReflection();
        VerifySaveConditions(game, log);
        HarmonyProof.CheckSharedStateReferences(scope, log);
        AppContext.SetData("MonoMod.DMDType", "cecil");
        _harmony = scope.LoadFromAssemblyName(new AssemblyName("0Harmony"));
        // Preload verified helpers into the same game context before type
        // discovery. Shared game/Harmony/Godot identities cannot be replaced.
        foreach (var (name, library) in _libraries)
        {
            ModCompatibility.ForMod(library.Owner, () => {
                if (scope.Assemblies.Any(a => string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Duplicate or conflicting DLL: " + name);
                using var file = LocalMods.Open(library.Path);
                if (!System.Security.Cryptography.SHA256.HashData(file).AsSpan().SequenceEqual(library.Digest))
                    throw new InvalidDataException("Changed runtime dependency: " + name);
                var dependency = scope.LoadFromAssemblyPath(library.Path);
                if (string.IsNullOrEmpty(dependency.Location))
                    throw new InvalidDataException("Missing dependency location: " + name);
                if (dependency.GetName().Name != name) throw new InvalidDataException("Invalid runtime dependency: " + name);
                return dependency;
            });
        }
        log($"DLL MOD private libraries={_libraries.Count}");
        _libraries.Clear();
        var assemblies = _modules.Select((mod, index) => ModCompatibility.ForMod(mod.Id, () =>
            scope.LoadFromAssemblyPath(Path.Combine(_trees[index].Folder, mod.Id + ".dll")))).ToArray();
        // Discover concrete models without instantiation or computing IDs. A Mod
        // initializer can still patch GetEntry before the game's ModelDb.Init.
        var modelType = game.GetType("MegaCrit.Sts2.Core.Models.AbstractModel", true)!;
        var candidates = new List<Type>();
        for (int i = 0; i < assemblies.Length; i++)
        {
            var module = _modules[i];
            var assembly = assemblies[i];
            long start = System.Environment.TickCount64;
            var types = ModCompatibility.ForMod(module.Id, () => {
                try
                {
                    // GetTypes alone does not resolve field signatures on Mono.
                    // Resolve the pinned persistence contract before any initializer runs.
                    if (module.Id == "JmcModLib" && DllModAudit.IsJmcRuntime(module.Image))
                    {
                        var document = assembly.GetType("JmcModLib.Persistence.Run.RunPersistenceDocument", true)!;
                        var field = document.GetField("root", Static | BindingFlags.Instance)
                            ?? throw new MissingFieldException(document.FullName, "root");
                        _ = field.FieldType;
                        log("DLL MOD JmcModLib persistence signature verified");
                    }
                    if (module.Id == "STS2-RitsuLib")
                    {
                        _ritsuFramework = assembly.GetType("STS2RitsuLib.RitsuLibFramework", true)!;
                        log("DLL MOD RitsuLib runtime=0.114.0 facade=shared");
                    }
                    return assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    var cause = ex.LoaderExceptions.FirstOrDefault(e => e != null) ?? ex;
                    throw new InvalidDataException("Cannot discover models in " + module.Id +
                        ": " + cause.GetType().Name, cause);
                }
            });
            candidates.AddRange(types);
            log($"DLL MOD discovery id={module.Id} types={types.Length} ms={System.Environment.TickCount64 - start}");
        }
        StartupModels = ModelOrder.Discover(modelType, candidates);
        log($"DLL MOD startup models={StartupModels.Length}");
        var conversion = HasBase ? assemblies[0].GetType("BaseLib.Patches.UI.SceneConversionPatch", true)!.GetMethod("Postfix", Static)! : null;
        _updates = new HarmonyUpdates(_harmony, conversion, log);
        if (OS.HasFeature("ios"))
            _updates.GenericEnabled = File.Exists(GenericProof) && File.ReadAllText(GenericProof) == ProofIdentity;
        log($"DLL MOD generic dispatch enabled={_updates.GenericEnabled}");
        var metadata = _updates.StageTarget(game, gameImage);
        // Registration must still complete before the first game scene. Unknown
        // extensions retain their own property predicates and synchronous patches.
        foreach (var module in _modules.Where(m => m.Rule != "auto"))
        {
            log($"DLL MOD local rule id={module.Id} mode={module.Rule}");
            fastStartup = false;
        }
        _delayValidation = fastStartup;
        var extras = _modules.Where(m => m.Id is not ("BaseLib" or "QuickRestart")).ToArray();
        var audited = _modules.Select(m => m.Id is "BaseLib" or "QuickRestart" ||
            PortableStartup.Audited(m.Id, m.Image)).ToArray();
        bool known = audited.All(value => value);
        bool filtered = fastStartup && (known || extras.All(m => PortableStartup.SavedScanAllowed(m.Id, m.Image)));
        // Only the observed JmcModLib / QuickSL PatchAll loops. LAN Connect
        // installs its packet and generic handlers outside these scopes.
        bool grouped = filtered && !HasBase && PortableStartup.GroupedProfile(extras.Select(m => m.Id).ToArray());
        for (int i = 0; i < assemblies.Length; i++)
            if (_modules[i].Rule is "scene" or "models") _updates.FactoryPhase(assemblies[i], _modules[i].Rule);
        _updates.WatchProcessors(game, assemblies.Where((_, i) =>
            _modules[i].Id is not ("BaseLib" or "QuickRestart") &&
            (_modules[i].Rule is "models" or "scene" || !audited[i])),
            fastStartup, () => FinishSavedScan(log), grouped);
        if (fastStartup)
            for (int i = 0; i < assemblies.Length; ++i)
                if (_modules[i].Id is not ("BaseLib" or "QuickRestart"))
                    _updates.EnableBulk(assemblies[i], _modules[i].Id == "CombatStats" &&
                        DllModAudit.IsCombatStats(_modules[i].Image));
        if (_ritsuFramework?.Assembly.GetType("Airspire.StartupHooks") is Type hooks)
        {
            _startupSignal = hooks.GetField("Signal", Static) ?? throw new MissingFieldException("StartupHooks.Signal");
            _startupSignal.SetValue(null, _updates.StartupObserver(hooks));
        }
        if (fastStartup && _sceneRuns != null) _updates.SceneRuns = _sceneRuns;
        _expectSettings = known && extras.Any(m => m.Id == "BonModConfig");
        _expectClone = known && extras.Any(m => m.Id == "FreeLoadout");
        bool compact = fastStartup && known && extras.Length == 2 &&
            extras[0].Id == "BonModConfig" && extras[1].Id == "FreeLoadout";
        log($"DLL MOD startup fast={fastStartup} base={HasBase} extras={extras.Length} audited={known} compact={compact}");
        if (compact) _updates.EnablePortableBatches(game);
        _sceneRuns = null; // Ownership transferred to updates until ModelsReady.
        if (filtered)
        {
            try { _savedFilter = SavedPropertyFilter.Install(game, metadata, Trace); }
            catch (Exception ex) { log("DLL MOD saved filter fallback " + ex.GetType().Name); }
            if (_savedFilter == null) log("DLL MOD saved filter inactive");
        }
        if (HasBase)
        {
            var initializeScroll = assemblies[0].GetType("BaseLib.Patches.UI.ScrollCharSelectPatch", true)!
                .GetMethod("cctor", Static) ?? throw new MissingMethodException("BaseLib scroll setup");
            if (fastStartup) _updates.EnableBaseLibBatches(game);
            _updates.AfterModels("BaseLib.ScrollCharSelect", () => initializeScroll.Invoke(null, null));
        }
        if (ExpectedQuick != 0)
            _updates.AfterModels(game.GetType("MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu.NPauseMenu", true)!
                .GetMethod("_Ready", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                ?? throw new MissingMethodException("Pause menu ready"));
        for (int i = 0; i < assemblies.Length; i++)
        {
            if (_modules[i].Id is "BaseLib" or "QuickRestart")
                _updates.StageTarget(assemblies[i], _modules[i].Image);
            _modules[i] = _modules[i] with { Image = Array.Empty<byte>() };
        }
        if (!_delayValidation) _updates.ValidateTargets();
        // BaseLib registers its own scripts from its initializer; QuickRestart does not.
        if (ExpectedQuick != 0) Godot.Bridge.ScriptManagerBridge.LookupScriptsInAssembly(assemblies[1]);

        var manager = Find(game, "ModManager");
        var fileIo = Activator.CreateInstance(Find(game, "ModManagerFileIo"));
        manager.GetField("_fileIo", Static)!.SetValue(null, fileIo);
        var mods = (ICollection)manager.GetField("_mods", Static)!.GetValue(null)!;
        if (mods.Count != 0) throw new InvalidDataException("Original ModManager already has a mod list.");
        var scan = manager.GetMethod("ReadModsInDirRecursive", Static)!;
        var source = Enum.ToObject(Find(game, "ModSource"), 1); // same local source as the pinned game's directory scan
        for (int i = 0; i < _modules.Length; i++)
        {
            ModCompatibility.ForMod(_modules[i].Id, () => scan.Invoke(null, new[] { _trees[i].Folder, source, null }));
            log("DLL MOD queued " + _modules[i].Id);
        }
        if (mods.Count != _modules.Length) throw new InvalidDataException("Original ModManager did not discover all selected DLLs.");
        foreach (var tree in _trees) tree.Publish();
    }

    private (int Members, int Overrides)? _access;
    internal void Observe(Func<long> footprint, Func<long> available, Action<string>? boot = null, Func<long>? metal = null, Action? trim = null)
    {
        if (_access is { } access)
            boot?.Invoke($"DLL MOD preflight xml=verified inferred={access.Members} overrides={access.Overrides}");
        _updates!.Observe(footprint, available, boot, metal, trim);
    }

    internal void CheckRegistration(string? id, Action<string> log)
    {
        if (id == null || !_modules.Any(m => m.Id == id)) return;
        log($"DLL MOD registration failed id={id}");
        Trace("registration-failed");
        var error = new InvalidDataException(id + ": registration failed. Restart Mod Lab without this Mod and its dependents.");
        error.Data["Airspire.ModOwner"] = id;
        throw error;
    }

    internal void BeforeMenu(Assembly game, Action<string> log)
    {
        _updates!.Trace("tree-ready");
        if (_savedFilter?.HasRun == true) FinishSavedScan(log);
        _updates.Reclaim();
    }

    private void FinishSavedScan(Action<string> log)
    {
        if (_savedFilter == null) return;
        _savedFilter.Dispose();
        _savedFilter.Report(log);
        _savedFilter = null;
    }

    internal void ModelsReady(Action<string> log)
    {
        if (_updates!.ModelsApplied) return;
        FinishSavedScan(log);
        _updates.ModelsReady();
        StartupModels = Array.Empty<Type>();
        // Calls after registration stay synchronous, including worker threads.
        _startupSignal?.SetValue(null, (Action<string, bool>)((_, _) => { }));
        _startupSignal = null;
    }

    internal Func<string>? MeasureScenes() => _updates?.MeasureScenes();

    private bool _initializersChecked;
    internal void CheckInitializers(Assembly game, Action<string> log, Action<string> record)
    {
        // Once ModManager has completed, reject partial groups before replaying
        // deferred model/scene patches. Already-run DLLs require a fresh process.
        if (_initializersChecked) return;
        var mods = (IEnumerable)Find(game, "ModManager").GetMethod("GetLoadedMods", Static)!.Invoke(null, null)!;
        var loaded = new HashSet<string>(StringComparer.Ordinal);
        foreach (object mod in mods)
        {
            var manifest = mod.GetType().GetField("manifest")!.GetValue(mod)!;
            string id = (string)manifest.GetType().GetField("id")!.GetValue(manifest)!;
            if (mod.GetType().GetField("errors")!.GetValue(mod) is ICollection { Count: > 0 } errors)
            {
                log($"DLL MOD initialization errors id={id} count={errors.Count}");
                continue;
            }
            loaded.Add(id);
        }
        foreach (var module in _modules)
            record(module.Id + (loaded.Contains(module.Id) ? " loaded" : " not loaded"));
        if (!loaded.SetEquals(_modules.Select(mod => mod.Id)))
        {
            Trace("registration-failed");
            log("DLL MOD initialization incomplete; loaded=" + string.Join(",", loaded));
            throw new InvalidDataException("DLL Mod initialization incomplete. Restart Mod Lab.");
        }
        if (_ritsuFramework != null)
        {
            if (_ritsuFramework.GetProperty("IsInitialized", Static)?.GetValue(null) is not true)
            {
                var cause = _ritsuFramework.GetProperty("InitializationFailure", Static)?.GetValue(null) as Exception;
                var failure = new InvalidDataException("STS2-RitsuLib: runtime initializer failed.", cause);
                failure.Data["Airspire.ModOwner"] = "STS2-RitsuLib";
                throw failure;
            }
            log("DLL MOD RitsuLib initialized");
        }
        _initializersChecked = true;
        Trace("initialized");
    }

    internal void VerifyLoaded(Assembly game, Action<string> log, Action<string> record)
    {
        CheckInitializers(game, log, record);
        _updates!.SceneReady();
        record("Checking patches");
        var (baseLib, reward, quick) = LogPatchCounts(game, log);
        if ((_expectSettings && !_settingsPatched) || (_expectClone && !_clonePatched))
        {
            record("Patches incomplete");
            throw new InvalidDataException("Missing required settings or card clone patch. Check Airspire-Code.txt.");
        }
        if (!_updates!.ModelsApplied || baseLib != ExpectedBase || reward != HasBase || quick != ExpectedQuick)
        {
            record("Patches incomplete");
            if (_updates.Refusal is { } refusal) log("DLL MOD patch refused / " + refusal);
            throw new InvalidDataException($"DLL Mod patches incomplete (BaseLib {baseLib}/{ExpectedBase}, reward={reward}, QuickRestart {quick}/{ExpectedQuick}). Restart Mod Lab.");
        }
        foreach (var id in _updates.RolledBackMods) record(id + " protocol rollback");
        Trace("verified");
        log($"DLL MOD ready BaseLib targets={baseLib + (reward ? 1 : 0)} QuickRestart targets={quick}");
    }

    internal (int BaseLib, bool Reward, int QuickRestart) LogPatchCounts(Assembly game, Action<string> log)
    {
        var harmony = _harmony!.GetType("HarmonyLib.Harmony", true)!;
        var patches = (IEnumerable)harmony.GetMethod("GetAllPatchedMethods", Static)!.Invoke(null, null)!;
        var info = harmony.GetMethod("GetPatchInfo", Static)!;
        int baseLib = 0, quick = 0;
        bool reward = false;
        int config = 0, loadout = 0;
        _settingsPatched = _clonePatched = false;
        foreach (MethodBase target in patches)
        {
            var patch = info.Invoke(null, new[] { target });
            if (patch == null) continue;
            foreach (string owner in (IEnumerable)patch.GetType().GetProperty("Owners")!.GetValue(patch)!)
            {
                if (owner == "bon.modconfig")
                {
                    config++;
                    if (target.Module.Assembly == game && target.MetadataToken == 0x06007af5)
                        _settingsPatched = true;
                }
                if (owner == "bon.freeloadout")
                {
                    loadout++;
                    if (target.Module.Assembly == game && target.MetadataToken == 0x0600184c)
                        _clonePatched = true;
                }
                if (owner == "QuickRestart") quick++;
                if (owner != "BaseLib") continue;
                // ModelDb.Init adds NRewardButton._Ready after the initial 315.
                if (target.Module.Assembly == game && target.MetadataToken == 0x06008bab)
                    reward = true;
                else baseLib++;
            }
        }
        if (_expectSettings || _expectClone || config + loadout > 0)
            log($"DLL MOD portable targets config={config} settings={_settingsPatched} loadout={loadout} clone={_clonePatched}");
        log($"DLL MOD targets BaseLib={baseLib}/{ExpectedBase} reward={reward} QuickRestart={quick}/{ExpectedQuick}");
        return (baseLib, reward, quick);
    }

    private static Type Find(Assembly game, string type) => game.GetType("MegaCrit.Sts2.Core.Modding." + type, true)!;
}
#endif
