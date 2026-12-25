using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// Inspect the two candidate mods without loading their assemblies or resource packs.
internal static class DllModAudit
{
    internal const string ReportName = "Airspire-DLL-Mod.txt";
    internal const string PickerName = "Airspire-DLL-Mod.zip";
    private static readonly string[] Candidates = { "BaseLib", "QuickRestart" };
    private static readonly Regex PackagePath = new(@"\A(?:[A-Za-z0-9_-]+/)?[A-Za-z0-9_.-]+\z");
    private sealed record Dependency(string Id, Version? Minimum);
    private sealed record Manifest(string Id, Version Version, Version? MinGame, Version? MaxGame,
        bool NeedsPack, List<Dependency> Dependencies);
    internal sealed record Result(string Modules, string Report);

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
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        foreach (var entry in zip.Entries)
        {
            string name = entry.FullName;
            bool directory = name.EndsWith("/", StringComparison.Ordinal);
            int type = (entry.ExternalAttributes >> 16) & 0xf000;
            if (name.Length is < 1 or > 200 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                (type != 0 && type != (directory ? 0x4000 : 0x8000)) ||
                !PackagePath.IsMatch(directory ? name + "placeholder" : name) ||
                name.Split('/').Any(segment => segment is "." or "..") ||
                entry.Length < 0 || entry.Length > LocalMods.MaxArchive || (bytes += entry.Length) > LocalMods.MaxArchive)
                throw new InvalidDataException("Invalid DLL Mod ZIP layout.");
            if (directory)
            {
                if (entry.Length != 0) throw new InvalidDataException("Invalid DLL Mod ZIP layout.");
                continue;
            }
            if (!entries.TryAdd(name, entry)) throw new InvalidDataException("Invalid DLL Mod ZIP layout.");
        }

        var mods = new Dictionary<string, Manifest>(StringComparer.Ordinal);
        var packages = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries.Values)
        {
            string id = Path.GetFileNameWithoutExtension(entry.FullName);
            if (!Candidates.Contains(id, StringComparer.Ordinal) || Path.GetExtension(entry.FullName) != ".json") continue;
            if (entry.Length is < 1 or > 16 * 1024) throw new InvalidDataException("Invalid DLL Mod manifest.");
            using var body = new MemoryStream(Read(entry, 16 * 1024), writable: false);
            var manifest = Parse(body, id);
            if (!mods.TryAdd(id, manifest)) throw new InvalidDataException("Duplicate DLL Mod manifest.");
            packages.Add(id, entry.FullName[..^5]);
        }
        if (mods.Count == 0) throw new InvalidDataException("Choose a ZIP with BaseLib.json or QuickRestart.json.");

        var report = new StringBuilder();
        report.AppendLine($"{InputCheck.Profile} / GodotSharp {engineApi}");
        report.AppendLine($"Runtime metadata updates reported supported: {hotReload}");
        report.AppendLine("Stock Harmony method replacement is not enabled in Airspire's iOS interpreter.");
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
