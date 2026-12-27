using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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
    private static readonly Regex PortableFile = new(@"\Adll-(?:(?<blocked>!desktop!|!newer!))?([A-Za-z0-9_][A-Za-z0-9_.-]{0,62})-([A-F0-9]{64})\.zip\z");
    private static readonly Version GameApi = Version.Parse(InputCheck.GameVersion[1..]);
    private sealed record Package(Manifest Info, byte[] Json, byte[] Image, byte[] Pack, string[] Paths,
        Version BinaryVersion, Dictionary<string, Version> References, Dictionary<string, byte[]> Sidecars, string Hold = "");

    internal static string HoldReason(string name) => PortableFile.Match(name).Groups["blocked"].Value switch
    {
        "!desktop!" => "Stored only (desktop runtime)",
        "!newer!" => "Stored only (requires newer .NET)",
        _ => ""
    };

    internal static bool IsPortable(string name) => PortableFile.IsMatch(name);
    internal static string PortableId(string name) => PortableFile.Match(name).Groups[1].Value;
    internal static IEnumerable<string> PortableInstalled(string root) =>
        Directory.EnumerateFiles(LocalMods.Store(root), "dll-*.zip").Select(path => Path.GetFileName(path))
            .Where(IsPortable).OrderBy(name => name, StringComparer.Ordinal);

    internal static void RemoveVersion(string root, string name)
    {
        if (!IsPortable(name)) throw new InvalidDataException("Invalid DLL package name.");
        string path = Path.Combine(LocalMods.Store(root), name);
        using (var input = LocalMods.Open(path))
            if (Convert.ToHexString(SHA256.HashData(input)) != PortableFile.Match(name).Groups[2].Value)
                throw new InvalidDataException("DLL package changed. Import it again.");
        File.Delete(path); // Never recursively remove a shared Mod root, working tree or save.
    }

    internal static string VersionLabel(string root, string name) => VersionLabel(root, name, out _, out _);

    internal static string VersionLabel(string root, string name, out bool archiveOnly, out string[] requires)
    {
        if (!IsPortable(name)) throw new InvalidDataException("Invalid DLL package name.");
        using var input = LocalMods.Open(Path.Combine(LocalMods.Store(root), name));
        using var zip = LocalMods.OpenArchive(input);
        var entries = ReadEntries(zip, true);
        var (_, json) = FindManifest(entries.Values);
        string id = PortableId(name);
        archiveOnly = HoldReason(name).Length != 0;
        using var config = new MemoryStream(json, false);
        var info = Parse(config, id);
        requires = info.Dependencies.Select(d => d.Id).ToArray();
        return info.Version.ToString();
    }

    internal static bool ContainsDll(string source)
    {
        using var file = LocalMods.Open(source);
        using var zip = LocalMods.OpenArchive(file);
        return zip.Entries.Any(entry => entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
    }

    internal static string InstallPortable(string root, string source)
    {
        string store = LocalMods.Store(root);
        var temporary = new List<string>();
        var staged = new List<(string Path, string Destination, string Digest)>();
        var published = new List<string>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var labels = new List<string>();
        string Temp()
        {
            string name = Path.Combine(store, Guid.NewGuid().ToString("N") + ".tmp");
            temporary.Add(name);
            return name;
        }
        void StageFile(string path)
        {
            using var file = LocalMods.Open(path);
            string digest = Convert.ToHexString(SHA256.HashData(file));
            file.Position = 0;
            var item = ReadPortable(file, false, importing: true);
            string id = item.Info.Id;
            if (!ids.Add(id)) throw new InvalidDataException("Duplicate Mod: " + id);
            string name = $"dll-{item.Hold}{id}-{digest}.zip";
            if (!IsPortable(name)) throw new InvalidDataException("Invalid DLL id.");
            staged.Add((path, Path.Combine(store, name), digest));
            labels.Add(item.Hold.Length == 0 ? id : HoldReason(name) + ": " + id);
        }
        try
        {
            string original = Temp();
            using (var input = LocalMods.Open(source))
            using (var output = new FileStream(original, FileMode.CreateNew)) input.CopyTo(output);
            using (var file = LocalMods.Open(original))
            using (var zip = LocalMods.OpenArchive(file))
            {
                var files = ReadEntries(zip, true).Values;
                var manifests = FindManifests(files);
                if (manifests.Count == 1) StageFile(original);
                else
                {
                    var folders = manifests.Select(m => m.Entry.FullName[..^m.Entry.Name.Length]).ToArray();
                    if (folders.Length > 8 || folders.Any(f => f.Length == 0 ||
                        folders.Count(g => f.StartsWith(g, StringComparison.OrdinalIgnoreCase)) != 1))
                        throw new InvalidDataException("Use separate folders for each Mod (up to 8).");
                    if (files.Any(f => !folders.Any(d => f.FullName.StartsWith(d, StringComparison.Ordinal))))
                        throw new InvalidDataException("Unowned file outside Mod folders.");
                    foreach (string folder in folders)
                    {
                        string part = Temp();
                        using (var target = ZipFile.Open(part, ZipArchiveMode.Create))
                        foreach (var entry in files.Where(e => e.FullName.StartsWith(folder, StringComparison.Ordinal))
                            .OrderBy(e => e.FullName, StringComparer.Ordinal))
                        {
                            // Strip the wrapper and stabilize hashes across reimports.
                            var copy = target.CreateEntry(entry.FullName[folder.Length..], CompressionLevel.Fastest);
                            copy.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                            using var input = entry.Open();
                            using var output = copy.Open();
                            var buffer = new byte[32768];
                            long remaining = entry.Length;
                            while (remaining > 0)
                            {
                                int n = input.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                                if (n == 0) throw new InvalidDataException("Incomplete Mod entry.");
                                output.Write(buffer, 0, n);
                                remaining -= n;
                            }
                            if (input.ReadByte() != -1) throw new InvalidDataException("Oversized Mod entry.");
                        }
                        StageFile(part);
                    }
                }
            }
            // Publish only after every member passed. A failed move must never
            // remove a previous version or an already installed identical file.
            foreach (var item in staged)
            {
                if (File.Exists(item.Destination))
                {
                    using var old = LocalMods.Open(item.Destination);
                    if (Convert.ToHexString(SHA256.HashData(old)) != item.Digest)
                        throw new InvalidDataException("DLL package changed. Import it again.");
                    continue;
                }
                File.Move(item.Path, item.Destination);
                published.Add(item.Destination);
            }
            return string.Join("\n", labels);
        }
        catch
        {
            foreach (string path in published) File.Delete(path);
            throw;
        }
        finally { foreach (string path in temporary) File.Delete(path); }
    }

    // Originals are immutable, content-addressed archives. A launch materializes a
    // private working tree per ID. Unselected IDs and old ZIPs are never replaced.
    internal sealed class WorkingTree
    {
        private readonly string owner, previous, current;
        private readonly string id;
        private readonly Dictionary<string, byte[]> data;
        internal string Folder => Path.Combine(current, "files");

        private static void CheckPath(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Linked Mod path rejected.");
        }

        private static void CheckTree(string path, int depth = 0)
        {
            CheckPath(path);
            if (depth > 14) throw new InvalidDataException("Mod directory too deep.");
            foreach (string entry in Directory.EnumerateFileSystemEntries(path))
            {
                CheckPath(entry);
                if (Directory.Exists(entry)) CheckTree(entry, depth+1);
            }
        }

        internal WorkingTree(string root, RuntimeModule module)
        {
            id = module.Id;
            data = module.Sidecars ?? new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            if (!SafePackagePath(id) || id.Contains('/')) throw new InvalidDataException("Invalid Mod id.");
            owner = Path.Combine(LocalMods.Store(root), "runtime-" + id);
            Directory.CreateDirectory(owner);
            CheckPath(owner);
            previous = Path.Combine(owner, "previous");
            current = Path.Combine(owner, "current");
            // A crash before the commit marker leaves the last working tree intact.
            foreach (var dir in new[] { previous, current })
                if (Directory.Exists(dir)) CheckTree(dir);
            if (Directory.Exists(current))
            {
                if (File.Exists(Path.Combine(current, "ready")))
                {
                    if (Directory.Exists(previous)) Directory.Delete(previous, true);
                    Directory.Move(current, previous);
                }
                else Directory.Delete(current, true);
            }
            Directory.CreateDirectory(Folder);
        }

        private static bool Mutable(string name) => Path.GetExtension(name).ToLowerInvariant()
            is ".json" or ".cfg" or ".ini" or ".toml" or ".xml" or ".yaml" or ".yml";

        // Publish data only after the original recursive manifest scan. The game
        // would otherwise attempt to parse a settings file as another manifest.
        internal void Publish()
        {
            var defaults = new List<string>();
            foreach (var pair in data)
                if (Mutable(pair.Key)) defaults.Add(Convert.ToHexString(SHA256.HashData(pair.Value)) + " " + pair.Key);
            string old = Path.Combine(previous, "files");
            string index = Path.Combine(previous, "ready");
            if (Directory.Exists(old) && File.Exists(index))
            {
                if (new FileInfo(index).Length > 65536) throw new InvalidDataException("Invalid Mod data index.");
                var hashes = new HashSet<string>(File.ReadAllLines(index), StringComparer.Ordinal);
                long bytes = 0;
                int count = 0;
                foreach (string file in Directory.EnumerateFiles(old, "*", SearchOption.AllDirectories))
                {
                    string path = Path.GetRelativePath(old, file).Replace(Path.DirectorySeparatorChar, '/');
                    if (!Mutable(path) || path.Equals(id + ".json", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!SafePackagePath(path) || path.Length > 200 || ++count > 128 ||
                        (bytes += new FileInfo(file).Length) > 16 << 20)
                        throw new InvalidDataException("Invalid or oversized Mod configuration.");
                    byte[] content = File.ReadAllBytes(file);
                    if (!hashes.Contains(Convert.ToHexString(SHA256.HashData(content)) + " " + path))
                        data[path] = content;
                }
            }
            if (data.Count > 256 || data.Values.Sum(bytes => (long)bytes.Length) > 32 << 20)
                throw new InvalidDataException("Mod data limit exceeded.");
            foreach (var pair in data)
            {
                string path = Path.Combine(Folder, pair.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                stream.Write(pair.Value);
            }
            File.WriteAllLines(Path.Combine(current, "pending"), defaults);
            File.Move(Path.Combine(current, "pending"), Path.Combine(current, "ready"));
            data.Clear();
        }
    }

    private static bool SafePackagePath(string path)
    {
        string[] parts = path.Split('/');
        return parts.Length <= 12 && parts.All(part => part.Length is > 0 and <= 128 &&
            part == part.Trim() && !part.EndsWith('.') && part.IsNormalized() &&
            !part.Any(c => char.IsControl(c) || "\\:*?\"<>|".Contains(c)) &&
            !Regex.IsMatch(part, @"\A(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?:\.|\z)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }

    private static string CanonicalField(string key) => key switch
    {
        "Id" or "mod_id" or "modId" => "id",
        "version" or "Version" or "mod_version" => "version",
        "hasDll" or "HasDll" => "has_dll",
        "hasPck" or "HasPck" => "has_pck",
        "pckName" or "PckName" => "pck_name",
        "minGameVersion" => "min_game_version",
        "maxGameVersion" => "max_game_version",
        "affectsGameplay" => "affects_gameplay",
        "display_name" => "name",
        _ => key
    };

    // An unrelated settings JSON may contain an id. Require a payload declaration.
    private static List<(ZipArchiveEntry Entry, byte[] Json)> FindManifests(IEnumerable<ZipArchiveEntry> files)
    {
        var found = new List<(ZipArchiveEntry Entry, byte[] Json)>();
        foreach (var file in files)
        {
            if (!file.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || file.Length is 0 or > 16384) continue;
            var data = ReadManifest(file);
            JsonDocument doc;
            try { doc = JsonDocument.Parse(data); }
            catch (JsonException) { continue; }
            using (doc)
            {
                var value = doc.RootElement;
                if (value.ValueKind != JsonValueKind.Object) continue;
                var fields = value.EnumerateObject().Select(x => CanonicalField(x.Name)).ToArray();
                if (!fields.Contains("id") || !(fields.Contains("has_dll") || fields.Contains("has_pck"))) continue;
                using var output = new MemoryStream();
                using (var writer = new Utf8JsonWriter(output))
                {
                    writer.WriteStartObject();
                    foreach (var prop in value.EnumerateObject())
                    {
                        writer.WritePropertyName(CanonicalField(prop.Name));
                        prop.Value.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                }
                found.Add((file, output.ToArray()));
            }
        }
        if (found.Count == 0) throw new InvalidDataException("No Mod manifest with id and has_dll found.");
        return found;
    }

    private static (ZipArchiveEntry Entry, byte[] Json) FindManifest(IEnumerable<ZipArchiveEntry> files)
    {
        var found = FindManifests(files);
        if (found.Count > 1) throw new InvalidDataException("Multiple Mod manifests: " +
            string.Join(", ", found.Take(6).Select(candidate => candidate.Entry.FullName)));
        return found[0];
    }

    private static Package ReadPortable(Stream input, bool arm64, bool importing = false)
    {
        using var zip = LocalMods.OpenArchive(input);
        var entries = ReadEntries(zip, portable: true);
        var (entry, json) = FindManifest(entries.Values);
        using var doc = JsonDocument.Parse(json);
        string id = Value(doc.RootElement, "id");
        if (!Regex.IsMatch(id, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,62}\z") || !SafePackagePath(id) ||
            Regex.IsMatch(id, @"\A(BaseLib|QuickRestart|quickRestart2|sts2|0Harmony|HarmonyLib|GodotSharp|Airspire.*|mscorlib|netstandard|(?:System|Microsoft|MonoMod)(?:\..*)?)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new InvalidDataException("Invalid or reserved DLL id: " + id);
        string folder = entry.FullName[..^entry.Name.Length];
        using var config = new MemoryStream(json, false);
        var info = Parse(config, id);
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
        string packName = id;
        if (doc.RootElement.TryGetProperty("pck_name", out var pckName))
        {
            packName = Value(doc.RootElement, "pck_name");
            if (!SafePackagePath(packName) || packName.Contains('/'))
                throw new InvalidDataException("Invalid PCK name.");
        }
        if ((info.MinGame != null && CompareVersion(GameApi, info.MinGame) < 0) ||
            (info.MaxGame != null && CompareVersion(GameApi, info.MaxGame) > 0))
            throw new InvalidDataException(id + " requires a different game version.");
        if (!entries.TryGetValue(folder + id + ".dll", out var binary))
            throw new InvalidDataException(id + ": missing matching DLL.");
        entries.TryGetValue(folder + packName + ".pck", out var packEntry);
        if (info.NeedsPack != (packEntry != null))
            throw new InvalidDataException(id + ": PCK declaration mismatch.");
        // Dispatch packages use a separate desktop loader and private DLLs.
        // Validate them for inventory only. Never stage their files or run
        // their bootstrap, including on selection from a saved profile.
        bool archiveOnly = entries.TryGetValue(folder + id + ".runtime.config", out var descriptor);
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string runtime = "";
        if (archiveOnly)
        {
            if (!importing) throw new InvalidDataException("Stored only (desktop runtime): " + id);
            using var settings = JsonDocument.Parse(ReadManifest(descriptor!));
            void Require(string name)
            {
                if (!SafePackagePath(name) || name.Contains('/') || !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(id + ".dll", StringComparison.OrdinalIgnoreCase) ||
                    !libraries.Add(name) || !entries.ContainsKey(folder + name))
                    throw new InvalidDataException("Invalid runtime dependency: " + name);
            }
            runtime = Value(settings.RootElement, "runtimeAssembly");
            Require(runtime);
            if (settings.RootElement.TryGetProperty("dependencies", out var dependenciesList))
            {
                if (dependenciesList.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Invalid runtime dependencies.");
                foreach (var dependency in dependenciesList.EnumerateArray())
                    Require(dependency.ValueKind == JsonValueKind.String ? dependency.GetString()! : "");
            }
        }
        var sidecars = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        long sidecarBytes = 0;
        foreach (var file in entries.Values)
        {
            if (file == entry || file == binary || file == packEntry) continue;
            if (!file.FullName.StartsWith(folder, StringComparison.Ordinal))
                throw new InvalidDataException("Unowned file outside Mod folder: " + file.FullName);
            string path = file.FullName[folder.Length..];
            string top = path.Split('/')[0];
            if (new[] { ".json", ".dll", ".pck" }.Any(ext => top.Equals(id + ext, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Conflicting Mod file: " + path);
            if (archiveOnly)
            {
                if (file == descriptor) continue;
                if (libraries.Contains(path))
                {
                    using var data = new MemoryStream(Read(file, 12 << 20), false);
                    using var library = new PEReader(data);
                    if (!library.PEHeaders.IsDll || !library.HasMetadata ||
                        library.PEHeaders.CorHeader is not { Flags: var flags } || (flags & CorFlags.ILOnly) == 0 ||
                        library.GetMetadataReader().GetString(library.GetMetadataReader().GetAssemblyDefinition().Name) !=
                            (path == runtime ? id : Path.GetFileNameWithoutExtension(path)))
                        throw new InvalidDataException("Invalid runtime dependency: " + path);
                    continue;
                }
                // Project and build files stay inside the inert ZIP.
                if (Path.GetExtension(path).ToLowerInvariant() is ".cs" or ".csproj" or ".props" or ".targets" or ".ps1")
                    continue;
            }
            if (Path.GetExtension(path).ToLowerInvariant() is not
                ("" or ".json" or ".txt" or ".md" or ".ini" or ".cfg" or ".toml" or ".yaml" or ".yml" or
                ".xml" or ".csv" or ".png" or ".webp" or ".jpg" or ".jpeg" or ".ogg" or ".wav" or ".translation"))
                throw new InvalidDataException("Unsupported Mod file: " + path);
            if ((sidecarBytes += file.Length) > 16 << 20) throw new InvalidDataException("Mod data exceeds 16 MiB.");
            sidecars.Add(path, file.Length == 0 ? Array.Empty<byte>() : Read(file, 16 << 20));
        }
        var image = Read(binary, 12 << 20);
        using var pe = new PEReader(new MemoryStream(image, false));
        var headers = pe.PEHeaders;
        if (!headers.IsDll || !pe.HasMetadata || headers.CorHeader is not {} clr ||
            (clr.Flags & (CorFlags.ILOnly | CorFlags.Requires32Bit | CorFlags.NativeEntryPoint)) != CorFlags.ILOnly ||
            clr.ManagedNativeHeaderDirectory.Size != 0 || clr.EntryPointTokenOrRelativeVirtualAddress != 0)
            throw new InvalidDataException(id + ": managed IL-only DLL required.");
        var md = pe.GetMetadataReader();
        if (!md.IsAssembly || md.GetString(md.GetAssemblyDefinition().Name) != (archiveOnly ? id + ".Bootstrap" : id) ||
            md.AssemblyFiles.Count != 0 || (!archiveOnly &&
            md.MethodDefinitions.Any(h => (md.GetMethodDefinition(h).Attributes & MethodAttributes.PinvokeImpl) != 0)))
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
        bool newer = references.Any(r => r.Key.StartsWith("System.", StringComparison.Ordinal) && r.Value.Major > 9);
        if (newer && !importing) throw new InvalidDataException("Stored only (requires newer .NET): " + id);
        var (pack, paths) = info.NeedsPack ? ReadPairPack(Read(packEntry!, LocalMods.MaxArchive))
            : (Array.Empty<byte>(), Array.Empty<string>());
        return new Package(info, json, image, pack, paths, md.GetAssemblyDefinition().Version, references, sidecars,
            archiveOnly ? "!desktop!" : newer ? "!newer!" : "");
    }

    // Read PE metadata only. Never resolve a user assembly by executing it in the UI.
    private static (string Name, Version Version) Identity(Stream stream)
    {
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        var md = pe.GetMetadataReader();
        var definition = md.GetAssemblyDefinition();
        return (md.GetString(definition.Name), definition.Version);
    }

    internal static Dictionary<string, Version> GameInventory(string documents)
    {
        var result = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);
        using (var game = InputCheck.OpenPinnedGameAssembly(documents))
            result.Add("sts2", Identity(game).Version);
        using (var file = LocalMods.Open(Path.Combine(documents, InputCheck.DependenciesFile)))
        {
            if (file.Length != 4813952 || !Convert.ToHexString(SHA256.HashData(file)).Equals(
                "3cbd15185fffae90d464c9c6f1faad564869ac498c56b36978ac211d456b2cd4", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid AirspireDeps.zip");
            file.Position = 0;
            using var zip = new ZipArchive(file, ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                using var stream = new MemoryStream(Read(entry, LocalMods.MaxArchive), false);
                var assembly = Identity(stream);
                result.Add(assembly.Name, assembly.Version);
            }
        }
        string harmony = Path.Combine(documents, "Airspire-Harmony.bin");
        if (!File.Exists(harmony)) throw new InvalidDataException("Place Airspire-Harmony.bin in the Mod Lab folder.");
        using var bridge = LocalMods.Open(harmony);
        if (!Convert.ToHexString(SHA256.HashData(bridge)).Equals(HarmonySha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("HARMONY BLOCKED / Replace Airspire-Harmony.bin with this build's version.");
        bridge.Position = 0;
        result["0Harmony"] = Identity(bridge).Version;
        return result;
    }

    internal static Dictionary<string, Version> ImageInventory(Dictionary<string, byte[]> images)
    {
        var result = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in images)
        {
            using var stream = new MemoryStream(item.Value, false);
            result.Add(item.Key, Identity(stream).Version);
        }
        return result;
    }

    internal static void CheckRuntime(RuntimeModule[] modules, Dictionary<string, Version> inventory, string bundle, Action<string>? report = null)
    {
        inventory = new Dictionary<string, Version>(inventory, StringComparer.OrdinalIgnoreCase);
        var resources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var libraries = Directory.EnumerateFiles(bundle, "*.dll").ToDictionary(
            path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase);
        foreach (var mod in modules)
        {
            foreach (var path in mod.Resources)
                if (!resources.TryAdd(path, mod.Id))
                    throw new InvalidDataException($"Duplicate Mod resource: {resources[path]} + {mod.Id} / {path}");
            using var stream = new MemoryStream(mod.Image, false);
            if (libraries.ContainsKey(mod.Id) || !inventory.TryAdd(mod.Id, Identity(stream).Version))
                throw new InvalidDataException("Duplicate or conflicting DLL: " + mod.Id);
        }
        var gaps = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var mod in modules)
        {
            using var pe = new PEReader(new MemoryStream(mod.Image, false));
            foreach (var (name, required) in References(pe.GetMetadataReader()))
            {
                if (name is "System.Net.Http" or "System.Net.WebSockets" or "System.Net.WebSockets.Client"
                    or "System.Net.Sockets" or "System.Net.NetworkInformation" or "Steamworks.NET")
                    report?.Invoke($"DLL MOD network reference {mod.Id} {name} {required}");
                if (!inventory.TryGetValue(name, out var version))
                {
                    // Match CodeProbe.Scope's shared-runtime resolution policy.
                    if (libraries.TryGetValue(name, out var path) &&
                        (name is "GodotSharp" or "netstandard" or "mscorlib" or "System" ||
                         name.StartsWith("System.", StringComparison.Ordinal) ||
                         name.StartsWith("Microsoft.", StringComparison.Ordinal)))
                    {
                        using var file = File.OpenRead(path);
                        var actual = Identity(file);
                        if (actual.Name == name) inventory[name] = version = actual.Version;
                    }
                }
                if (version == null || version < required)
                    gaps.Add($"{mod.Id} → {name} >= {required} ({version?.ToString() ?? "missing"})");
            }
        }
        if (gaps.Count > 0)
            throw new InvalidDataException("Missing or incompatible assemblies:\n" + string.Join("\n", gaps.Take(12)));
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
            using var file = ModCompatibility.ForMod(match.Groups[1].Value,
                () => LocalMods.Open(Path.Combine(LocalMods.Store(root), name)));
            if (Convert.ToHexString(SHA256.HashData(file)) != match.Groups[2].Value)
                throw new InvalidDataException(match.Groups[1].Value + ": DLL package changed. Import it again.");
            file.Position = 0;
            var item = ModCompatibility.ForMod(match.Groups[1].Value, () => ReadPortable(file, arm64));
            string id = item.Info.Id;
            if (id != match.Groups[1].Value || !packages.TryAdd(id, item) || game?.Keys.Contains(id, StringComparer.OrdinalIgnoreCase) == true)
                throw new InvalidDataException("Duplicate or conflicting DLL: " + id);
            if ((total += item.Image.Length + item.Pack.Length + item.Sidecars.Values.Sum(data => data.Length)) > LocalMods.MaxArchive)
                throw new InvalidDataException("Combined DLL Mod limit: 64 MiB.");
        }
        var versions = new Dictionary<string, Version>(StringComparer.Ordinal);
        if (baseLib) versions.Add("BaseLib", new Version(3, 4, 10));
        if (quick) versions.Add("QuickRestart", new Version(2, 0, 0));
        var profiles = names.ToDictionary(PortableId, name => ModCompatibility.Rule(root, name), StringComparer.Ordinal);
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
            foreach (var (name, version) in package.References.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (packages.TryGetValue(name, out var provider))
                {
                    Visit(provider);
                    if (provider.BinaryVersion < version)
                        throw new InvalidDataException(info.Id + ": incompatible dependency " + name);
                }
                if (name == "BaseLib" && !baseLib || name == "QuickRestart" && !quick)
                    throw new InvalidDataException(info.Id + " requires " + name);
            }
            visiting.Remove(info.Id);
            versions.Add(info.Id, info.Version);
            order.Add(new RuntimeModule(info.Id, package.Json, package.Image, package.Pack, package.Paths, package.Sidecars, profiles[info.Id]));
        }
        foreach (var name in names) Visit(packages[PortableId(name)]);
        return order.ToArray();
    }
}
