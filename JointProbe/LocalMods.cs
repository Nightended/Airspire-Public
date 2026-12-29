using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class LocalMods
{
    internal const string ImportName = "Airspire-Mod.zip";
    internal const int MaxArchive = 64 << 20;
    private const int MaxImage = 12 << 20;
    private const int MaxTextures = 32;
    private static readonly Regex ModId = new(@"\A[a-z0-9][a-z0-9_-]{0,39}\z");
    private static readonly Regex InstalledName = new(@"\A[a-z0-9][a-z0-9_-]{0,39}-[0-9A-F]{16}\.zip\z");
    private static readonly Regex ImagePath = new(@"\A(?:images|animations)/(?:[a-zA-Z0-9_-]+/)*[a-zA-Z0-9_-]+\.png\z");
    private static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };
    private static readonly byte[] PngHeader = { 0, 0, 0, 13, 73, 72, 68, 82 };
    internal sealed record Texture(ZipArchiveEntry File, int Width, int Height);
    internal sealed record Manifest(string Id, string Name, List<Texture> Textures, long PackLength = 0, string[]? Paths = null);

    internal static void CheckSelection(string root, List<string> names)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0, pixels = 0, packed = 0;
        int pngCount = 0;
        foreach (string name in names)
        {
            using var input = Open(InstalledPath(root, name));
            if ((bytes += input.Length) > MaxArchive) throw new InvalidDataException("Combined ZIP limit: 64 MiB");
            using var archive = OpenArchive(input);
            var manifest = Read(archive);
            if (!ids.Add(manifest.Id)) throw new InvalidDataException("Duplicate Mod: png_" + manifest.Id);
            if (manifest.PackLength != 0)
            {
                if ((packed += manifest.PackLength) > MaxArchive) throw new InvalidDataException("Combined PCK limit: 64 MiB");
                foreach (string path in manifest.Paths!)
                    if (!paths.TryAdd(path, manifest.Id)) throw new InvalidDataException("Duplicate Mod resource: " + path);
            }
            foreach (var texture in manifest.Textures)
            {
                if (!paths.TryAdd(texture.File.FullName, manifest.Id))
                    throw new InvalidDataException($"Duplicate Mod resource: png_{paths[texture.File.FullName]} + png_{manifest.Id} / {texture.File.FullName}");
                pixels += (long)texture.Width * texture.Height;
                if (++pngCount > 32 || pixels > 16 * 1024 * 1024)
                    throw new InvalidDataException("Combined limit: 32 textures, 64 MiB decoded");
            }
        }
    }

    internal static string Store(string root)
    {
        string dir = Path.Combine(root, "Airspire Local Mods");
        Directory.CreateDirectory(dir);
        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Invalid local Mod folder.");
        return dir;
    }

    internal static IEnumerable<string> Installed(string root)
    {
        var names = new List<string>();
        foreach (string file in Directory.EnumerateFiles(Store(root), "*.zip"))
        {
            string name = Path.GetFileName(file);
            if (InstalledName.IsMatch(name)) names.Add(name);
        }
        names.Sort(StringComparer.Ordinal);
        return names;
    }

    internal static string InstalledPath(string root, string name) =>
        InstalledName.IsMatch(name) ? Path.Combine(Store(root), name) :
            throw new InvalidDataException("Invalid local Mod package name.");

    internal static FileStream Open(string path, int limit = MaxArchive)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) != 0)
            throw new InvalidDataException("Invalid local Mod package.");
        var input = File.OpenRead(path);
        if (input.Length > 0 && input.Length <= limit) return input;
        input.Dispose();
        throw new InvalidDataException($"Local Mod ZIP exceeds {limit >> 20} MiB.");
    }

    internal static string Install(string root, string source, Action<Manifest> validateTargets)
    {
        string dir = Store(root);
        string pending = Path.Combine(dir, ".import-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var input = Open(source))
            using (var output = new FileStream(pending, FileMode.CreateNew, System.IO.FileAccess.Write))
                input.CopyTo(output);
            string name;
            using (var copy = Open(pending))
            {
                using (var archive = OpenArchive(copy))
                {
                    var manifest = Read(archive);
                    validateTargets(manifest);
                    name = manifest.Id;
                }
                copy.Position = 0;
                name += "-" + Convert.ToHexString(SHA256.HashData(copy))[..16] + ".zip";
            }
            string path = InstalledPath(root, name);
            if (File.Exists(path))
            {
                using var prior = Open(path);
                using var current = Open(pending);
                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(prior), SHA256.HashData(current)))
                    throw new InvalidDataException("An installed Mod ZIP has changed.");
            }
            else File.Move(pending, path);
            return name;
        }
        finally { File.Delete(pending); }
    }

    internal static ZipArchive OpenArchive(Stream input, bool allowSingle = false)
    {
        // Only small, single-disk ZIP files are expected. Check the directory
        // size before ZipArchive allocates one object per directory entry.
        var tail = new byte[(int)Math.Min(input.Length, 65535 + 22)];
        long origin = input.Length - tail.Length;
        input.Position = origin;
        input.ReadExactly(tail);
        for (int offset = tail.Length - 22; offset >= 0; offset--)
        {
            var end = tail.AsSpan(offset);
            if (BinaryPrimitives.ReadUInt32LittleEndian(end) != 0x06054B50 ||
                BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) != end.Length - 22) continue;
            int count = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
            if (count < (allowSingle ? 1 : 2) || count > 128 || size > 256 * 1024 ||
                BinaryPrimitives.ReadUInt32LittleEndian(end[4..]) != 0 ||
                BinaryPrimitives.ReadUInt16LittleEndian(end[8..]) != count ||
                (long)start + size != origin + offset)
                break;
            input.Position = 0;
            return new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        }
        throw new InvalidDataException("Invalid local Mod package.");
    }

    internal static Manifest Read(ZipArchive archive, Stream? destination = null)
    {
        if (archive.Entries.Count is < 2 or > 128)
            throw new InvalidDataException("Invalid local Mod package.");
        foreach (var file in archive.Entries)
            if (file.Name.EndsWith(".pck", StringComparison.OrdinalIgnoreCase))
                return DllModAudit.ReadVisualPack(archive, destination);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var textures = new List<Texture>();
        ZipArchiveEntry? manifest = null;
        long files = 0, pixels = 0;
        foreach (var entry in archive.Entries)
        {
            string name = entry.FullName;
            int kind = (entry.ExternalAttributes >> 16) & 0xf000;
            bool directory = name.EndsWith("/", StringComparison.Ordinal);
            if (name.Length > 200 || !paths.Add(name.TrimEnd('/')) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                (kind != 0 && kind != (directory ? 0x4000 : 0x8000)))
                throw new InvalidDataException("Invalid local Mod package.");
            if (directory)
            {
                if (entry.Length != 0 || !ImagePath.IsMatch(name + "example.png"))
                    throw new InvalidDataException("Invalid local Mod package.");
                continue;
            }
            if (name == "mod.json")
            {
                if (entry.Length is < 1 or > 4096) throw new InvalidDataException("Invalid mod.json.");
                manifest = entry;
                continue;
            }
            if (!ImagePath.IsMatch(name) || entry.Length is < 33 or > MaxImage ||
                textures.Count == MaxTextures || (files += entry.Length) > MaxArchive)
                throw new InvalidDataException("Only bounded PNG textures are supported.");
            var (width, height) = ReadPngDimensions(entry);
            if ((pixels += (long)width * height) * 4 > MaxArchive)
                throw new InvalidDataException("Local Mod texture budget exceeded.");
            textures.Add(new Texture(entry, width, height));
        }
        if (manifest == null || textures.Count == 0) throw new InvalidDataException("Mod needs mod.json and at least one PNG.");
        using var stream = manifest.Open();
        using var config = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 4 });
        var json = config.RootElement;
        if (json.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid mod.json.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in json.EnumerateObject())
            if (!fields.Add(field.Name) || field.Name is not ("schema" or "id" or "name" or "gameVersion" or "requires"))
                throw new InvalidDataException("Invalid mod.json.");
        string GetString(string key) => json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : "";
        if (!json.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number ||
            !schema.TryGetInt32(out int version) || version != 1) throw new InvalidDataException("Invalid mod.json.");
        string id = GetString("id"), title = GetString("name");
        if (!ModId.IsMatch(id) || title.Length is < 1 or > 48 || title.Trim() != title ||
            Array.Exists(title.ToCharArray(), char.IsControl)) throw new InvalidDataException("Invalid mod.json.");
        if (GetString("gameVersion") != InputCheck.GameVersion)
            throw new InvalidDataException("Mod game version does not match " + InputCheck.Profile + ".");
        if (json.TryGetProperty("requires", out var dependencies))
        {
            if (dependencies.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Invalid mod.json.");
            if (dependencies.GetArrayLength() != 0)
                throw new InvalidDataException("This Mod has dependencies. This version supports one standalone texture Mod.");
        }
        return new Manifest(id, title, textures);
    }

    private static (int Width, int Height) ReadPngDimensions(ZipArchiveEntry file)
    {
        using var stream = file.Open();
        Span<byte> header = stackalloc byte[24];
        stream.ReadExactly(header);
        int width = BinaryPrimitives.ReadInt32BigEndian(header[16..]);
        int height = BinaryPrimitives.ReadInt32BigEndian(header[20..]);
        if (!header[..8].SequenceEqual(PngSignature) ||
            !header[8..16].SequenceEqual(PngHeader) ||
            width is < 1 or > 4096 || height is < 1 or > 4096)
            throw new InvalidDataException("Invalid or oversized Mod PNG.");
        return (width, height);
    }
}
