using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// Inspect the two candidate mods without loading their assemblies or resource packs.
internal static partial class DllModAudit
{
    internal const string ReportName = "Airspire-DLL-Mod.txt";
    internal const string PickerName = "Airspire-DLL-Mod.zip";
    internal const string HarmonySha = "882788a645a8e8f91e21ae0cc46bae9f7e0102fc1c365bd472af35db1b27473d";
    internal const string PairName = "Airspire-DLL-Mod-Pair.zip";
    internal const string PairTitle = "BaseLib 3.4.10 + QuickRestart 2.0.0";
    private static readonly string[] Candidates = { "BaseLib", "QuickRestart" };
    private static readonly Regex PackagePath = new(@"\A(?:[A-Za-z0-9_-]+/)?[A-Za-z0-9_.-]+\z");
    private sealed record Dependency(string Id, Version? Minimum);
    private sealed record Manifest(string Id, Version Version, Version? MinGame, Version? MaxGame,
        bool NeedsPack, List<Dependency> Dependencies);
    internal sealed record Result(string Modules, string Report);
    internal sealed record RuntimeModule(string Id, byte[] Manifest, byte[] Image, byte[] Pack, string[] Resources,
        Dictionary<string, byte[]>? Sidecars = null, string Rule = "auto", Dictionary<string, byte[]>? Libraries = null);

    internal static string PairPath(string root) => Path.Combine(LocalMods.Store(root), PairName);

