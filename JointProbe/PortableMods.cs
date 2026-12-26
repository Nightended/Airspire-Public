using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

// Imported code has the app's privileges. Metadata checks are compatibility checks,
// never an assertion that a mod is safe. No Assembly.Load during import or selection.
internal static partial class DllModAudit
{
    internal const string PortablePicker = "Airspire-Portable-Mod.zip";
    private static readonly Regex PortableFile = new(@"\Adll-([A-Za-z0-9_][A-Za-z0-9_.-]{0,62})-([A-F0-9]{64})\.zip\z");
    private static readonly Version GameApi = Version.Parse(InputCheck.GameVersion[1..]);
    private sealed record Package(Manifest Info, byte[] Json, byte[] Image, byte[] Pack, string[] Paths,
        Version BinaryVersion, Dictionary<string, Version> References);

    internal static bool IsPortable(string name) => PortableFile.IsMatch(name);
    internal static string PortableId(string name) => PortableFile.Match(name).Groups[1].Value;
    internal static IEnumerable<string> PortableInstalled(string root) =>
        Directory.EnumerateFiles(LocalMods.Store(root), "dll-*.zip").Select(path => Path.GetFileName(path))
            .Where(IsPortable).OrderBy(name => name, StringComparer.Ordinal);

    internal static string InstallPortable(string root, string source)
    {
        string store = LocalMods.Store(root);
        string pending = Path.Combine(store, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var input = LocalMods.Open(source))
            using (var output = new FileStream(pending, FileMode.CreateNew)) input.CopyTo(output);
            string id, digest;
            using (var file = LocalMods.Open(pending))
            {
                digest = Convert.ToHexString(SHA256.HashData(file));
                file.Position = 0;
                id = ReadPortable(file, false).Info.Id;
            }
            string name = $"dll-{id}-{digest}.zip";
            if (!IsPortable(name)) throw new InvalidDataException("Invalid DLL id.");
            File.Move(pending, Path.Combine(store, name), true);
            return id;
        }
        finally { File.Delete(pending); }
    }

    private static Package ReadPortable(Stream input, bool arm64)
    {
        using var zip = LocalMods.OpenArchive(input);
        var entries = ReadEntries(zip);
        var jsons = entries.Values.Where(x => x.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (jsons.Length != 1) throw new InvalidDataException("Choose one Mod per ZIP (JSON + DLL, optional PCK).");
        var entry = jsons[0];
        string id = Path.GetFileNameWithoutExtension(entry.FullName);
        if (!Regex.IsMatch(id, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,62}\z") || id.EndsWith('.') ||
            Regex.IsMatch(id, @"\A(BaseLib|QuickRestart|quickRestart2|sts2|0Harmony|HarmonyLib|GodotSharp|Airspire.*|mscorlib|netstandard|(?:System|Microsoft|MonoMod)(?:\..*)?)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new InvalidDataException("Invalid or reserved DLL id: " + id);
        string prefix = entry.FullName[..^5];
        var json = ReadManifest(entry);
        using var config = new MemoryStream(json, false);
        var info = Parse(config, id);
        using var doc = JsonDocument.Parse(json);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in doc.RootElement.EnumerateObject())
            if (!keys.Add(field.Name) || field.Name is not ("id" or "name" or "author" or "version" or "description" or
                "has_dll" or "has_pck" or "dependencies" or "min_game_version" or "max_game_version" or "affects_gameplay" or "pck_name"))
                throw new InvalidDataException("Unexpected manifest field: " + field.Name);
        if (doc.RootElement.TryGetProperty("has_pck", out var packFlag) &&
            packFlag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("Expected a boolean has_pck.");
        if (doc.RootElement.TryGetProperty("dependencies", out var dependencies))
        {
            foreach (var dependency in dependencies.EnumerateArray())
            {
                if (dependency.ValueKind != JsonValueKind.Object) continue;
                var fields = new HashSet<string>();
                foreach (var field in dependency.EnumerateObject())
                    if (!fields.Add(field.Name) || field.Name is not ("id" or "min_version") ||
                        field.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                        throw new InvalidDataException("Invalid DLL dependency field: " + field.Name);
            }
        }
        if (doc.RootElement.TryGetProperty("pck_name", out var pckName) &&
            (pckName.ValueKind != JsonValueKind.String || pckName.GetString() != id))
            throw new InvalidDataException("Mismatched PCK name.");
        if ((info.MinGame != null && CompareVersion(GameApi, info.MinGame) < 0) ||
            (info.MaxGame != null && CompareVersion(GameApi, info.MaxGame) > 0))
            throw new InvalidDataException(id + " requires a different game version.");
        if (!entries.TryGetValue(prefix + ".dll", out var binary) || entries.Count != (info.NeedsPack ? 3 : 2) ||
            info.NeedsPack != entries.ContainsKey(prefix + ".pck"))
            throw new InvalidDataException(id + ": expected matching JSON, DLL and declared PCK only.");
        var image = Read(binary, 12 << 20);
        using var pe = new PEReader(new MemoryStream(image, false));
        var headers = pe.PEHeaders;
        if (!headers.IsDll || !pe.HasMetadata || headers.CorHeader is not {} clr ||
            (clr.Flags & (CorFlags.ILOnly | CorFlags.Requires32Bit | CorFlags.NativeEntryPoint)) != CorFlags.ILOnly ||
            clr.ManagedNativeHeaderDirectory.Size != 0 || clr.EntryPointTokenOrRelativeVirtualAddress != 0)
            throw new InvalidDataException(id + ": managed IL-only DLL required.");
        var md = pe.GetMetadataReader();
        if (!md.IsAssembly || md.GetString(md.GetAssemblyDefinition().Name) != id || md.AssemblyFiles.Count != 0 ||
            md.MethodDefinitions.Any(h => (md.GetMethodDefinition(h).Attributes & MethodAttributes.PinvokeImpl) != 0))
            throw new InvalidDataException(id + ": DLL identity mismatch, extra module or native import.");
        if (headers.CoffHeader.Machine == Machine.Amd64)
        {
            // Like the Android CoreCLR compatibility layer, adapt only unsigned
            // pure IL in the private launch copy. Never translate native x64.
            var opt = headers.PEHeader!;
            if (opt.Magic != PEMagic.PE32Plus || opt.AddressOfEntryPoint != 0 || clr.Flags != CorFlags.ILOnly ||
                !md.GetAssemblyDefinition().PublicKey.IsNil ||
                new[] { opt.CertificateTableDirectory, opt.ImportTableDirectory, opt.ExportTableDirectory,
                    opt.ThreadLocalStorageTableDirectory, clr.StrongNameSignatureDirectory, clr.CodeManagerTableDirectory,
                    clr.VtableFixupsDirectory, clr.ExportAddressTableJumpsDirectory }.Any(d => d.Size != 0 || d.RelativeVirtualAddress != 0))
                throw new InvalidDataException(id + ": requires an AnyCPU release.");
            if (arm64) System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(
                image.AsSpan(headers.CoffHeaderStartOffset), (ushort)Machine.Arm64);
        }
        else if (headers.CoffHeader.Machine is not (Machine.I386 or Machine.Arm64))
            throw new InvalidDataException(id + ": unsupported architecture.");
        var references = References(md);
        if (!references.ContainsKey("sts2") && !references.ContainsKey("0Harmony"))
            throw new InvalidDataException(id + ": no game or Harmony reference.");
        foreach (var reference in references)
            if (reference.Key.StartsWith("System.", StringComparison.Ordinal) && reference.Value.Major > 9)
                throw new InvalidDataException(id + ": requires newer .NET.");
        var (pack, paths) = info.NeedsPack ? ReadPairPack(Read(entries[prefix + ".pck"], LocalMods.MaxArchive))
            : (Array.Empty<byte>(), Array.Empty<string>());
        return new Package(info, json, image, pack, paths, md.GetAssemblyDefinition().Version, references);
    }

    internal static RuntimeModule[] ResolvePortable(string root, string[] names, bool baseLib, bool quick,
        bool arm64, Dictionary<string, byte[]>? game = null)
    {
        if (quick && !baseLib) throw new InvalidDataException("QuickRestart requires BaseLib.");
        if (names.Length > 8) throw new InvalidDataException("Select at most 8 additional DLL Mods.");
        var packages = new Dictionary<string, Package>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (string name in names)
        {
            var match = PortableFile.Match(name);
            if (!match.Success) throw new InvalidDataException("Invalid installed DLL package name.");
            using var file = LocalMods.Open(Path.Combine(LocalMods.Store(root), name));
            if (Convert.ToHexString(SHA256.HashData(file)) != match.Groups[2].Value)
                throw new InvalidDataException("DLL package changed. Import it again.");
            file.Position = 0;
            var item = ReadPortable(file, arm64);
            string id = item.Info.Id;
            if (id != match.Groups[1].Value || !packages.TryAdd(id, item) || game?.Keys.Contains(id, StringComparer.OrdinalIgnoreCase) == true)
                throw new InvalidDataException("Duplicate or conflicting DLL: " + id);
            if ((total += item.Image.Length + item.Pack.Length) > LocalMods.MaxArchive)
                throw new InvalidDataException("Combined DLL Mod limit: 64 MiB.");
        }
        var versions = new Dictionary<string, Version>(StringComparer.Ordinal);
        if (baseLib) versions.Add("BaseLib", new Version(3, 4, 10));
        if (quick) versions.Add("QuickRestart", new Version(2, 0, 0));
        var order = new List<RuntimeModule>();
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        void Visit(Package package)
        {
            var info = package.Info;
            if (versions.ContainsKey(info.Id)) return;
            if (!visiting.Add(info.Id)) throw new InvalidDataException("Cyclic Mod dependency: " + info.Id);
            foreach (var dependency in info.Dependencies)
            {
                if (packages.TryGetValue(dependency.Id, out var other)) Visit(other);
                if (!versions.TryGetValue(dependency.Id, out var actual) ||
                    dependency.Minimum != null && CompareVersion(actual, dependency.Minimum) < 0)
                    throw new InvalidDataException(info.Id + " requires " + dependency.Id + " " + dependency.Minimum);
            }
            foreach (var (name, version) in package.References)
            {
                if (packages.TryGetValue(name, out var provider) &&
                    (!versions.ContainsKey(name) || provider.BinaryVersion < version || !info.Dependencies.Any(d => d.Id == name)))
                    throw new InvalidDataException(info.Id + ": missing or incompatible dependency " + name);
                if (name == "BaseLib" && !baseLib || name == "QuickRestart" && !quick)
                    throw new InvalidDataException(info.Id + " requires " + name);
            }
            visiting.Remove(info.Id);
            versions.Add(info.Id, info.Version);
            order.Add(new RuntimeModule(info.Id, package.Json, package.Image, package.Pack, package.Paths));
        }
        foreach (var item in packages.Values) Visit(item);
        return order.ToArray();
    }
}
