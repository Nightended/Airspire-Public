using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.Metadata;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// Validate the pinned pair and share archive and metadata checks with portable DLL imports.
internal static partial class DllModAudit
{
    internal const int HarmonySize = 2331648;
    internal const string HarmonySha = "26dd43c9ff06dc4f481c7389907d2ff140ee9f546845c001b356100de4099506";
    internal const string PairName = "Airspire-DLL-Mod-Pair.zip";
    private static readonly string[] Candidates = { "BaseLib", "QuickRestart" };
    private static readonly Regex PackagePath = new(@"\A(?:[A-Za-z0-9_-]+/)?[A-Za-z0-9_.-]+\z");
    private sealed record Dependency(string Id, Version? Minimum);
    private sealed record Manifest(string Id, Version Version, Version? MinGame, Version? MaxGame,
        bool NeedsPack, List<Dependency> Dependencies);
    internal sealed record RuntimeModule(string Id, byte[] Manifest, byte[] Image, byte[] Pack, string[] Resources,
        Dictionary<string, byte[]>? Sidecars = null, string Rule = "auto", Dictionary<string, byte[]>? Libraries = null,
        Dictionary<string, string>? LibraryPaths = null);

    internal static string PairPath(string root) => Path.Combine(LocalMods.Store(root), PairName);

    internal static void InstallPair(string root, string source)
    {
        string path = PairPath(root), pending = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            // Accept legacy pairs but only publish the BaseLib files.
            using (var input = LocalMods.Open(source))
            using (var zip = LocalMods.OpenArchive(input))
            using (var output = ZipFile.Open(pending, ZipArchiveMode.Create))
            {
                foreach (var entry in ReadEntries(zip).Values)
                {
                    if (entry.Name is not ("BaseLib.json" or "BaseLib.dll" or "BaseLib.pck")) continue;
                    using var from = entry.Open();
                    using var to = output.CreateEntry(entry.Name).Open();
                    from.CopyTo(to);
                }
            }
            ReadPair(pending, false);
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
        if (entries.Count != 6 && (includeQuickRestart || entries.Count != 3)) throw new InvalidDataException("The DLL pair ZIP needs both manifests, DLLs and PCKs.");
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

    internal static LocalMods.Manifest ReadVisualPack(ZipArchive archive, Stream? destination)
    {
        var files = ReadEntries(archive, true);
        var (entry, json) = FindManifest(files.Values);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string id = Value(root, "id");
        string name = Value(root, "pck_name");
        if (name.Length == 0) name = id;
        string prefix = entry.FullName[..^entry.Name.Length];
        if (!Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,39}\z") ||
            !SafePackagePath(name) || name.Contains('/') ||
            !root.TryGetProperty("has_pck", out var pck) || pck.ValueKind != JsonValueKind.True ||
            !root.TryGetProperty("has_dll", out var dll) || dll.ValueKind != JsonValueKind.False ||
            root.EnumerateObject().Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != root.EnumerateObject().Count() ||
            (root.TryGetProperty("dependencies", out var deps) && (deps.ValueKind != JsonValueKind.Array || deps.GetArrayLength() != 0)) ||
            (root.TryGetProperty("affects_gameplay", out var gameplay) && gameplay.ValueKind != JsonValueKind.False) ||
            !files.TryGetValue(prefix + name + ".pck", out var payload) ||
            files.Values.Any(f => f != entry && f != payload && Path.GetExtension(f.Name).ToLowerInvariant() is not (".txt" or ".md")))
            throw new InvalidDataException("Expected a standalone visual PCK and its manifest.");
        if (ParseVersion(root, "min_game_version") is Version min && min > GameApi ||
            ParseVersion(root, "max_game_version") is Version max && max < GameApi)
            throw new InvalidDataException("Visual Mod requires another game version.");
        // Stream the payload once. Only the directory needs random access.
        using var source = payload.Open();
        byte[] header = new byte[40];
        source.ReadExactly(header);
        using var reader = new BinaryReader(new MemoryStream(header, false));
        var (start, index) = PackHeader(reader, payload.Length);
        if (payload.Length - index > 5 << 20) throw new InvalidDataException("Oversized PCK index.");
        destination?.Write(header);
        byte[] buffer = new byte[65536];
        for (long left = index - 40; left > 0;)
        {
            int size = (int)Math.Min(left, buffer.Length);
            source.ReadExactly(buffer.AsSpan(0, size));
            destination?.Write(buffer, 0, size);
            left -= size;
        }
        byte[] directory = new byte[(int)(payload.Length - index)];
        source.ReadExactly(directory);
        if (source.ReadByte() != -1) throw new InvalidDataException("Oversized PCK.");
        var (compact, paths) = FilterDirectory(directory, 0, index - start, true);
        destination?.Write(compact);
        return new LocalMods.Manifest(id.ToLowerInvariant(), id, new(), payload.Length, paths);
    }