    internal static void InstallPair(string root, string source)
    {
        string path = PairPath(root), pending = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var input = LocalMods.Open(source))
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write)) input.CopyTo(output);
            ReadPair(pending);
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Invalid DLL Mod ZIP layout.");
            File.Move(pending, path, overwrite: true);
        }
        finally { File.Delete(pending); }
    }

    internal static RuntimeModule[] ReadPair(string path, bool includeQuickRestart = true)
    {
        using var file = LocalMods.Open(path);
        using var zip = LocalMods.OpenArchive(file);
        var entries = ReadEntries(zip);
        if (entries.Count != 6) throw new InvalidDataException("The DLL pair ZIP needs both manifests, DLLs and PCKs.");
        var version = Version.Parse(InputCheck.GameVersion[1..]);
        var modules = new List<RuntimeModule>();
        var resources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in Candidates)
        {
            if (!includeQuickRestart && id == "QuickRestart") continue;
            string fileName = id + ".json";
            var manifest = entries.Values.SingleOrDefault(entry => Path.GetFileName(entry.FullName) == fileName)
                ?? throw new InvalidDataException("Missing DLL Mod manifest: " + fileName);
            string prefix = manifest.FullName[..^5];
            var json = ReadManifest(manifest);
            using var config = new MemoryStream(json, writable: false);
            var mod = Parse(config, id);
            var expectedVersion = Version.Parse(id == "BaseLib" ? "3.4.10" : "2.0.0");
            if (!mod.NeedsPack || CompareVersion(mod.Version, expectedVersion) != 0 ||
                mod.MinGame != null && CompareVersion(version, mod.MinGame) < 0 ||
                mod.MaxGame != null && CompareVersion(version, mod.MaxGame) > 0 ||
                (id == "BaseLib" ? mod.Dependencies.Count != 0 : mod.Dependencies.Count != 1 ||
                    mod.Dependencies[0].Id != "BaseLib" || mod.Dependencies[0].Minimum is { } minimum &&
                    CompareVersion(minimum, new Version(3, 4, 10)) > 0))
                throw new InvalidDataException("Unsupported DLL Mod manifest: " + id);
            using (var document = JsonDocument.Parse(json))
            {
                var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var field in document.RootElement.EnumerateObject())
                    if (!fields.Add(field.Name) || field.Name is not ("id" or "name" or "author" or "description" or "version" or
                        "has_pck" or "has_dll" or "min_game_version" or "max_game_version" or "dependencies" or "affects_gameplay"))
                        throw new InvalidDataException("Unexpected field in DLL Mod manifest: " + id);
            }
            if (!entries.TryGetValue(prefix + ".dll", out var dll) || !entries.TryGetValue(prefix + ".pck", out var pck))
                throw new InvalidDataException("The DLL pair ZIP needs both manifests, DLLs and PCKs.");
            var image = Read(dll, 12 << 20);
            // BaseLib release 3.4.10 and the tested portable QuickRestart 2.0.0 local build.
            string digest = id == "BaseLib" ? "584832B77CA07DDD103DDDAE0030FAEC793DF8504C4C0E43932EAD6210C91487" :
                "6CEEB0E389C79B136C0FCDB188DA16076A17AF61F25319284765E3D3F24A84AF";
            if (Convert.ToHexString(SHA256.HashData(image)) != digest)
                throw new InvalidDataException("Unsupported DLL Mod build: " + id);
            var (pack, paths) = ReadPairPack(Read(pck, LocalMods.MaxArchive));
            foreach (string name in paths)
                if (!resources.Add(name)) throw new InvalidDataException("DLL Mod packs share a resource: " + name);
            modules.Add(new RuntimeModule(id, json, image, pack, paths));
        }
        return modules.ToArray();
    }

    private static (byte[] Pack, string[] Paths) ReadPairPack(byte[] pack)
    {
        using var stream = new MemoryStream(pack, writable: false);
        using var reader = new BinaryReader(stream);
        if (pack.Length < 116 || reader.ReadUInt32() != 0x43504447 || reader.ReadUInt32() != 3 ||
            reader.ReadUInt32() != 4 || reader.ReadUInt32() != 5) throw new InvalidDataException("Unsupported DLL Mod PCK.");
        reader.ReadUInt32(); // Godot 4.5 patch version.
        if (reader.ReadUInt32() != 2) throw new InvalidDataException("Unsupported DLL Mod PCK storage.");
        long start = reader.ReadInt64(), index = reader.ReadInt64();
        if (start < 112 || index < start || index > pack.Length - 4) throw new InvalidDataException("Invalid DLL Mod PCK index.");
        stream.Position = index;
        int count = reader.ReadInt32();
        if (count is < 1 or > 4096) throw new InvalidDataException("Invalid DLL Mod PCK size.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var records = new List<(int Start, int Length)>(count);
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var utf8 = new UTF8Encoding(false, true);
        for (int i = 0; i < count; i++)
        {
            int record = (int)stream.Position;
            if (stream.Position > stream.Length - 40) throw new InvalidDataException("Invalid DLL Mod PCK path.");
            int length = reader.ReadInt32();
            if (length is < 1 or > 1024 || (length & 3) != 0 || stream.Position + length + 36 > stream.Length)
                throw new InvalidDataException("Invalid DLL Mod PCK path.");
            string name = utf8.GetString(reader.ReadBytes(length)).TrimEnd('\0');
            long offset = reader.ReadInt64(), size = reader.ReadInt64();
            reader.ReadBytes(16);
            if (reader.ReadUInt32() != 0 || offset < 0 || offset > index - start || size < 0 || size > index - start - offset ||
                name.Split('/').Any(part => part.Length == 0 || part is "." or ".." || part.Any(char.IsControl)) ||
                name.Contains(':') || name.Contains('\\') || !all.Add(name) ||
                Path.GetExtension(name).ToLowerInvariant() is ".gdextension" or ".gdnlib" or ".dll" or ".dylib" or ".so" or ".exe")
                throw new InvalidDataException("DLL Mod PCK contains a restricted or duplicate resource.");
            // Godot exports project-wide metadata even when it packages a mod's assets.
            // Keep those entries outside the mounted index, leaving payload offsets intact.
            if (name.ToLowerInvariant() is "project.binary" or "project.godot" or "override.cfg" or ".godot/uid_cache.bin" or
                ".godot/global_script_class_cache.cfg" or ".godot/extension_list.cfg") continue;
            paths.Add(name);
            records.Add((record, (int)stream.Position - record));
        }
        if (stream.Position != stream.Length || records.Count == 0) throw new InvalidDataException("Invalid DLL Mod PCK index.");
        if (records.Count == count) return (pack, paths.ToArray());
        // Only the trailing directory changes. Forward compaction is overlap-safe.
        int cursor = (int)index;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(pack.AsSpan(cursor), records.Count);
        cursor += 4;
        foreach (var record in records)
        {
            Array.Copy(pack, record.Start, pack, cursor, record.Length);
            cursor += record.Length;
        }
        Array.Resize(ref pack, cursor);
        return (pack, paths.ToArray());
    }

    internal static void Publish(string documents, string report)
    {
        string temporary = Path.Combine(documents, ".dll-mod-report-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(temporary, report);
            File.Move(temporary, Path.Combine(documents, ReportName), overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal static Result Inspect(string path, string documents, Version engineApi, bool hotReload)
    {
        using var pinned = InputCheck.OpenPinnedGameAssembly(documents);
        using var gamePe = new PEReader(pinned);
        var game = gamePe.GetMetadataReader();
        var gameTypes = game.TypeDefinitions.Select(handle => DefinitionName(game, handle)).ToHashSet(StringComparer.Ordinal);
        var gameRefs = References(game);
        gameRefs["sts2"] = game.GetAssemblyDefinition().Version;
        gameRefs["GodotSharp"] = engineApi;

        using var file = LocalMods.Open(path);
        using var zip = LocalMods.OpenArchive(file);
        var entries = ReadEntries(zip);
        return InspectEntries(entries, gameRefs, gameTypes, engineApi, hotReload);
    }

    private static Dictionary<string, ZipArchiveEntry> ReadEntries(ZipArchive zip, bool portable = false)
    {
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        foreach (var entry in zip.Entries)
        {
            string name = entry.FullName;
            bool directory = name.EndsWith("/", StringComparison.Ordinal);
            int type = (entry.ExternalAttributes >> 16) & 0xf000;
            if (name.Length is < 1 or > 200 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                (type != 0 && type != (directory ? 0x4000 : 0x8000)) ||
                !(portable ? SafePackagePath(directory ? name[..^1] : name) :
                    PackagePath.IsMatch(directory ? name + "placeholder" : name)) ||
                name.Split('/').Any(segment => segment is "." or "..") ||
                entry.Length < 0 || entry.Length > LocalMods.MaxArchive || (bytes += entry.Length) > LocalMods.MaxArchive)
                throw new InvalidDataException("Invalid DLL Mod ZIP layout.");
            if (portable)
            {
                string prefix = "";
                foreach (string part in name.TrimEnd('/').Split('/'))
                {
                    prefix += part;
                    string identity = prefix == name ? name : prefix + "/";
                    if (paths.TryGetValue(prefix, out var previous) && previous != identity)
                        throw new InvalidDataException("Conflicting Mod paths: " + prefix);
                    paths[prefix] = identity;
                    prefix += "/";
                }
            }
            if (directory)
            {
                if (entry.Length != 0) throw new InvalidDataException("Invalid DLL Mod ZIP layout.");
                continue;
            }
            if (!entries.TryAdd(name, entry)) throw new InvalidDataException("Invalid DLL Mod ZIP layout.");
        }
        return entries;
    }

    private static Result InspectEntries(Dictionary<string, ZipArchiveEntry> entries, Dictionary<string, Version> gameRefs,
        HashSet<string> gameTypes, Version engineApi, bool hotReload)
    {
        var mods = new Dictionary<string, Manifest>(StringComparer.Ordinal);
        var packages = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries.Values)
        {
            string id = Path.GetFileNameWithoutExtension(entry.FullName);
            if (!Candidates.Contains(id, StringComparer.Ordinal) || Path.GetExtension(entry.FullName) != ".json") continue;
            if (entry.Length is < 1 or > 16 * 1024) throw new InvalidDataException("Invalid DLL Mod manifest.");
            using var body = new MemoryStream(ReadManifest(entry), writable: false);
            var manifest = Parse(body, id);
            if (!mods.TryAdd(id, manifest)) throw new InvalidDataException("Duplicate DLL Mod manifest.");
            packages.Add(id, entry.FullName[..^5]);
        }
        if (mods.Count == 0) throw new InvalidDataException("Choose a ZIP with BaseLib.json or QuickRestart.json.");

        var report = new StringBuilder();
        report.AppendLine($"{InputCheck.Profile} / GodotSharp {engineApi}");
        report.AppendLine($"Runtime metadata updates reported supported: {hotReload}");
        report.AppendLine("DLL Mod launch uses the validated Mod Lab pair and its Harmony bridge.");
        var installedVersions = mods.ToDictionary(pair => pair.Key, pair => pair.Value.Version, StringComparer.Ordinal);
        var audits = new List<string>();
        foreach (string id in Candidates)
        {
            if (!mods.TryGetValue(id, out var mod)) continue;
            string prefix = packages[id];
            var version = Version.Parse(InputCheck.GameVersion[1..]);
            report.AppendLine().AppendLine($"{mod.Id} {mod.Version}");
            bool matches = (mod.MinGame == null || version >= mod.MinGame) && (mod.MaxGame == null || version <= mod.MaxGame);
            report.AppendLine($"Manifest game range: {(matches ? "matches" : "does not match")}");
            if (mod.NeedsPack && !entries.ContainsKey(prefix + ".pck")) report.AppendLine("Required PCK: missing");
            foreach (var dependency in mod.Dependencies)
                if (!installedVersions.TryGetValue(dependency.Id, out var actual) ||
                    dependency.Minimum != null && actual < dependency.Minimum ||
                    !entries.ContainsKey(packages[dependency.Id] + ".dll"))
                    report.AppendLine($"Manifest dependency not satisfied: {dependency.Id} {dependency.Minimum}".TrimEnd());
            audits.Add($"{id} {mod.Version}");

            if (!entries.TryGetValue(prefix + ".dll", out var image))
            {
                report.AppendLine("Managed DLL: missing");
                continue;
            }
            using var pe = new PEReader(new MemoryStream(Read(image, 12 * 1024 * 1024), writable: false));
            if (!pe.HasMetadata || pe.PEHeaders.CorHeader is not { } clr ||
                (clr.Flags & CorFlags.ILOnly) == 0 ||
                (clr.Flags & CorFlags.NativeEntryPoint) != 0)
                throw new InvalidDataException("DLL Mod must be managed IL.");
            var dll = pe.GetMetadataReader();
            if (!dll.IsAssembly || dll.GetString(dll.GetAssemblyDefinition().Name) != id)
                throw new InvalidDataException("DLL identity does not match the Mod manifest.");
            report.AppendLine($"Managed DLL: {dll.GetAssemblyDefinition().Version}");
            var machine = pe.PEHeaders.CoffHeader.Machine;
            report.AppendLine($"PE machine: {machine}");
            if (machine is not (Machine.I386 or Machine.Arm64) || (clr.Flags & CorFlags.Requires32Bit) != 0)
                report.AppendLine("PE architecture needs a portable rebuild before iOS execution.");
            foreach (var (name, wanted) in References(dll))
            {
                if (name is "0Harmony" or "BaseLib" || name.StartsWith("MonoMod", StringComparison.Ordinal))
                    report.AppendLine($"Patch or library dependency: {name} {wanted}");
                if (name == "BaseLib" && (!installedVersions.TryGetValue(name, out var providedMod) ||
                    CompareVersion(providedMod, wanted) < 0 || !entries.ContainsKey(packages[name] + ".dll")))
                    report.AppendLine($"Referenced DLL dependency not satisfied: {name} {wanted}");
                if (!gameRefs.TryGetValue(name, out var provided)) continue;
                if (provided < wanted) report.AppendLine($"Newer API requested: {name} {wanted} (game references {provided})");
            }
            var missing = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var handle in dll.TypeReferences)
            {
                var (assembly, name) = ReferenceName(dll, handle);
                if (assembly == "sts2" && !gameTypes.Contains(name)) missing.Add(name);
            }
            report.AppendLine($"Unresolved direct game type references: {missing.Count}");
            foreach (string name in missing.Take(24)) report.AppendLine("  " + name);
            report.AppendLine("Runtime initialization and method patching: not run");
        }
        return new Result(string.Join(" / ", audits), report.ToString());
    }

    private static byte[] Read(ZipArchiveEntry entry, int limit)
    {
        if (entry.Length is < 1 || entry.Length > limit) throw new InvalidDataException("Invalid DLL Mod package size.");
        var bytes = new byte[(int)entry.Length];
        using var stream = entry.Open();
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Invalid DLL Mod package size.");
        return bytes;
    }

    private static byte[] ReadManifest(ZipArchiveEntry entry)
    {
        var bytes = Read(entry, 16 * 1024);
        return bytes.AsSpan().StartsWith("\uFEFF"u8) ? bytes[3..] : bytes;
    }

    private static Manifest Parse(Stream input, string id)
    {
        using var json = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 6 });
        var value = json.RootElement;
        if (value.ValueKind != JsonValueKind.Object || Value(value, "id") != id ||
            !value.TryGetProperty("has_dll", out var dll) || dll.ValueKind != JsonValueKind.True)
            throw new InvalidDataException("Invalid DLL Mod manifest.");
        var version = ParseVersion(value, "version") ?? throw new InvalidDataException("Invalid DLL Mod version.");
        var dependencies = new List<Dependency>();
        if (value.TryGetProperty("dependencies", out var depends))
        {
            if (depends.ValueKind != JsonValueKind.Array || depends.GetArrayLength() > 32)
                throw new InvalidDataException("Invalid DLL Mod manifest.");
            foreach (var item in depends.EnumerateArray())
            {
                string name = item.ValueKind == JsonValueKind.String ? item.GetString()! : Value(item, "id");
                if (name.Length is < 1 or > 64 || !Regex.IsMatch(name, @"\A[A-Za-z0-9_.-]+\z"))
                    throw new InvalidDataException("Invalid DLL Mod manifest.");
                dependencies.Add(new Dependency(name, item.ValueKind == JsonValueKind.Object ? ParseVersion(item, "min_version") : null));
            }
        }
        return new Manifest(id, version, ParseVersion(value, "min_game_version"), ParseVersion(value, "max_game_version"),
            value.TryGetProperty("has_pck", out var pck) && pck.ValueKind == JsonValueKind.True, dependencies);
    }

    private static string Value(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : "";

    private static Version? ParseVersion(JsonElement item, string field)
    {
        string text = Value(item, field).TrimStart('v');
        if (text.Length == 0) return null;
        return Version.TryParse(text, out var parsed) ? parsed : throw new InvalidDataException("Invalid DLL Mod version.");
    }

    private static int CompareVersion(Version left, Version right) =>
        new Version(left.Major, left.Minor, Math.Max(left.Build, 0), Math.Max(left.Revision, 0))
            .CompareTo(new Version(right.Major, right.Minor, Math.Max(right.Build, 0), Math.Max(right.Revision, 0)));

    private static Dictionary<string, Version> References(MetadataReader metadata) =>
        metadata.AssemblyReferences.Select(metadata.GetAssemblyReference)
            .ToDictionary(entry => metadata.GetString(entry.Name), entry => entry.Version, StringComparer.OrdinalIgnoreCase);

    private static string DefinitionName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        return type.GetDeclaringType() is { IsNil: false } parent
            ? DefinitionName(reader, parent) + "+" + reader.GetString(type.Name)
            : Qualified(reader, type.Namespace, type.Name);
    }

    private static (string Assembly, string Name) ReferenceName(MetadataReader reader, TypeReferenceHandle handle)
    {
        var type = reader.GetTypeReference(handle);
        string name = reader.GetString(type.Name);
        var scope = type.ResolutionScope;
        for (int depth = 0; scope.Kind == HandleKind.TypeReference && depth < 32; depth++)
        {
            type = reader.GetTypeReference((TypeReferenceHandle)scope);
            name = reader.GetString(type.Name) + "+" + name;
            scope = type.ResolutionScope;
        }
        string ns = reader.GetString(type.Namespace);
        return (scope.Kind == HandleKind.AssemblyReference
            ? reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name) : "",
            ns.Length == 0 ? name : ns + "." + name);
    }

    private static string Qualified(MetadataReader reader, StringHandle ns, StringHandle name) =>
        ns.IsNil ? reader.GetString(name) : reader.GetString(ns) + "." + reader.GetString(name);
}
