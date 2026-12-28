using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Godot;
using File = System.IO.File;

internal static class ModTextures
{
    private sealed record Target(LocalMods.Texture Texture, string Resource, string Imported);

    internal static void ValidateTargets(string documents, LocalMods.Manifest mod)
    {
        if (mod.PackLength == 0) Plan(documents, mod);
    }

    private static List<Target> Plan(string documents, LocalMods.Manifest mod)
    {
        using var original = File.OpenRead(Path.Combine(documents, "Game", InputCheck.Names[2]));
        return Plan(original, MenuTexturePlan.Index(original), mod);
    }

    private static List<Target> Plan(Stream original, Dictionary<string, (long Offset, int Size)> index, LocalMods.Manifest mod)
    {
        const string importRoot = "res://.godot/imported/";
        var targets = new List<Target>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        Span<byte> header = stackalloc byte[16];
        foreach (var texture in mod.Textures)
        {
            string name = texture.File.FullName;
            if (!index.TryGetValue(name + ".import", out var entry) || entry.Size is < 1 or > 8192)
                throw new InvalidDataException("Unknown Mod texture path: " + name);
            string import = MenuTexturePlan.ReadText(original, entry);
            if (!import.Contains("type=\"CompressedTexture2D\"", StringComparison.Ordinal))
                throw new InvalidDataException("Unsupported Mod texture target: " + name);
            bool found = false;
            foreach (string line in import.Split('\n'))
            {
                if (!line.StartsWith("path=", StringComparison.Ordinal) && !line.StartsWith("path.", StringComparison.Ordinal))
                    continue;
                int start = line.IndexOf("=\"" + importRoot, StringComparison.Ordinal);
                string value = line.TrimEnd('\r');
                if (start < 0 || !value.EndsWith(".ctex\"", StringComparison.Ordinal)) continue;
                string path = value[(start + 2)..^1];
                if (!index.TryGetValue(path[6..], out var data) || data.Size < 52 || !names.Add(path))
                    throw new InvalidDataException("Unsupported Mod texture target: " + name);
                original.Position = data.Offset;
                original.ReadExactly(header);
                if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x32545347 ||
                    BinaryPrimitives.ReadInt32LittleEndian(header[4..]) != 1 ||
                    BinaryPrimitives.ReadInt32LittleEndian(header[8..]) != texture.Width ||
                    BinaryPrimitives.ReadInt32LittleEndian(header[12..]) != texture.Height)
                    throw new InvalidDataException("Mod PNG must match the original texture size: " + name);
                found = true;
                targets.Add(new Target(texture, "res://" + name, path));
            }
            if (!found) throw new InvalidDataException("Unsupported Mod texture target: " + name);
        }
        return targets;
    }

    internal static IEnumerator<string> Mount(string documents, string root, string selected, Action<string> log)
    {
        string path = LocalMods.InstalledPath(root, selected);
        using var input = LocalMods.Open(path);
        string hash = Convert.ToHexString(SHA256.HashData(input))[..16];
        if (!selected.EndsWith("-" + hash + ".zip", StringComparison.Ordinal))
            throw new InvalidDataException("An installed Mod ZIP has changed.");
        input.Position = 0;
        using var archive = LocalMods.OpenArchive(input);
        string output = Path.Combine(LocalMods.Store(root), ".runtime-" + hash + ".pck");
        string partial = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        if (archive.Entries.Any(e => e.Name.EndsWith(".pck", StringComparison.OrdinalIgnoreCase)))
        {
            yield return "Preparing Mod PCK " + selected[..^21];
            try
            {
                LocalMods.Manifest visual;
                using (var stream = File.Create(partial)) visual = LocalMods.Read(archive, stream);
                File.Move(partial, output, overwrite: true);
                if (!ProjectSettings.LoadResourcePack(output, true)) throw new IOException("Could not mount Mod PCK.");
                log($"MOD visual PCK mounted id={visual.Id} resources={visual.Paths.Length}");
            }
            finally { File.Delete(partial); }
            yield break;
        }
        var mod = LocalMods.Read(archive);
        var targets = Plan(documents, mod);
        var scratch = Directory.CreateTempSubdirectory("AirspireMod-");
        try
        {
            var entries = new List<string>();
            using (var pack = new PckPacker())
            {
                Check(pack.PckStart(partial));
                int count = 0;
                foreach (var group in targets.GroupBy(target => target.Texture))
                {
                    yield return $"Preparing Mod texture {++count}/{mod.Textures.Count}";
                    string textureFile = Path.Combine(scratch.FullName, count + ".ctex");
                    WriteTexture(group.Key, textureFile);
                    foreach (var target in group)
                    {
                        if (ResourceLoader.HasCached(target.Resource) || ResourceLoader.HasCached(target.Imported))
                            throw new InvalidDataException("Mod texture was already loaded. Restart Airspire Mod Lab.");
                        Check(pack.AddFile(target.Imported, textureFile));
                        entries.Add(target.Imported);
                    }
                }
                Check(pack.Flush());
            }
            using (var built = File.OpenRead(partial)) OverlayCache.Index(built, entries);
            File.Move(partial, output, overwrite: true);
            if (!ProjectSettings.LoadResourcePack(output, true)) throw new IOException("Could not mount Mod textures.");
            log($"MOD textures mounted id={mod.Id} images={mod.Textures.Count}");
        }
        finally
        {
            File.Delete(partial);
            scratch.Delete(true);
        }

        static void Check(Error status)
        {
            if (status != Error.Ok) throw new IOException("Could not prepare Mod texture pack.");
        }
    }

    private static void WriteTexture(LocalMods.Texture texture, string output)
    {
        byte[] data = new byte[checked((int)texture.File.Length)];
        using (var stream = texture.File.Open())
        {
            stream.ReadExactly(data);
            if (stream.ReadByte() != -1) throw new InvalidDataException("Invalid Mod PNG length.");
        }
        using var image = new Image();
        if (image.LoadPngFromBuffer(data) != Error.Ok || image.GetWidth() != texture.Width || image.GetHeight() != texture.Height)
            throw new InvalidDataException("Could not decode Mod PNG: " + texture.File.FullName);
        image.Convert(Image.Format.Rgba8);
        var pixels = image.GetData();
        if (pixels.Length != checked(texture.Width * texture.Height * 4))
            throw new InvalidDataException("Invalid Mod PNG pixels.");
        using var writer = new BinaryWriter(File.Create(output));
        writer.Write(0x32545347);
        writer.Write(1);
        writer.Write(texture.Width);
        writer.Write(texture.Height);
        writer.Write(0);
        writer.Write(-1);
        writer.Write(new byte[12]);
        writer.Write(0); // raw Image data
        writer.Write((ushort)texture.Width);
        writer.Write((ushort)texture.Height);
        writer.Write(0);
        writer.Write((int)Image.Format.Rgba8);
        writer.Write(pixels);
    }
}