    private static (long Start, long Index) PackHeader(BinaryReader reader, long length)
    {
        if (length < 116 || reader.ReadUInt32() != 0x43504447 || reader.ReadUInt32() != 3 ||
            reader.ReadUInt32() != 4 || reader.ReadUInt32() != 5) throw new InvalidDataException("Unsupported DLL Mod PCK.");
        reader.ReadUInt32(); // Godot 4.5 patch version.
        if (reader.ReadUInt32() != 2) throw new InvalidDataException("Unsupported DLL Mod PCK storage.");
        long start = reader.ReadInt64(), index = reader.ReadInt64();
        if (start < 112 || index < start || index > length - 4) throw new InvalidDataException("Invalid DLL Mod PCK index.");
        return (start, index);
    }

    private static (byte[] Pack, string[] Paths) ReadPairPack(byte[] pack)
    {
        using var header = new BinaryReader(new MemoryStream(pack, false));
        var (start, index) = PackHeader(header, pack.Length);
        return FilterDirectory(pack, (int)index, index - start, false);
    }

    private static (byte[] Pack, string[] Paths) FilterDirectory(byte[] pack, int index, long dataSize, bool visual)
    {
        using var stream = new MemoryStream(pack, false);
        using var reader = new BinaryReader(stream);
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
            if (reader.ReadUInt32() != 0 || offset < 0 || offset > dataSize || size < 0 || size > dataSize - offset ||
                name.Split('/').Any(part => part.Length == 0 || part is "." or ".." || part.Any(char.IsControl)) ||
                name.Contains(':') || name.Contains('\\') || !all.Add(name) ||
                Path.GetExtension(name).ToLowerInvariant() is ".gdextension" or ".gdnlib" or ".dll" or ".dylib" or ".so" or ".exe")
                throw new InvalidDataException("DLL Mod PCK contains a restricted or duplicate resource.");
            // Godot exports project-wide metadata even when it packages a mod's assets.
            // Keep those entries outside the mounted index, leaving payload offsets intact.
            if (name.ToLowerInvariant() is "project.binary" or "project.godot" or "override.cfg" or ".godot/uid_cache.bin" or
                ".godot/global_script_class_cache.cfg" or ".godot/extension_list.cfg") continue;
            if (visual)
            {
                // Use the game's own scripts. Exported scenes may reference them.
                string key = name.ToLowerInvariant();
                if (key is "icon.svg" or "icon.svg.import" || key.EndsWith(".gd.remap") ||
                    key.EndsWith(".gdc") || key.EndsWith(".gd")) continue;
                if (Path.GetExtension(key) is not (".import" or ".remap" or ".ctex" or ".res" or ".scn" or
                    ".spatlas" or ".spskel" or ".gdshader" or ".png" or ".webp" or ".jpg") ||
                    key.EndsWith(".remap") && !key.EndsWith(".tscn.remap") && !key.EndsWith(".tres.remap"))
                    throw new InvalidDataException("Unsupported visual PCK resource: " + name);
            }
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

    private static Dictionary<string, ZipArchiveEntry> ReadEntries(ZipArchive zip, bool portable = false, long limit = LocalMods.MaxArchive)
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
                entry.Length < 0 || entry.Length > LocalMods.MaxArchive || (bytes += entry.Length) > limit)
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
}
