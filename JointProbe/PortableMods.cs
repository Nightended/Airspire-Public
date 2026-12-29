using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

// Imported code has the app's privileges. Metadata checks are compatibility checks,
// never an assertion that a mod is safe. No Assembly.Load during import or selection.
internal static partial class DllModAudit
{
    private static readonly Regex PortableFile = new(@"\Adll-(?:(?<blocked>!desktop!|!newer!))?([A-Za-z0-9_][A-Za-z0-9_.-]{0,62})-([A-F0-9]{64})\.zip\z");
    private static readonly Version GameApi = Version.Parse(InputCheck.GameVersion[1..]);
    private sealed record Package(Manifest Info, byte[] Json, byte[] Image, byte[] Pack, string[] Paths,
        Version BinaryVersion, Dictionary<string, Version> References, Dictionary<string, byte[]> Sidecars, Dictionary<string, byte[]> Libraries, Dictionary<string, string> LibraryPaths, string Hold = "");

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

    internal static string VersionLabel(string root, string name) => VersionLabel(root, name, out _, out _, out _, out _);

    internal static string VersionLabel(string root, string name, out bool archiveOnly, out string[] requires,
        out string title, out string author)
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
        using var doc = JsonDocument.Parse(json);
        string Caption(string key, string fallback)
        {
            if (!doc.RootElement.TryGetProperty(key, out var field) || field.ValueKind != JsonValueKind.String)
                return fallback;
            string text = (field.GetString() ?? "").Trim();
            return text.Length is > 0 and <= 128 && !text.Any(char.IsControl) ? text : fallback;
        }
        title = Caption("name", id);
        author = Caption("author", "");
        return info.Version.ToString();
    }

    internal enum PackageKind { Texture, Pair, Portable, Bundle }

    internal static PackageKind DetectPackage(string source)
    {
        using var file = LocalMods.Open(source, BundleLimit);
        using var zip = LocalMods.OpenArchive(file, allowSingle: true);
        // File picker names and wrapper folders are arbitrary. Inspect each
        // candidate again with its normal installer before publishing anything.
        if (zip.Entries.Any(e => !IgnoredWrapperFile(e) && IsArchive(e)))
            return PackageKind.Bundle;
        if (!zip.Entries.Any(entry => entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
            return PackageKind.Texture;
        return zip.Entries.Any(entry => entry.Name == "BaseLib.json")
            ? PackageKind.Pair : PackageKind.Portable;
    }

    private static bool IsArchive(ZipArchiveEntry entry) =>
        entry.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    private static bool IgnoredWrapperFile(ZipArchiveEntry entry) =>
        entry.FullName.Split('/').Contains("__MACOSX", StringComparer.OrdinalIgnoreCase) ||
        entry.Name.StartsWith("._", StringComparison.Ordinal) ||
        entry.Name is ".DS_Store" or "Thumbs.db" ||
        entry.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
        entry.Name.EndsWith(".md", StringComparison.OrdinalIgnoreCase);

    private const int BundleLimit = 128 << 20;
    internal const string RitsuCompanionHash = "013A28A087DAF455D8BA6C1FBFBA2A06C397D3086F83ED2BA2EB52BB5ED2548F";

    // Bundle members are independent local packages. Never extract a supplied path.
    internal static int InstallBundle(string root, string documents, string source, Action<LocalMods.Manifest> validate)
    {
        using var file = LocalMods.Open(source, BundleLimit);
        using var zip = LocalMods.OpenArchive(file, allowSingle: true);
        // Validate paths, sizes, links and collisions even for ignored metadata.
        var entries = ReadEntries(zip, portable: true, limit: BundleLimit).Values
            .Where(e => !IgnoredWrapperFile(e)).ToArray();
        if (entries.Length is < 1 or > 18 || entries.Any(e => e.Length == 0 ||
            (!IsArchive(e) && !e.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("Invalid Mod bundle member.");
        string stage = Directory.CreateDirectory(Path.Combine(root, ".bundle-" + Guid.NewGuid().ToString("N"))).FullName;
        var added = new List<string>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var textures = new List<string>();
        string? companion = null;
        bool library = false;
        try
        {
            foreach (var entry in entries)
            {
                string tmp = Path.Combine(stage, Guid.NewGuid().ToString("N"));
                using (var input = entry.Open())
                using (var output = File.Create(tmp))
                {
                    var buffer = new byte[81920];
                    int count;
                    while ((count = input.Read(buffer)) > 0)
                    {
                        if (output.Length + count > entry.Length) throw new InvalidDataException("Oversized Mod.");
                        output.Write(buffer, 0, count);
                    }
                    if (output.Length != entry.Length) throw new InvalidDataException("Incomplete Mod.");
                }
                if (!IsArchive(entry))
                {
                    using var image = LocalMods.Open(tmp);
                    if (companion != null || Convert.ToHexString(SHA256.HashData(image)) != RitsuCompanionHash)
                        throw new InvalidDataException("Invalid RitsuLib companion.");
                    companion = tmp;
                    continue;
                }
                switch (DetectPackage(tmp))
                {
                    case PackageKind.Pair when !library:
                        InstallPair(stage, tmp);
                        library = true;
                        break;
                    case PackageKind.Portable:
                        InstallPortable(stage, tmp, ids);
                        break;
                    case PackageKind.Texture:
                        textures.Add(LocalMods.Install(stage, tmp, validate));
                        break;
                    default: throw new InvalidDataException("Nested bundle or duplicate BaseLib.");
                }
                File.Delete(tmp);
            }
            var names = PortableInstalled(stage).ToArray();
            int installed = names.Length + textures.Count + (library ? 1 : 0);
            if (installed == 0 || companion != null && !names.Any(n => PortableId(n) == Ritsu))
                throw new InvalidDataException("Incomplete Mod bundle.");
            LocalMods.CheckSelection(stage, textures);
            ResolvePortable(stage, names, library, false, true);

            void Publish(string from, string to)
            {
                if (File.Exists(to))
                {
                    using var old = LocalMods.Open(to);
                    using var fresh = LocalMods.Open(from);
                    if (!SHA256.HashData(old).SequenceEqual(SHA256.HashData(fresh)))
                        throw new InvalidDataException("Existing file differs: " + Path.GetFileName(to));
                    return;
                }
                File.Move(from, to);
                added.Add(to);
            }
            foreach (string name in names.Concat(textures))
                Publish(Path.Combine(LocalMods.Store(stage), name), Path.Combine(LocalMods.Store(root), name));
            if (library)
            {
                // A legacy pair already includes the pinned BaseLib. Preserve the user's archive.
                if (File.Exists(PairPath(root))) ReadPair(PairPath(root), false);
                else Publish(PairPath(stage), PairPath(root));
            }
            if (companion != null) Publish(companion, Path.Combine(documents, "Airspire-Ritsu.bin"));
            return installed;
        }
        catch
        {
            foreach (string path in added) File.Delete(path);
            throw;
        }
        finally { Directory.Delete(stage, recursive: true); }
    }


    // Materialize just the selected managed graph at import. Never execute
    // the dispatcher or extract arbitrary paths from its descriptor.
    private const string Ritsu = "STS2-RitsuLib";
    private const string FacadeHash = "93E40803659B3D9209957D10E53D756BD8D15E7068E3E551FA0F46A56C000D54";
    private const string RuntimeHash = "24FE43ECB7ABF84A9CDAB7292E5DB064531C68DA7DAEDDC7ACA8C3E91BD68DA8";
    private const string UiHash = "E2E10C892BE91E8277546EAF4DFCC719BCCE18BA13C1EA0A28D2122F6FE6FF71";
    internal static Version SelectVariant(IEnumerable<Version> versions, Version game) =>
        versions.Where(v => v <= game).OrderByDescending(v => v).FirstOrDefault()
        ?? throw new InvalidDataException("No compatible Mod runtime for this game version.");

    private static string ProjectVariants(string source, Func<string> temporary)
    {
        using var file = LocalMods.Open(source);
        using var zip = LocalMods.OpenArchive(file);
        var descriptor = zip.Entries.FirstOrDefault(e => e.Name == "ritsulib-variants.manifest");
        if (descriptor == null) return source;
        // Debug symbols and XML docs across all desktop targets exceed 64 MiB.
        // Bound the index scan separately. The normalized package retains the usual caps.
        var entries = ReadEntries(zip, true, 96L << 20);
        var (entry, json) = FindManifest(entries.Values);
        string prefix = entry.FullName[..^entry.Name.Length];
        var manifest = ReadManifest(descriptor);
        using var metadata = JsonDocument.Parse(json);
        if (Value(metadata.RootElement, "id") != Ritsu || descriptor.FullName != prefix + descriptor.Name ||
            entries.Keys.Any(k => !k.StartsWith(prefix, StringComparison.Ordinal)) ||
            !Pinned(manifest, "385F75CD3548EB2193445A7ADF3CE095AD16FD1286ED4EB355ACE28FB1AA6F62"))
            throw new InvalidDataException("Unsupported RitsuLib variant manifest.");
        using var doc = JsonDocument.Parse(manifest);
        var variants = doc.RootElement.GetProperty("variants").EnumerateArray()
            .ToDictionary(v => Version.Parse(Value(v, "compatTarget")));
        var target = SelectVariant(variants.Keys, GameApi);
        string result = temporary();
        using var output = ZipFile.Open(result, ZipArchiveMode.Create);
        void Put(string name, byte[] bytes)
        {
            var member = output.CreateEntry(name, CompressionLevel.Fastest);
            member.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var stream = member.Open();
            stream.Write(bytes);
        }
        void Copy(string from, string to, string digest)
        {
            if (!entries.TryGetValue(prefix + from, out var item))
                throw new InvalidDataException("Missing runtime file: " + from);
            var bytes = Read(item, 12 << 20);
            if (!Pinned(bytes, digest.ToUpperInvariant())) throw new InvalidDataException("Modified runtime file: " + from);
            Put(to, bytes);
        }
        void Group(JsonElement list, string folder)
        {
            foreach (var part in list.EnumerateArray())
            {
                string name = Value(part, "assembly") + ".dll";
                Copy(folder + name, name, Value(part, "sha256"));
            }
        }
        Put(Ritsu + ".json", json);
        Group(doc.RootElement.GetProperty("shared"), "shared/");
        Group(variants[target].GetProperty("files"), $"compat/{target}/");
        Copy("assets.rpak", "assets.rpak", "8BB52B7BB4F9FCDE97A151D38315C29E6BDB4BD147A9C6DA854AD85D4C5A83AB");
        return result;
    }

    // Desktop-only imports are accepted only for the inspected IL images.
    // Never map a Win32/Linux symbol to an iOS function.
    internal static bool IsCombatStats(byte[] image) => PlatformImage("CombatStats", image);

    private static bool PlatformImage(string name, byte[] bytes) => name switch
    {
        "CombatStats" => Pinned(bytes, "0C86EFB7091BED50C0EC541342E32A80880A93D8DD2CC5DEB2A18F2B9B2459BE"),
        Ritsu + ".Runtime" => Pinned(bytes, RuntimeHash),
        Ritsu + ".Ui" => Pinned(bytes, UiHash),
        _ => false
    };

    internal static string InstallPortable(string root, string source, HashSet<string>? bundleIds = null)
    {
        string store = LocalMods.Store(root);
        var temporary = new List<string>();
        var staged = new List<(string Path, string Destination, string Digest)>();
        var published = new List<string>();
        var ids = bundleIds ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
            original = ProjectVariants(original, Temp);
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

        // Only materialize already verified managed dependencies, never ZIP paths
        // supplied by the caller. Use the original relative layout for Location.
        internal string StageLibrary(RuntimeModule module, string name)
        {
            if (module.Id != id || module.Libraries == null || !module.Libraries.TryGetValue(name, out var image))
                throw new InvalidDataException("Unknown dependency: " + name);
            string relative = module.LibraryPaths?.GetValueOrDefault(name) ?? name + ".dll";
            string leaf = Path.GetFileName(relative);
            if (!SafePackagePath(relative) || relative[..^leaf.Length] is not ("" or "lib/" or "libs/" or "shared/") ||
                !leaf.Equals(name + ".dll", StringComparison.OrdinalIgnoreCase) ||
                relative.Equals(id + ".dll", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid dependency path: " + name);
            string path = Path.GetFullPath(Path.Combine(Folder, relative));
            CheckPath(Folder);
            CheckPath(Directory.CreateDirectory(Path.GetDirectoryName(path)!).FullName);
            using var output = File.Open(path, FileMode.CreateNew, FileAccess.Write);
            output.Write(image);
            return path;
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

    // Only these exact, locally tested IL images have a compatibility profile.
    // Version strings and filenames alone never authorize a runtime substitution.
    private const string JmcLoader = "A1FABF1F42E7C6E3689DC9C8A923670FF3DAE4522C0C6006AA25AA37611ED267";
    private const string JmcRuntime = "2483A7E1D3CD32D00E1670C5C3F82EBD3D9D17F9DEB0436A18498FF67D78945F";
    private const string QuickSlImage = "39910BC1F703E133137DA17F67BAD79ECE8214DBCD6161A33436419A3D217844";
    private static bool Pinned(byte[] bytes, string expected) => Convert.ToHexString(SHA256.HashData(bytes)) == expected;
    internal static bool IsJmcRuntime(byte[] bytes) => Pinned(bytes, JmcRuntime);

    // These seven AssemblyRefs use APIs available on .NET 9 in QuickSL 1.9.0.
    // Adapt a fresh in-memory launch copy, never the installed archive.
    private static void BindQuickSl(byte[] image)
    {
        using var pe = new PEReader(new MemoryStream(image, false));
        var md = pe.GetMetadataReader();
        var expected = new HashSet<string>(StringComparer.Ordinal) { "System.Runtime", "System.Collections",
            "System.Reflection.Emit", "System.Reflection.Emit.ILGeneration", "System.Threading", "System.Linq",
            "System.Reflection.Primitives" };
        int offset = pe.PEHeaders.MetadataStartOffset + md.GetTableMetadataOffset(TableIndex.AssemblyRef);
        foreach (var handle in md.AssemblyReferences)
        {
            var reference = md.GetAssemblyReference(handle);
            if (reference.Version.Major != 10) continue;
            if (!expected.Remove(md.GetString(reference.Name)) || reference.Version != new Version(10, 0, 0, 0))
                throw new InvalidDataException("Unexpected QuickSL runtime reference.");
            int row = offset + (MetadataTokens.GetRowNumber(handle) - 1) * md.GetTableRowSize(TableIndex.AssemblyRef);
            if (image[row] != 10) throw new InvalidDataException("Unexpected QuickSL metadata.");
            image[row] = 9;
        }
        if (expected.Count != 0) throw new InvalidDataException("Incomplete QuickSL runtime profile.");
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
        // A desktop dispatcher is never loaded. Only an independently pinned
        // runtime can replace it. Other dispatchers remain inventory-only.
        bool archiveOnly = entries.TryGetValue(folder + id + ".runtime.config", out var descriptor);
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string runtime = "";
        bool mainInitializer = false;
        var libraryPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var privateDlls = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        byte[]? implementation = null;
        if (archiveOnly)
        {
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
            mainInitializer = settings.RootElement.TryGetProperty("initializerType", out var type) &&
                type.ValueKind == JsonValueKind.String && type.GetString() == id + ".MainFile" &&
                settings.RootElement.TryGetProperty("initializerMethod", out var initializer) &&
                initializer.ValueKind == JsonValueKind.String && initializer.GetString() == "Initialize";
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
            if (!archiveOnly && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                string directory = path[..^file.Name.Length];
                if (directory is not ("" or "lib/" or "libs/" or "shared/") || privateDlls.Count >= 8 ||
                    !privateDlls.TryAdd(Path.GetFileNameWithoutExtension(path), Read(file, 12 << 20)))
                    throw new InvalidDataException("Invalid runtime dependency: " + path);
                libraryPaths.Add(Path.GetFileNameWithoutExtension(path), path);
                continue;
            }
            if (archiveOnly)
            {
                if (file == descriptor) continue;
                if (libraries.Contains(path))
                {
                    var bytes = Read(file, 12 << 20);
                    using var data = new MemoryStream(bytes, false);
                    using var library = new PEReader(data);
                    if (!library.PEHeaders.IsDll || !library.HasMetadata ||
                        library.PEHeaders.CorHeader is not { Flags: var flags } || (flags & CorFlags.ILOnly) == 0)
                        throw new InvalidDataException("Invalid runtime dependency: " + path);
                    var module = library.GetMetadataReader();
                    if (!module.IsAssembly || module.GetString(module.GetAssemblyDefinition().Name) !=
                        (path == runtime ? id : Path.GetFileNameWithoutExtension(path)))
                        throw new InvalidDataException("Invalid runtime dependency: " + path);
                    if (path == runtime) implementation = bytes;
                    else privateDlls.Add(Path.GetFileNameWithoutExtension(path), bytes);
                    continue;
                }
                // Project and build files stay inside the inert ZIP.
                if (Path.GetExtension(path).ToLowerInvariant() is ".cs" or ".csproj" or ".props" or ".targets" or ".ps1")
                    continue;
            }
            if (id == Ritsu && path == "assets.rpak")
            {
                sidecars.Add(path, Read(file, 8 << 20));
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
        bool jmc = archiveOnly && mainInitializer && id == "JmcModLib" && info.Version == new Version(1, 10, 0) &&
            Pinned(image, JmcLoader) && runtime == "JmcModLib.Runtime.dll" && implementation != null &&
            IsJmcRuntime(implementation) && privateDlls.Count == 1 && privateDlls.TryGetValue("Newtonsoft.Json", out var jsonDll) &&
            Pinned(jsonDll, "A28C251DFE36D881E9E2462E171441B8B0EC156FE3F452602C9149B1B9EFE05B");
        if (jmc) { image = implementation!; archiveOnly = false; }
        if (archiveOnly && !importing) throw new InvalidDataException("Stored only (desktop runtime): " + id);
        if (id == "QuickSL" && info.Version == new Version(1, 9, 0) && Pinned(image, QuickSlImage))
        {
            if (!info.Dependencies.Any(d => d.Id == "JmcModLib")) throw new InvalidDataException("QuickSL requires JmcModLib");
            BindQuickSl(image);
        }
        using var pe = new PEReader(new MemoryStream(image, false));
        var headers = pe.PEHeaders;
        if (!headers.IsDll || !pe.HasMetadata || headers.CorHeader is not {} clr ||
            (clr.Flags & (CorFlags.ILOnly | CorFlags.Requires32Bit | CorFlags.NativeEntryPoint)) != CorFlags.ILOnly ||
            clr.ManagedNativeHeaderDirectory.Size != 0 || clr.EntryPointTokenOrRelativeVirtualAddress != 0)
            throw new InvalidDataException(id + ": managed IL-only DLL required.");
        var md = pe.GetMetadataReader();
        if (!md.IsAssembly || md.GetString(md.GetAssemblyDefinition().Name) != (archiveOnly ? id + ".Bootstrap" : id) ||
            md.AssemblyFiles.Count != 0 || (!archiveOnly && !jmc && !PlatformImage(id, image) &&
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
        if (id == Ritsu)
        {
            if (!Pinned(image, FacadeHash) || !privateDlls.TryGetValue(Ritsu + ".Runtime", out var runtimeImage) ||
                !Pinned(runtimeImage, RuntimeHash) || privateDlls.Count != 4 ||
                !privateDlls.TryGetValue(Ritsu + ".Ui", out var ui) || !Pinned(ui, UiHash) ||
                !privateDlls.TryGetValue(Ritsu + ".Shared", out var shared) ||
                !Pinned(shared, "B36CA97E82DC430362657D38F4FE53296DB89436DDD6318DAB27DE226C88492A") ||
                !privateDlls.TryGetValue(Ritsu + ".Settings", out var settingsImage) ||
                !Pinned(settingsImage, "EEE5D878F7317CE2DE9E170812540F7405EC264180F879E3AA82AFCF75E83775") ||
                !sidecars.TryGetValue("assets.rpak", out var assets) ||
                !Pinned(assets, "8BB52B7BB4F9FCDE97A151D38315C29E6BDB4BD147A9C6DA854AD85D4C5A83AB"))
                throw new InvalidDataException("Import the complete RitsuLib 0.6.27 workshop ZIP.");
        }
        else if (!references.ContainsKey("sts2") && !references.ContainsKey("0Harmony"))
            throw new InvalidDataException(id + ": no game or Harmony reference.");
        if (!archiveOnly) ValidateLibraries(privateDlls, references, id);
        bool newer = references.Any(r => r.Key.StartsWith("System.", StringComparison.Ordinal) && r.Value.Major > 9);
        if (newer && !importing) throw new InvalidDataException("Stored only (requires newer .NET): " + id);
        var (pack, paths) = info.NeedsPack ? ReadPairPack(Read(packEntry!, LocalMods.MaxArchive))
            : (Array.Empty<byte>(), Array.Empty<string>());
        return new Package(info, json, image, pack, paths, md.GetAssemblyDefinition().Version, references, sidecars, privateDlls, libraryPaths,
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
        using (var file = LocalMods.Open(Path.Combine(InputCheck.RuntimeFolder(documents), InputCheck.DependenciesFile)))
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
        string harmony = Path.Combine(InputCheck.RuntimeFolder(documents), "Airspire-Harmony.bin");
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

    // Only resolve private helpers declared by the selected, hash-checked package.
    // No directory probing, framework shadowing or unrelated DLL auto-loading.
    private static void ValidateLibraries(Dictionary<string, byte[]> files, Dictionary<string, Version> owner, string ownerId)
    {
        if (files.Count == 0) return;
        if (files.Count > 8 || files.Values.Sum(b => (long)b.Length) > 16 << 20)
            throw new InvalidDataException("Mod DLL dependencies exceed the limit.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Resolve transitive contracts before building the Mod initialization
        // order. Keep private DLLs local even if another Mod references the name.
        var ordered = new List<string>();
        var external = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);
        void Visit(Dictionary<string, Version> refs)
        {
            foreach (var (name, minimum) in refs)
            {
                if (!files.TryGetValue(name, out var bytes))
                {
                    if (!external.TryGetValue(name, out var prior) || prior < minimum) external[name] = minimum;
                    continue;
                }
                using var pe = new PEReader(new MemoryStream(bytes, false));
                var headers = pe.PEHeaders;
                if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,100}\z") ||
                    Regex.IsMatch(name, @"\A(sts2|0Harmony|HarmonyLib|GodotSharp|BaseLib|QuickRestart|Airspire.*|mscorlib|netstandard|(?:System|Microsoft|Mono|MonoMod)(?:\..*)?)\z",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
                    !headers.IsDll || !pe.HasMetadata || headers.CoffHeader.Machine is not (Machine.I386 or Machine.Arm64) ||
                    headers.CorHeader is not {} clr || (clr.Flags & (CorFlags.ILOnly | CorFlags.Requires32Bit |
                        CorFlags.NativeEntryPoint)) != CorFlags.ILOnly || clr.ManagedNativeHeaderDirectory.Size != 0 ||
                    clr.EntryPointTokenOrRelativeVirtualAddress != 0)
                    throw new InvalidDataException("Invalid runtime dependency: " + name);
                var md = pe.GetMetadataReader();
                if (!md.IsAssembly || md.GetString(md.GetAssemblyDefinition().Name) != name ||
                    md.GetAssemblyDefinition().Version < minimum || md.AssemblyFiles.Count != 0 ||
                    !PlatformImage(name, bytes) && md.MethodDefinitions.Any(h => (md.GetMethodDefinition(h).Attributes & MethodAttributes.PinvokeImpl) != 0))
                    throw new InvalidDataException("Invalid runtime dependency: " + name);
                if (seen.Add(name))
                {
                    Visit(References(md));
                    ordered.Add(name);
                }
            }
        }
        Visit(owner);
        if (seen.Count != files.Count) throw new InvalidDataException("Unreferenced DLL in Mod package.");
        foreach (var (name, required) in external)
            if (!name.Equals(ownerId, StringComparison.OrdinalIgnoreCase) &&
                (!owner.TryGetValue(name, out var prior) || prior < required)) owner[name] = required;
        var images = ordered.Select(name => files[name]).ToArray();
        files.Clear();
        for (int i = 0; i < ordered.Count; i++) files.Add(ordered[i], images[i]);
    }

    // The file can be present and have the right version but be missing types
    // after linking. Inspect only framework metadata, never load an imported DLL.
    internal static HashSet<string> ExportedTypes(Stream file)
    {
        using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
        var md = pe.GetMetadataReader();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var handle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(handle);
            if ((type.Attributes & TypeAttributes.VisibilityMask) == TypeAttributes.Public)
                names.Add(md.GetString(type.Namespace) + "." + md.GetString(type.Name));
        }
        foreach (var handle in md.ExportedTypes)
        {
            var type = md.GetExportedType(handle);
            if (type.IsForwarder) names.Add(md.GetString(type.Namespace) + "." + md.GetString(type.Name));
        }
        return names;
    }

    internal static void ProbeNotifications()
    {
        var items = new System.Collections.ObjectModel.ObservableCollection<int>();
        int changes = 0, count = 0;
        ((System.Collections.Specialized.INotifyCollectionChanged)items).CollectionChanged += (_, e) => {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add) changes++;
        };
        ((System.ComponentModel.INotifyPropertyChanged)items).PropertyChanged += (_, e) => {
            if (e.PropertyName == "Count") count++;
        };
        items.Add(1);
        if (changes != 1 || count != 1) throw new TypeLoadException("System.ObjectModel notifications unavailable");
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
            var identity = Identity(stream);
            if (identity.Name != (mod.Id == Ritsu ? Ritsu + ".Runtime" : mod.Id))
                throw new InvalidDataException("Unexpected Mod assembly identity: " + mod.Id);
            if (mod.Id == Ritsu && mod.Libraries != null)
                foreach (var (key, bytes) in mod.Libraries)
                {
                    using var shared = new MemoryStream(bytes, false);
                    if (libraries.ContainsKey(key) || !inventory.TryAdd(key, Identity(shared).Version))
                        throw new InvalidDataException("Duplicate RitsuLib dependency: " + key);
                }
            if (libraries.ContainsKey(identity.Name) || !inventory.TryAdd(identity.Name, identity.Version))
                throw new InvalidDataException("Duplicate or conflicting DLL: " + mod.Id);
        }
        var gaps = new SortedSet<string>(StringComparer.Ordinal);
        var contracts = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var mod in modules)
        {
            var available = new Dictionary<string, Version>(inventory, StringComparer.OrdinalIgnoreCase);
            if (mod.Libraries != null && mod.Id != Ritsu)
            {
                foreach (var (name, bytes) in mod.Libraries)
                {
                    using var data = new MemoryStream(bytes, false);
                    if (libraries.ContainsKey(name) || !available.TryAdd(name, Identity(data).Version))
                        throw new InvalidDataException("Duplicate or conflicting DLL: " + name);
                }
            }
            int hooks = 0, native = 0, locations = 0, generators = 0;
            CheckImage(mod.Image);
            if (mod.Libraries != null) foreach (var bytes in mod.Libraries.Values) CheckImage(bytes);
            report?.Invoke($"DLL MOD capabilities id={mod.Id} helpers={mod.Libraries?.Count ?? 0} data={mod.Sidecars?.Count ?? 0} " +
                $"harmonyRefs={hooks} locationRefs={locations} emitRefs={generators} pinvoke={native} rule={mod.Rule}");
            void CheckImage(byte[] image)
            {
                using var pe = new PEReader(new MemoryStream(image, false));
                var reader = pe.GetMetadataReader();
                if (report != null)
                {
                    foreach (var h in reader.MethodDefinitions)
                        if ((reader.GetMethodDefinition(h).Attributes & MethodAttributes.PinvokeImpl) != 0) native++;
                    foreach (var h in reader.MemberReferences)
                    {
                        var member = reader.GetMemberReference(h);
                        if (member.Parent.Kind != HandleKind.TypeReference) continue;
                        var type = reader.GetTypeReference((TypeReferenceHandle)member.Parent);
                        if (reader.StringComparer.Equals(type.Namespace, "HarmonyLib")) hooks++;
                        if (reader.StringComparer.Equals(type.Namespace, "System.Reflection.Emit")) generators++;
                        if (reader.StringComparer.Equals(type.Namespace, "System.Reflection") &&
                            reader.StringComparer.Equals(type.Name, "Assembly") &&
                            reader.StringComparer.Equals(member.Name, "get_Location")) locations++;
                    }
                }
                foreach (var handle in reader.TypeReferences)
                {
                    var type = reader.GetTypeReference(handle);
                    if (type.ResolutionScope.Kind != HandleKind.AssemblyReference) continue;
                    var reference = reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
                    string framework = reader.GetString(reference.Name);
                    if (framework is not ("System.ObjectModel" or "System.Runtime.Serialization.Primitives" or
                        "System.Runtime.Serialization.Xml" or "System.ComponentModel")) continue;
                    if (!libraries.TryGetValue(framework, out var path)) continue; // version check below
                    if (!contracts.TryGetValue(framework, out var types))
                    {
                        using var file = File.OpenRead(path);
                        contracts.Add(framework, types = ExportedTypes(file));
                    }
                    string fullName = reader.GetString(type.Namespace) + "." + reader.GetString(type.Name);
                    if (!types.Contains(fullName))
                        gaps.Add($"{mod.Id} → {framework} (missing type {fullName})");
                }
                foreach (var (name, required) in References(reader))
                {
                    if (name is "System.Net.Http" or "System.Net.WebSockets" or "System.Net.WebSockets.Client"
                        or "System.Net.Sockets" or "System.Net.NetworkInformation" or "Steamworks.NET")
                        report?.Invoke($"DLL MOD network reference {mod.Id} {name} {required}");
                    // Only referenced in the Windows-only Steam path of the pinned runtime.
                    if (name == "Microsoft.Win32.Registry" && IsJmcRuntime(image))
                    {
                        report?.Invoke("DLL MOD optional Windows registry reference skipped");
                        continue;
                    }
                    if (!available.TryGetValue(name, out var version))
                    {
                        // Match CodeProbe.Scope's shared-runtime resolution policy.
                        if (libraries.TryGetValue(name, out var path) &&
                            (name is "GodotSharp" or "netstandard" or "mscorlib" or "System" ||
                             name.StartsWith("System.", StringComparison.Ordinal) ||
                             name.StartsWith("Microsoft.", StringComparison.Ordinal)))
                        {
                            using var file = File.OpenRead(path);
                            var actual = Identity(file);
                            if (actual.Name == name) available[name] = version = actual.Version;
                        }
                    }
                    if (version == null || version < required)
                        gaps.Add($"{mod.Id} → {name} >= {required} ({version?.ToString() ?? "missing"})");
                }
            }
        }
        if (gaps.Count > 0)
            throw new InvalidDataException("Missing or incompatible assemblies:\n" + string.Join("\n", gaps.Take(12)));
    }

    internal static RuntimeModule[] ResolvePortable(string root, string[] names, bool baseLib, bool quick,
        bool arm64, Dictionary<string, byte[]>? game = null)
    {
        if (quick && names.Any(n => PortableId(n) == "QuickSL"))
            throw new InvalidDataException("Choose QuickSL or QuickRestart, not both.");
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
            if ((total += item.Image.Length + item.Pack.Length + item.Libraries.Values.Sum(data => data.Length) + item.Sidecars.Values.Sum(data => data.Length)) > LocalMods.MaxArchive)
                throw new InvalidDataException("Combined DLL Mod limit: 64 MiB.");
        }
        // Only expose explicitly shared contract libraries. Other helper DLLs
        // stay private. Direct references also establish initialization order
        // for consumers whose manifests omit the framework dependency.
        var sharedOwners = new Dictionary<string, Package>(StringComparer.OrdinalIgnoreCase);
        if (packages.TryGetValue(Ritsu, out var framework))
            foreach (var key in framework.Libraries.Keys) sharedOwners.Add(key, framework);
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
                else if (sharedOwners.TryGetValue(name, out var host) && !ReferenceEquals(host, package))
                    Visit(host);
                if (name == "BaseLib" && !baseLib || name == "QuickRestart" && !quick)
                    throw new InvalidDataException(info.Id + " requires " + name);
            }
            visiting.Remove(info.Id);
            versions.Add(info.Id, info.Version);
            var module = new RuntimeModule(info.Id, package.Json, package.Image, package.Pack, package.Paths, package.Sidecars, profiles[info.Id], package.Libraries, package.LibraryPaths);
            // ModManager discovers initializers in the main image. Keep the
            // forwarding assembly for consumers compiled against its public API.
            if (info.Id == Ritsu)
            {
                var libs = new Dictionary<string, byte[]>(package.Libraries, StringComparer.OrdinalIgnoreCase);
                var implementation = libs[Ritsu + ".Runtime"];
                libs.Remove(Ritsu + ".Runtime");
                libs.Add(Ritsu, package.Image);
                module = module with { Image = implementation, Libraries = libs,
                    LibraryPaths = libs.Keys.ToDictionary(k => k, k => "shared/" + k + ".dll", StringComparer.OrdinalIgnoreCase) };
            }
            order.Add(module);
        }
        var providers = new Dictionary<string, (string Owner, byte[] Image)>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages.Values)
        foreach (var (name, data) in package.Libraries)
        {
            if (packages.ContainsKey(name) || game?.Keys.Contains(name, StringComparer.OrdinalIgnoreCase) == true)
                throw new InvalidDataException($"Duplicate or conflicting DLL: {name} ({package.Info.Id} / game or Mod)");
            if (providers.TryGetValue(name, out var existing) && !existing.Image.AsSpan().SequenceEqual(data))
                throw new InvalidDataException($"Duplicate or conflicting DLL: {name} ({existing.Owner} / {package.Info.Id})");
            providers[name] = (package.Info.Id, data);
        }
        foreach (var name in names) Visit(packages[PortableId(name)]);
        return order.ToArray();
    }
}
